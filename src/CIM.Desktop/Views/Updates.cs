using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CIM.Infrastructure;

namespace CIM.Desktop;

public partial class MainWindow
{
    private static readonly Version Installed = typeof(App).Assembly.GetName().Version!;
    private readonly DispatcherTimer _offerRetry = new() { Interval = TimeSpan.FromSeconds(1) };
    private Func<Version, CancellationToken, Task<UpdateInfo?>>? _checkUpdate;
    private Func<UpdateInfo, IProgress<int>, CancellationToken, Task>? _installUpdate;
    private Func<FileInfo, Task<bool>>? _openDeb;
    private Func<DirectoryInfo, Task<bool>>? _openDebDirectory;
    private FileInfo? _downloadedDeb;
    private UpdateInfo? _available;
    private CancellationTokenSource? _updateWork;
    private bool _updatePending, _returnToProfile;

    private bool UpgradeBlocked => _connecting || _meetingWindow != null || _node.HasActiveFileTransfers ||
        _sending || !FileButton.IsEnabled || _shareDownload != null;

    private void ConfigurePlatformUpdates()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        if (OperatingSystem.IsWindows()) ConfigureClient(() => new UpdateClient());
        else if (OperatingSystem.IsLinux()) ConfigureLinuxUpdates(() => new UpdateClient(UpdatePackage.Linux),
            file => Launcher.LaunchFileInfoAsync(file), directory => Launcher.LaunchDirectoryInfoAsync(directory));
    }

    internal void ConfigureLinuxUpdates(Func<UpdateClient> create, Func<FileInfo, Task<bool>> openDeb,
        Func<DirectoryInfo, Task<bool>> openDirectory)
    {
        _openDeb = openDeb;
        _openDebDirectory = openDirectory;
        ConfigureClient(create);
    }

    private void ConfigureClient(Func<UpdateClient> create)
    {
        // Rechecking in the same session must not remove a DEB still in use by
        // the graphical installer, nor a download the user is locating manually.
        bool first = true;
        ConfigureUpdates(async (version, token) =>
        {
            var client = create();
            if (first)
            {
                first = false;
                await Task.Run(() => client.CleanupLaunchedAsync(token), token);
            }
            return await client.CheckAsync(version, token);
        }, (update, progress, token) => DownloadAndLaunchAsync(create(), update, progress, token));
    }

    internal void ConfigureUpdates(Func<Version, CancellationToken, Task<UpdateInfo?>> check,
        Func<UpdateInfo, IProgress<int>, CancellationToken, Task> install)
    {
        _checkUpdate = check;
        _installUpdate = install;
        UpdateButton.IsVisible = true;
        CurrentVersion.Text = $"当前版本 {Installed.ToString(3)}   ·   {(_openDeb != null ? "Linux" : "Windows")} x64";
        ToolTip.SetTip(ReleaseSource, UpdateClient.ReleasesPage);
        Opened += CheckOnStartup;
        Activated += (_, _) =>
        {
            if (_updatePending) Dispatcher.UIThread.Post(OfferWhenReady, DispatcherPriority.Background);
        };
        _offerRetry.Tick += (_, _) => OfferWhenReady();
        Closed += (_, _) =>
        {
            _offerRetry.Stop();
            _updateWork?.Cancel();
        };
    }

    private async void CheckOnStartup(object? sender, EventArgs e)
    {
        Opened -= CheckOnStartup;
        await CheckAsync(background: true);
    }

    private void OfferWhenReady()
    {
        _offerRetry.Stop();
        // Never activate a hidden window or replace onboarding, another prompt or an active call.
        if (_closed || !_ready || !_updatePending || _available == null || _startInTray ||
            !IsVisible || WindowState == WindowState.Minimized || !IsActive) return;
        if (DialogOpen || UpgradeBlocked || _pendingRoom != null)
        {
            _offerRetry.Start();
            return;
        }
        ShowUpdateDialog();
        ShowOffer(_available);
    }

    private void ShowUpdateDialog()
    {
        _updatePending = false;
        _offerRetry.Stop();
        DismissComposerPopups();
        _returnToProfile = Overlay.IsVisible;
        Overlay.IsVisible = false;
        Workspace.IsEnabled = false;
        UpgradeOverlay.IsVisible = true;
        UpdateLater.Focus();
    }

    private async void OpenUpdates(object? sender, RoutedEventArgs e)
    {
        if (_closed || !_ready || UpgradeOverlay.IsVisible) return;
        // A manual request supersedes any unfinished startup check.
        _updateWork?.Cancel();
        ShowUpdateDialog();
        await CheckAsync(background: false);
    }

    private async void RetryCheck(object? sender, RoutedEventArgs e)
    {
        if (_updateWork == null && UpgradeOverlay.IsVisible) await CheckAsync(background: false);
    }

    private void CloseUpdates(object? sender, RoutedEventArgs e)
    {
        _updateWork?.Cancel();
        _updateWork = null;
        _downloadedDeb = null;
        DebPath.IsVisible = false;
        DebPath.Text = null;
        UpgradeOverlay.IsVisible = false;
        Overlay.IsVisible = _returnToProfile;
        Workspace.IsEnabled = !_returnToProfile;
        RefreshLayout();
        if (_returnToProfile) ProfileUpdates.Focus();
        else Draft.Focus();
        Dispatcher.UIThread.Post(ResumeNotification, DispatcherPriority.Background);
    }

    private void ShowOffer(UpdateInfo update)
    {
        UpdateTitle.Text = "发现新版本，是否更新？";
        ReleaseVersion.Text = $"CIM {update.Version}";
        PackageSize.Text = (_openDeb != null ? "DEB · " : "") + Display.FileSize(update.Size);
        ReleaseCard.IsVisible = true;
        UpgradeStatus.Text = _openDeb != null
            ? "校验 DEB 后交给系统安装器，请在系统中确认。便携版用户将安装系统版，原目录和聊天资料会保留。"
            : "下载并校验安装包后，Windows 将请求管理员授权。安装向导启动后，CIM 会退出。";
        UpgradeAction.Content = _openDeb != null ? "下载并打开" : "下载并安装";
        UpgradeProgress.IsVisible = CheckUpdatesButton.IsVisible = false;
        UpgradeAction.IsVisible = true;
        UpdateLater.Content = "稍后";
        UpdateLater.Focus();
    }

    private async Task CheckAsync(bool background)
    {
        if (_checkUpdate == null) return;
        using var work = new CancellationTokenSource();
        _updateWork = work;
        if (!background)
        {
            ReleaseCard.IsVisible = CheckUpdatesButton.IsVisible = UpgradeAction.IsVisible = false;
            UpgradeProgress.IsIndeterminate = UpgradeProgress.IsVisible = true;
            UpdateTitle.Text = "正在检查更新";
            UpgradeStatus.Text = "正在从 GitHub 获取最新正式版并验证发布签名…";
            UpdateLater.Content = "取消";
            UpdateLater.Focus();
        }
        try
        {
            var update = await _checkUpdate(Installed, work.Token);
            if (work.IsCancellationRequested || _closed) return;
            if (_openDeb != null && update != null && !update.FileName.EndsWith(".deb", StringComparison.Ordinal))
                throw new InvalidDataException("更新清单不是 Linux DEB 安装包。");
            _available = update;
            UpdateDot.IsVisible = update != null;
            if (background)
            {
                _updatePending = update != null;
                if (_updatePending) Dispatcher.UIThread.Post(OfferWhenReady, DispatcherPriority.Background);
            }
            else if (update != null) ShowOffer(update);
            else
            {
                UpgradeProgress.IsVisible = false;
                UpdateTitle.Text = "已是最新版本";
                UpgradeStatus.Text = "你正在使用 CIM 最新正式版。下次启动时会自动检查更新。";
                UpdateLater.Content = "知道了";
            }
        }
        catch (Exception ex)
        {
            // Offline LAN chat is independent of GitHub. Report errors only on an explicit check.
            if (!background && !work.IsCancellationRequested && !_closed)
            {
                UpgradeProgress.IsVisible = false;
                CheckUpdatesButton.IsVisible = true;
                UpdateTitle.Text = "检查更新失败";
                UpgradeStatus.Text = ex.Message;
                UpdateLater.Content = "关闭";
            }
        }
        finally { if (_updateWork == work) _updateWork = null; }
    }

    private void EnsureReadyToUpgrade()
    {
        if (UpgradeBlocked) throw new InvalidOperationException("请先退出会议并等待文件传输完成，再下载并安装。");
        if (!IsVisible || WindowState == WindowState.Minimized)
            throw new InvalidOperationException("窗口已收起，更新已取消。请重新下载并安装。");
    }

    private async void InstallUpdate(object? sender, RoutedEventArgs e)
    {
        if (_closed || _updateWork != null || !UpgradeOverlay.IsVisible || !UpgradeAction.IsVisible ||
            _available is not { } update) return;
        using var work = new CancellationTokenSource();
        _updateWork = work;
        try
        {
            if (_downloadedDeb?.Directory is { } directory && _openDebDirectory != null)
            {
                try { if (await _openDebDirectory(directory)) return; }
                catch (Exception) { /* The path remains selectable on desktops without a file manager. */ }
                if (!_closed && !work.IsCancellationRequested)
                    UpgradeStatus.Text = "未能打开文件夹。请复制下方路径，在文件管理器中用系统安装器打开 DEB。";
                return;
            }
            if (_installUpdate == null) return;
            EnsureReadyToUpgrade();
            UpdateTitle.Text = "正在下载更新";
            UpgradeProgress.IsIndeterminate = false;
            UpgradeProgress.Value = 0;
            UpgradeProgress.IsVisible = true;
            UpgradeAction.IsVisible = false;
            UpdateLater.Content = "取消下载";
            UpdateLater.Focus();
            UpgradeStatus.Text = "正在从 GitHub 下载安装包…";
            var progress = new Progress<int>(value =>
            {
                if (_updateWork != work || work.IsCancellationRequested) return;
                UpgradeProgress.Value = value;
                UpgradeStatus.Text = value < 100 ? $"已下载 {value}%" : "正在校验安装程序，请稍候。";
            });
            await _installUpdate(update, progress, work.Token);
            if (_openDeb == null && !_closed && !work.IsCancellationRequested) Close();
        }
        catch (Exception ex)
        {
            if (_closed || work.IsCancellationRequested) return;
            ShowOffer(update);
            UpgradeStatus.Text = ex is Win32Exception { NativeErrorCode: 1223 }
                ? "已取消管理员授权，CIM 将继续运行。" : ex.Message;
        }
        finally { if (_updateWork == work) _updateWork = null; }
    }

    private async Task DownloadAndLaunchAsync(UpdateClient client, UpdateInfo update, IProgress<int> progress,
        CancellationToken token)
    {
        var path = await client.DownloadAsync(update, progress, token);
        var started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            using var verified = await client.OpenVerifiedAsync(path, token);
            token.ThrowIfCancellationRequested();
            // An incoming file can have started while the installer was downloading.
            EnsureReadyToUpgrade();
            if (_openDeb != null)
            {
                var file = new FileInfo(verified.Name);
                if (file.Name != update.FileName || file.Extension != ".deb")
                    throw new InvalidDataException("下载文件不是预期的 DEB 安装包。");
                bool opened;
                try { opened = await _openDeb(file); }
                catch (Exception) { opened = false; }
                // A desktop association can open an archive viewer instead of an
                // installer. Leave the verified file available in either case.
                started = true;
                client.MarkLaunched(path);
                if (_closed || token.IsCancellationRequested) return;
                _downloadedDeb = file;
                UpdateTitle.Text = "DEB 已下载并校验";
                UpgradeStatus.Text = opened
                    ? "已请求系统打开 DEB。若未出现安装器，请在文件夹中选择软件包安装器打开。安装完成后，从应用菜单重新启动 CIM。"
                    : "未能启动系统安装器。请在文件夹中手动打开下方 DEB，安装完成后从应用菜单重新启动 CIM。";
                DebPath.Text = file.FullName;
                DebPath.IsVisible = true;
                UpgradeProgress.IsVisible = false;
                UpgradeAction.Content = "打开所在文件夹";
                UpgradeAction.IsVisible = true;
                UpdateLater.Content = "关闭";
                UpdateLater.Focus();
                return;
            }
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var installer = new ProcessStartInfo
            {
                FileName = verified.Name,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            };
            using var process = Process.Start(installer) ?? throw new IOException("无法启动安装向导。");
            started = true;
            client.MarkLaunched(path);
        }
        finally { if (!started) client.Discard(path); }
    }
}

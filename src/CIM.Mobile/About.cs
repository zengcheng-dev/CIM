using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private static readonly Version InstalledVersion = typeof(MobileShell).Assembly.GetName().Version!;
    private MobileUpdate? _suggestedUpdate;
    private CancellationTokenSource? _startupCheck;

    public async Task CheckUpdatesOnStartupAsync()
    {
        if (_disposed || _startupCheck != null) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _startupCheck = work;
        try
        {
            var update = await _platform.CheckUpdateAsync(InstalledVersion, work.Token);
            if (work.IsCancellationRequested || update == null) return;
            _suggestedUpdate = update;
            if (!_active || _sheet.IsVisible || _toast.IsVisible || _downloadNotice.IsVisible) return;
            Notify($"发现 CIM {update.Version}，点此查看");
            _toast.Tag = update;
        }
        catch (Exception) { /* LAN chat remains usable offline. A manual check shows errors. */ }
        finally { _startupCheck = null; }
    }

    private StackPanel AboutPanel()
    {
        static TextBlock Info(string text) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse(Muted), FontSize = 13, LineHeight = 20
        };
        var check = Tap("CheckUpdates", "检查更新", Label("检查更新", 14, Blue, true));
        check.Background = Brush.Parse("#EBF3FF");
        check.Padding = new(12, 0);
        var status = Info("");
        status.Name = "UpdateStatus";
        status.IsVisible = false;
        var repository = Tap("ProjectRepository", "在 GitHub 打开 CIM 仓库",
            new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children =
            {
                MobileIcon.Make("GitHub", 20, Ink),
                Place(new Border { Margin = new(10, 0), Child = Label("zengcheng-dev/CIM", 14) }, 1),
                Place(MobileIcon.Make("arrow", 18, Blue), 2)
            } }, async () =>
            {
                try { await _platform.OpenWebLinkAsync(new Uri("https://github.com/zengcheng-dev/CIM")); }
                catch (Exception) { Notify("无法打开 GitHub，请检查浏览器。"); }
            });
        repository.HorizontalAlignment = repository.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        repository.Background = Brush.Parse("#F2F5F9");
        repository.Padding = new(12, 0);

        CancellationTokenSource? pending = null;
        var download = Primary("DownloadUpdate", "下载并安装", () => { });
        download.IsVisible = false;
        var cancel = Tap("CancelUpdate", "取消下载", Label("取消下载", 14, Blue), () => pending?.Cancel());
        cancel.IsVisible = false;
        var panel = new StackPanel
        {
            Spacing = 8, Margin = new(0, 6, 0, 4), Children =
            {
                new Grid { ColumnDefinitions = new("*,Auto"), Children =
                {
                    Label($"CIM  {InstalledVersion.ToString(3)}", 16, Ink, true), Place(check, 1)
                }},
                status, download, cancel, repository,
                Label("局域网权限", 14, Ink, true),
                Info("用于查找同一网络里的设备、聊天和传文件。"),
                Label("文件和聊天记录", 14, Ink, true),
                Info("长按附件可保存到系统“下载”。卸载 CIM 会删除聊天记录和应用内的附件。"),
                Label("安装应用", 14, Ink, true),
                Info("打开 APK 或更新 CIM 时，由系统请你确认安装。")
            }
        };
        panel.DetachedFromVisualTree += (_, _) => pending?.Cancel();
        panel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && !panel.IsVisible) pending?.Cancel();
        };
        void Offer(MobileUpdate? update)
        {
            status.IsVisible = true;
            download.IsVisible = update != null;
            status.Text = update == null ? "已是最新版本。" :
                $"发现 CIM {update.Version}  ·  {MobileBubble.SizeOf(update.Size)}。下载并校验后由系统确认安装。";
        }
        if (_suggestedUpdate != null) Offer(_suggestedUpdate);

        check.Click += async (_, _) =>
        {
            if (_disposed || pending != null) return;
            _startupCheck?.Cancel();
            using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            pending = work;
            _suggestedUpdate = null;
            check.IsEnabled = download.IsVisible = false;
            status.Text = "正在从 GitHub 检查更新…";
            status.IsVisible = true;
            try
            {
                var result = await _platform.CheckUpdateAsync(InstalledVersion, work.Token);
                if (work.IsCancellationRequested) return;
                Offer(_suggestedUpdate = result);
            }
            catch (Exception ex)
            {
                if (!work.IsCancellationRequested) status.Text = $"检查更新失败。{ex.Message}";
            }
            finally
            {
                if (work.IsCancellationRequested) status.IsVisible = false;
                pending = null;
                check.IsEnabled = true;
            }
        };
        download.Click += async (_, _) =>
        {
            if (_disposed || pending != null || _suggestedUpdate is not { } update) return;
            if (_node.HasActiveFileTransfers || _downloading.Count > 0 || _attachmentActions.Count > 0)
            {
                status.Text = "正在传文件，请稍后再更新。";
                return;
            }
            using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            pending = work;
            check.IsEnabled = download.IsVisible = false;
            cancel.IsVisible = true;
            status.Text = "正在下载…";
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    if (pending == work && !work.IsCancellationRequested)
                        status.Text = percent < 100 ? $"正在下载 {percent}%" : "正在校验安装包…";
                });
                await update.InstallAsync(progress, work.Token);
                status.Text = "已交给系统安装器，请按系统提示操作。";
            }
            catch (OperationCanceledException) { status.Text = "已取消下载。"; }
            catch (Exception ex) { status.Text = $"更新失败。{ex.Message}"; }
            finally
            {
                pending = null;
                cancel.IsVisible = false;
                check.IsEnabled = download.IsVisible = true;
            }
        };
        return panel;
    }
}

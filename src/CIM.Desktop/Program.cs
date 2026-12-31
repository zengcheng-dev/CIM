using CIM.Infrastructure;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using CIM.Core;
using System.Security.Cryptography;
using System.Text;

namespace CIM.Desktop;

public sealed class App : Application
{
    internal ChatNode Node { get; private set; } = null!;
    private DesktopProfile? _profile;
    private static EventWaitHandle? _activate;
    private RegisteredWaitHandle? _registration;
    private static string LegacyDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CIM", "Lan");
    private static string? OverrideDirectory => Environment.GetEnvironmentVariable("CIM_DATA_DIR");

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            // A second shortcut invocation can only signal "show". No command line or files cross instances.
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(OverrideDirectory ?? LegacyDirectory)).ToUpperInvariant();
                    var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
                    _activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CIM.Show." + key, out var first);
                    if (!first)
                    {
                        if (!WindowsStartup.IsLoginLaunch(args)) _activate.Set();
                        return 0;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or WaitHandleCannotBeOpenedException)
                {
                    // The exclusive profile lock below remains authoritative.
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
            return AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace()
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
        }
        finally
        {
            (Current as App)?._registration?.Unregister(null);
            _activate?.Dispose();
            if (Current is App app)
            {
                try
                {
                    if (app.Node != null)
                        Task.Run(async () => await app.Node.DisposeAsync()).GetAwaiter().GetResult();
                }
                finally { app._profile?.Dispose(); }
            }
        }
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var custom = OverrideDirectory;
            var installed = OperatingSystem.IsWindows() && custom == null &&
                string.Equals(Path.GetFileName(Environment.ProcessPath), "CIM.Desktop.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"));
            DesktopProfile OpenProfile() => DesktopProfile.Open(LegacyDirectory, installed ? AppContext.BaseDirectory : null, custom);

            // A legacy archive can contain gigabytes of local files. Give the first
            // launch a responsive progress window while copying on a worker thread.
            if (installed && DesktopProfile.NeedsMigrationProgress(LegacyDirectory, AppContext.BaseDirectory))
            {
                var progress = new Window
                {
                    Title = "CIM · 本机资料", CanResize = false, Width = 420, SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(26), Spacing = 14, Children =
                        {
                            new TextBlock { Text = "正在迁移聊天记录和附件", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                            new ProgressBar { IsIndeterminate = true, Height = 5 },
                            new TextBlock { Text = "旧资料会保留。文件较多时可能需要几分钟，完成后将自动进入 CIM。",
                                TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Avalonia.Media.Brush.Parse("#58647A") }
                        }
                    }
                };
                desktop.MainWindow = progress;
                progress.Closing += (_, e) =>
                {
                    if (desktop.MainWindow == progress && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true;
                };
                progress.Opened += async (_, _) =>
                {
                    try { StartClient(desktop, await Task.Run(OpenProfile), installed); }
                    catch (Exception ex) { desktop.MainWindow = StartupFailure(ex); }
                    desktop.MainWindow!.Show();
                    progress.Close();
                };
            }
            else
            {
                try { StartClient(desktop, OpenProfile(), installed); }
                catch (Exception ex) { desktop.MainWindow = StartupFailure(ex); }
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void StartClient(IClassicDesktopStyleApplicationLifetime desktop, DesktopProfile profile, bool installed)
    {
        _profile = profile;
        Node = LanClient.Create(_profile.Folder);
        // Initialize only the codec libraries here. GPU sessions are per active screen.
        Node.EnableHevc = ScreenCodecs.Available;
        if (OperatingSystem.IsLinux() && OverrideDirectory == null &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "System.Private.CoreLib.dll")))
            Node.ConfigureArchiveDefault(Path.Combine(AppContext.BaseDirectory, "Files", Node.Id[..12]));
        var window = new MainWindow();
        desktop.MainWindow = window;
        if (_profile.Notice is { } notice) window.Opened += (_, _) => window.ShowNotice(notice);
        if (OperatingSystem.IsWindows())
        {
            window.Opened += window.AttachTray;
            // Only the published, self-contained app with its normal profile owns the login entry.
            if (installed && Environment.ProcessPath is { } exe)
                window.ConfigureStartup(new WindowsStartup(new CurrentUserStartupStore(), exe),
                    WindowsStartup.IsLoginLaunch(desktop.Args));
        }
        if (_activate != null)
            _registration = ThreadPool.RegisterWaitForSingleObject(_activate,
                (_, _) => Dispatcher.UIThread.Post(window.RestoreWindow), null, Timeout.Infinite, false);
    }

    private static Window StartupFailure(Exception ex)
    {
        return new Window
        {
            Title = "CIM", Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new TextBlock
            {
                Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Text = "CIM 启动失败。请检查程序是否已经打开、磁盘空间是否充足，以及能否读写资料目录。\n\n" + ex.Message
            }
        };
    }
}

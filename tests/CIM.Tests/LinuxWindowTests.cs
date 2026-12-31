using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void CheckResizeHandles(Window window)
    {
        double w = window.Bounds.Width, h = window.Bounds.Height;
        var grips = window.FindControl<Panel>("ResizeHandles")!.Children;
        if (grips.Count != 8) throw new Exception("Linux 需要四边和四角缩放");
        foreach (var (x, y, edge) in new (double, double, WindowEdge)[]
        {
            (w/2, 2, WindowEdge.North), (w/2, h-2, WindowEdge.South),
            (2, h/2, WindowEdge.West), (w-2, h/2, WindowEdge.East),
            (5, 5, WindowEdge.NorthWest), (w-5, 5, WindowEdge.NorthEast),
            (5, h-5, WindowEdge.SouthWest), (w-5, h-5, WindowEdge.SouthEast)
        })
            if (window.InputHitTest(new Point(x, y)) is not Border { Tag: WindowEdge target } || target != edge)
                throw new Exception($"Linux 缩放边缘命中错误 {edge}");
        foreach (var name in new[] { "CloseButton", "MaxButton", "MinButton" })
        {
            var button = window.FindControl<Button>(name)!;
            var center = button.TranslatePoint(new Point(button.Bounds.Width/2, button.Bounds.Height/2), window)!.Value;
            if (window.InputHitTest(center) is Border { Tag: WindowEdge })
                throw new Exception("缩放区域挡住了标题栏按钮");
        }
    }

    // Exercise the X11 window configuration even when CI runs on Windows.
    private static void TestLinuxWindow(string directory)
    {
        var network = new Preview.PreviewNetwork([]);
        var node = new ChatNode(new ChatStore(directory), network, (_, _, _) => network);
        var window = new MainWindow(node, linux: true);
        T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
        // Window.Close() is a programmatic quit. Invoke the headless backend's WM callback instead.
        bool SystemCloseCanceled()
        {
            var callback = typeof(IWindowImpl).GetProperty("Closing", BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(window.PlatformImpl);
            return ((Func<WindowCloseReason, bool>)callback!)(WindowCloseReason.WindowClosing);
        }
        void CheckFrame(string image)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("Linux 窗口渲染失败");
            var maximized = window.WindowState == WindowState.Maximized;
            if (window.SystemDecorations != SystemDecorations.None || window.ExtendClientAreaToDecorationsHint ||
                !window.TransparencyLevelHint.Contains(WindowTransparencyLevel.Transparent) ||
                !Get<StackPanel>("CaptionButtons").IsVisible || !Get<Button>("CloseButton").IsEffectivelyVisible ||
                !Get<Button>("MinButton").IsEffectivelyVisible ||
                Get<Border>("Frame").CornerRadius != new CornerRadius(maximized ? 0 : 16) ||
                Get<Border>("Frame").BorderThickness != new Thickness(maximized ? 0 : 1))
                throw new Exception($"Linux 只应显示一套自绘按钮，最大化时去掉圆角和边框。{image}");
            if (Get<Panel>("ResizeHandles").IsVisible != (window.CanResize && !maximized))
                throw new Exception($"Linux 边缘缩放状态错误。{image}");
            if (window.ActualTransparencyLevel == WindowTransparencyLevel.None &&
                window.Background != Get<Border>("Frame").Background)
                throw new Exception("不支持透明时应使用浅色背景");
            var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
            if (string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, image));
            // Headless uses an opaque framebuffer. Render the actual client frame
            // to a separate alpha surface to also inspect the composited corners.
            using var client = new RenderTargetBitmap(frame.PixelSize);
            client.Render(Get<Border>("Frame"));
            client.Save(Path.Combine(previews, "frame-" + image));
        }

        try
        {
            window.Show();
            CheckFrame("linux-join.png");
            if (window.CanResize || !Get<Grid>("Onboarding").IsVisible || !Get<Border>("JoinDragArea").IsVisible ||
                Get<Button>("MaxButton").IsVisible ||
                SystemCloseCanceled() || window.IsVisible)
                throw new Exception("Linux 首次加入时应允许系统直接关闭");

            window = new MainWindow(node, linux: true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var nickname = Get<TextBox>("Nickname");
            nickname.Focus();
            nickname.Text = "小夏";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            CheckFrame("linux-lobby.png");
            if (!window.CanResize || !Get<Grid>("Workspace").IsVisible || !Get<Button>("MaxButton").IsEffectivelyVisible ||
                Get<Grid>("NavigationColumn").RowDefinitions[0].ActualHeight != 84 ||
                Get<Grid>("PeopleColumn").RowDefinitions[0].ActualHeight != 84 ||
                Get<Grid>("ConversationHeader").Height != 84 ||
                Get<Button>("DetailsButton").VerticalAlignment != VerticalAlignment.Bottom)
                throw new Exception("Linux 大厅与 Windows 的工具栏布局不一致");
            CheckResizeHandles(window);
            TestComposerResize(window, "linux");

            Click(Get<Button>("Shares"));
            Click(Get<Button>("MaxButton"));
            CheckFrame("linux-shares.png");
            if (window.WindowState != WindowState.Maximized || !Get<Grid>("SharePane").IsVisible ||
                Get<Grid>("SharePane").RowDefinitions[0].ActualHeight != 84 ||
                Get<Button>("OpenOwnShare").VerticalAlignment != VerticalAlignment.Bottom)
                throw new Exception("Linux 共享页最大化或标题布局异常");
            Click(Get<Button>("MaxButton"));
            CheckFrame("linux-restored.png");
            if (window.WindowState != WindowState.Normal) throw new Exception("Linux 还原按钮失效");
            foreach (var name in new[] { "MinButton", "CloseButton" })
            {
                Click(Get<Button>(name));
                if (window.WindowState != WindowState.Minimized || !window.IsVisible)
                    throw new Exception($"Linux 的 {name} 未最小化到任务栏");
                window.RestoreWindow();
            }
            if (!SystemCloseCanceled() ||
                window.WindowState != WindowState.Minimized || !window.IsVisible)
                throw new Exception("无托盘时系统关闭应最小化到任务栏");
            window.RestoreWindow();
            if (window.WindowState != WindowState.Normal || !window.IsVisible)
                throw new Exception("从任务栏恢复失败");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (window.IsVisible) throw new Exception("主动退出时不应拦截关闭");
        Dispatcher.UIThread.RunJobs(); // A restore can still have an activation queued after quit.

        network = new Preview.PreviewNetwork([]);
        node = new ChatNode(new ChatStore(directory), network, (_, _, _) => network);
        window = new MainWindow(node, linux: true);
        var installed = typeof(App).Assembly.GetName().Version!;
        var next = new Version(installed.Major, installed.Minor, installed.Build + 1);
        var update = new UpdateInfo(next, new UpdateManifest(next.ToString(),
            UpdateManifest.PackageName(next.ToString()), 12345, "", ""));
        int checks = 0;
        Uri? browser = null;
        window.ConfigureLinuxUpdates((version, _) =>
        {
            if (version != installed) throw new Exception("Linux 检查更新版本错误");
            return Task.FromResult<UpdateInfo?>(++checks == 1 ? update : null);
        }, uri => { browser = uri; return Task.FromResult(true); });
        try
        {
            window.Show();
            CheckFrame("linux-reopen.png");
            if (Math.Abs(Get<Border>("Composer").Bounds.Height - 204) > 1)
                throw new Exception("重启后未恢复桌面端输入框高度");
            if (Get<Grid>("Onboarding").IsVisible || !window.CanResize || !Get<Grid>("Workspace").IsVisible)
                throw new Exception("保存昵称后直接启动应保留自绘按钮和可调整大小的工作区");
            Click(Get<Button>("SettingsButton"));
            Get<TabControl>("SettingsTabs").SelectedIndex = 2;
            Dispatcher.UIThread.RunJobs();
            if (checks != 0 || !Get<Button>("ProfileUpdates").IsEffectivelyVisible)
                throw new Exception("Linux 只应在关于页手动检查更新");
            Click(Get<Button>("ProfileUpdates"));
            if (browser != null || Get<TextBlock>("ReleaseVersion").Text != $"CIM {next}" ||
                Get<TextBlock>("PackageSize").Text != "DEB" || Get<Button>("UpgradeAction").Content as string != "下载 DEB")
                throw new Exception("Linux 应显示对应平台的确认信息");
            Click(Get<Button>("UpgradeAction"));
            if (browser != update.LinuxDownload || !window.IsVisible || !Get<Grid>("Overlay").IsVisible)
                throw new Exception("下载 DEB 后应返回个人设置");
            Click(Get<Button>("ProfileUpdates"));
            if (checks != 2 || Get<TextBlock>("UpdateTitle").Text != "已是最新版本" ||
                Get<Button>("UpgradeAction").IsVisible || Get<TextBlock>("UpgradeStatus").Text!.Contains("自动"))
                throw new Exception("Linux 手动检查最新版本提示错误");
            Click(Get<Button>("UpdateLater"));
            Click(Get<Button>("AltButton"));
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var bounds = MainWindow.WorkspaceBounds(new PixelRect(-1536, 30, 1536, 840), 1.5);
        if (bounds.Client != new Size(1024, 560) || bounds.Position != new PixelPoint(-1536, 30))
            throw new Exception("缩放后窗口外框超出可用工作区");
        bounds = MainWindow.WorkspaceBounds(new PixelRect(0, 0, 1920, 1080), 1);
        if (bounds.Client != new Size(1060, 708) || bounds.Position != new PixelPoint(430, 186))
            throw new Exception("自绘窗口应直接按可用工作区居中");

        foreach (var dialog in new Window[] { new GroupDialog(), new MeetingWindow(), new VideoPreviewWindow(),
                     new PictureWindow(new RenderTargetBitmap(new PixelSize(2, 2)), "preview.png") })
        {
            if (dialog.SystemDecorations != SystemDecorations.Full || dialog.ExtendClientAreaToDecorationsHint)
                throw new Exception($"窗口 {dialog.Title} 应使用系统标题栏");
            dialog.Close();
        }
    }
}

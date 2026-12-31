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
    // Exercise the Linux client area on every CI host. The actual title bar belongs to the WM.
    private static void TestLinuxWindow(string directory)
    {
        var network = new Preview.PreviewNetwork([]);
        var node = new ChatNode(new ChatStore(directory), network, (_, _, _) => network);
        var window = new MainWindow(node, nativeTitleBar: true);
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
            if (window.SystemDecorations != SystemDecorations.Full || window.ExtendClientAreaToDecorationsHint ||
                window.TransparencyLevelHint.Contains(WindowTransparencyLevel.Transparent) ||
                Get<StackPanel>("CaptionButtons").IsVisible || Get<Button>("CloseButton").IsEffectivelyVisible ||
                Get<Border>("Frame").CornerRadius != default || Get<Border>("Frame").BorderThickness != default)
                throw new Exception("Linux 出现自绘窗口装饰或重复关闭按钮");
            var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
            if (string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, image));
        }

        try
        {
            window.Show();
            CheckFrame("linux-join.png");
            if (window.CanResize || !Get<Grid>("Onboarding").IsVisible || Get<Border>("JoinDragArea").IsVisible ||
                SystemCloseCanceled() || window.IsVisible)
                throw new Exception("Linux 首次加入时应允许系统直接关闭");

            window = new MainWindow(node, nativeTitleBar: true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var nickname = Get<TextBox>("Nickname");
            nickname.Focus();
            nickname.Text = "小夏";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            CheckFrame("linux-lobby.png");
            if (!window.CanResize || !Get<Grid>("Workspace").IsVisible || Get<Button>("MaxButton").IsVisible ||
                Get<Grid>("NavigationColumn").RowDefinitions[0].ActualHeight != 64 ||
                Get<Grid>("PeopleColumn").RowDefinitions[0].ActualHeight != 64 ||
                Get<Grid>("ConversationPane").RowDefinitions[0].ActualHeight != 64 ||
                Get<Button>("DetailsButton").VerticalAlignment != VerticalAlignment.Center)
                throw new Exception("Linux 大厅没有回收标题栏空间");

            Click(Get<Button>("Shares"));
            window.WindowState = WindowState.Maximized;
            CheckFrame("linux-shares.png");
            if (!Get<Grid>("SharePane").IsVisible || Get<Grid>("SharePane").RowDefinitions[0].ActualHeight != 64 ||
                Get<Button>("OpenOwnShare").VerticalAlignment != VerticalAlignment.Center)
                throw new Exception("Linux 共享页标题错位");
            window.WindowState = WindowState.Normal;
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
        window = new MainWindow(node, nativeTitleBar: true);
        try
        {
            window.Show();
            CheckFrame("linux-reopen.png");
            if (Get<Grid>("Onboarding").IsVisible || !window.CanResize || !Get<Grid>("Workspace").IsVisible)
                throw new Exception("保存昵称后直接启动应保留系统标题栏和可调整大小的工作区");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var bounds = MainWindow.WorkspaceBounds(new PixelRect(-1536, 30, 1536, 840), 1.5, true,
            new Size(694, 472), new Size(690, 438));
        if (bounds.Client != new Size(1020, 526) || bounds.Position != new PixelPoint(-1536, 30))
            throw new Exception("缩放后窗口外框超出可用工作区");
        bounds = MainWindow.WorkspaceBounds(new PixelRect(0, 0, 1920, 1080), 1, true, null, default);
        if (bounds.Client != new Size(1060, 708) || bounds.Position != new PixelPoint(430, 170))
            throw new Exception("未获取系统边框信息时应预留标题栏并居中");

        foreach (var dialog in new Window[] { new GroupDialog(), new MeetingWindow(), new VideoPreviewWindow(),
                     new PictureWindow(new RenderTargetBitmap(new PixelSize(2, 2)), "preview.png") })
        {
            if (dialog.SystemDecorations != SystemDecorations.Full || dialog.ExtendClientAreaToDecorationsHint)
                throw new Exception($"窗口 {dialog.Title} 应使用系统标题栏");
            dialog.Close();
        }
    }
}

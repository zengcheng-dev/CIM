using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;
using SkiaSharp;

namespace CIM.Tests;

public static class AssistanceTests
{
    private sealed class SimulatedWindow : IAssistanceTarget
    {
        public bool IsCurrent { get; set; } = true;
        public int Clicks, Cancelled;
        public bool Apply(RemoteInput input) { Clicks++; return true; }
        public void Cancel() => Cancelled++;
    }

    public static void Run()
    {
        // Wide and portrait pictures centered within a square viewer, including a 2x display.
        var size = new Size(800, 800);
        if (!AssistanceInput.TryMap(size, new(1920, 1080), new(400, 400), out var p) ||
            p != new Point(.5, .5) || AssistanceInput.TryMap(size, new(1920, 1080), new(100, 174), out _) ||
            AssistanceInput.TryMap(size, new(1080, 1920), new(625, 250), out _) ||
            AssistanceInput.TryMap(size, new(1080, 1920), new(double.NaN, 250), out _) ||
            AssistanceInput.TryMap(size, default, default, out _) ||
            AssistanceInput.ToPixels(new(3840, 2160), new(RemoteInputKind.Move, 1, 1)) != new PixelPoint(3839, 2159))
            throw new Exception("等比缩放、黑边或高 DPI 坐标映射出错");
        if (AssistanceInput.VirtualKey(Key.LeftCtrl) != 0 || AssistanceInput.VirtualKey(Key.F10) != 0 ||
            AssistanceInput.VirtualKey(Key.Escape) != 0 || AssistanceInput.VirtualKey(Key.A) != 'A' ||
            AssistanceInput.VirtualKey(Key.Enter) != 13) throw new Exception("按键范围错误");
        var id = Guid.NewGuid();
        var target = new SimulatedWindow();
        var click = new RemoteInput(RemoteInputKind.LeftDown, .1, .2);
        using var grant = new WindowGrant(id, target);
        if (!grant.Deliver(id, true, click)) throw new Exception("模拟窗口没有接收授权点击");
        target.IsCurrent = false;
        if (grant.Deliver(id, true, click)) throw new Exception("切换窗口未撤销控制");
        target.IsCurrent = true;
        if (grant.Deliver(id, true, click) || target.Cancelled != 1)
            throw new Exception("撤销后不能自动恢复控制");
        void Block(Guid? current, bool visible, RemoteInput input)
        {
            using var other = new WindowGrant(id, target);
            if (other.Deliver(current, visible, input) || target.Clicks != 1)
                throw new Exception("未授权、隐藏、过期或无效的操作到达模拟目标");
        }
        Block(null, true, click);
        Block(Guid.NewGuid(), true, click);
        Block(id, false, click);
        Block(id, true, new(RemoteInputKind.KeyDown, Value: 0x5b));
        Block(id, true, new(RemoteInputKind.Move, 1.2));
    }

    // Only the viewing side has a window. The sharing side is a protocol peer with a
    // synthetic slide and an in-memory input queue. No capture or native adapter exists.
    internal static void RunDesktop(MainWindow window, ChatNode other, string? previews)
    {
        CheckFrameAge();
        static void Click(Window w, string name) =>
            w.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(window, "AssistButton");
        Click(window, "ConfirmButton");
        Wait(() => window.ActiveMeeting is { IsVisible: true });
        var viewer = window.ActiveMeeting!;
        var control = viewer.FindControl<Button>("ControlButton")!;
        if (!viewer.Session.IsAssistance || !viewer.Title!.Contains("远程控制") ||
            !viewer.FindControl<Border>("ControlBadge")!.IsEffectivelyVisible ||
            new[] { "MeetingTabs", "RosterPanel", "BoardView", "MicButton", "SoundButton", "ShareButton", "AssistShareButton" }
                .Any(name => viewer.FindControl<Control>(name)!.IsEffectivelyVisible))
            throw new Exception("远程控制窗口与会议未分离");
        if (control.IsEffectivelyVisible) throw new Exception("尚未共享就显示了控制入口");
        Wait(() => other.Meetings.Any(m => m.Id == viewer.Session.Id));
        var join = other.JoinMeetingAsync(other.Meetings.Single(m => m.Id == viewer.Session.Id));
        Wait(() => join.IsCompleted);
        var peer = join.GetAwaiter().GetResult();
        using var picture = new SKBitmap(1280, 720, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(picture);
        canvas.Clear(new SKColor(233, 242, 253));
        using var brush = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawRoundRect(86, 66, 1108, 588, 26, 26, brush);
        brush.Color = new SKColor(28, 61, 102);
        brush.TextSize = 50;
        canvas.DrawText("CIM    /    Weekly review", 148, 170, brush);
        brush.Color = new SKColor(33, 105, 245);
        for (int i = 0; i < 8; i++)
        {
            int height = 80 + i * 29 + i % 3 * 51;
            canvas.DrawRoundRect(151 + i * 125, 560 - height, 72, height, 9, 9, brush);
        }
        canvas.Flush();
        if (OperatingSystem.IsWindows()) ScreenPointerTests.DrawExample(picture, 826, 258);
        using var data = picture.Encode(SKEncodedImageFormat.Jpeg, 86);
        var events = new ConcurrentQueue<RemoteInput>();
        peer.InputReceived += (_, input) => events.Enqueue(input);
        peer.StartSharing();
        Wait(() => peer.PresenterId == other.Id);
        peer.SendScreen(data.ToArray());
        var image = viewer.FindControl<Image>("DisplayFrame")!;
        Wait(() => image.Source != null && control.IsEffectivelyVisible);
        if (OperatingSystem.IsWindows())
        {
            Wait(() => peer.ControlRequestId != null && control.Content as string == "取消申请");
            if (viewer.Session.ControlId != null || !events.IsEmpty) throw new Exception("未经同意自动授权");
            peer.RejectControl(peer.ControlRequestId!.Value);
            Wait(() => control.Content as string == "申请控制");
            Click(viewer, "ControlButton");
            Wait(() => peer.ControlRequestId != null);
            if (!peer.AcceptControl(peer.ControlRequestId!.Value)) throw new Exception("模拟同意失败");
            Wait(() => control.Content as string == "结束控制");
            viewer.Activate();
            using var frame = viewer.CaptureRenderedFrame() ?? throw new Exception("远程协助界面绘制失败");
            if (!string.IsNullOrWhiteSpace(previews)) frame.Save(Path.Combine(previews, "assistance.png"));
            var center = image.TranslatePoint(new Point(image.Bounds.Width / 2, image.Bounds.Height / 2), viewer)!.Value;
            viewer.MouseDown(center, MouseButton.Left);
            viewer.MouseUp(center, MouseButton.Left);
            Wait(() => events.Any(e => e.Kind == RemoteInputKind.LeftUp));
            if (!events.Any(e => e.Kind == RemoteInputKind.LeftDown && Math.Abs(e.X - .5) < .01 && Math.Abs(e.Y - .5) < .01))
                throw new Exception("共享画面中心点击映射错误");
            viewer.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
            viewer.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.None);
            Wait(() => events.Any(e => e.Kind == RemoteInputKind.KeyUp && e.Value == 'A'));

            Click(viewer, "ActualSize");
            viewer.UpdateLayout();
            double original = Canvas.GetLeft(image);
            var end = center + new Vector(50, 30);
            viewer.MouseDown(center, MouseButton.Middle);
            viewer.MouseMove(end, RawInputModifiers.MiddleMouseButton);
            viewer.MouseUp(end, MouseButton.Middle);
            if (Canvas.GetLeft(image) <= original || !viewer.Session.ControlId.HasValue)
                throw new Exception("控制时未能用鼠标中键平移原始画面");
            Click(viewer, "FitSize");

            // Passes the wire size/marker checks but lacks data for a decodable JPEG.
            // The link is still live. The viewer must independently revoke access.
            byte[] unreadable = [255, 216, 255, 192, 0, 8, 8, 0, 1, 0, 1, 0, 255, 218, 0, 2, 255, 217];
            peer.SendScreen(unreadable);
            Wait(() => image.Source == null && viewer.Session.ControlId == null && peer.ControlId == null);
            if (!viewer.Session.CanRequestControl || control.IsEffectivelyVisible ||
                viewer.FindControl<TextBlock>("NoticeText")!.Text?.Contains("已停止协助") != true)
                throw new Exception("画面无法解码时应立即停止协助，不能等到连接超时");
            Click(viewer, "ControlButton");
            if (viewer.Session.ControlRequestId.HasValue) throw new Exception("无可见画面时仍可申请控制");

            peer.SendScreen(data.ToArray());
            Wait(() => image.Source != null && control.IsEffectivelyVisible && control.IsEnabled);
            if (viewer.Session.ControlId != null || viewer.Session.ControlRequestId != null)
                throw new Exception("恢复画面后不能自动恢复控制");
            Click(viewer, "ControlButton");
            Wait(() => peer.ControlRequestId != null);
            if (!peer.AcceptControl(peer.ControlRequestId!.Value)) throw new Exception("无法重新申请控制");
            Wait(() => control.Content as string == "结束控制");
            viewer.Activate();
            Click(viewer, "FullScreenButton");
            if (!viewer.FindControl<Button>("StopFullControl")!.IsEffectivelyVisible)
                throw new Exception("远程控制全屏时必须有停止入口");
            viewer.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            viewer.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Wait(() => peer.ControlId == null && viewer.Session.ControlId == null);
        }
        peer.StopSharing();
        Wait(() => peer.IsClosed && window.ActiveMeeting == null);
    }

    private static void CheckFrameAge()
    {
        var frame = new MeetingWindow.ScreenPicture([1, 2], 100);
        if (frame.Remaining(200) != 0 || frame.Repeat([1, 2], 200))
            throw new Exception("尚未显示的重复帧不能续期");
        frame.Displayed = true;
        if (frame.Remaining(4_099) != 1 || frame.Repeat([1, 3], 4_099) ||
            !frame.Repeat([1, 2], 4_099) || frame.Remaining(4_100) != 3_999)
            throw new Exception("只有相同且已显示的静态画面可续期");
        if (frame.Remaining(8_099) != 0 || frame.Repeat([1, 2], 8_099))
            throw new Exception("超过四秒未显示新画面，重复帧不能直接恢复控制");
    }

    private static void Wait(Func<bool> condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (timer.ElapsedMilliseconds >= 6_000) throw new TimeoutException("协助联测超时 " + expression);
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }
}

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using SkiaSharp;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    private static void TestScreenViewing(ChatNode node, ChatNode peer, ChatGroup group, string directory)
    {
        var path = Path.Combine(directory, "screen-chart.png");
        WriteChart(path);
        using var chart = SKBitmap.Decode(path);
        using var data = chart.Encode(SKEncodedImageFormat.Jpeg, 84);
        var frame = data.ToArray();
        using var shell = new MobileShell(node, new Platform());
        var window = new Window { Width = 390, Height = 812, Content = shell };
        T? Find<T>(string name) where T : Control => window.GetVisualDescendants()
            .OfType<T>().FirstOrDefault(x => x.IsEffectivelyVisible && x.Name == name);
        bool Has(string name) => Find<Control>(name) != null;
        void Click(string name)
        {
            var button = Find<Button>(name) ?? throw new Exception("未显示 " + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        void Capture(string name)
        {
            using var settle = new CancellationTokenSource(120);
            Dispatcher.UIThread.MainLoop(settle.Token);
            using var image = window.CaptureRenderedFrame() ?? throw new Exception("手机共享截图失败");
            var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
            if (string.IsNullOrEmpty(previews)) return;
            Directory.CreateDirectory(previews);
            image.Save(Path.Combine(previews, $"mobile-screen-{name}.png"));
        }
        void Join(MeetingSession host)
        {
            Wait(() => Has("WatchScreen"));
            Click("WatchScreen");
            Wait(() => host.Members.Count == 2 && Find<TextBlock>("ScreenStatus")?.Text == "等待成员共享屏幕");
            if (host.PresenterId != null || host.ControllerId != null || Has("Draft"))
                throw new Exception("手机观看者不应发起共享或控制");
        }
        void Leave(MeetingSession host)
        {
            Wait(() => host.Members.Count == 1 && !Has("ScreenViewer"));
            if (host.IsClosed) throw new Exception("观看者不应结束主持人的会议");
        }
        try
        {
            window.Show();
            shell.OpenRoom(peer.Id);
            Wait(() => Has("Draft"));
            Find<TextBox>("Draft")!.Text = "未发的消息";
            var start = peer.StartMeetingAsync(node.Id);
            Complete(start);
            var host = start.Result;
            try
            {
                Wait(() => Has("WatchScreen"));
                Capture("invite");
                shell.OpenRoom(group.Id);
                Dispatcher.UIThread.RunJobs();
                if (Has("WatchScreen")) throw new Exception("私聊邀请出现在群聊中");
                shell.OpenRoom(peer.Id);
                Join(host);
                host.StartSharing();
                Wait(() => Find<TextBlock>("ScreenStatus")?.Text == "正在接收共享画面…");
                host.SendScreen(frame);
                Wait(() => Find<Image>("SharedScreen")?.Source != null && Has("ScreenFps"));
                var screen = Find<Image>("SharedScreen")!;
                var original = screen.Source;
                if (screen.Stretch != Stretch.Uniform || original!.Size.Width != chart.Width ||
                    original.Size.Height != chart.Height) throw new Exception("手机未按原始比例显示共享画面");
                Capture("portrait");
                window.Width = 920;
                window.Height = 414;
                Capture("landscape");
                if (Find<Grid>("ScreenViewer")?.Bounds is not { Width: >= 900, Height: >= 400 } ||
                    screen.Bounds.Height < 400 || Math.Abs(screen.Bounds.Width / screen.Bounds.Height -
                        (double)chart.Width / chart.Height) > 0.01) throw new Exception("横屏未全屏等比显示");
                host.SendScreen(frame.ToArray());
                // Run the real dispatcher timer rather than only pumping posted jobs.
                using (var settle = new CancellationTokenSource(1650)) Dispatcher.UIThread.MainLoop(settle.Token);
                if (Find<TextBlock>("ScreenFps")?.Text != "0 FPS") throw new Exception("静帧导致帧率虚高");
                if (screen.Source != original) throw new Exception("静帧被重复解码");
                host.StopSharing();
                Wait(() => screen.Source == null && !Has("ScreenFps"));
                if (!shell.GoBack()) throw new Exception("返回键没有离开会议");
                Leave(host);
                Wait(() => Has("Draft"));
                if (Find<TextBox>("Draft")?.Text != "未发的消息") throw new Exception("观看共享后草稿丢失");
                Join(host);
                shell.SetActive(false);
                Leave(host);
                shell.SetActive(true);
                Join(host);
                Click("LeaveScreen");
                Leave(host);
            }
            finally { host.Leave(); }
            Wait(() => !Has("WatchScreen"));
            shell.OpenRoom(group.Id);
            var groupStart = peer.StartMeetingAsync(group.Id);
            Complete(groupStart);
            var groupHost = groupStart.Result;
            try
            {
                Join(groupHost);
                groupHost.StartSharing();
                Wait(() => Find<TextBlock>("ScreenStatus")?.Text == "正在接收共享画面…");
                groupHost.SendScreen(frame);
                Wait(() => Find<Image>("SharedScreen")?.Source != null);
            }
            finally { groupHost.Leave(); }
            Wait(() => !Has("ScreenViewer") && !Has("WatchScreen"));
            Console.WriteLine("通过  手机只读观看私聊和群聊共享、横竖屏、静帧复用、返回、后台和远端结束");
        }
        finally { window.Close(); }
    }
}

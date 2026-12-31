using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestMeetingInvitations(string directory)
    {
        // The real TLS and room protocols run only between the synthetic peers.
        // Discovery is simulated to avoid any broadcasts to other devices.
        (ChatNode Node, Preview.PreviewNetwork Network) MakePeer(string name)
        {
            var folder = Path.Combine(directory, name);
            var network = new Preview.PreviewNetwork([]);
            var store = new ChatStore(folder) { Name = name };
            return (new ChatNode(store, new Transport(folder), (_, _, _) => network), network);
        }
        static void See(Preview.PreviewNetwork network, ChatNode peer) =>
            network.ObserveAuthenticated(new Peer(peer.Id, peer.Name, IPAddress.Loopback, peer.Port));
        static Button ButtonIn(Window target, string name) =>
            target.FindControl<Button>(name) ?? throw new Exception("缺少按钮 " + name);
        var (alice, first) = MakePeer("林晓悦");
        var (bob, second) = MakePeer("小夏");
        var (carol, third) = MakePeer("陈越");
        var window = new MainWindow(bob);
        var otherWindow = new MainWindow(carol);
        try
        {
            alice.Start(alice.Name);
            window.Show();
            otherWindow.Show();
            See(first, bob);
            See(second, alice);
            See(first, carol);
            See(third, alice);
            See(second, carol);
            See(third, bob);
            var room = window.FindControl<TextBlock>("RoomName")!;
            var draft = window.FindControl<TextBox>("Draft")!;
            draft.Text = "还没写完的草稿";
            window.Hide();
            var call = alice.StartMeetingAsync(bob.Id).GetAwaiter().GetResult();
            WaitUntil(() => window.PendingInvitation?.IsVisible == true);
            var direct = window.PendingInvitation!;
            if (direct.ShowActivated || window.IsVisible || otherWindow.PendingInvitation != null ||
                direct.Invite.Id != call.Id || direct.FindControl<TextBlock>("Caller")!.Text != alice.Name)
                throw new Exception("私聊误通知、会话选择错误或邀请抢了焦点");
            Click(ButtonIn(direct, "LaterButton"));
            if (window.PendingInvitation != null || window.ActiveMeeting != null || draft.Text != "还没写完的草稿")
                throw new Exception("暂不加入后切换了会话");
            call.Leave();
            WaitUntil(() => bob.Meetings.Count == 0);

            var creating = alice.CreateGroupAsync("首页改版评审", [bob.Id, carol.Id]);
            WaitUntil(() => creating.IsCompleted);
            var group = creating.GetAwaiter().GetResult();
            Click(ButtonIn(otherWindow, "SettingsButton"));
            var host = alice.StartMeetingAsync(group.Id).GetAwaiter().GetResult();
            WaitUntil(() => window.PendingInvitation?.Invite.Id == host.Id && carol.Meetings.Count == 1);
            if (otherWindow.PendingInvitation != null || !otherWindow.FindControl<Grid>("Overlay")!.IsVisible)
                throw new Exception("邀请打断了已有确认");
            Click(ButtonIn(otherWindow, "AltButton"));
            WaitUntil(() => otherWindow.PendingInvitation?.Invite.Id == host.Id);
            var expired = otherWindow.PendingInvitation!;
            var prompt = window.PendingInvitation!;
            if (!prompt.FindControl<TextBlock>("Scope")!.Text!.Contains(group.Name))
                throw new Exception("邀请未显示会议所属群");
            if (Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR") is { Length: > 0 } previews)
            {
                using var frame = prompt.CaptureRenderedFrame() ?? throw new Exception("会议邀请未绘制");
                Directory.CreateDirectory(previews);
                frame.Save(Path.Combine(previews, "meeting-invite.png"));
            }
            Click(ButtonIn(prompt, "JoinNowButton"));
            Click(ButtonIn(prompt, "JoinNowButton"));
            WaitUntil(() => window.ActiveMeeting?.Session.Id == host.Id && host.Members.Count == 2);
            if (window.PendingInvitation != null || !window.IsVisible || room.Text != group.Name ||
                host.PresenterId != null || host.ControllerId != null)
                throw new Exception("邀请没有消失、加入房间错误或自动开启了共享控制");
            var waiting = carol.StartMeetingAsync(bob.Id).GetAwaiter().GetResult();
            WaitUntil(() => bob.Meetings.Any(i => i.Id == waiting.Id));
            if (window.PendingInvitation != null || otherWindow.PendingInvitation != expired)
                throw new Exception("重复提示或在现有会议中弹出了另一个邀请");
            waiting.Leave();
            WaitUntil(() => bob.Meetings.All(i => i.Id != waiting.Id));
            window.ActiveMeeting!.Close();
            WaitUntil(() => host.Members.Count == 1 && window.ActiveMeeting == null);
            if (window.PendingInvitation != null) throw new Exception("离开后重复提示同一邀请");
            host.Leave();
            WaitUntil(() => otherWindow.PendingInvitation == null && bob.Meetings.Count == 0);
            Click(ButtonIn(expired, "JoinNowButton"));
            if (otherWindow.ActiveMeeting != null) throw new Exception("过期邀请仍可加入");
            Console.WriteLine("通过  会议邀请仅通知参与方、后台提示、确认期间暂缓、加入去重和过期撤销");
        }
        finally
        {
            window.Close();
            otherWindow.Close();
            alice.DisposeAsync().AsTask().GetAwaiter().GetResult();
            bob.DisposeAsync().AsTask().GetAwaiter().GetResult();
            carol.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

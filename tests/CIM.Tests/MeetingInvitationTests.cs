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
            if (OperatingSystem.IsWindows()) TestAssistanceInvitations(window, bob, alice);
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

    private static void TestAssistanceInvitations(MainWindow window, ChatNode local, ChatNode caller)
    {
        static Button ButtonIn(Window target, string name) => target.FindControl<Button>(name)!;
        static void Finish(Task task)
        {
            WaitUntil(() => task.IsCompleted);
            task.GetAwaiter().GetResult();
        }
        (MeetingSession Host, MeetingInvitation Request) Invite()
        {
            var start = caller.StartAssistanceAsync(local.Id);
            Finish(start);
            WaitUntil(() => window.PendingInvitation?.Invite.Id == start.Result.Id);
            return (start.Result, window.PendingInvitation!);
        }
        Finish(caller.ChangeFriendshipAsync(local.Id, true));
        Finish(local.ChangeFriendshipAsync(caller.Id, true));
        var draft = window.FindControl<TextBox>("Draft")!;
        draft.Text = "尚未保存的群聊草稿";
        window.Hide();
        var (declined, prompt) = Invite();
        if (!prompt.Invite.IsAssistance || prompt.ShowActivated || window.IsVisible ||
            ButtonIn(prompt, "JoinNowButton").Content as string != "接受邀请" ||
            ButtonIn(prompt, "LaterButton").Content as string != "拒绝" ||
            prompt.FindControl<TextBlock>("Detail")!.Text is not { } detail ||
            !detail.Contains("整个主屏幕") || !detail.Contains("单独授权"))
            throw new Exception("控制请求应明确显示共享范围及独立的接受和拒绝操作");
        if (Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR") is { Length: > 0 } previews)
        {
            using var frame = prompt.CaptureRenderedFrame() ?? throw new Exception("控制请求未绘制");
            frame.Save(Path.Combine(previews, "assistance-invite.png"));
        }
        Click(ButtonIn(prompt, "LaterButton"));
        WaitUntil(() => declined.IsClosed && local.Meetings.Count == 0);
        if (declined.EndReason?.Contains("拒绝") != true || draft.Text != "尚未保存的群聊草稿" || window.IsVisible)
            throw new Exception("拒绝控制请求后未通知发起人或意外切换了会话");

        var (cancelled, stale) = Invite();
        cancelled.Leave();
        WaitUntil(() => window.PendingInvitation == null && local.Meetings.Count == 0);
        var (host, next) = Invite();
        Click(ButtonIn(stale, "JoinNowButton"));
        if (window.ActiveMeeting != null || next != window.PendingInvitation)
            throw new Exception("已撤销的控制请求影响了新请求");
        Click(ButtonIn(next, "JoinNowButton"));
        Click(ButtonIn(next, "JoinNowButton"));
        WaitUntil(() => window.ActiveMeeting?.Session.Id == host.Id && host.Members.Count == 2);
        var guest = window.ActiveMeeting!;
        var back = ButtonIn(window, "JoinButton");
        if (!guest.Session.IsAssistance || guest.Session.PresenterId != null || guest.Session.ControllerId != null ||
            guest.Session.ControlRequestId != null || window.PendingInvitation != null ||
            back.Content as string != "回到远程控制" || !back.IsEffectivelyVisible)
            throw new Exception("接受邀请只能进入远程协助界面，不应自动共享或授权");
        var share = ButtonIn(guest, "AssistShareButton");
        if (!share.IsEffectivelyVisible || !share.IsEnabled || guest.IsPresenting)
            throw new Exception("被协助端没有独立的共享入口");
        Click(share);
        if (!ButtonIn(guest, "CancelPrompt").IsEffectivelyVisible ||
            ButtonIn(guest, "AcceptPrompt").Content as string != "开始共享" ||
            guest.FindControl<TextBlock>("PromptTitle")!.Text?.Contains("整个主屏幕") != true ||
            guest.FindControl<TextBlock>("PromptBody")!.Text?.Contains("选定窗口") != true ||
            guest.IsPresenting || guest.Session.PresenterId != null)
            throw new Exception("共享前应说明主屏幕可见范围和窗口授权，等待本人确认");
        // Never confirm: these headless tests must not start a capture or inject any input.
        Click(ButtonIn(guest, "CancelPrompt"));
        Dispatcher.UIThread.RunJobs();
        if (ButtonIn(guest, "CancelPrompt").IsEffectivelyVisible || !share.IsEffectivelyEnabled ||
            guest.IsPresenting || guest.Session.PresenterId != null || host.PresenterId != null ||
            guest.Session.ControlRequestId != null || host.ControlId != null)
            throw new Exception("取消共享后仍有共享、控制请求或授权");
        Click(back);
        Click(ButtonIn(window, "AssistButton"));
        if (window.ActiveMeeting != guest || window.FindControl<Grid>("Overlay")!.IsVisible)
            throw new Exception("返回远程控制窗口时重复发起了邀请");
        guest.Close();
        WaitUntil(() => window.ActiveMeeting == null && host.IsClosed && local.Meetings.Count == 0);

        var (retry, incoming) = Invite();
        Click(ButtonIn(window, "AssistButton"));
        if (window.PendingInvitation != incoming || window.ActiveMeeting != null || back.IsEffectivelyVisible ||
            !ButtonIn(window, "Meet").IsEffectivelyVisible || window.FindControl<Grid>("Overlay")!.IsVisible)
            throw new Exception("私聊入口不得把控制邀请显示为会议或直接接受");
        Click(ButtonIn(incoming, "LaterButton"));
        WaitUntil(() => retry.IsClosed && local.Meetings.Count == 0);

        Click(ButtonIn(window, "AssistButton"));
        Click(ButtonIn(window, "ConfirmButton"));
        WaitUntil(() => window.ActiveMeeting?.Session.IsAssistance == true &&
            caller.Meetings.Any(i => i.Id == window.ActiveMeeting.Session.Id && i.IsAssistance));
        var active = window.ActiveMeeting!.Session;
        Finish(caller.DeclineAssistanceAsync(caller.Meetings.Single(i => i.Id == active.Id)));
        WaitUntil(() => window.ActiveMeeting == null);
        if (window.FindControl<TextBlock>("Notice")!.Text?.Contains("拒绝") != true)
            throw new Exception("拒绝控制请求后发起端未提示拒绝原因");
        Console.WriteLine("通过  独立远程控制请求、拒绝与撤销、接受后无共享或授权、共享确认与取消、返回及被动退出");
    }
}

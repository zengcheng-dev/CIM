using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private MeetingWindow? _meetingWindow;
    internal MeetingWindow? ActiveMeeting => _meetingWindow;
    private bool _connecting;
    internal MeetingInvitation? PendingInvitation { get; private set; }
    private readonly Queue<(string Host, string Meeting)> _answeredInvitations = [];
    private DispatcherTimer? _invitationWatch;
    private long _invitationDeadline;

    private void RefreshMeetings()
    {
        if (!_ready || _closed) return;
        UpdateMeetingHeader();
        PopulatePeople();
        ReviewInvitations();
    }

    // One independent, non-activating window can reach a user in the tray. Never
    // show invite details over a screen share, another call or a confirmation.
    private void ReviewInvitations(MeetingInvite? requested = null)
    {
        if (_closed || !_ready || _connecting || _meetingWindow != null)
        {
            _invitationWatch?.Stop();
            DismissInvitation();
            return;
        }
        var offers = _node.Meetings;
        bool CanPrompt(MeetingInvite m) => !_answeredInvitations.Contains((m.HostId, m.Id)) &&
            (!m.IsAssistance || (m.Room == m.HostId && TrustedPeer(m.HostId)));
        if (requested != null && (!offers.Contains(requested) || !CanPrompt(requested))) return;
        var current = PendingInvitation;
        if (current != null && (DialogOpen || !offers.Contains(current.Invite) || !CanPrompt(current.Invite) ||
            (requested != null && requested != current.Invite))) DismissInvitation();
        if (PendingInvitation != null)
        {
            if (Environment.TickCount64 < _invitationDeadline) return;
            RememberInvitation(PendingInvitation.Invite);
            DismissInvitation();
        }
        var next = requested ?? offers.FirstOrDefault(m => m.IsAssistance && CanPrompt(m)) ?? offers.FirstOrDefault(CanPrompt);
        if (next == null) { _invitationWatch?.Stop(); return; }
        if (_invitationWatch == null)
        {
            _invitationWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _invitationWatch.Tick += (_, _) => ReviewInvitations();
            Closed += (_, _) => { _invitationWatch.Stop(); DismissInvitation(); };
        }
        _invitationWatch.Start();
        if (DialogOpen) return;
        var host = _node.DisplayName(next.HostId, next.HostName);
        var room = ChatNode.IsGroup(next.Room) ? _node.Groups.FirstOrDefault(g => g.Id == next.Room)?.Name : null;
        var prompt = new MeetingInvitation(next, host, room);
        PendingInvitation = prompt;
        _invitationDeadline = Environment.TickCount64 + 30_000;
        prompt.JoinRequested += () =>
        {
            if (PendingInvitation != prompt || _closed || DialogOpen || _meetingWindow != null) return;
            if (Environment.TickCount64 >= _invitationDeadline || !_node.Meetings.Contains(next) || !CanPrompt(next))
            {
                ReviewInvitations();
                return;
            }
            DismissInvitation();
            OpenMessage(next.Room);
            if (!_closed && !DialogOpen && _room == next.Room) ConnectMeeting(next, next.IsAssistance);
        };
        prompt.Closed += (_, _) =>
        {
            if (PendingInvitation != prompt) return;
            PendingInvitation = null;
            RememberInvitation(next);
            if (next.IsAssistance && !_closed && _node.Meetings.Contains(next)) DeclineAssistance(next);
            // Wait until the next tick before presenting a different caller.
        };
        prompt.Present();
    }

    private void DismissInvitation()
    {
        var prompt = PendingInvitation;
        PendingInvitation = null;
        prompt?.Close();
    }

    private void RememberInvitation(MeetingInvite invite)
    {
        var key = (invite.HostId, invite.Id);
        if (_answeredInvitations.Contains(key)) return;
        // Keep recently answered IDs even if a delayed heartbeat follows expiry.
        if (_answeredInvitations.Count >= 256) _answeredInvitations.Dequeue();
        _answeredInvitations.Enqueue(key);
    }

    private MeetingInvite[] RoomMeetings() => _node.Meetings.Where(m => !m.IsAssistance && m.Room == _room).ToArray();

    private void UpdateMeetingHeader()
    {
        var here = _meetingWindow is { Session.IsClosed: false } live && live.Session.Room == _room ? live.Session : null;
        var invites = RoomMeetings();
        MeetingBanner.IsVisible = here != null || invites.Length != 0;
        Meet.IsVisible = _room != ChatNode.Lobby && !MeetingBanner.IsVisible;
        AssistButton.IsEnabled = Meet.IsEnabled = JoinButton.IsEnabled = !_connecting;
        SessionIcon.Kind = here?.IsAssistance == true ? Glyph.Assist : Glyph.Meeting;
        if (here?.IsAssistance == true)
        {
            JoinButton.Content = "回到远程控制";
            MeetingHint.Text = here.Members.Count < 2 ? "等待好友接受远程控制请求" : "远程协助进行中";
            return;
        }
        JoinButton.Content = here != null ? "回到会议" : "加入会议";
        MeetingHint.Text = here != null ? "你正在参加本场会议" : invites.Length switch
        {
            0 => "",
            1 => $"{_node.DisplayName(invites[0].HostId, invites[0].HostName)} 发起了会议",
            _ => $"有 {invites.Length} 场会议正在进行"
        };
    }

    private bool ReturnToSession(bool assistance)
    {
        if (_meetingWindow is not { Session.IsClosed: false } current) return false;
        if (current.Session.Room != _room || current.Session.IsAssistance != assistance)
            ShowNotice(current.Session.IsAssistance ? "请先结束当前远程控制。" : "请先离开当前会议。");
        else
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
        }
        return true;
    }

    private void OpenMeeting(object? sender, RoutedEventArgs e)
    {
        if (_closed || _connecting || DialogOpen || _room == ChatNode.Lobby) return;
        if (ReturnToSession(sender == JoinButton && _meetingWindow?.Session.IsAssistance == true)) return;
        var invites = RoomMeetings();
        if (sender == JoinButton && invites.Length == 0) { ShowNotice("会议已结束。"); RefreshMeetings(); return; }
        if (invites.Length > 1)
        {
            var menu = new MenuFlyout();
            foreach (var offer in invites)
            {
                var item = new MenuItem { Header = $"{_node.DisplayName(offer.HostId, offer.HostName)}  ·  {offer.HostId[..8]}" };
                item.Click += (_, _) => { if (offer.Room == _room) ConnectMeeting(offer); };
                menu.Items.Add(item);
            }
            menu.ShowAt(JoinButton);
            return;
        }
        ConnectMeeting(invites.FirstOrDefault());
    }

    private async void ConnectMeeting(MeetingInvite? invite, bool assistance = false)
    {
        if (_connecting || _closed || DialogOpen || _meetingWindow != null) return;
        if (invite != null && (invite.IsAssistance != assistance || invite.Room != _room || !_node.Meetings.Contains(invite)))
        {
            ShowNotice(assistance ? "远程控制请求已失效。" : "会议已结束。");
            return;
        }
        if (assistance && !TrustedPeer(_room)) { ShowNotice("好友已离线或好友关系已变化。"); return; }
        _connecting = true;
        if (invite != null) RememberInvitation(invite);
        ReviewInvitations();
        UpdateMeetingHeader();
        var title = RoomName.Text ?? "CIM";
        MeetingSession? session = null;
        try
        {
            session = invite != null ? await _node.JoinMeetingAsync(invite) :
                assistance ? await _node.StartAssistanceAsync(_room) : await _node.StartMeetingAsync(_room);
            if (_closed || session.IsClosed)
            {
                session.Leave();
                if (!_closed && assistance) ShowNotice(session.EndReason ?? "远程控制已结束。");
                return;
            }
            var window = new MeetingWindow(session, _node.Id, title, _node);
            _meetingWindow = window;
            window.SharingRequested += HideMessageAlert;
            void RefreshAssistance() => Dispatcher.UIThread.Post(() =>
            {
                if (!_closed && _meetingWindow == window) UpdateMeetingHeader();
            });
            if (assistance) session.Changed += RefreshAssistance;
            window.Closed += (_, _) =>
            {
                if (assistance) session.Changed -= RefreshAssistance;
                if (_meetingWindow == window) _meetingWindow = null;
                if (window.Disconnected) ShowNotice(assistance
                    ? session.EndReason ?? "远程控制已结束或与好友的连接已断开。"
                    : "会议已结束或与发起人的连接已断开。");
                RefreshMeetings();
            };
            // Avalonia hides owned windows with their owner. Meeting controls must remain accessible.
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Show();
        }
        catch (Exception ex)
        {
            session?.Leave();
            _meetingWindow = null;
            ShowNotice((assistance ? "无法连接远程控制。" : "无法进入会议。") + ex.Message);
        }
        finally { _connecting = false; RefreshMeetings(); }
    }
}

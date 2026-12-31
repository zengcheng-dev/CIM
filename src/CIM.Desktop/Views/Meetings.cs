using Avalonia.Controls;
using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private MeetingWindow? _meetingWindow;
    internal MeetingWindow? ActiveMeeting => _meetingWindow;
    private bool _connecting;

    private void RefreshMeetings()
    {
        if (!_ready || _closed) return;
        UpdateMeetingHeader();
        PopulatePeople();
    }

    private void UpdateMeetingHeader()
    {
        var here = _meetingWindow is { Session.IsClosed: false } live && live.Session.Room == _room;
        var invites = _node.Meetings.Where(m => m.Room == _room).ToArray();
        MeetingBanner.IsVisible = here || invites.Length != 0;
        Meet.IsVisible = _room != ChatNode.Lobby && !MeetingBanner.IsVisible;
        Meet.IsEnabled = JoinButton.IsEnabled = !_connecting;
        JoinButton.Content = here ? "回到会议" : "加入会议";
        MeetingHint.Text = here ? "你正在参加本场会议" : invites.Length switch
        {
            0 => "",
            1 => $"{_node.DisplayName(invites[0].HostId, invites[0].HostName)} 发起了会议",
            _ => $"有 {invites.Length} 场会议正在进行"
        };
    }

    private void OpenMeeting(object? sender, RoutedEventArgs e)
    {
        if (_connecting || _room == ChatNode.Lobby) return;
        if (_meetingWindow is { Session.IsClosed: false } current)
        {
            if (current.Session.Room != _room) { ShowNotice("请先离开当前会议，再参加其他会议。"); return; }
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
            return;
        }
        var invites = _node.Meetings.Where(m => m.Room == _room).ToArray();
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

    private async void ConnectMeeting(MeetingInvite? invite)
    {
        if (_connecting) return;
        _connecting = true;
        UpdateMeetingHeader();
        var title = RoomName.Text ?? "CIM";
        MeetingSession? session = null;
        try
        {
            session = invite == null ? await _node.StartMeetingAsync(_room) : await _node.JoinMeetingAsync(invite);
            if (_closed || session.IsClosed) { session.Leave(); return; }
            var window = new MeetingWindow(session, _node.Id, title, _node);
            _meetingWindow = window;
            window.SharingRequested += HideMessageAlert;
            window.Closed += (_, _) =>
            {
                if (_meetingWindow == window) _meetingWindow = null;
                if (window.Disconnected) ShowNotice("会议已结束或与发起人的连接已断开。");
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
            ShowNotice("无法进入会议。" + ex.Message);
        }
        finally { _connecting = false; RefreshMeetings(); }
    }
}

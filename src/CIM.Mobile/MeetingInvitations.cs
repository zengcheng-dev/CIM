using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class ChatView
{
    internal event Action? WatchRequested;
    private readonly Button _watch = ActionButton("WatchScreen", "观看共享");
    private readonly TextBlock _meetingTitle = MobileShell.Label("", 14, "#2D5189");
    private IReadOnlyList<MeetingInvite> _meetings = [];

    private Control MeetingBanner()
    {
        var action = MobileShell.Label("观看共享", 14, "#2169E5", true);
        _watch.Content = new Grid
        {
            ColumnDefinitions = new("Auto,*,Auto"),
            Children = { MobileIcon.Make("monitor", 19, "#2169E5"),
                MobileShell.Place(_meetingTitle, 1), MobileShell.Place(action, 2) }
        };
        _meetingTitle.Margin = new(9, 0, 10, 0);
        _watch.HorizontalAlignment = _watch.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _watch.Padding = new(16, 6);
        _watch.CornerRadius = new(0);
        _watch.Background = Brush.Parse("#E9F2FF");
        _watch.IsVisible = false;
        _watch.Click += (_, _) =>
        {
            _tray.IsVisible = false;
            _prompt?.Hide();
            WatchRequested?.Invoke();
        };
        return _watch;
    }

    internal void SetMeetings(IReadOnlyList<MeetingInvite> meetings)
    {
        _meetings = meetings;
        RefreshMeeting();
    }

    private void RefreshMeeting()
    {
        var first = _meetings.FirstOrDefault(x => x.Room == _room);
        _watch.IsVisible = first != null;
        if (first == null) return;
        int count = _meetings.Count(x => x.Room == _room);
        _meetingTitle.Text = count > 1 ? $"{count} 场会议进行中" :
            _node.DisplayName(first.HostId, first.HostName) + " 的会议";
    }
}

public sealed partial class MobileShell
{
    private readonly HashSet<string> _meetingRooms = [];
    private MobileScreenViewer? _viewer;
    private int _meetingsScheduled;

    private void MeetingsChanged()
    {
        if (!_active || Interlocked.Exchange(ref _meetingsScheduled, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _meetingsScheduled, 0);
            if (_disposed || !_active) return;
            RefreshMeetings();
            if (_list.IsVisible) RefreshRows();
        });
    }

    private void RefreshMeetings()
    {
        var meetings = _node.Meetings.Where(x => !x.IsAssistance).ToArray();
        _meetingRooms.Clear();
        foreach (var invite in meetings) _meetingRooms.Add(invite.Room);
        _chat.SetMeetings(meetings);
    }

    private void WatchMeeting()
    {
        if (_disposed || !_active || _sheet.IsVisible) return;
        var choices = _node.Meetings.Where(x => !x.IsAssistance && x.Room == _room).ToArray();
        if (choices.Length == 0) { Notify("会议已结束"); return; }
        if (choices.Length == 1) { OpenViewer(choices[0]); return; }
        var list = new StackPanel { Spacing = 6 };
        foreach (var invite in choices)
        {
            string title = _node.DisplayName(invite.HostId, invite.HostName) + " 的会议";
            var button = Tap(null, title, Label(title, 15, Blue), () =>
            {
                CloseSheet();
                OpenViewer(invite);
            });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            list.Children.Add(button);
        }
        ShowSheet("选择会议", list);
    }

    private void OpenViewer(MeetingInvite invite)
    {
        if (_disposed || !_active || _sheet.IsVisible || invite.IsAssistance || invite.Room != _room) return;
        _hide.Stop();
        _toast.IsVisible = false;
        _back = CloseViewer;
        _chat.SetActive(false);
        _list.IsEnabled = _navigation.IsEnabled = _chat.IsEnabled = false;
        _sheet.Child = _viewer = new MobileScreenViewer(_node, CloseViewer);
        _sheet.IsVisible = true;
        _viewer.Join(invite);
    }

    private void CloseViewer() => CloseViewer(null);

    private void CloseViewer(string? reason)
    {
        _viewer?.Dispose();
        _viewer = null;
        CloseSheet();
        _chat.SetActive(_active && _chat.IsVisible);
        if (reason != null && _active) Notify(reason);
    }
}

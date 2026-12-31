using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell : UserControl, IDisposable
{
    private const string Blue = "#2169F5", Ink = "#182841", Muted = "#64758D";
    private enum Section { Chats, Contacts, Groups, Shares }
    private readonly ChatNode _node;
    private readonly IMobilePlatform _platform;
    private readonly ChatView _chat;
    private readonly Grid _root = new() { Background = Brushes.White };
    private readonly Grid _list = new() { RowDefinitions = new("Auto,Auto,*") };
    private readonly Grid _tabs = new();
    private readonly Border _navigation = new() { Background = Brushes.White, BorderBrush = Brush.Parse("#E7EBF0") };
    private readonly StackPanel _rows = new() { Margin = new(9, 0, 9, 10), Spacing = RowSpacing };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBox _search = Field("Search", "搜索备注、昵称、群聊或 ID");
    private readonly TextBlock _heading = Label("会话", 23, Ink, true);
    private readonly TextBlock _count = Label("", 12, Muted);
    private readonly Border _sheet = new() { Background = Brush.Parse("#650D1D39"), IsVisible = false };
    private readonly TextBlock _tip = Label("", 14, "White");
    private readonly Border _toast = new()
    {
        CornerRadius = new(15), Padding = new(17, 12), Margin = new(12, 24),
        Background = Brush.Parse("#EF273850"), IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
    };
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Button _profile, _action;
    private volatile string _room = ChatNode.Lobby;
    private Section _section;
    private bool _wide, _inChat, _disposed;
    private volatile bool _active = true;
    private int _scheduled, _peopleChanged, _roomChanged;
    private Border? _unreadDot;
    private long _lastSound;
    private Action? _back;
    private string? _pendingNotification, _clearedRoom;

    public MobileShell(ChatNode node, IMobilePlatform platform)
    {
        _node = node;
        _platform = platform;
        _chat = new ChatView(node, platform, () => GoBack(), Notify);
        _chat.HistoryClosed += RefreshRows;
        _chat.RemarkRequested += EditRemark;
        _chat.RoomActionsRequested += RoomActions;
        _chat.WatchRequested += WatchMeeting;
        _chat.ShareRequested += (message, link) => ShowMessageActions(message, link, false);
        _chat.ApkRequested += message => ShowMessageActions(message, null, true);
        _chat.OpenLinkRequested += OpenWebLink;
        _chat.FilesPicked += (room, files) => BeginShare(null, files, true, room);
        _profile = Tap("Settings", "个人设置", MobileIcon.Make("settings"), () => Settings());
        _action = Tap("NewGroup", "新建群聊", MobileIcon.Make("plus", 24, Blue), Action);
        _action.Background = Brush.Parse("#EEF4FF");
        var titles = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { _heading, _count } };
        var header = new Grid
        {
            ColumnDefinitions = new("*,Auto,Auto"), Margin = new(19, 14, 14, 14),
            Children = { titles, Place(_profile, 1), Place(_action, 2) }
        };
        _search.InnerLeftContent = new Border { Margin = new(11, 0, 0, 0), Child = MobileIcon.Make("search", 18, "#78899F") };
        _search.Margin = new(15, 0, 15, 12);
        _search.TextChanged += (_, _) => { _scroll.ScrollToHome(); RefreshRows(); };
        _scroll.Content = _rows;
        _scroll.ScrollChanged += (_, _) => ShowRows(_scroll.Offset.Y);
        _list.Children.Add(header);
        _list.Children.Add(Place(_search, 0, 1));
        _list.Children.Add(Place(_scroll, 0, 2));
        _navigation.Child = _tabs;
        _tip.TextWrapping = TextWrapping.Wrap;
        _toast.Child = _tip;
        _toast.Name = "MessageToast";
        _toast.Tapped += (_, _) =>
        {
            if (_toast.Tag is MobileUpdate update && _suggestedUpdate == update && !_sheet.IsVisible && _active)
            {
                _toast.IsVisible = false;
                Settings(showAbout: true);
            }
            else if (_toast.Tag is string room) OpenNotification(room);
        };
        _hide.Tick += (_, _) => { _toast.IsVisible = false; _hide.Stop(); };
        _downloadTimer.Tick += (_, _) => DismissDownload();
        _root.Children.AddRange([_navigation, _list, _chat, _sheet, _toast, _downloadNotice]);
        Content = _root;
        SizeChanged += (_, e) =>
        {
            _downloadNotice.Margin = new(12, 8, 12, e.NewSize.Height >= 460 ? 84 : 12);
            bool wide = e.NewSize.Width >= 720;
            if (wide != _wide) { _wide = wide; LayoutPanes(); }
        };
        node.Changed += Changed;
        node.MessageReceived += Received;
        node.Warning += Warning;
        node.ShareChanged += ShareChanged;
        node.MeetingsChanged += MeetingsChanged;
        RefreshMeetings();
        LayoutPanes();
    }

    internal static T Place<T>(T control, int col, int row = 0) where T : Control
    {
        Grid.SetColumn(control, col);
        Grid.SetRow(control, row);
        return control;
    }

    internal static TextBlock Label(string text, double size = 15, string color = Ink, bool bold = false) =>
        new() { Text = text, FontSize = size, Foreground = Brush.Parse(color), TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = bold ? MobileFont.Emphasis : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };

    internal static TextBox Field(string name, string prompt) => new()
    {
        Name = name, Watermark = prompt, MinHeight = 44, MinWidth = 0, Padding = new(11, 7),
        FontSize = 15, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new(13),
        Background = Brush.Parse("#F2F5F9"), BorderThickness = new(0), MaxLength = 128
    };

    internal static Button Tap(string? name, string label, Control child, Action? action = null)
    {
        var button = new Button
        {
            Name = name, Content = child, CornerRadius = new(13), Padding = new(0), MinWidth = 44, MinHeight = 44,
            BorderThickness = new(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, label);
        if (action != null) button.Click += (_, _) => action();
        return button;
    }

    private void LayoutPanes()
    {
        _root.ColumnDefinitions = new(_wide ? "74,294,*" : "*");
        _root.RowDefinitions = new(_wide ? "*" : "*,Auto");
        Place(_navigation, 0, _wide ? 0 : 1);
        Place(_list, _wide ? 1 : 0);
        Place(_chat, _wide ? 2 : 0);
        foreach (var overlay in new[] { _sheet, _toast, _downloadNotice })
        {
            Grid.SetColumnSpan(overlay, _wide ? 3 : 1);
            Grid.SetRowSpan(overlay, _wide ? 1 : 2);
        }
        _navigation.BorderThickness = _wide ? new(0, 0, 1, 0) : new(0, 1, 0, 0);
        _navigation.Padding = _wide ? new(5, 14) : new(6, 5);
        _list.ColumnDefinitions = new("*");
        _chat.SetCompact(!_wide);
        _unreadDot = null;
        ShowPanes();
    }

    private void ShowPanes()
    {
        _navigation.IsVisible = _list.IsVisible = _wide || !_inChat;
        _chat.IsVisible = _wide || _inChat;
        _chat.SetActive(_active && _chat.IsVisible && _viewer == null);
        if (_chat.IsVisible) _chat.SelectRoom(_room);
        RefreshRows();
    }

    private void DrawTabs(bool unread)
    {
        if (_unreadDot != null) { _unreadDot.IsVisible = unread; return; }
        _tabs.Children.Clear();
        _tabs.ColumnDefinitions = new(_wide ? "*" : "*,*,*,*");
        _tabs.RowDefinitions = new(_wide ? "72,72,72,72,*" : "60");
        foreach (var item in Enum.GetValues<Section>())
        {
            var i = (int)item;
            var label = Names[i];
            string tone = item == _section ? Blue : Muted;
            var stack = new StackPanel { Spacing = 3, Children = { MobileIcon.Make(Icons[i], 23, tone), Label(label, 12, tone, item == _section) } };
            var content = new Grid { Children = { stack } };
            if (item == Section.Chats)
                content.Children.Add(_unreadDot = new Border { IsVisible = unread, Width = 10, Height = 10, Background = Brush.Parse("#FA5268"),
                    BorderBrush = Brushes.White, BorderThickness = new(1), CornerRadius = new(5),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, -2, -4, 0) });
            var tab = Tap("Tab" + item, label, content, () => SwitchTo(item));
            tab.HorizontalAlignment = HorizontalAlignment.Stretch;
            tab.VerticalAlignment = VerticalAlignment.Stretch;
            tab.Margin = new(2, 2);
            if (item == _section) tab.Background = Brush.Parse("#ECF3FF");
            _tabs.Children.Add(Place(tab, _wide ? 0 : i, _wide ? i : 0));
        }
    }

    private static readonly string[] Names = ["会话", "好友", "群聊", "共享"];
    private static readonly string[] Icons = ["chat", "people", "group", "share"];

    private void SwitchTo(Section section)
    {
        if (section != _section)
        {
            if (_section == Section.Shares) ResetShareQueries();
            _section = section;
            _unreadDot = null;
        }
        _search.Text = "";
        _scroll.ScrollToHome();
        _heading.Text = Names[(int)section];
        var refresh = section is Section.Contacts or Section.Shares;
        _action.Content = MobileIcon.Make(refresh ? "refresh" : "plus", 22, Blue);
        AutomationProperties.SetName(_action, refresh ? "刷新" : "新建群聊");
        RefreshRows();
    }

    private void Action()
    {
        if (_section is Section.Chats or Section.Groups) NewGroup();
        else
        {
            _node.Refresh();
            if (_section == Section.Shares) { ResetShareQueries(); RefreshRows(); }
            Notify("正在查找局域网设备");
        }
    }

    public void OpenRoom(string room)
    {
        if (_viewer != null) CloseViewer();
        _hide.Stop();
        _toast.IsVisible = false;
        _room = room;
        _inChat = true;
        ShowPanes();
    }

    public void OpenNotification(string room)
    {
        if (_disposed || _node.History.Messages(room, 1).Count == 0) return;
        if (_sheet.IsVisible)
        {
            _pendingNotification = room;
            Notify("完成当前操作后打开消息");
            return;
        }
        OpenRoom(room);
        _chat.RevealNotification();
    }

    public bool GoBack()
    {
        if (_share != null) { BackFromShare(); return true; }
        if (_sheet.IsVisible) { if (_back != null) _back(); else CloseSheet(); return true; }
        if (_chat.IsVisible && _chat.BackFromHistory()) return true;
        if (!_wide && _inChat) { _inChat = false; ShowPanes(); return true; }
        if (!string.IsNullOrEmpty(_search.Text)) { _search.Text = ""; return true; }
        if (_section != Section.Chats) { SwitchTo(Section.Chats); return true; }
        return false;
    }

    public void SetActive(bool active)
    {
        if (_disposed || active == _active) return;
        _active = active;
        _chat.SetActive(active && _chat.IsVisible);
        if (active)
        {
            RefreshMeetings();
            _node.Refresh();
            Changed(null);
            if (_downloadNotice.IsVisible) _downloadTimer.Start();
        }
        else
        {
            if (_viewer != null) CloseViewer();
            _clearedRoom = null;
            _downloadTimer.Stop();
            ResetShareQueries();
        }
    }

    private void Changed(string? room)
    {
        if (room == null) Interlocked.Exchange(ref _peopleChanged, 1);
        else if (room == _room) Interlocked.Exchange(ref _roomChanged, 1);
        if (!_active || Interlocked.Exchange(ref _scheduled, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _scheduled, 0);
            if (_disposed || !_active) return;
            var current = Interlocked.Exchange(ref _roomChanged, 0) != 0;
            if (Interlocked.Exchange(ref _peopleChanged, 0) != 0)
            {
                current = true;
                _previews.Clear();
                if (_chat.IsVisible) _chat.RefreshPeople();
            }
            if (current && _chat.IsVisible) _chat.Refresh();
            if (current || _list.IsVisible) RefreshRows();
            _refreshRecipients?.Invoke();
        }, DispatcherPriority.Background);
    }

    private void Warning(string message) => Dispatcher.UIThread.Post(() => Notify(message));

    private void Received(ChatMessage message) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || message.SenderId == _node.Id) return;
        if (_active && _chat.IsVisible && message.Room == _room) _chat.RefreshEmptyHistory();
        var priority = _node.ShouldNotify(message);
        if (!_active)
        {
            var sender = _node.DisplayName(message.SenderId, message.SenderName);
            var title = message.Room == ChatNode.Lobby ? "局域网大厅" : ChatNode.IsGroup(message.Room)
                ? _node.Groups.FirstOrDefault(g => g.Id == message.Room)?.Name ?? "群聊" : null;
            var text = Preview(message);
            _platform.ShowMessageNotification(message.Room, title ?? sender,
                title == null ? text : $"{sender}：{text}", priority);
            return;
        }
        if (!priority) return;
        if (Environment.TickCount64 - _lastSound > 1000 && _platform.NotificationSound)
        {
            _lastSound = Environment.TickCount64;
            _platform.PlayNotification();
        }
        if (!_chat.IsVisible || message.Room != _room)
        {
            Notify(_node.DisplayName(message.SenderId, message.SenderName) + " 发来新消息");
            _toast.Tag = message.Room;
        }
    });

    private void Notify(string message)
    {
        if (_disposed) return;
        _tip.Text = message;
        _toast.Tag = null;
        _toast.IsVisible = true;
        _hide.Stop();
        _hide.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
        ResetShareQueries();
        _node.Changed -= Changed;
        _node.Warning -= Warning;
        _node.ShareChanged -= ShareChanged;
        _node.MeetingsChanged -= MeetingsChanged;
        _viewer?.Dispose();
        _node.MessageReceived -= Received;
        _lifetime.Cancel();
        if (_share is { Sending: false } share) share.CleanUp();
        _lifetime.Dispose();
        _hide.Stop();
        DismissDownload();
        _chat.Dispose();
    }
}

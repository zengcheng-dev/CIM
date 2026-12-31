using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow : Window
{
    private readonly ChatNode _node;
    private readonly bool _nativeTitleBar;
    private readonly Dictionary<string, string> _drafts = [];
    private readonly AvaloniaList<Bubble> _bubbles = [];
    private readonly AvaloniaList<PersonRow> _people = [];
    private readonly HashSet<string?> _changedRooms = [];
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private string _room = ChatNode.Lobby;
    private Button _tab;
    private bool _ready, _closed;
    private const int PageSize = 50;

    public MainWindow() : this(((App)Application.Current!).Node) => ConfigureWindowsUpdates();

    public MainWindow(ChatNode node) : this(node, OperatingSystem.IsLinux()) { }

    internal MainWindow(ChatNode node, bool nativeTitleBar)
    {
        _node = node;
        _nativeTitleBar = nativeTitleBar;
        InitializeComponent();
        ConfigureWindowChrome();
        ConfigureFileDrop();
        ConfigureNotifications();
        _node.FileReceiveChanged += ReceiveChanged;
        _node.EnableAutoReceive();
        _tab = Chats;
        ConfigureShares();
        Messages.ItemsSource = _bubbles;
        ConfigureHistoryNavigation();
        People.ItemsSource = _people;
        _toastTimer.Tick += (_, _) => { Toast.IsVisible = false; _toastTimer.Stop(); };
        _node.Warning += QueueWarning;
        _node.MeetingsChanged += QueueMeetingRefresh;
        _node.Changed += QueueRoomRefresh;
        Activated += (_, _) => { if (_ready && !_closed) RefreshLayout(); };
        Closed += (_, _) =>
        {
            _closed = true;
            EndAvatarEdit();
            ResetHistoryNavigation();
            _node.Warning -= QueueWarning;
            _node.MeetingsChanged -= QueueMeetingRefresh;
            _node.Changed -= QueueRoomRefresh;
            _node.FileReceiveChanged -= ReceiveChanged;
            _meetingWindow?.Close();
            _toastTimer.Stop();
        };
        AddHandler(KeyDownEvent, HandleKeys, RoutingStrategies.Tunnel);
        SetupEmoji();

        if (node.Name.Length > 0 && Enter(node.Name)) return;
        Workspace.IsVisible = MaxButton.IsVisible = CanResize = false;
        Onboarding.IsVisible = true;
        MinWidth = Width = 690;
        MinHeight = Height = 438;
        Opened += (_, _) => { if (!_ready) Nickname.Focus(); };
    }

    private void ConfigureWindowChrome()
    {
        if (!_nativeTitleBar)
        {
            Background = Brushes.Transparent;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 0;
            return;
        }

        // Linux window managers can keep their own decorations even with NoChrome.
        CaptionButtons.IsVisible = JoinDragArea.IsVisible = false;
        Frame.CornerRadius = default;
        Frame.BorderThickness = default;
        JoinForm.Margin = new Thickness(36, 0);
        Toast.Margin = new Thickness(0, 12, 0, 0);
        const int headerHeight = 64;
        NavigationColumn.RowDefinitions[0].Height = PeopleColumn.RowDefinitions[0].Height =
            SharePane.RowDefinitions[0].Height = new GridLength(headerHeight);
        ConversationHeader.Height = headerHeight - 1; // bottom divider
        foreach (var button in new[] { FriendAction, Meet, MemberButton, FindHistory, DetailsButton, ChatWithOwner, OpenOwnShare })
        {
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = new Thickness(0, 0, button.Margin.Right, 0);
        }
    }

    private bool Enter(string name)
    {
        try { _node.Start(name); }
        catch (Exception ex) { ShowNotice(ex.Message); return false; }
        _ready = true;
        SetCloseHint();
        Onboarding.IsVisible = false;
        Workspace.IsVisible = CanResize = true;
        MaxButton.IsVisible = !_nativeTitleBar;
        MinWidth = 780;
        MinHeight = 535;
        if (IsVisible) FitWorkspace();
        else if (_nativeTitleBar) Opened += FitOnFirstShow;
        SelectRoom(ChatNode.Lobby);
        if (_updatePending) Dispatcher.UIThread.Post(OfferWhenReady, DispatcherPriority.Background);
        return true;
    }

    private void FitOnFirstShow(object? sender, EventArgs args)
    {
        Opened -= FitOnFirstShow;
        if (WindowState == WindowState.Normal) FitWorkspace();
    }

    private void FitWorkspace()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen)
        {
            Width = 1060;
            Height = 708;
            return;
        }
        var area = screen.WorkingArea;
        var bounds = WorkspaceBounds(area, screen.Scaling, _nativeTitleBar, FrameSize, ClientSize);
        if (_nativeTitleBar)
        {
            MinWidth = Math.Min(MinWidth, bounds.Client.Width);
            MinHeight = Math.Min(MinHeight, bounds.Client.Height);
        }
        Width = bounds.Client.Width;
        Height = bounds.Client.Height;
        Position = bounds.Position;
    }

    internal static (Size Client, PixelPoint Position) WorkspaceBounds(PixelRect area, double scaling,
        bool nativeTitleBar, Size? frame, Size client)
    {
        // The WM may not have published its frame extents yet on the first X11 map.
        double border = nativeTitleBar ? Math.Max(0, (frame?.Width ?? 0) - client.Width) : 0;
        double title = nativeTitleBar ? (frame?.Height > client.Height ? frame.Value.Height - client.Height : 32) : 0;
        var width = Math.Clamp(area.Width / scaling - border, 1, 1060);
        var height = Math.Clamp(area.Height / scaling - title, 1, 708);
        return (new Size(width, height), new PixelPoint(
            area.X + Math.Max(0, (area.Width - (int)((width + border) * scaling)) / 2),
            area.Y + Math.Max(0, (area.Height - (int)((height + title) * scaling)) / 2)));
    }

    private void Join(object? sender, RoutedEventArgs e) => Enter(Nickname.Text ?? "");

    private void NameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (sender == Nickname) Join(sender, e);
        else Confirm(sender, e);
    }

    internal void ShowNotice(string message)
    {
        if (_closed) return;
        Notice.Text = message;
        Toast.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void QueueWarning(string warning) => Dispatcher.UIThread.Post(() => ShowNotice(warning));

    private void QueueMeetingRefresh() => Dispatcher.UIThread.Post(RefreshMeetings);

    private void QueueRoomRefresh(string? room)
    {
        lock (_changedRooms)
        {
            if (!_changedRooms.Add(room) || _changedRooms.Count > 1) return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            bool transcript, identities;
            lock (_changedRooms)
            {
                transcript = _changedRooms.Contains(_room);
                identities = _changedRooms.Contains(null);
                _changedRooms.Clear();
            }
            if (!_ready || _closed) return;
            if (transcript) UpdateTranscript();
            if (identities)
                foreach (var bubble in _bubbles) bubble.ShowSender(_node);
            RefreshLayout();
            if (identities && HistoryOverlay.Child is HistoryPanel panel) panel.RefreshProfiles(RoomName.Text!);
        }, DispatcherPriority.Background);
    }

    private void RefreshLayout()
    {
        if (ReadingRoom && !Latest.IsVisible) _node.MarkRead(_room);
        var photo = AvatarImages.Get(_node, _node.Id);
        MyAvatar.Background = Display.Avatar(_node.Id, photo);
        MyInitial.Text = Display.Initial(_node.Name, photo);
        MyName.Text = _node.Name;
        MyShortId.Text = "ID  " + _node.Id[..8];
        bool lobby = _room == ChatNode.Lobby;
        bool online = _node.Online.TryGetValue(_room, out var peer);
        var group = CurrentGroup;
        var contact = lobby || group != null ? null : _node.GetContact(_room);
        var name = lobby ? "局域网大厅" : group?.Name ?? _node.DisplayName(_room, peer?.Name ?? contact!.Name);
        RoomName.Text = name;
        RoomDescription.Text = lobby ? $"{_node.Online.Count + 1} 人在线  ·  同一局域网内可见"
            : group != null ? $"{group.Members.Count} 位成员  ·  {group.Members.Count(m => m.Id == _node.Id || _node.Online.ContainsKey(m.Id))} 人在线"
            : (online ? "在线" : "离线") + (contact!.Relation == Relationship.Friend ? "  ·  好友" : "") + "  ·  " + _room[..8];
        OnlineLight.Background = Brush.Parse(lobby || group != null || online ? "#15C782" : "#A2ACB5");
        MemberButton.IsVisible = lobby || group != null;
        RefreshMentionButton(MemberButton.IsVisible);
        AssistButton.IsVisible = contact?.Relation == Relationship.Friend;
        UpdateMeetingHeader();
        RequestBar.IsVisible = contact?.Relation == Relationship.Incoming;
        FriendAction.IsVisible = contact?.Relation is Relationship.None or Relationship.Outgoing;
        AddIcon.IsVisible = contact?.Relation == Relationship.None;
        FriendLabel.Text = AddIcon.IsVisible ? "加好友" : "等待验证";
        Welcome.IsVisible = _bubbles.Count == 0;
        WelcomeTitle.Text = lobby ? "欢迎来到局域网大厅" : group != null ? "开始群聊" : "开始私聊";
        WelcomeText.Text = lobby
            ? _node.Online.Count == 0 ? "目前只有你在线。\n伙伴在同一局域网打开 CIM 后会自动加入。"
                : "在这里发送的消息和文件，所有当前在线的伙伴都能收到。"
            : group != null ? "群成员可以在这里聊天、传文件和开会。"
            : online ? "你们可以直接聊天、发送文件，也可以加为好友。" : "对方暂时离线，重新上线后就可以继续聊天。";
        Draft.Watermark = lobby ? "发送消息到局域网大厅…" : group != null ? "发送群消息…" : "输入私聊消息…";
        PopulatePeople();
    }

    private void PopulatePeople()
    {
        var conversations = _node.History.Conversations();
        UpdateUnread(conversations);
        if (_tab == Shares)
        {
            RequestDot.IsVisible = _node.History.Contacts().Any(c => c.Relation == Relationship.Incoming);
            UnreadDot.IsVisible = conversations.Any(c => c.Unread > 0);
            ClearSearch.IsVisible = !string.IsNullOrWhiteSpace(Search.Text);
            RefreshSharePeers();
            return;
        }
        var tab = _memberList ? SidebarTab.Members : _tab == Chats ? SidebarTab.Chats :
            _tab == Friends ? SidebarTab.Friends : SidebarTab.Groups;
        CreateGroupButton.IsVisible = tab == SidebarTab.Groups;
        ReturnFriends.IsVisible = _memberList;
        var activeRooms = _node.Meetings.Select(m => m.Room).ToHashSet();
        if (_meetingWindow is { Session.IsClosed: false } current) activeRooms.Add(current.Session.Room);
        var sidebar = Sidebar.Build(tab, Search.Text, _room, _node.Id, _node.Online.Values,
            _node.History.Contacts(), conversations, time => Display.When(time, true), _node.Groups, activeRooms, _node);
        RequestDot.IsVisible = sidebar.ShowRequests;
        UnreadDot.IsVisible = sidebar.ShowUnread;
        ClearSearch.IsVisible = sidebar.Searching;
        FindPeople.IsVisible = sidebar.ShowFindPeople;
        HintText.Text = sidebar.Hint;
        PeopleHint.IsVisible = sidebar.Rows.Count == 0;
        UpdatePeople(sidebar.Rows);
    }

    private void UpdatePeople(IReadOnlyList<PersonRow> rows)
    {
        // Preserve the controls outside the changed slice, including during searches and new chats.
        int first = 0, oldEnd = _people.Count, newEnd = rows.Count;
        while (first < oldEnd && first < newEnd && _people[first] == rows[first]) first++;
        while (first < oldEnd && first < newEnd && _people[oldEnd - 1] == rows[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        if (first == oldEnd && first == newEnd) return;

        if (oldEnd == newEnd)
        {
            // A message commonly promotes one conversation past many unchanged rows.
            if (oldEnd > first + 1 && !rows[first].Heading && _people[oldEnd - 1].Id == rows[first].Id)
            {
                int i = first;
                while (i + 1 < oldEnd && _people[i] == rows[i + 1]) i++;
                if (i + 1 == oldEnd)
                {
                    _people.RemoveAt(i);
                    _people.Insert(first, rows[first]);
                    return;
                }
            }
            for (int i = first; i < newEnd; i++)
                if (_people[i] != rows[i]) _people[i] = rows[i];
            return;
        }

        if (oldEnd > first) _people.RemoveRange(first, oldEnd - first);
        if (newEnd > first) _people.InsertRange(first, rows.Skip(first).Take(newEnd - first));
    }

    private void SwitchTab(object? sender, RoutedEventArgs e)
    {
        DismissComposerPopups();
        var browsing = _tab == Shares;
        _tab.Classes.Remove("current");
        _tab = (Button)sender!;
        _tab.Classes.Add("current");
        _memberList = false;
        if (browsing != (_tab == Shares)) SwitchShareView(!browsing);
        Search.Text = "";
        PopulatePeople();
        if (browsing && _tab != Shares)
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed && ReadingRoom && !Latest.IsVisible) _node.MarkRead(_room);
            }, DispatcherPriority.Background);
    }

    private void ResetSearch(object? sender, RoutedEventArgs e) => Search.Text = "";
    private void SearchChanged(object? sender, TextChangedEventArgs e) { if (_ready) PopulatePeople(); }

    private bool _memberList;

    private void BackToFriends(object? sender, RoutedEventArgs e) => SwitchTab(Friends, e);

    private void FindMembers(object? sender, RoutedEventArgs e)
    {
        SwitchTab(Friends, e);
        _memberList = true;
        PopulatePeople();
        PeopleScroll.ScrollToHome();
        Search.Focus();
        _node.Refresh();
    }

    private void RefreshPeers(object? sender, RoutedEventArgs e)
    {
        _node.Refresh();
        if (_tab == Shares) RefreshShares(sender, e);
        ShowNotice("正在查找同一局域网内的设备…");
    }

    private void ChoosePerson(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) SelectRoom(id);
    }

    private void VisitSender(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        if (id == _node.Id) EditProfile(sender, e);
        else if (id == _room) RoomDetails(sender, e);
        else { SwitchTab(Chats, e); SelectRoom(id); }
    }

    private void SelectRoom(string room)
    {
        if (room != _room) { Toast.IsVisible = false; _toastTimer.Stop(); }
        _drafts[_room] = Draft.Text ?? "";
        _room = room;
        Draft.Text = _drafts.GetValueOrDefault(room, "");
        Draft.CaretIndex = Draft.Text.Length;
        ShowLatest();
        RefreshLayout();
        Draft.Focus();
    }

    private void DragTitle(object? sender, PointerPressedEventArgs e)
    {
        if (_nativeTitleBar || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && CanResize) Maximize(sender, e);
        else BeginMoveDrag(e);
    }

    private void Minimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Quit(object? sender, RoutedEventArgs e) => Close();
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class ChatView : UserControl, IDisposable
{
    private const int PageSize = 32;
    private const int RowLimit = 4 * PageSize;
    private readonly ChatNode _node;
    private readonly IMobilePlatform _platform;
    private readonly Action<string> _notify;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, string> _drafts = [];
    private string _room = ChatNode.Lobby;
    private bool _disposed, _scrollPending, _hasNewer;
    private CancellationTokenSource? _loadingPage;
    private bool _active = true;
    private IReadOnlyList<ChatMessage>? _lastPage;
    private readonly Button _back = ActionButton("ChatBack", "返回会话", "back");
    private readonly TextBlock _title = new()
    {
        Name = "ChatTitle", FontSize = 17, FontWeight = MobileFont.Emphasis,
        Foreground = Brush.Parse("#182841"), TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _status = new()
    {
        Name = "ChatStatus", FontSize = 12, Foreground = Brush.Parse("#65758D"),
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly Border _dot = new() { Width = 7, Height = 7, CornerRadius = new(4), Margin = new(0, 0, 6, 0) };
    private readonly Control _pen = MobileIcon.Make("pen", 14, "#6F84A2");
    private readonly Button _contact = ActionButton("SetRemark", "设置备注");
    internal event Action<string>? RemarkRequested;
    internal event Action<string, string, Action?>? RoomActionsRequested;
    private readonly Button _options = ActionButton("RoomOptions", "会话设置", "more");
    private readonly Button _friend = ActionButton("FriendAction", "加好友");
    private readonly Button _decline = ActionButton("DeclineRequest", "婉拒");
    private readonly ScrollViewer _transcript = new()
    {
        Name = "Transcript", HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly StackPanel _lines = new() { Name = "ChatLines", Spacing = 14 };
    private readonly Button _older = ActionButton("Older", "查看更早消息");
    private readonly Button _newer = ActionButton("Newer", "查看后续消息");
    private readonly Button _latest = ActionButton("Latest", "回到最新");
    private readonly StackPanel _empty = new()
    {
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        Spacing = 10, IsHitTestVisible = false
    };
    private readonly TextBox _draft = new()
    {
        Name = "Draft", Watermark = "输入消息", FontSize = 16, TextWrapping = TextWrapping.Wrap,
        AcceptsReturn = true, MinWidth = 0, MinHeight = 44, MaxHeight = 108, MaxLength = 8000,
        VerticalContentAlignment = VerticalAlignment.Center, Padding = new(12, 9),
        Background = Brush.Parse("#F2F5F9"), BorderThickness = new(0), CornerRadius = new(12)
    };
    private readonly Button _attach = ActionButton("AttachmentMenu", "相册、拍照和文件", "plus");
    private readonly Grid _tray = new() { IsVisible = false, ColumnDefinitions = new("*,*,*"), MaxWidth = 420, Margin = new(6, 8, 0, 4) };
    internal event Action<ChatMessage, MessageLink?>? ShareRequested;
    internal event Action<Uri>? OpenLinkRequested;
    internal event Action<string, IReadOnlyList<string>>? FilesPicked;
    private readonly Grid _layout = new() { RowDefinitions = new("Auto,*,Auto"), Background = Brush.Parse("#F4F6F9") };
    private MobileHistory? _history;
    internal bool BrowsingHistory => _history != null;
    internal void RefreshEmptyHistory() => _history?.RefreshEmpty();
    internal event Action? HistoryClosed;

    public ChatView(ChatNode node, IMobilePlatform platform, Action back, Action<string> notify)
    {
        _node = node;
        _platform = platform;
        _notify = notify;
        _back.Click += (_, _) => back();
        _friend.Click += (_, _) => FriendAction();
        _options.Click += (_, _) => ShowRoomOptions();
        _decline.Click += (_, _) => Confirm(_decline, "婉拒好友申请", () => ChangeFriendship(false));
        _attach.Focusable = true;
        _attach.Click += (_, _) => _tray.IsVisible = !_tray.IsVisible;
        _draft.GotFocus += (_, _) => _tray.IsVisible = false;
        _transcript.PointerPressed += (_, _) => _tray.IsVisible = false;
        _draft.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Control) return;
            e.Handled = true;
            SendText();
        };
        _older.Click += (_, _) => LoadPage(false);
        _newer.Click += (_, _) => LoadPage(true);
        _latest.Click += (_, _) => ScrollToLatest();
        _transcript.ScrollChanged += (_, e) =>
        {
            var gap = _transcript.Extent.Height - _transcript.Offset.Y - _transcript.Viewport.Height;
            _latest.IsVisible = _hasNewer || gap > Math.Max(140, _transcript.Viewport.Height * .65);
            if (_hasNewer || _loadingPage != null) return;
            // Keep the newest message above the software keyboard without pulling a reader
            // away from older messages when thumbnails finish decoding.
            if ((e.ViewportDelta.Y != 0 || e.ExtentDelta.Y != 0) &&
                gap - e.ExtentDelta.Y + e.ViewportDelta.Y + e.OffsetDelta.Y < 40) ScrollToLatest();
        };

        _layout.Children.Add(new StackPanel { Children = { Header(), MeetingBanner() } });
        _layout.Children.Add(Transcript());
        _layout.Children.Add(Composer());
        Content = _layout;
        SizeChanged += (_, e) => _draft.MaxHeight = Math.Clamp(e.NewSize.Height / 5, 44, 108);
        SetCompact(false);
        _node.FileReceiveChanged += FileReceiveChanged;
    }

    private static Button ActionButton(string name, string label, string? icon = null)
    {
        var button = new Button
        {
            Name = name, Content = icon == null ? label : MobileIcon.Make(icon),
            CornerRadius = new(12), Padding = new(10, 6), MinHeight = 44, MinWidth = 44,
            BorderThickness = new(0), Background = Brushes.Transparent, Foreground = Brush.Parse("#2169E5"),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 14, Focusable = false
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private Border Header()
    {
        var status = new Grid { ColumnDefinitions = new("Auto,*") };
        Grid.SetColumn(_status, 1);
        status.Children.Add(_dot);
        status.Children.Add(_status);
        var titleLine = new DockPanel { LastChildFill = true, HorizontalAlignment = HorizontalAlignment.Left };
        _pen.Margin = new(6, 0, 0, 0);
        DockPanel.SetDock(_pen, Dock.Right);
        titleLine.Children.Add(_pen);
        titleLine.Children.Add(_title);
        var heading = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 3, Margin = new(6, 0, 8, 0),
            Children = { titleLine, status }
        };
        _contact.Content = heading;
        _contact.Padding = new(0);
        _contact.MinWidth = 0;
        _contact.HorizontalAlignment = _contact.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _contact.Click += (_, _) =>
        {
            if (_disposed || !_pen.IsVisible) return;
            _prompt?.Hide();
            RemarkRequested?.Invoke(_room);
        };
        _decline.Foreground = Brush.Parse("#68778B");
        var search = ActionButton("FindHistory", "查找聊天内容", "search");
        search.Click += (_, _) =>
        {
            if (_disposed || _history != null) return;
            CancelPage();
            _tray.IsVisible = false;
            _prompt?.Hide();
            Content = _history = new MobileHistory(_node, _room, MakeBubble, CloseHistory, _notify);
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 5,
            Children = { _decline, _friend, _options, search }
        };
        Grid.SetColumn(_contact, 1);
        Grid.SetColumn(actions, 2);
        return new Border
        {
            Background = Brushes.White, BorderThickness = new(0, 0, 0, 1), BorderBrush = Brush.Parse("#E4EAF1"),
            Padding = new(8, 9, 14, 9),
            Child = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children = { _back, _contact, actions } }
        };
    }

    private Grid Transcript()
    {
        _older.HorizontalAlignment = HorizontalAlignment.Center;
        _older.Foreground = Brush.Parse("#5276AB");
        _older.IsVisible = false;
        _newer.IsVisible = false;
        _newer.HorizontalAlignment = HorizontalAlignment.Left;
        _transcript.Content = new StackPanel { Margin = new(14, 14), Children = { _older, _lines, _newer } };
        _empty.Children.Add(new Border
        {
            Width = 62, Height = 62, Background = Brush.Parse("#E5EEFE"), CornerRadius = new(21),
            Child = MobileIcon.Make("chat", 30, "#5087E8")
        });
        _empty.Children.Add(new TextBlock
        {
            Text = "还没有消息", Foreground = Brush.Parse("#697B95"), FontSize = 14
        });
        _latest.HorizontalAlignment = HorizontalAlignment.Center;
        _latest.VerticalAlignment = VerticalAlignment.Bottom;
        _latest.Background = Brushes.White;
        _latest.Margin = new(0, 0, 0, 10);
        _latest.Padding = new(18, 6);
        _latest.CornerRadius = new(22);
        _latest.IsVisible = false;
        var area = new Grid { Children = { _transcript, _empty, _latest } };
        Grid.SetRow(area, 1);
        return area;
    }

    private Border Composer()
    {
        var send = ActionButton("SendButton", "发送");
        send.Background = Brush.Parse("#2169F5");
        send.Foreground = Brushes.White;
        send.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { new TextBlock { Text = "发送", FontWeight = MobileFont.Emphasis }, MobileIcon.Make("send", 17, "White") }
        };
        send.Click += (_, _) => SendText();
        send.VerticalAlignment = _attach.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(_draft, 1);
        Grid.SetColumn(send, 3);
        void Option(int column, string name, string title, string icon, string color, bool? camera)
        {
            var tile = new Border { Background = Brush.Parse(color), CornerRadius = new(16),
                Width = 52, Height = 52, Child = MobileIcon.Make(icon, 26, "#2169F5") };
            var text = MobileShell.Label(title, 13);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var option = MobileShell.Tap(name, title, new StackPanel { Spacing = 5, Children = { tile, text } },
                () => PickFiles(camera));
            option.HorizontalAlignment = HorizontalAlignment.Stretch;
            _tray.Children.Add(MobileShell.Place(option, column));
        }
        Option(0, "AlbumButton", "相册", "image", "#E8F2FF", false);
        Option(1, "CameraButton", "拍照", "camera", "#E9F5F8", true);
        Option(2, "FileButton", "文件", "folder", "#EEF0FF", null);
        var composer = new Border
        {
            Background = Brushes.White, Padding = new(4, 9, 12, 9),
            BorderBrush = Brush.Parse("#E4EAF1"), BorderThickness = new(0, 1, 0, 0),
            Child = new StackPanel { Children =
            {
                new Grid { ColumnDefinitions = new("Auto,*,8,Auto"), Children = { _attach, _draft, send } }, _tray
            } }
        };
        Grid.SetRow(composer, 2);
        return composer;
    }

    public void SetCompact(bool compact)
    {
        _back.IsVisible = compact;
        _title.FontSize = compact ? 16 : 17;
    }

    public void SelectRoom(string room)
    {
        if (_disposed) return;
        if (room != _room)
        {
            CancelPage();
            _tray.IsVisible = false;
            _history?.Dispose();
            _history = null;
            Content = _layout;
            _prompt?.Hide();
            if (!string.IsNullOrEmpty(_draft.Text)) _drafts[_room] = _draft.Text;
            _room = room;
            RefreshMeeting();
            _draft.Text = _drafts.Remove(room, out var draft) ? draft : "";
            _draft.CaretIndex = _draft.Text.Length;
            _lastPage = null;
            SetNewer(false);
            _lines.Children.Clear();
        }
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed || !_active || BrowsingHistory) return;
        RefreshHeader();
        if (_loadingPage != null || _hasNewer) return;
        var page = _node.History.Messages(_room, PageSize + 1);
        if (ReferenceEquals(page, _lastPage)) return;
        _lastPage = page;
        bool atEnd = _transcript.Extent.Height - _transcript.Viewport.Height - _transcript.Offset.Y < 48;
        var lines = _lines.Children;
        var tail = (lines.LastOrDefault() as MobileBubble)?.Message;
        var incoming = 0;
        while (tail != null && incoming < page.Count && !SameMessage(page[page.Count - 1 - incoming], tail))
            incoming++;
        bool overlap = tail != null && incoming < page.Count;
        // A long pause can put the whole live page beyond the reader's scrollback.
        // Keep a contiguous history instead of jumping or silently skipping messages.
        if (!atEnd && tail != null && page.Count > PageSize &&
            (!overlap || lines.Count + incoming > RowLimit))
        {
            SetNewer(true);
            return;
        }
        if (!overlap)
        {
            lines.Clear();
            _older.IsVisible = page.Count > PageSize;
            atEnd = true;
        }
        else if (atEnd && lines.Count > 3 * PageSize)
        {
            lines.RemoveRange(0, lines.Count - PageSize);
            _older.IsVisible = true;
        }
        int existing = lines.Count;
        int i = Math.Max(0, existing - PageSize);
        foreach (var message in page.TakeLast(PageSize))
        {
            while (i < existing && !SameMessage(((MobileBubble)lines[i]).Message, message)) i++;
            if (i == existing) lines.Add(MakeBubble(message));
            else
            {
                if (!((MobileBubble)lines[i]).UpdateMessage(message)) lines[i] = MakeBubble(message);
                i++;
            }
        }
        _empty.IsVisible = lines.Count == 0;
        if (atEnd) ScrollToLatest();
    }

    internal void RefreshPeople()
    {
        RefreshMeeting();
        foreach (MobileBubble row in _lines.Children) row.RefreshPerson(_node);
        _history?.RefreshPeople();
    }

    internal bool BackFromHistory()
    {
        if (_tray.IsVisible) { _tray.IsVisible = false; return true; }
        if (_history == null) return false;
        _history.Back();
        return true;
    }

    private void CloseHistory(bool latest)
    {
        _history?.Dispose();
        _history = null;
        Content = _layout;
        if (latest)
        {
            SetNewer(false);
            _lines.Children.Clear();
            _lastPage = null;
        }
        Refresh();
        HistoryClosed?.Invoke();
    }

    private static bool SameMessage(ChatMessage left, ChatMessage right) =>
        left.Id == right.Id && left.SenderId == right.SenderId;

    private void SetNewer(bool value)
    {
        _hasNewer = _newer.IsVisible = value;
        _latest.HorizontalAlignment = value ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        _latest.IsVisible = value || _transcript.Extent.Height - _transcript.Viewport.Height - _transcript.Offset.Y > 140;
    }

    private void CancelPage()
    {
        _loadingPage?.Cancel();
        _loadingPage = null;
    }

    private async void LoadPage(bool newer)
    {
        var rows = _lines.Children;
        if (_disposed || _loadingPage != null || rows.Count == 0) return;
        var cursor = ((MobileBubble)rows[newer ? rows.Count - 1 : 0]).Message;
        using var request = new CancellationTokenSource();
        _loadingPage = request;
        try
        {
            var page = newer
                ? await _node.History.NewerAsync(_room, cursor, PageSize, request.Token)
                : await _node.History.SearchAsync(_room, "", HistoryKind.All, null, cursor, PageSize, request.Token);
            if (request.IsCancellationRequested) return;
            // Preserve the boundary bubble's screen position. The total height delta
            // is insufficient when the opposite end also loses variable-height rows.
            var anchor = rows[newer ? rows.Count - 1 : 0];
            var top = anchor.TranslatePoint(default, _transcript)?.Y;
            int trim = Math.Max(0, rows.Count + page.Items.Count - RowLimit);
            if (trim > 0) rows.RemoveRange(newer ? 0 : rows.Count - trim, trim);
            foreach (var message in page.Items)
                rows.Insert(newer ? rows.Count : 0, MakeBubble(message));
            _older.IsVisible = newer ? trim > 0 || _older.IsVisible : page.HasMore;
            SetNewer(newer ? page.HasMore : trim > 0 || _hasNewer);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!request.IsCancellationRequested && top is double y && anchor.TranslatePoint(default, _transcript) is { } point)
                    _transcript.Offset = new Vector(0, Math.Max(0, _transcript.Offset.Y + point.Y - y));
            }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!request.IsCancellationRequested) Report(ex, "读取消息失败，请重试。"); }
        finally
        {
            if (_loadingPage == request)
            {
                _loadingPage = null;
                Refresh();
            }
        }
    }

    internal void RevealNotification()
    {
        if (BrowsingHistory) CloseHistory(true);
        ScrollToLatest();
    }

    internal void ScrollToLatest()
    {
        CancelPage();
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollPending = false;
            if (_disposed || !_active || BrowsingHistory || _loadingPage != null) return;
            if (!_hasNewer) { _transcript.ScrollToEnd(); return; }
            SetNewer(false);
            _lines.Children.Clear();
            _lastPage = null;
            _latest.IsVisible = false;
            Refresh();
        }, DispatcherPriority.Loaded);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPage();
        _node.FileReceiveChanged -= FileReceiveChanged;
        _history?.Dispose();
        lock (_pending) _pending.Clear();
        _prompt?.Hide();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _lines.Children.Clear();
        _drafts.Clear();
        _transfers.Clear();
    }
}

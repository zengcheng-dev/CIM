using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Desktop;

public partial class MeetingWindow : Window
{
    public MeetingSession Session { get; } = null!;
    public bool Disconnected { get; private set; }
    private readonly string _self = "";
    private readonly ChatNode? _node;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly MeetingMedia _media = new();
    private Action? _pending;
    private long _noticeUntil;
    private bool _closed, _thick;
    private string _color = "#2169F5";
    private IReadOnlyList<Contact> _roster = [];
    private int _refreshQueued;
    private bool IsHost => Session.HostId == _self;

    // XAML previews never connect to a live meeting or open media devices.
    public MeetingWindow() => InitializeComponent();

    public MeetingWindow(MeetingSession session, string self, string name, ChatNode? node = null) : this()
    {
        Session = session;
        _self = self;
        _node = node;
        if (session.IsAssistance) SetupAssistance(name);
        else
        {
            MeetingName.Text = name + " · 会议";
            LeaveButton.Content = IsHost ? "结束会议" : "离开会议";
            ClearButton.IsVisible = IsHost;
            SetupBrushes();
            Board.Drawing += () => BoardHint.IsVisible = false;
            Board.Committed += Session.Draw;
        }
        Session.Changed += QueueRefresh;
        Session.Warning += Warning;
        SetupMedia();
        if (session.IsAssistance && IsHost) SetupControl();
        _tick.Tick += (_, _) => Tick();
        Tick();
        _tick.Start();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && Prompt.IsVisible) DismissPrompt(this, args);
        };
        Opened += (_, _) => RefreshState();
        Closing += (_, args) =>
        {
            if (Session.IsAssistance || args.IsProgrammatic || args.CloseReason != WindowCloseReason.WindowClosing || Session.IsClosed) return;
            args.Cancel = true;
            LeaveMeeting(this, new RoutedEventArgs());
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _tick.Stop();
            Session.Changed -= QueueRefresh;
            Session.Warning -= Warning;
            ShutdownMedia();
            Session.Leave();
        };
    }

    private void Tick()
    {
        if (_expanded && !ScreenTools.IsPointerOver && Environment.TickCount64 >= _toolsUntil)
            ScreenTools.IsVisible = false;
        var duration = _clock.Elapsed;
        var mode = Session.IsAssistance ? IsHost ? "控制端" : "被协助端" : "局域网会议";
        Duration.Text = $"{mode}  ·  {(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
        RefreshScreenMetrics();
        RefreshControl();
        if (Environment.TickCount64 > _noticeUntil) NoticeBox.IsVisible = false;
        if (_requestedUntil != 0 && Environment.TickCount64 > _requestedUntil && !_media.IsSharing)
        {
            StopPresenting();
            Notify("共享请求超时，请重试。");
        }
    }

    private void QueueRefresh()
    {
        // Track even a brief stop/start by the same presenter before coalescing UI refreshes.
        ObservePresenter();
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() => { Interlocked.Exchange(ref _refreshQueued, 0); RefreshState(); });
    }

    private void RefreshState()
    {
        if (_closed) return;
        if (Session.IsClosed) { Disconnected = true; Close(); return; }
        var members = Session.Members;
        var feed = ObservePresenter();
        if (feed != _displayFeed || !_roster.SequenceEqual(members))
        {
            _roster = members;
            if (!Session.IsAssistance) RefreshRoster(members, feed?.Sender);
            RefreshPresenter(feed);
        }
        if (Session.IsAssistance) { RefreshControl(); return; }
        var strokes = Session.Strokes;
        Board.Present(strokes);
        BoardHint.IsVisible = strokes.Count == 0;
        ClearButton.IsEnabled = strokes.Count > 0;
        RefreshControl();
    }

    private void RefreshRoster(IReadOnlyList<Contact> roster, string? presenter)
    {
        ParticipantCount.Text = $"参会成员  ·  {roster.Count}";
        Participants.Children.Clear();
        foreach (var member in roster)
        {
            var name = _node?.DisplayName(member.Id, member.Name) ?? member.Name;
            var photo = _node == null ? null : AvatarImages.Get(_node, member.Id);
            var role = member.Id == Session.HostId ? "主持人" : "参会者";
            if (presenter == member.Id) role += "  ·  共享中";
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("45,*") };
            grid.Children.Add(new Border { Background = Display.Avatar(member.Id, photo), CornerRadius = new(10), Width = 36,
                Height = 36, HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock {
                    Text = Display.Initial(name, photo), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } });
            var label = new StackPanel { Spacing = 3, Children = {
                new TextBlock { Text = name + (_self == member.Id ? "（我）" : ""), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = role, FontSize = 11, Foreground = Brush.Parse(member.Id == presenter ? "#2169F5" : "#717987") } } };
            ToolTip.SetTip(label, member.Id);
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
            Participants.Children.Add(grid);
        }
    }

    private void ViewBoard(object? sender, RoutedEventArgs e) => ChooseStage(true);
    private void ViewScreen(object? sender, RoutedEventArgs e) => ChooseStage(false);

    private void ChooseStage(bool board)
    {
        if (Session.IsAssistance) board = false;
        BoardView.IsVisible = board;
        ScreenView.IsVisible = !board;
        BoardTab.Classes.Set("active", board);
        ScreenTab.Classes.Set("active", !board);
        UpdateViewing();
    }

    private void SetupBrushes()
    {
        foreach (var (ink, label) in new[] { ("#2169F5", "蓝色"), ("#1D2B43", "墨色"), ("#0CA781", "绿色"),
            ("#F4A229", "橙色"), ("#E45160", "红色") })
        {
            var button = new Button { Tag = ink, Padding = new(5), CornerRadius = new(15),
                BorderThickness = new(2), Content = new Border { Width = 16, Height = 16, CornerRadius = new(8),
                    Background = Brush.Parse(ink) } };
            ToolTip.SetTip(button, label);
            button.Click += (_, _) => { _color = ink; ChoosePaint(false); };
            Paints.Children.Add(button);
        }
        ChoosePaint(false);
    }

    private void ChangeWeight(object? sender, RoutedEventArgs e)
    {
        _thick = !_thick;
        WeightButton.Content = _thick ? "粗笔" : "细笔";
        ChoosePaint(false);
    }

    private void Erase(object? sender, RoutedEventArgs e) => ChoosePaint(Board.Ink != "#FFFFFF");

    private void ChoosePaint(bool erase)
    {
        Board.Ink = erase ? "#FFFFFF" : _color;
        Board.Thickness = erase ? 24 : _thick ? 9 : 4;
        EraseButton.Classes.Set("active", erase);
        foreach (var btn in Paints.Children.OfType<Button>())
            btn.BorderBrush = Board.Ink == (string?)btn.Tag ? Brush.Parse(_color) : Brushes.Transparent;
    }

    private void ClearBoard(object? sender, RoutedEventArgs e) =>
        Ask("清空白板", "所有参会者的白板都将清空，操作无法撤销。", "确认清空", Session.ClearBoard);

    private async void SaveBoard(object? sender, RoutedEventArgs e)
    {
        try
        {
            using var picture = new RenderTargetBitmap(new PixelSize(1920, 1080), new Vector(192, 192));
            picture.Render(Board);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存白板图片", SuggestedFileName = $"CIM-白板-{DateTime.Now:yyyyMMdd-HHmmss}.png",
                FileTypeChoices = [new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }], DefaultExtension = "png"
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            picture.Save(stream);
            Notify("白板图片已保存在本机。");
        }
        catch (Exception ex) { Notify("保存失败。" + ex.Message); }
    }

    private void Notify(string text)
    {
        _noticeUntil = Environment.TickCount64 + 4400;
        NoticeText.Text = text;
        NoticeBox.IsVisible = true;
    }

    private void Ask(string title, string message, string action, Action confirm)
    {
        if (Session.ControlRequestId.HasValue || Session.ControlId.HasValue) EndViewControl();
        _pending = confirm;
        PromptTitle.Text = title;
        PromptBody.Text = message;
        AcceptPrompt.Content = action;
        Prompt.IsVisible = true;
        ContentGrid.IsEnabled = false;
        CancelPrompt.Focus();
    }

    private void DismissPrompt(object? sender, RoutedEventArgs e)
    {
        Prompt.IsVisible = false;
        ContentGrid.IsEnabled = true;
        _pending = null;
    }

    private void ConfirmPrompt(object? sender, RoutedEventArgs e)
    {
        var action = _pending;
        DismissPrompt(sender, e);
        try { action?.Invoke(); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private void LeaveMeeting(object? sender, RoutedEventArgs e)
    {
        if (Session.IsAssistance) { Close(); return; }
        Ask(IsHost ? "结束本场会议" : "离开本场会议",
            IsHost ? "所有参会者都会断开连接，白板将被清空。请先保存需要的内容。" : "麦克风和屏幕共享将关闭。会议进行期间可再次加入。",
            IsHost ? "结束会议" : "离开会议", Close);
    }
}

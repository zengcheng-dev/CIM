using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;
using static CIM.Mobile.MobileShell;

namespace CIM.Mobile;

internal sealed class MobileHistory : UserControl, IDisposable
{
    private const int Limit = 24;
    private readonly ChatNode _node;
    private readonly List<(TextBlock Label, ChatMessage Hit)> _authors = [];
    private readonly IChatHistory _store;
    private readonly string _room;
    private readonly Func<ChatMessage, MobileBubble> _bubble;
    private readonly Action<bool> _close;
    private readonly Action<string> _notify;
    private readonly TextBlock _title = Label("查找聊天内容", 17, bold: true);
    private readonly TextBox _query = Field("HistoryQuery", "搜索当前会话");
    private readonly ComboBox _kind = new()
    {
        Name = "HistoryKind", ItemsSource = new[] { "全部类型", "文件", "图片与视频", "链接", "音频" },
        SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        MinHeight = 44, MinWidth = 0, CornerRadius = new(11), FontSize = 14,
        Background = Brush.Parse("#F2F5F9"), BorderThickness = new(0), Foreground = Brush.Parse("#263D5D")
    };
    private readonly CalendarDatePicker _date = new()
    {
        Name = "HistoryDate", Watermark = "所有日期", SelectedDateFormat = CalendarDatePickerFormat.Custom,
        CustomDateFormatString = "yyyy-MM-dd", MinHeight = 44, MinWidth = 0, CornerRadius = new(11), FontSize = 14,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
        Background = Brush.Parse("#F2F5F9"), BorderThickness = new(0), Foreground = Brush.Parse("#263D5D")
    };
    private readonly StackPanel _matches = new() { Margin = new(12), Spacing = 6 };
    private readonly StackPanel _messages = new() { Margin = new(12), Spacing = 12 };
    private readonly ScrollViewer _results = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly ScrollViewer _context = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsVisible = false };
    private readonly Grid _search = new() { RowDefinitions = new("Auto,*") };
    private readonly List<ChatMessage?> _cursors = [null];
    private CancellationTokenSource? _request;
    private bool _disposed, _empty, _receivedDuringSearch;

    internal Controls ContextRows => _messages.Children;

    internal MobileHistory(ChatNode node, string room, Func<ChatMessage, MobileBubble> bubble,
        Action<bool> close, Action<string> notify)
    {
        _node = node;
        _store = node.History;
        _room = room;
        _bubble = bubble;
        _close = close;
        _notify = notify;
        _results.Content = _matches;
        _context.Content = _messages;
        var back = Tap("HistoryBack", "返回", MobileIcon.Make("back"), Back);
        var latest = Link("HistoryLatest", "回到最新", () => close(true));
        var header = new Grid
        {
            ColumnDefinitions = new("Auto,*,Auto"), Background = Brushes.White,
            Children = { back, Place(_title, 1), Place(latest, 2) }
        };
        _query.InnerLeftContent = new Border { Margin = new(10, 0, 0, 0), Child = MobileIcon.Make("search", 18) };
        var filters = new Grid
        {
            ColumnDefinitions = new("*,6,1.25*,Auto"),
            Children = { _kind, Place(_date, 2), Place(Link("HistoryReset", "重置", Reset), 3) }
        };
        _search.Children.Add(new Border
        {
            Background = Brushes.White, Padding = new(12, 3, 12, 12),
            Child = new StackPanel { Spacing = 8, Children = { _query, filters } }
        });
        _search.Children.Add(Place(_results, 0, 1));
        Content = new Grid
        {
            RowDefinitions = new("Auto,*"), Background = Brush.Parse("#F4F6F9"),
            Children = { header, Place(_search, 0, 1), Place(_context, 0, 1) }
        };
        _query.TextChanged += (_, _) => Search(0, true);
        _query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; back.Focus(); Search(0); }
        };
        _kind.SelectionChanged += (_, _) => Search(0, true);
        _date.SelectedDateChanged += (_, _) => Search(0, true);
        Search(0);
    }

    internal void RefreshPeople()
    {
        foreach (var (label, hit) in _authors) label.Text = _node.DisplayName(hit.SenderId, hit.SenderName);
        foreach (var row in _messages.Children)
            if (((row as Border)?.Child ?? row) is MobileBubble bubble) bubble.RefreshPerson(_node);
    }

    private static Button Link(string name, string text, Action action)
    {
        var button = Tap(name, text, Label(text, 14, "#2169E5"), action);
        button.Padding = new(9, 2);
        return button;
    }

    private void Reset()
    {
        _query.Text = "";
        _date.SelectedDate = null;
        _kind.SelectedIndex = 0;
        Search(0, true);
    }

    // An empty result can become stale as soon as a matching message arrives.
    // Leave nonempty pages in place so live traffic cannot move the user's target.
    internal void RefreshEmpty()
    {
        if (_disposed || _context.IsVisible) return;
        if (_request != null) _receivedDuringSearch = true;
        else if (_empty) Search(0, true);
    }

    private async void Run(Func<CancellationToken, Task> operation)
    {
        if (_disposed) return;
        _request?.Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        try { await operation(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (request.IsCancellationRequested) return;
            if (_matches.Children.Count == 0) _matches.Children.Add(Link("HistoryRetry", "读取失败，点按重试", () => Search(0)));
            else _notify("未能读取聊天记录，请重试。");
        }
        finally { if (_request == request) _request = null; }
    }

    private void Search(int page, bool debounce = false)
    {
        if (_disposed || _context.IsVisible || page >= _cursors.Count) return;
        var before = _cursors[page];
        var query = _query.Text?.Trim() ?? "";
        var kind = (HistoryKind)Math.Max(0, _kind.SelectedIndex);
        DateOnly? day = _date.SelectedDate is { } date ? DateOnly.FromDateTime(date) : null;
        _authors.Clear();
        _matches.Children.Clear();
        Run(async token =>
        {
            if (debounce) await Task.Delay(200, token);
            _receivedDuringSearch = false;
            var result = await _store.SearchAsync(_room, query, kind, day, before, Limit, token);
            token.ThrowIfCancellationRequested();
            _empty = page == 0 && result.Items.Count == 0;
            if (_empty && _receivedDuringSearch) Dispatcher.UIThread.Post(RefreshEmpty, DispatcherPriority.Background);
            _cursors.RemoveRange(page + 1, _cursors.Count - page - 1);
            foreach (var hit in result.Items) _matches.Children.Add(Result(hit, query));
            if (result.Items.Count == 0)
                _matches.Children.Add(Label("没有匹配的聊天记录", 14, "#65758D"));
            var pager = new Grid { ColumnDefinitions = new("*,*") };
            if (page > 0) pager.Children.Add(Link("HistoryPrev", "上一页", () => Search(page - 1)));
            if (result.HasMore && result.Items.Count > 0)
            {
                _cursors.Add(result.Items[^1] with { Text = "", FileName = null, LocalPath = null });
                var next = Link("HistoryNext", "下一页", () => Search(page + 1));
                next.HorizontalAlignment = HorizontalAlignment.Right;
                pager.Children.Add(Place(next, 1));
            }
            _matches.Children.Add(pager);
            _results.ScrollToHome();
        });
    }

    private Button Result(ChatMessage hit, string query)
    {
        var text = hit.FileName is { } file ? MobileBubble.IsImage(file) ? "[图片]" : "[文件] " + file : hit.Text;
        var start = Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 18);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        var snippet = Label((start > 0 ? "…" : "") + text[start..].ReplaceLineEndings(" "), 14);
        snippet.TextWrapping = TextWrapping.Wrap;
        snippet.MaxLines = 2;
        var who = _node.DisplayName(hit.SenderId, hit.SenderName);
        var sender = Label(who, 13, "#436899", true);
        _authors.Add((sender, hit));
        var stamp = Label(hit.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), 12, "#73839A");
        var line = new Grid
        {
            ColumnDefinitions = new("*,Auto"),
            Children = { sender, Place(stamp, 1) }
        };
        var result = Tap("HistoryResult", who + " 的消息", new StackPanel
        {
            Spacing = 6, Children = { line, snippet }
        }, () => Context(hit, 0));
        result.Tag = hit;
        result.Padding = new(13, 11);
        result.Background = Brushes.White;
        result.HorizontalAlignment = result.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return result;
    }

    // Only keep the current context page. The first and last messages are stable
    // boundaries even if several messages have the same timestamp.
    private void Context(ChatMessage hit, int direction) => Run(async token =>
    {
        var target = await _store.LocateAsync(_room, hit, token);
        token.ThrowIfCancellationRequested();
        if (target == null) { _notify("该消息已被删除。"); return; }
        var count = direction == 0 ? Limit / 2 : Limit;
        var older = direction > 0 ? [] : await Task.Run(() =>
            _store.Messages(_room, count + 1, target.Id, target.SenderId), token);
        var newer = direction < 0 ? null : await _store.NewerAsync(_room, target, count, token);
        token.ThrowIfCancellationRequested();
        _messages.Children.Clear();
        var rows = older.TakeLast(count).ToList();
        if (direction == 0) rows.Add(target);
        if (newer != null) rows.AddRange(newer.Items);
        if (rows.Count == 0) { _notify("没有更多记录了。"); Back(); return; }
        _title.Text = "消息上下文";
        _search.IsVisible = false;
        _context.IsVisible = true;
        if (direction > 0 || older.Count > count)
            _messages.Children.Add(Link("ContextOlder", "更早的消息", () => Context(rows[0], -1)));
        Control? anchor = null;
        foreach (var row in rows)
        {
            var bubble = _bubble(row);
            if (row == target)
                _messages.Children.Add(anchor = new Border
                {
                    Name = "HistoryAnchor", Background = Brush.Parse("#DDEBFF"), CornerRadius = new(14),
                    BorderBrush = Brush.Parse("#8CB9FF"), BorderThickness = new(1), Padding = new(6), Child = bubble
                });
            else _messages.Children.Add(bubble);
        }
        if (direction < 0 || newer?.HasMore == true)
            _messages.Children.Add(Link("ContextNewer", "更新的消息", () => Context(rows[^1], 1)));
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !_context.IsVisible) return;
            if (anchor != null)
                _context.Offset = new Vector(0, Math.Max(0, anchor.Bounds.Y - _context.Viewport.Height / 3));
            else if (direction < 0) _context.ScrollToEnd();
            else _context.ScrollToHome();
        }, DispatcherPriority.Loaded);
    });

    internal void Back()
    {
        _request?.Cancel();
        if (!_context.IsVisible) { _close(false); return; }
        _title.Text = "查找聊天内容";
        _context.IsVisible = false;
        _messages.Children.Clear();
        _search.IsVisible = true;
    }

    public void Dispose()
    {
        _disposed = true;
        _request?.Cancel();
    }
}

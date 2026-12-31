using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private const int MaxTranscriptRows = PageSize * 4;
    private ChatMessage? _located;
    private CancellationTokenSource? _loadingNewer;
    private int _historyRevision;
    private bool BrowsingHistory => _located != null || Newer.IsVisible;
    private bool AtLatest => Transcript.Extent.Height - Transcript.Viewport.Height - Transcript.Offset.Y < 55;

    private static bool SameMessage(ChatMessage a, ChatMessage b) =>
        a.SenderId == b.SenderId && a.Id == b.Id;

    private void ConfigureHistoryNavigation()
    {
        Transcript.ScrollChanged += (_, change) =>
        {
            // When the editor grows, keep the newest bubble visible only if the
            // previous viewport was at the end. Leave older messages anchored.
            if (change.ViewportDelta.Y < 0 && !BrowsingHistory)
            {
                var oldExtent = Transcript.Extent.Height - change.ExtentDelta.Y;
                var oldViewport = Transcript.Viewport.Height - change.ViewportDelta.Y;
                var oldOffset = Transcript.Offset.Y - change.OffsetDelta.Y;
                if (oldExtent - oldViewport - oldOffset <= 1) Transcript.ScrollToEnd();
            }
            bool reviewing = BrowsingHistory || !AtLatest;
            if (Latest.IsVisible == reviewing) return;
            Latest.IsVisible = reviewing;
            if (reviewing || !_ready || _closed || !ReadingRoom) return;
            // Scrolling to the live tail manually should acknowledge messages just
            // like pressing the return button, without marking scrolled-up pages read.
            _node.MarkRead(_room);
            PopulatePeople();
        };
        // Completed downloads replace the card, and paging may bring the located row back.
        _bubbles.CollectionChanged += (_, e) =>
        {
            if (_located == null || e.NewItems == null) return;
            foreach (Bubble row in e.NewItems) row.Located = SameMessage(_located, row.Message);
        };
    }

    private void ResetHistoryNavigation()
    {
        _historyRevision++;
        _loadingNewer?.Cancel();
        _loadingNewer = null;
        _located = null;
        Newer.IsEnabled = true;
        Newer.IsVisible = Latest.IsVisible = false;
    }

    private async Task<bool> JumpToMessageAsync(string room, ChatMessage hit, CancellationToken token)
    {
        if (_closed || room != _room || hit.Room != room) return false;
        int revision = ++_historyRevision;
        var history = _node.History;
        var before = await history.SearchAsync(room, "", HistoryKind.All, null, hit, PageSize / 2, token);
        var after = await history.NewerAsync(room, hit, PageSize / 2, token);
        // Re-check the actual stored row, including the current attachment path, before committing.
        var current = await history.LocateAsync(room, hit, token);
        token.ThrowIfCancellationRequested();
        if (current == null || _closed || revision != _historyRevision || room != _room) return false;
        ResetHistoryNavigation();
        _located = current;
        Older.IsVisible = before.HasMore;
        Latest.IsVisible = true;
        _bubbles.Clear();
        _bubbles.AddRange(before.Items.Reverse().Append(current).Concat(after.Items).Select(MakeBubble));
        Newer.IsVisible = after.HasMore || HasFollowingMessages();
        Welcome.IsVisible = false;
        PositionMessage(current, null);
        return true;
    }

    private bool HasFollowingMessages() =>
        _node.History.Messages(_room, PageSize + 1).LastOrDefault() is { } last && !SameMessage(_bubbles[^1].Message, last);

    private void ShowLatest()
    {
        // Clicking the current conversation or returning from its older pages
        // should keep the live tail attached, including playing media.
        if (_located != null)
            foreach (var row in _bubbles) row.Located = false;
        ResetHistoryNavigation();
        UpdateTranscript(followLatest: true);
    }

    private void ReturnToLatest(object? sender, RoutedEventArgs e)
    {
        ShowLatest();
        RefreshLayout();
        Draft.Focus();
    }

    private void ScrollToLatestWhenLoaded()
    {
        var revision = _historyRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && revision == _historyRevision && !BrowsingHistory) Transcript.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    // Insertion order is stable and the visible rows are contiguous. Match the
    // previous tail against this page, checking both parts of the message key.
    private int FindTail(IReadOnlyList<ChatMessage> page, int first)
    {
        if (_bubbles.Count == 0 || _bubbles[^1].Message.Room != _room) return -1;
        int end = page.Count - 1;
        while (end >= 0 && !SameMessage(_bubbles[^1].Message, page[end])) end--;
        int offset = _bubbles.Count - 1 - end;
        if (offset + first < 0) return -1;
        for (int i = first; i < end; i++)
            if (!SameMessage(_bubbles[offset + i].Message, page[i])) return -1;
        return end;
    }

    private void UpdateTranscript(bool followLatest = false)
    {
        var page = _node.History.Messages(_room, PageSize + 1);
        var atEnd = followLatest || AtLatest;
        int first = Math.Max(0, page.Count - PageSize);
        int end = FindTail(page, first);
        // A burst can outrun a live page. Keep a reader's current window contiguous
        // and offer a forward cursor instead of splicing in a non-adjacent tail.
        if (page.Count != 0 && _bubbles.Count != 0 && (BrowsingHistory ||
            (!atEnd && (end < 0 || _bubbles.Count > MaxTranscriptRows - PageSize) && end != page.Count - 1)))
        {
            Newer.IsVisible = !SameMessage(_bubbles[^1].Message, page[^1]);
            Latest.IsVisible = true;
            return;
        }
        if (end < 0)
        {
            if (page.Count == 0) ResetHistoryNavigation();
            _bubbles.Clear();
            Older.IsVisible = page.Count > PageSize;
            _bubbles.AddRange(page.TakeLast(PageSize).Select(MakeBubble));
            atEnd = true;
        }
        else
        {
            int offset = _bubbles.Count - 1 - end;
            for (int i = first; i <= end; i++)
            {
                var msg = page[i];
                if (!_bubbles[offset + i].TryRefresh(msg)) _bubbles[offset + i] = MakeBubble(msg);
            }
            if (end == page.Count - 2) _bubbles.Add(MakeBubble(page[^1]));
            else if (end < page.Count - 1) _bubbles.AddRange(page.Skip(end + 1).Select(MakeBubble));
            // Keep visible media attached when dropping old rows from the live tail.
            if (atEnd && _bubbles.Count > (followLatest ? PageSize : 3 * PageSize))
            {
                _bubbles.RemoveRange(0, _bubbles.Count - PageSize);
                Older.IsVisible = true;
            }
        }
        if (atEnd) ScrollToLatestWhenLoaded();
    }

    private void LoadOlder(object? sender, RoutedEventArgs e)
    {
        if (_bubbles.Count == 0 || !Older.IsVisible) return;
        _historyRevision++;
        _loadingNewer?.Cancel();
        var cursor = _bubbles[0].Message;
        var page = _node.History.Messages(_room, PageSize + 1, cursor.Id, cursor.SenderId);
        var y = MessageTop(0);
        Older.IsVisible = page.Count > PageSize;
        _bubbles.InsertRange(0, page.TakeLast(PageSize).Select(MakeBubble));
        if (_bubbles.Count > MaxTranscriptRows)
        {
            _bubbles.RemoveRange(MaxTranscriptRows, _bubbles.Count - MaxTranscriptRows);
            Newer.IsVisible = Latest.IsVisible = true;
        }
        PositionMessage(cursor, y);
    }

    private async void LoadNewer(object? sender, RoutedEventArgs e)
    {
        if (_loadingNewer != null || _bubbles.Count == 0 || !Newer.IsVisible) return;
        var revision = ++_historyRevision;
        var cursor = _bubbles[^1].Message;
        using var load = _loadingNewer = new CancellationTokenSource();
        Newer.IsEnabled = false;
        try
        {
            var page = await _node.History.NewerAsync(_room, cursor, PageSize, load.Token);
            if (_closed || revision != _historyRevision || load.IsCancellationRequested) return;
            var y = MessageTop(_bubbles.Count - 1);
            _bubbles.AddRange(page.Items.Select(MakeBubble));
            if (_bubbles.Count > MaxTranscriptRows)
            {
                _bubbles.RemoveRange(0, _bubbles.Count - MaxTranscriptRows);
                Older.IsVisible = true;
            }
            Newer.IsVisible = page.HasMore || HasFollowingMessages();
            PositionMessage(cursor, y);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) { if (revision == _historyRevision) ShowNotice("无法加载后续消息。" + ex.Message); }
        finally
        {
            if (ReferenceEquals(_loadingNewer, load))
            {
                _loadingNewer = null;
                Newer.IsEnabled = true;
            }
        }
    }

    private double MessageTop(int index) =>
        Messages.ContainerFromIndex(index)?.TranslatePoint(default, Transcript)?.Y ?? 0;

    // Row heights vary. Anchor to a retained row, not a change in total height:
    // extending one end may simultaneously remove a page from the other.
    private void PositionMessage(ChatMessage message, double? previousY)
    {
        var revision = _historyRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || revision != _historyRevision) return;
            var row = _bubbles.FirstOrDefault(b => SameMessage(b.Message, message));
            if (row == null || Messages.ContainerFromItem(row) is not { } visual) return;
            var top = visual.TranslatePoint(default, Transcript)?.Y;
            if (top == null) return;
            var target = previousY ?? Math.Max(0, (Transcript.Viewport.Height - visual.Bounds.Height) / 2);
            Transcript.Offset = new Vector(0, Math.Max(0, Transcript.Offset.Y + top.Value - target));
        }, DispatcherPriority.Loaded);
    }
}

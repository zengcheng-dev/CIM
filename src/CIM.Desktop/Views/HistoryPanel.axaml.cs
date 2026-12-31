using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private void OpenHistory(object? sender, RoutedEventArgs e)
    {
        if (_closed || !_ready || _tab == Shares || HistoryOverlay.IsVisible) return;
        if (Overlay.IsVisible) Dismiss(sender, e);
        DismissComposerPopups();
        var panel = new HistoryPanel();
        HistoryOverlay.Child = panel;
        Workspace.IsEnabled = false;
        HistoryOverlay.IsVisible = true;
        panel.Start(_node, _room, RoomName.Text!, JumpToMessageAsync, () =>
        {
            HistoryOverlay.IsVisible = false;
            HistoryOverlay.Child = null;
            Workspace.IsEnabled = true;
            Draft.Focus();
            Dispatcher.UIThread.Post(ResumeNotification, DispatcherPriority.Background);
        });
    }
}

public sealed class HistoryResult(ChatMessage message, string query)
{
    public ChatMessage Message => message;
    public Bubble Sender { get; } = new(message, false);
    public string Timestamp => message.Time.LocalDateTime.ToString("yyyy-MM-dd  HH:mm");
    public Bubble? Preview => Sender.HasPreview ? Sender : null;
    public bool HasPreview => Preview != null;
    public string Summary
    {
        get
        {
            if (message.FileName != null) return Display.Summary(message);
            // Keep the match visible even if it occurs late in a long paragraph.
            int start = Math.Max(0, message.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 12);
            if (start > 0 && char.IsLowSurrogate(message.Text[start])) start--;
            return (start == 0 ? "" : "…") + message.Text.Substring(start, Math.Min(200, message.Text.Length - start))
                .ReplaceLineEndings(" ");
        }
    }
}

public partial class HistoryPanel : UserControl
{
    private const int PageSize = 24;
    private readonly Stack<ChatMessage?> _previous = new();
    private ChatNode _node = null!;
    private string _room = "";
    private HistoryKind _kind;
    private DateOnly? _day;
    private ChatMessage? _cursor, _last;
    private Func<string, ChatMessage, CancellationToken, Task<bool>> _jump = null!;
    private Action _close = null!;
    private CancellationTokenSource? _work, _calendar;
    private bool _changingMonth, _closed;
    private readonly int _lastYear = DateTime.Today.Year + 1;

    public HistoryPanel()
    {
        InitializeComponent();
        Year.ItemsSource = Enumerable.Range(1970, _lastYear - 1969).Reverse().Select(y => $"{y} 年").ToArray();
        Month.ItemsSource = Enumerable.Range(1, 12).Select(m => $"{m} 月").ToArray();
        Year.SelectionChanged += MonthChanged;
        Month.SelectionChanged += MonthChanged;
        foreach (var label in "一二三四五六日")
            Week.Children.Add(new TextBlock { Text = label.ToString(), FontSize = 12,
                Foreground = Brushes.SlateGray, HorizontalAlignment = HorizontalAlignment.Center });
        Query.TextChanged += (_, _) =>
        {
            ClearQuery.IsVisible = Query.Text?.Length > 0;
            Search(delay: true);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _closed = true;
            _work?.Cancel();
            _calendar?.Cancel();
        };
    }

    internal void Start(ChatNode node, string room, string name,
        Func<string, ChatMessage, CancellationToken, Task<bool>> jump, Action close)
    {
        (_node, _room, _jump, _close) = (node, room, jump, close);
        Heading.Text = name + " · 聊天记录";
        Query.Focus();
        Search();
    }

    internal void RefreshProfiles(string roomName)
    {
        Heading.Text = roomName + " · 聊天记录";
        foreach (var hit in Hits.Items.OfType<HistoryResult>()) hit.Sender.ShowSender(_node);
    }

    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search();
    }

    private void Filter(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button current || !Enum.TryParse(current.Name, out HistoryKind value)) return;
        _kind = value;
        foreach (var button in Kinds.Children.OfType<Button>()) button.Classes.Set("current", button == current);
        Search();
    }

    private void ClearText(object? sender, RoutedEventArgs e) { Query.Text = ""; Query.Focus(); }
    private void CloseClick(object? sender, RoutedEventArgs e) => _close();
    internal void GoBack()
    {
        if (Dates.IsVisible) HideCalendar();
        else _close();
    }

    private void PreviousPage(object? sender, RoutedEventArgs e)
    {
        if (_previous.TryPop(out var before)) Search(before, reset: false);
    }

    private void NextPage(object? sender, RoutedEventArgs e)
    {
        if (_last == null) return;
        _previous.Push(_cursor);
        Search(_last, reset: false);
    }

    private async void Search(ChatMessage? before = null, bool reset = true, bool delay = false)
    {
        if (_closed || _room.Length == 0) return;
        HideCalendar();
        if (reset) _previous.Clear();
        _work?.Cancel();
        using var work = new CancellationTokenSource();
        _work = work;
        var query = Query.Text?.Trim() ?? "";
        _cursor = before;
        _last = null;
        Pages.IsVisible = false;
        Hits.IsEnabled = false;
        Status.Text = "";
        try
        {
            if (delay) await Task.Delay(220, work.Token);
            var page = await _node.History.SearchAsync(_room, query, _kind, _day, before, PageSize, work.Token);
            if (work.IsCancellationRequested || _closed) return;
            var results = page.Items.Select(m => new HistoryResult(m, query)).ToArray();
            foreach (var hit in results) hit.Sender.ShowSender(_node);
            Hits.ItemsSource = results;
            Hits.IsEnabled = true;
            ResultScroll.ScrollToHome();
            Status.Text = page.Items.Count == 0 ? "没有匹配的聊天记录" : "";
            _last = page.Items.LastOrDefault();
            Previous.IsEnabled = _previous.Count > 0;
            Next.IsEnabled = page.HasMore;
            PageNumber.Text = $"第 {_previous.Count + 1} 页";
            Pages.IsVisible = Previous.IsEnabled || Next.IsEnabled;
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception)
        {
            if (work.IsCancellationRequested) return;
            Hits.ItemsSource = null;
            Status.Text = "读取失败，请按回车重试";
        }
        finally { if (_work == work) _work = null; }
    }

    private async void Locate(object? sender, RoutedEventArgs e)
    {
        if (_closed || _work != null || sender is not Button { Tag: ChatMessage target }) return;
        using var work = new CancellationTokenSource();
        _work = work;
        try
        {
            bool found = await _jump(_room, target, work.Token);
            if (_closed || work.IsCancellationRequested) return;
            if (found) _close();
            else Search();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!work.IsCancellationRequested)
            {
                Hits.ItemsSource = null;
                Status.Text = "无法定位，请按回车刷新";
            }
        }
        finally { if (_work == work) _work = null; }
    }

    private void ToggleDates(object? sender, RoutedEventArgs e)
    {
        if (Dates.IsVisible) { HideCalendar(); return; }
        Dates.IsVisible = true;
        ResultScroll.IsVisible = false;
        var selected = _day ?? DateOnly.FromDateTime(DateTime.Today);
        SetMonth(selected.Year, selected.Month);
    }

    private void HideCalendar()
    {
        _calendar?.Cancel();
        Dates.IsVisible = false;
        ResultScroll.IsVisible = true;
    }

    private void ClearDate(object? sender, RoutedEventArgs e) => SelectDate(null);

    private void SelectDate(DateOnly? day)
    {
        _day = day;
        DateLabel.Text = day?.ToString("yyyy-MM-dd") ?? "日期";
        ChooseDay.Classes.Set("current", day.HasValue);
        ClearDay.IsVisible = day.HasValue;
        Search();
    }

    private void StepMonth(object? sender, RoutedEventArgs e)
    {
        var next = new DateOnly(_lastYear - Year.SelectedIndex, Month.SelectedIndex + 1, 1)
            .AddMonths(sender == PrevMonth ? -1 : 1);
        SetMonth(next.Year, next.Month);
    }

    private void SetMonth(int year, int month)
    {
        _changingMonth = true;
        Year.SelectedIndex = _lastYear - year;
        Month.SelectedIndex = month - 1;
        _changingMonth = false;
        ShowMonth();
    }

    private void MonthChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_changingMonth && Dates.IsVisible) ShowMonth();
    }

    private async void ShowMonth()
    {
        if (Year.SelectedIndex < 0 || Month.SelectedIndex < 0 || _closed) return;
        int year = _lastYear - Year.SelectedIndex, month = Month.SelectedIndex + 1;
        PrevMonth.IsEnabled = year > 1970 || month > 1;
        NextMonth.IsEnabled = year < _lastYear || month < 12;
        _calendar?.Cancel();
        using var work = new CancellationTokenSource();
        _calendar = work;
        Days.Children.Clear();
        MonthInfo.Text = "";
        try
        {
            var days = await _node.History.HistoryDaysAsync(_room, year, month, work.Token);
            if (work.IsCancellationRequested || _closed) return;
            var start = new DateOnly(year, month, 1);
            int offset = ((int)start.DayOfWeek + 6) % 7;
            for (int i = 0; i < offset; i++) Days.Children.Add(new Border());
            for (int number = 1; number <= DateTime.DaysInMonth(year, month); number++)
            {
                var date = new DateOnly(year, month, number);
                if (!days.Contains(number))
                {
                    Days.Children.Add(new TextBlock
                    {
                        Text = number.ToString(), Foreground = Brushes.DarkGray,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    });
                    continue;
                }
                var button = new Button { Tag = date, Content = number.ToString(),
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                    Padding = new Thickness(0), Margin = new Thickness(2, 1) };
                if (date == _day) button.Classes.Add("primary");
                else button.Classes.Add("tinted");
                button.Click += (_, _) => SelectDate(date);
                Days.Children.Add(button);
            }
            MonthInfo.Text = days.Count == 0 ? "本月没有聊天记录" : "蓝色日期有聊天记录";
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception) { if (!work.IsCancellationRequested) MonthInfo.Text = "读取日期失败"; }
        finally { if (_calendar == work) _calendar = null; }
    }
}

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public sealed record MentionChoice(string Id, string Label, string Detail, string Token, string? Nickname = null, Bitmap? Photo = null)
{
    public string Initial => Id.Length == 0 ? "@" : Display.Initial(Label, Photo);
    public IBrush Avatar => Id.Length == 0 ? Brush.Parse("#DCEBFF") : Display.Avatar(Id, Photo);

    public static IReadOnlyList<MentionChoice> Build(string self, string ownName, IEnumerable<Peer> peers,
        ChatGroup? group, ChatNode? node = null)
    {
        var online = peers.ToDictionary(p => p.Id);
        var members = group?.Members ?? online.Values.Select(p => new Contact(p.Id, p.Name, Relationship.None)).ToArray();
        var people = members.Where(m => m.Id != self)
            .Select(m => (m.Id, Name: online.GetValueOrDefault(m.Id)?.Name ?? m.Name, Online: online.ContainsKey(m.Id)))
            .OrderByDescending(m => m.Online).ThenBy(m => m.Name).ThenBy(m => m.Id).ToArray();
        // Qualify against the full room before applying the search filter.
        var names = people.Select(m => m.Name).Append(ownName).Append("全员").Append("所有人").Append("全体成员")
            .CountBy(name => name, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var prefixes = names.Keys.Where(name => name.Contains(' ')).SelectMany(name =>
            Enumerable.Range(1, name.Length - 1).Where(i => name[i] == ' ').Select(i => name[..i]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = new List<MentionChoice> { new("", "@全员", "所有在线成员", "@全员 ") };
        foreach (var (id, name, present) in people)
        {
            var shortId = id[..8];
            var qualifier = names[name] > 1 || prefixes.Contains(name) ? "#" + shortId : "";
            // The local remark is for picking a person only. Send their public nickname.
            var label = node?.DisplayName(id, name) ?? name;
            var detail = present ? shortId : $"离线 · {shortId}";
            choices.Add(new(id, label, detail, $"@{name}{qualifier} ",
                name, node == null ? null : AvatarImages.Get(node, id)));
        }
        return choices;
    }

    public bool Matches(string query) => Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Nickname?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
        || Id.Contains(query, StringComparison.OrdinalIgnoreCase);

    public (int Start, string Text) Insertion(string draft, int start, int end)
    {
        if (start == end && start > 0 && draft[start - 1] is '@' or '＠') start--;
        // Keep mentions separate from email addresses, just as the notification matcher does.
        return (start, start > 0 && char.IsAsciiLetterOrDigit(draft[start - 1]) ? " " + Token : Token);
    }
}

public partial class MainWindow
{
    private IReadOnlyList<MentionChoice> _mentions = [];
    private string? _mentionRoom;
    private string _mentionDraft = "";
    private int _mentionStart, _mentionEnd;

    private void RefreshMentionButton(bool visible)
    {
        if (_mentionRoom == null)
            Draft.AddHandler(TextInputEvent, MentionTyped, RoutingStrategies.Bubble, handledEventsToo: true);
        if (_mentionRoom != _room || !visible) FlyoutBase.GetAttachedFlyout(MentionButton)?.Hide();
        _mentionRoom = _room;
        MentionButton.IsVisible = visible;
    }

    private void MentionTyped(object? sender, TextInputEventArgs e)
    {
        if (!MentionButton.IsVisible || e.Text is not ("@" or "＠")) return;
        var room = _room;
        Dispatcher.UIThread.Post(() =>
        {
            var caret = Draft.CaretIndex;
            var text = Draft.Text ?? "";
            if (!_closed && _room == room && Draft.IsFocused && caret > 0 && caret <= text.Length &&
                text[caret - 1] is '@' or '＠' && (caret == 1 || !char.IsAsciiLetterOrDigit(text[caret - 2])))
                ShowMentions();
        });
    }

    private void OpenMentions(object? sender, RoutedEventArgs e) => ShowMentions();

    private void ShowMentions()
    {
        if (!MentionButton.IsVisible) return;
        _mentionDraft = Draft.Text ?? "";
        _mentionStart = Math.Min(Draft.SelectionStart, Draft.SelectionEnd);
        _mentionEnd = Math.Max(Draft.SelectionStart, Draft.SelectionEnd);
        _mentions = MentionChoice.Build(_node.Id, _node.Name, _node.Online.Values, CurrentGroup, _node);
        MentionQuery.Text = "";
        ApplyMentionFilter();
        FlyoutBase.ShowAttachedFlyout(MentionButton);
        Dispatcher.UIThread.Post(() =>
        {
            if (FlyoutBase.GetAttachedFlyout(MentionButton)?.IsOpen == true) MentionQuery.Focus();
        }, DispatcherPriority.Input);
    }

    private void FilterMentions(object? sender, TextChangedEventArgs e) => ApplyMentionFilter();

    private IEnumerable<MentionChoice> MatchingMentions()
    {
        var query = MentionQuery.Text?.Trim().TrimStart('@', '＠') ?? "";
        return _mentions.Where(item => item.Matches(query));
    }

    private void ApplyMentionFilter()
    {
        var matches = MatchingMentions().ToArray();
        MentionResults.ItemsSource = matches;
        NoMentions.IsVisible = matches.Length == 0;
        MentionScroll.Offset = default;
    }

    private void MentionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && MatchingMentions().FirstOrDefault() is { } first)
        {
            e.Handled = true;
            InsertMention(first);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FlyoutBase.GetAttachedFlyout(MentionButton)?.Hide();
            Draft.Focus();
        }
    }

    private void ChooseMention(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MentionChoice choice }) InsertMention(choice);
    }

    private void InsertMention(MentionChoice choice)
    {
        FlyoutBase.GetAttachedFlyout(MentionButton)?.Hide();
        if (!MentionButton.IsVisible || (Draft.Text ?? "") != _mentionDraft) return;
        Draft.Focus();
        var (start, token) = choice.Insertion(_mentionDraft, _mentionStart, _mentionEnd);
        if (_mentionDraft.Length - (_mentionEnd - start) + token.Length > Draft.MaxLength)
        {
            ShowNotice("消息过长，请删减后再添加提醒。");
            return;
        }
        Draft.SelectionStart = start;
        Draft.SelectionEnd = _mentionEnd;
        Draft.SelectedText = token;
        Draft.CaretIndex = start + token.Length;
    }
}

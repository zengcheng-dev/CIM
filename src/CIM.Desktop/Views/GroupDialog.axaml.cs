using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CIM.Core;

namespace CIM.Desktop;

public partial class GroupDialog : Window
{
    private readonly ChatNode _node = null!;
    private readonly HashSet<string> _selected = [];
    private readonly List<(Control Row, string Search)> _rows = [];
    private readonly bool _creating;

    // The XAML previewer creates an unconnected instance.
    public GroupDialog() => InitializeComponent();

    public GroupDialog(ChatNode node, ChatGroup? group = null) : this()
    {
        _node = node;
        _creating = group == null;
        if (group != null)
        {
            Heading.Text = group.Name;
            Description.Text = $"{group.Members.Count} 位成员";
            GroupName.IsVisible = CreateButton.IsVisible = false;
            CancelButton.Content = "关闭";
        }
        var choices = group?.Members ?? node.Online.Values
            .Select(p => new Contact(p.Id, p.Name, Relationship.None))
            .Concat(node.History.Contacts().Where(c => c.Relation == Relationship.Friend))
            .DistinctBy(c => c.Id).Where(c => c.Id != node.Id).ToList();
        foreach (var member in choices.OrderByDescending(c => c.Id == group?.OwnerId)
            .ThenByDescending(c => node.Online.ContainsKey(c.Id)).ThenBy(c => node.DisplayName(c.Id, c.Name)))
        {
            var self = member.Id == node.Id;
            var peer = node.Online.GetValueOrDefault(member.Id);
            var nickname = self ? node.Name : peer?.Name ?? member.Name;
            var name = node.DisplayName(member.Id, nickname);
            var photo = AvatarImages.Get(node, member.Id);
            var status = member.Id == group?.OwnerId ? "群主  ·  " : "";
            var online = self || peer != null;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*,Auto"), Margin = new(2,7) };
            var avatar = new Border { Width = 36, Height = 36, CornerRadius = new(10),
                HorizontalAlignment = HorizontalAlignment.Left, Background = Display.Avatar(member.Id, photo),
                Child = new TextBlock { Text = Display.Initial(name, photo), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } };
            var label = new StackPanel { Spacing = 2, Children = {
                new TextBlock { Text = name + (self ? "（我）" : ""), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = member.Id[..8], Foreground = Brush.Parse("#717987"), FontSize = 11 } } };
            ToolTip.SetTip(label, nickname + "\n" + member.Id);
            var state = new TextBlock { Text = status + (online ? "在线" : "离线"), FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center, Foreground = Brush.Parse(online ? "#148360" : "#717987") };
            Grid.SetColumn(label, 1);
            Grid.SetColumn(state, 2);
            row.Children.AddRange([avatar, label, state]);
            Control item = row;
            if (_creating)
            {
                var check = new CheckBox { Content = row, Tag = member.Id, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch };
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) _selected.Add(member.Id);
                    else _selected.Remove(member.Id);
                    UpdateCount();
                };
                item = check;
            }
            _rows.Add((item, name + " " + nickname + " " + member.Id));
            Roster.Children.Add(item);
        }
        Opened += (_, _) => { if (_creating) GroupName.Focus(); else Query.Focus(); };
        UpdateCount();
        ApplyFilter();
    }

    private void UpdateCount()
    {
        CountLabel.Text = _creating ? $"已选 {_selected.Count} 人" : "";
        CreateButton.IsEnabled = _selected.Count is >= 1 and <= 127;
    }

    private void Filter(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        foreach (var (row, text) in _rows)
            row.IsVisible = text.Contains(Query.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        EmptyHint.Text = _rows.Count == 0 ? "暂无可选成员\n请让伙伴在同一局域网打开 CIM" : "未找到匹配的成员";
        EmptyHint.IsVisible = !_rows.Any(r => r.Row.IsVisible);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private async void Create(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(GroupName.Text)) { Error.Text = "请先填写群聊名称。"; GroupName.Focus(); return; }
        try
        {
            IsEnabled = false;
            var group = await _node.CreateGroupAsync(GroupName.Text, _selected.ToArray());
            if (IsVisible) Close(group);
        }
        catch (Exception ex) { Error.Text = ex.Message; IsEnabled = true; }
    }
}

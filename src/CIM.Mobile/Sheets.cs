using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private readonly Dictionary<string, SharedFolder?> _shares = [];
    private readonly Dictionary<string, CancellationTokenSource> _checking = [];
    private int _revision;

    private static Button Primary(string name, string label, Action action)
    {
        var button = Tap(name, label, Label(label, 16, "White", true), action);
        button.Background = Brush.Parse(Blue);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private ScrollViewer ShowSheet(string title, Control content, Action? back = null,
        Grid? tabs = null, Control? actions = null)
    {
        _back = back;
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), Children =
        {
            Label(title, 18, Ink, true),
            Place(Tap("SheetBack", back == null ? "关闭" : "返回", MobileIcon.Make(back == null ? "close" : "back"),
                () => GoBack()), 1)
        }};
        var scroll = new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new(0, 8, 0, actions == null ? 0 : 12)
        };
        var layout = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), Children = { bar, Place(scroll, 0, 2) } };
        if (tabs != null) layout.Children.Add(Place(tabs, 0, 1));
        if (actions != null) layout.Children.Add(Place(actions, 0, 3));
        var frame = new Border
        {
            MaxWidth = 420, CornerRadius = new(22), Padding = new(18, 12, 18, 20), Margin = new(16),
            Background = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Child = layout
        };
        // The Android keyboard and rotation can change the viewport after a sheet opens.
        // Keep actions reachable, and scroll the focused field instead of clipping it.
        var host = new Grid { Children = { frame } };
        bool? leftTabs = null;
        host.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Height < 320;
            bar.IsVisible = actions == null || !compact;
            frame.Margin = compact ? new(12, 4) : new(16);
            frame.Padding = compact ? new(14, 6) : new(18, 12, 18, 20);
            var left = e.NewSize.Width >= 560;
            if (tabs == null || actions == null || leftTabs == left) return;
            leftTabs = left;
            frame.MaxWidth = left ? 604 : 420;
            layout.ColumnDefinitions = new(left ? "116,20,*" : "*");
            Grid.SetColumnSpan(bar, left ? 3 : 1);
            Place(tabs, 0, left ? 2 : 1);
            tabs.VerticalAlignment = VerticalAlignment.Top;
            tabs.ColumnDefinitions = new(left ? "*" : "*,6,*");
            tabs.RowDefinitions = new(left ? "44,6,44" : "44");
            Place(tabs.Children[1], left ? 0 : 2, left ? 2 : 0);
            Place(scroll, left ? 2 : 0, 2);
            Place(actions, left ? 2 : 0, 3);
        };
        scroll.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Height < e.PreviousSize.Height &&
                TopLevel.GetTopLevel(scroll)?.FocusManager?.GetFocusedElement() is TextBox input)
                input.BringIntoView();
        };
        _sheet.Child = host;
        _sheet.IsVisible = true;
        _list.IsEnabled = _navigation.IsEnabled = _chat.IsEnabled = false;
        return scroll;
    }

    private void CloseSheet()
    {
        _revision++;
        _sheet.IsVisible = false;
        _sheet.Child = null;
        _back = null;
        _list.IsEnabled = _navigation.IsEnabled = _chat.IsEnabled = true;
        Changed(null);
    }

    private void NewGroup()
    {
        var name = Field("GroupName", "输入群聊名称");
        name.MaxLength = 24;
        var panel = new StackPanel { Spacing = 10, Children = { name, Label("选择群成员", 13, Muted) } };
        var selected = new HashSet<string>();
        foreach (var contact in Contacts())
        {
            var option = new CheckBox { Content = contact.Name + "  ·  " + contact.Id[..8], MinHeight = 44 };
            option.IsCheckedChanged += (_, _) =>
            {
                if (option.IsChecked == true) selected.Add(contact.Id);
                else selected.Remove(contact.Id);
            };
            panel.Children.Add(option);
        }
        if (panel.Children.Count == 2)
            panel.Children.Add(Label("同一网络有其他成员后即可建群", 14, Muted));
        else
        {
            var submit = Primary("CreateGroup", "创建群聊", () => { });
            submit.Click += async (_, _) =>
            {
                submit.IsEnabled = false;
                int revision = _revision;
                try
                {
                    var group = await _node.CreateGroupAsync(name.Text ?? "", selected.ToArray(), _lifetime.Token);
                    if (_disposed || revision != _revision) return;
                    CloseSheet();
                    SwitchTo(Section.Groups);
                    OpenRoom(group.Id);
                }
                catch (ArgumentException ex) { Notify(ex.Message); }
                catch (Exception) { Notify("暂时无法创建群聊"); }
                finally { submit.IsEnabled = true; }
            };
            panel.Children.Add(submit);
        }
        ShowSheet("新建群聊", panel);
    }

    private void ShareChanged(string id) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || _section != Section.Shares || !_active) return;
        InvalidateShare(id);
        Changed(null);
    });

    private readonly SemaphoreSlim _querySlots = new(4);
    private void InvalidateShare(string id)
    {
        _shares.Remove(id);
        if (_checking.Remove(id, out var check)) check.Cancel();
    }

    private void ResetShareQueries()
    {
        _shares.Clear();
        foreach (var id in _checking.Keys.ToArray()) InvalidateShare(id);
    }

    private void QueryShares()
    {
        foreach (var id in _shares.Keys.Concat(_checking.Keys).Where(k => !_node.Online.ContainsKey(k)).ToArray())
            InvalidateShare(id);
        foreach (var id in _node.Online.Keys)
        {
            if (_shares.ContainsKey(id) || _checking.ContainsKey(id)) continue;
            var check = new CancellationTokenSource();
            _checking[id] = check;
            _ = CheckAsync(id, check);
        }
    }

    private async Task CheckAsync(string id, CancellationTokenSource check)
    {
        SharedFolder? result = null;
        try
        {
            await _querySlots.WaitAsync(check.Token);
            try { result = await _node.GetSharedFolderAsync(id, check.Token); }
            finally { _querySlots.Release(); }
        }
        catch (Exception) { /* Unreachable devices and older clients have no available share. */ }
        finally { check.Dispose(); }
        // The peer can replace its share while a completed reply is waiting for the UI.
        if (_checking.GetValueOrDefault(id) != check) return;
        _checking.Remove(id);
        if (!_node.Online.ContainsKey(id)) return;
        _shares[id] = result;
        Changed(null);
    }

    private void OpenShare(string id)
    {
        if (_shares.GetValueOrDefault(id) is not { } folder)
        {
            Notify(_checking.ContainsKey(id) ? "正在查询共享状态" : "对方暂未开启共享或无法连接");
            return;
        }
        _ = BrowseAsync(id, folder, "", 0);
    }

    private async Task BrowseAsync(string id, SharedFolder folder, string path, int offset)
    {
        int revision = ++_revision;
        string[] segments = path.Split('/');
        var list = new StackPanel { Spacing = 5 };
        var pending = Label("正在读取目录…", 14, Muted);
        list.Children.Add(pending);
        ShowSheet(path == "" ? folder.Name : segments[^1], list, path == "" ? null :
            () => _ = BrowseAsync(id, folder, string.Join('/', segments.SkipLast(1)), 0));
        try
        {
            var page = await _node.BrowseShareAsync(id, folder, path, offset, _lifetime.Token);
            if (_disposed || revision != _revision) return;
            list.Children.Clear();
            if (page.Entries.Count == 0) list.Children.Add(Label("此文件夹为空", 14, Muted));
            foreach (var item in page.Entries)
            {
                string note = item.IsDirectory ? "文件夹" : $"{item.Size / 1048576d:0.##} MB  ·  下载并打开";
                var row = MakeRow(new Entry(item.RelativePath, item.Name, note, item.IsDirectory ? "folder" : "download"),
                    () => { if (item.IsDirectory) _ = BrowseAsync(id, folder, item.RelativePath, 0); });
                if (!item.IsDirectory)
                {
                    row.Click += async (_, _) =>
                    {
                        var target = Path.Combine(_node.FilesDirectory, "Shared", Guid.NewGuid().ToString("N"), AttachmentFiles.AndroidName(item.Name));
                        row.IsEnabled = false;
                        Notify("正在下载 " + item.Name);
                        try
                        {
                            await _node.DownloadSharedFileAsync(id, folder, item, target, token: _lifetime.Token);
                            if (!_disposed && _revision == revision) await _platform.OpenAttachmentAsync(target);
                        }
                        catch (Exception) { Notify(File.Exists(target) ? "已保存，设备暂时无法打开该格式" : "下载失败，请检查对方是否仍在共享"); }
                        finally { row.IsEnabled = true; }
                    };
                }
                list.Children.Add(row);
            }
            if (page.NextOffset is int next)
                list.Children.Add(Primary("MoreShared", "下一页", () => _ = BrowseAsync(id, folder, path, next)));
            if (offset > 0)
                list.Children.Add(Primary("FirstShared", "回到第一页", () => _ = BrowseAsync(id, folder, path, 0)));
        }
        catch (Exception) { pending.Text = "目录不可用，请刷新共享状态"; }
    }
}

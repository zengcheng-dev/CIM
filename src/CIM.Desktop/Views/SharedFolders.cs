using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public sealed record SharePerson(string Id, string Name, SharedFolder? Folder, bool Pending, bool Failed, bool Current,
    Bitmap? Photo = null)
{
    public bool Active => Folder != null;
    public IBrush Avatar => Display.Avatar(Id, Photo);
    public string Initial => Display.Initial(Name, Photo);
    public string Detail => Folder?.Name ?? (Pending ? "正在查询…" : Failed ? "暂时无法连接" : "未开启共享");
    public string Details => $"{Name}  ·  {Id[..8]}\n{Detail}";
}

public sealed record SharedItem(string Owner, SharedFolder Folder, ShareEntry Entry, bool ShowDate)
{
    public bool Image => !Entry.IsDirectory && PictureDecoder.IsPicture(Entry.Name);
    public bool Video => !Entry.IsDirectory && VideoPreviewWindow.IsVideoName(Entry.Name);
    public bool Preview => Image || (Video && VideoPreviewWindow.IsSupported);
    public string Date => Entry.Modified.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    public string Size => Entry.IsDirectory ? "—" : Display.FileSize(Entry.Size);
    public string ActionHint => Entry.IsDirectory ? "打开文件夹" : "另存为…";
    public string Hint => $"{(Preview ? "预览" : ActionHint)}  ·  {Entry.Name}\n修改于 {Date}";
}

public sealed class SharedItemIcon : Border
{
    public SharedItemIcon()
    {
        Width = Height = 34;
        CornerRadius = new(9);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not SharedItem item) return;
            var (glyph, ink, background) = item switch
            {
                { Entry.IsDirectory: true } => (Glyph.Folder, "#D18A12", "#FFF3D6"),
                { Image: true } => (Glyph.Picture, "#159073", "#E2F7F1"),
                { Video: true } => (Glyph.Video, "#7A58D8", "#F1EBFF"),
                _ when item.Entry.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) => (Glyph.File, "#D05157", "#FFEBEB"),
                _ => (Glyph.File, "#3172EC", "#EAF2FF")
            };
            Background = Brush.Parse(background);
            Child = new LineIcon { Kind = glyph, Size = 20, Foreground = Brush.Parse(ink),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        };
    }
}

public partial class MainWindow
{
    private readonly Dictionary<string, SharedFolder?> _folders = [];
    private readonly Dictionary<string, CancellationTokenSource> _shareChecks = [];
    private readonly HashSet<string> _shareErrors = [];
    private readonly SemaphoreSlim _checkSlots = new(4);
    private CancellationTokenSource? _listing, _shareDownload;
    private string? _shareOwner;
    private SharedFolder? _shownShare;
    private string _relativePath = "";
    private bool _pinnedShare, _wideList;
    private int _offset;
    private int? _nextOffset;
    private readonly Stack<int> _preceding = [];

    private void ConfigureShares()
    {
        _node.ShareChanged += ShareStatusChanged;
        Closed += (_, _) =>
        {
            _node.ShareChanged -= ShareStatusChanged;
            CancelShareQueries();
            _shareDownload?.Cancel();
        };
        SharePane.SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 569;
            if (wide == _wideList) return;
            ShareDateHeader.IsVisible = _wideList = wide;
            if (ShareFiles.ItemsSource is SharedItem[] items)
                ShareFiles.ItemsSource = items.Select(i => i with { ShowDate = wide }).ToArray();
        };
        ShareDateHeader.IsVisible = false;
        UpdateOwnShare();
    }

    private void SwitchShareView(bool active)
    {
        PeopleScroll.IsVisible = AddContact.IsVisible = ConversationPane.IsVisible = !active;
        ShareOwners.IsVisible = ReloadShares.IsVisible = SharePane.IsVisible = active;
        Search.Watermark = active ? "昵称、备注、文件夹或 ID" : "昵称、备注、群聊或 ID";
        if (!active) CancelShareQueries();
        else UpdateOwnShare();
    }

    private void CancelShareQueries()
    {
        foreach (var query in _shareChecks.Values.ToArray()) query.Cancel();
        _shareChecks.Clear();
        _shareErrors.Clear();
        _folders.Clear();
        ClearListing();
        _shareOwner = null;
        _pinnedShare = false;
    }

    private void UpdateOwnShare()
    {
        var folder = _node.SharedDirectory;
        SharingDot.IsVisible = StopShare.IsVisible = folder != null;
        ChooseShare.IsVisible = folder == null;
        MyShareName.Text = folder == null ? "未开启共享" : Path.GetFileName(folder);
        ToolTip.SetTip(ViewMyShare, folder ?? "查看我的共享");
        ToolTip.SetTip(Shares, folder == null ? "局域网共享" : "正在共享 " + Path.GetFileName(folder));
    }

    private void ShareStatusChanged(string peer) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        if (peer == _node.Id) UpdateOwnShare();
        if (_tab == Shares && (peer == _node.Id || _node.Online.ContainsKey(peer))) CheckShare(peer);
    });

    private void RefreshShares(object? sender, RoutedEventArgs e)
    {
        foreach (var id in _node.Online.Keys.Append(_node.Id)) CheckShare(id);
        if (_shownShare != null) ListDirectory(_relativePath, _offset);
    }

    private void RefreshSharePeers()
    {
        if (_tab != Shares || _closed) return;
        var ids = _node.Online.Keys.Append(_node.Id).ToHashSet();
        foreach (var id in _folders.Keys.Concat(_shareChecks.Keys).Except(ids).ToArray())
        {
            if (_shareChecks.Remove(id, out var pending)) pending.Cancel();
            _folders.Remove(id);
            _shareErrors.Remove(id);
        }
        foreach (var id in ids)
            if (!_folders.ContainsKey(id) && !_shareChecks.ContainsKey(id)) CheckShare(id);
        ShowShareOwners();
    }

    private async void CheckShare(string id)
    {
        if (_shareChecks.Remove(id, out var previous)) previous.Cancel();
        using var check = new CancellationTokenSource();
        _shareChecks[id] = check;
        SharedFolder? folder = null;
        bool failed = false;
        try
        {
            // Local state never waits in line behind slow or unreachable peers.
            if (id == _node.Id) folder = await _node.GetSharedFolderAsync(id, check.Token);
            else
            {
                await _checkSlots.WaitAsync(check.Token);
                try { folder = await _node.GetSharedFolderAsync(id, check.Token); }
                finally { _checkSlots.Release(); }
            }
        }
        catch (Exception) { failed = true; }
        if (_closed || _tab != Shares || _shareChecks.GetValueOrDefault(id) != check) return;
        _shareChecks.Remove(id);
        if (id != _node.Id && !_node.Online.ContainsKey(id)) { RefreshSharePeers(); return; }
        _folders[id] = folder;
        if (failed) _shareErrors.Add(id);
        else _shareErrors.Remove(id);
        ShowShareOwners();
    }

    private void ShowShareOwners()
    {
        var mine = _node.Id;
        var peers = _node.Online.Values.OrderByDescending(p => _folders.GetValueOrDefault(p.Id) != null)
            .ThenBy(p => _node.DisplayName(p.Id, p.Name)).ThenBy(p => p.Id).ToArray();
        if (_shareOwner != mine && !peers.Any(p => p.Id == _shareOwner)) _pinnedShare = false;
        if (!_pinnedShare && (_shareOwner == null || _folders.GetValueOrDefault(_shareOwner) == null))
        {
            var active = peers.FirstOrDefault(p => _folders.GetValueOrDefault(p.Id) != null)?.Id ?? mine;
            if (active != _shareOwner) ClearListing();
            _shareOwner = active;
        }
        var owner = _shareOwner ?? mine;
        var selected = peers.FirstOrDefault(p => p.Id == owner);
        var query = Search.Text?.Trim() ?? "";
        var rows = peers.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                _node.Remark(p.Id).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                _folders.GetValueOrDefault(p.Id)?.Name.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            .Select(p => new SharePerson(p.Id, _node.DisplayName(p.Id, p.Name), _folders.GetValueOrDefault(p.Id),
                !_folders.ContainsKey(p.Id), _shareErrors.Contains(p.Id), owner == p.Id, AvatarImages.Get(_node, p.Id))).ToArray();
        if (SharePeers.ItemsSource is not SharePerson[] last || !last.SequenceEqual(rows)) SharePeers.ItemsSource = rows;
        SharePeopleHint.IsVisible = rows.Length == 0;
        SharePeopleHint.Text = query.Length > 0 ? "没有匹配的成员或文件夹" : "等待其他设备上线…";
        var activeCount = rows.Count(p => p.Active);
        ShareOwnerCount.Text = activeCount > 0 ? $"{activeCount} 人共享" : $"{rows.Length} 人在线";
        var folder = _folders.GetValueOrDefault(owner);
        ShareTitle.Text = folder?.Name ?? "文件夹共享";
        ToolTip.SetTip(ShareTitle, folder?.Name);
        ShareSubtitle.Text = selected != null ? $"{_node.DisplayName(owner, selected.Name)}  ·  ID {owner[..8]}" + (folder != null ? "  ·  只读" : "") :
            folder == null ? "局域网内按需浏览文件" : "我的共享  ·  局域网成员可浏览并另存";
        ChatWithOwner.IsVisible = selected != null;
        OpenOwnShare.IsVisible = owner == mine && folder != null;
        ShareBrowser.IsVisible = folder != null;
        ShareEmpty.IsVisible = folder == null;
        if (folder == null)
        {
            var waiting = !_folders.ContainsKey(owner);
            var error = _shareErrors.Contains(owner);
            ShareEmptyTitle.Text = waiting ? "正在查询共享…" : error ? "暂时无法连接" :
                owner == mine ? "我的共享尚未开启" : "对方未开启共享";
            ShareEmptyHelp.Text = waiting ? "" : error ? "请确认设备在线，再刷新共享状态。" : owner == mine ?
                "在左侧选择一个文件夹，供局域网成员只读浏览。\n点击正在共享的成员，可直接查看对方的文件。" :
                "对方开启共享后，文件会显示在这里。";
        }
        if (_shownShare == folder) return;
        ClearListing();
        _shownShare = folder;
        if (folder != null) ListDirectory("");
    }

    private void SelectShare(string owner)
    {
        if (_shareOwner != owner) ClearListing();
        _shareOwner = owner;
        _pinnedShare = true;
        ShowShareOwners();
        if (_shareErrors.Contains(owner)) CheckShare(owner);
    }

    private void ChooseSharePeer(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && _node.Online.ContainsKey(id)) SelectShare(id);
    }

    private void ChooseOwnShare(object? sender, RoutedEventArgs e) => SelectShare(_node.Id);

    private void MessageShareOwner(object? sender, RoutedEventArgs e)
    {
        if (_shareOwner is not { } owner || owner == _node.Id) return;
        SwitchTab(Chats, e);
        SelectRoom(owner);
    }

    private void OpenSharedDirectory(object? sender, RoutedEventArgs e)
    {
        if (_node.SharedDirectory is { } folder && Directory.Exists(folder)) OpenLocalDirectory(folder);
        else ShowNotice("该文件夹已不存在，请重新选择。");
    }

    private async void ChooseShareFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            using var picker = BeginFilePicker();
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "选择一个本机文件夹用于共享", AllowMultiple = false });
            if (_closed || folders.Count == 0) return;
            ConfirmShareFolder(folders[0].TryGetLocalPath() ?? throw new IOException("请选择本机文件夹。"));
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    internal void ConfirmShareFolder(string path)
    {
        if (_closed || _tab != Shares || _node.SharedDirectory != null) return;
        Dialog("共享这个文件夹？", $"{path}\n\n同一局域网内的所有 CIM 用户（包括非好友）均可浏览、预览和另存此目录及子目录中的文件，包括之后新增的文件。对方不能修改本机文件。\n\n可随时停止共享。收起到托盘后仍会共享，退出 CIM 后停止。",
            "开启共享", () =>
            {
                if (_closed || _tab != Shares || _node.SharedDirectory != null) return;
                _node.StartSharingFolder(path);
                UpdateOwnShare();
                SelectShare(_node.Id);
                CheckShare(_node.Id);
            });
    }

    private void StopShareFolder(object? sender, RoutedEventArgs e)
    {
        _node.StopSharingFolder();
        UpdateOwnShare();
        _folders[_node.Id] = null;
        if (_shareOwner == _node.Id) _pinnedShare = false;
        ShowShareOwners();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private sealed class PendingShare(string? text, string[] files, bool temporary, string? currentRoom)
    {
        public string? Text { get; } = text;
        public string[] Files { get; } = files;
        public string? CurrentRoom { get; } = currentRoom;
        public string Query { get; set; } = "";
        public string Note { get; set; } = "";
        public bool Confirming { get; set; }
        public bool Sending { get; set; }
        public void CleanUp()
        {
            // Forwarding borrows the original archive. Only picker/incoming copies belong to us.
            if (temporary) DeleteTemporaryFiles(Files);
        }
    }

    private PendingShare? _share;
    private Action? _refreshRecipients;

    internal static void DeleteTemporaryFiles(IReadOnlyList<string> files)
    {
        foreach (var path in files)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Accepts ownership of the Android importer's private copies on successful return.</summary>
    public void ReceiveShare(string? text, IReadOnlyList<string> temporaryFiles) =>
        BeginShare(text, temporaryFiles, true, null);

    private void BeginShare(string? text, IReadOnlyList<string> files, bool temporary, string? room)
    {
        if (_disposed || _share != null || _sheet.IsVisible)
            throw new InvalidOperationException("请先完成当前操作，再重新分享。");
        if (string.IsNullOrWhiteSpace(text)) text = null;
        if (text == null && files.Count == 0) throw new InvalidOperationException("没有可分享的内容。");
        if (text?.Length > 8000 || files.Count > 20)
            throw new InvalidOperationException("每次最多分享 20 个文件和 8000 字。");
        _hide.Stop();
        _toast.IsVisible = false;
        var share = new PendingShare(text, files.ToArray(), temporary, room);
        _share = share;
        try
        {
            if (room != null) ConfirmRecipient(share, Recipient(room));
            else ChooseRecipient(share);
        }
        catch
        {
            EndShare();
            throw;
        }
    }

    private void BackFromShare()
    {
        if (_share is not { Sending: false } share) return;
        if (share.Confirming && share.CurrentRoom == null) ChooseRecipient(share);
        else
        {
            EndShare();
            share.CleanUp();
        }
    }

    private void EndShare()
    {
        _refreshRecipients = null;
        _share = null;
        CloseSheet();
    }

    private static Entry GroupEntry(ChatGroup group) =>
        new(group.Id, group.Name, $"群聊 · {group.Members.Count} 人", "group");

    private Entry Recipient(string room)
    {
        if (room == ChatNode.Lobby)
            return new(room, "局域网大厅", $"所有在线成员可见 · {_node.Online.Count} 人", "hall");
        if (ChatNode.IsGroup(room))
        {
            var group = _node.Groups.FirstOrDefault(g => g.Id == room);
            return group == null ? new(room, "群聊", "不可用", "group") : GroupEntry(group);
        }
        var contact = _node.GetContact(room);
        var online = _node.Online.TryGetValue(room, out var peer);
        var kind = contact.Relation == Relationship.Friend ? "好友" : "局域网成员";
        return Person(room, peer?.Name ?? contact.Name, $"{(online ? kind : "离线")} · {room[..8]}", online);
    }

    private static Border ShareSummary(PendingShare share)
    {
        var count = share.Files.Length;
        var first = count > 0 ? Path.GetFileName(share.Files[0]) : null;
        var title = first ?? share.Text!.ReplaceLineEndings(" ");
        var kind = first == null ? "chat" : MobileBubble.IsImage(first) ? "image" : "file";
        var summary = Label(title, 15, Ink, true);
        var body = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { summary } };
        if (count > 1) body.Children.Add(Label($"共 {count} 个文件", 12, Muted));
        return new Border
        {
            Background = Brush.Parse("#F1F5FC"), Padding = new(12, 10), CornerRadius = new(14),
            Child = new Grid { ColumnDefinitions = new("36,*"), Children =
            {
                new Border { HorizontalAlignment = HorizontalAlignment.Left, Child = MobileIcon.Make(kind, 24, Blue) },
                Place(body, 1)
            } }
        };
    }

    private void ChooseRecipient(PendingShare share)
    {
        share.Confirming = false;
        var search = Field("ShareSearch", "搜索备注、昵称、群聊或 ID");
        search.Text = share.Query;
        search.InnerLeftContent = new Border { Margin = new(10, 0, 0, 0), Child = MobileIcon.Make("search", 18, Muted) };
        var rows = new StackPanel { Spacing = 2 };
        var header = new Grid { RowDefinitions = new("Auto,8,Auto"),
            Children = { ShareSummary(share), Place(search, 0, 2) } };
        var scroll = ShowSheet("发送给", rows, tabs: header);
        Entry[] previous = [];
        var limit = 24;
        void Refresh()
        {
            if (_share != share || share.Confirming) return;
            var recent = _node.History.Conversations().Select(c => c.Last.Room);
            var contacts = Contacts();
            var groups = _node.Groups.ToDictionary(g => g.Id);
            var query = share.Query.Trim();
            var choices = recent.Concat(contacts.Where(c => c.Relation == Relationship.Friend).Select(c => c.Id))
                .Concat(groups.Keys).Concat(contacts.Select(c => c.Id))
                .Where(id => id != ChatNode.Lobby && id != _node.Id && (!ChatNode.IsGroup(id) || groups.ContainsKey(id)))
                .Distinct().Prepend(ChatNode.Lobby)
                .Select(id => groups.TryGetValue(id, out var group) ? GroupEntry(group) : Recipient(id))
                .Where(e => e.Matches(query))
                .Take(limit + 1).Select(WithAvatar).ToArray();
            if (rows.Children.Count > 0 && previous.SequenceEqual(choices)) return;
            previous = choices;
            rows.Children.Clear();
            if (choices.Length == 0) rows.Children.Add(Label("未找到联系人或群聊", 14, Muted));
            foreach (var entry in choices.Take(limit))
            {
                var row = MakeRow(entry, () =>
                {
                    if (_share == share && !share.Confirming) ConfirmRecipient(share, entry);
                });
                row.Name = "ShareRecipient";
                row.Tag = entry.Key;
                rows.Children.Add(row);
            }
            if (choices.Length > limit)
                rows.Children.Add(Tap("ShareMore", "更多联系人", Label("更多联系人", 14, Blue),
                    () => { limit += 24; Refresh(); }));
        }
        _refreshRecipients = Refresh;
        search.TextChanged += (_, _) =>
        {
            share.Query = search.Text ?? "";
            limit = 24;
            scroll.ScrollToHome();
            Refresh();
        };
        // Keep search and some results reachable with the landscape keyboard visible.
        if (_sheet.Child is Grid host) host.SizeChanged += (_, e) => header.Children[0].IsVisible = e.NewSize.Height >= 375;
        Refresh();
        if (_active) _node.Refresh();
    }

    private void ConfirmRecipient(PendingShare share, Entry recipient)
    {
        share.Confirming = true;
        _refreshRecipients = null;
        var body = new StackPanel { Spacing = 10 };
        var target = MakeRow(WithAvatar(recipient), () => { });
        target.IsHitTestVisible = target.Focusable = false;
        target.Name = "ShareTarget";
        body.Children.Add(target);
        if (share.Files.Length > 0)
        {
            if (share.Files.Length == 1 && MobileBubble.IsImage(share.Files[0]))
                body.Children.Add(new MobileBubblePreview(share.Files[0]));
            else
            {
                foreach (var path in share.Files)
                {
                    var name = Label(Path.GetFileName(path), 14);
                    name.TextWrapping = TextWrapping.Wrap;
                    body.Children.Add(new Border { Background = Brush.Parse("#F1F5FC"), Padding = new(10),
                        CornerRadius = new(12), Child = new Grid { ColumnDefinitions = new("32,*"),
                            Children = { MobileIcon.Make("file", 20, Blue), Place(name, 1) } } });
                }
            }
        }
        if (share.Text != null)
        {
            var text = Label(share.Text);
            text.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(text);
        }
        var note = Field("ShareNote", "给对方留言（可选）");
        note.MaxLength = 8000;
        note.Text = share.Note;
        note.TextChanged += (_, _) => share.Note = note.Text ?? "";
        body.Children.Add(note);
        var cancel = Tap("ShareCancel", "取消", Label("取消", 16), () =>
        {
            if (_share == share && !share.Sending) { EndShare(); share.CleanUp(); }
        });
        cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancel.Background = Brush.Parse("#F1F4F9");
        var send = Primary("ShareSend", recipient.Key == ChatNode.Lobby ? "发送到大厅" : "发送", () => { });
        var actions = new Grid { ColumnDefinitions = new("*,12,*"), Children = { cancel, Place(send, 2) } };
        ShowSheet("确认发送", body, share.CurrentRoom != null ? null : BackFromShare, actions: actions);
        send.Click += async (_, _) =>
        {
            if (_disposed || _share != share || share.Sending) return;
            var room = recipient.Key;
            if (room == ChatNode.Lobby && _node.Online.Count == 0)
            { Notify("大厅暂时没有其他在线成员"); return; }
            if (ChatNode.IsGroup(room) && !_node.Groups.Any(g => g.Id == room &&
                    g.Members.Any(m => m.Id != _node.Id && _node.Online.ContainsKey(m.Id))))
            { Notify("其他群成员暂时都不在线"); return; }
            if (room != ChatNode.Lobby && !ChatNode.IsGroup(room) && !_node.Online.ContainsKey(room))
            { Notify("对方暂时不在线"); return; }
            if (share.CurrentRoom != null && (room != _room || !_chat.IsVisible))
            { Notify("会话已切换，未发送"); BackFromShare(); return; }
            share.Sending = true;
            // Let the transcript own the only live thumbnail while waiting for receipts.
            body.Children.Clear();
            body.Children.Add(ShareSummary(share));
            actions.IsEnabled = false;
            send.Content = Label("发送中…", 15, "White");
            await SendShareAsync(share, room, note.Text, _lifetime.Token);
        };
    }

    private async Task SendShareAsync(PendingShare share, string room, string? note, CancellationToken token)
    {
        var sent = 0;
        string? failure = null;
        try
        {
            foreach (var file in share.Files)
            {
                if (await _node.SendFileAsync(room, file, token) == 0)
                    throw new InvalidOperationException("文件未送达，请确认对方在线");
                sent++;
            }
            foreach (var message in new[] { share.Text, note })
            {
                if (string.IsNullOrWhiteSpace(message)) continue;
                if (await _node.SendTextAsync(room, message, token) == 0)
                    throw new InvalidOperationException("消息未送达，请确认对方在线");
                sent++;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failure = ex is InvalidOperationException or ArgumentException ? ex.Message : "发送失败，请检查网络和本机空间";
        }
        finally { share.CleanUp(); }
        if (_disposed) return;
        EndShare();
        if (failure != null) { Notify(sent == 0 ? failure : $"已发送 {sent} 条，{failure}"); return; }
        if (share.CurrentRoom != null) _chat.ScrollToLatest();
        else Notify("已发送给 " + Recipient(room).Title);
    }

    private async void CopyText(string text)
    {
        CloseSheet();
        try
        {
            await _platform.CopyTextAsync(text);
            // Android 13 and later already show a system clipboard preview.
            if (!OperatingSystem.IsAndroidVersionAtLeast(33)) Notify("已复制");
        }
        catch (Exception) { Notify("复制失败，请检查剪贴板是否可用"); }
    }

    private async void OpenWebLink(Uri uri)
    {
        if (_disposed || !_active || _sheet.IsVisible || !uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0) return;
        try { await _platform.OpenWebLinkAsync(uri); }
        catch (Exception) { Notify("无法打开网页，请检查浏览器或复制链接"); }
    }

    private void ShowMessageActions(ChatMessage message, MessageLink? selected, bool apk)
    {
        if (_disposed || !_active || _sheet.IsVisible || message.Room != _room) return;
        if (message.FileName != null && message.LocalPath == null) { Notify("请先下载文件"); return; }
        var file = message.LocalPath;
        if ((file != null || apk) && !ValidAttachment(message))
        { Notify("本机附件已被移动、删除或更改，无法使用"); return; }
        var text = file == null ? message.Text : null;
        var revision = _revision;
        Button Option(string name, string caption, string icon, Action action)
        {
            var button = Tap(name, caption, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
                Children = { MobileIcon.Make(icon, 21, Blue), Label(caption, 16) } }, () =>
                {
                    if (!_disposed && _active && _sheet.IsVisible && revision == _revision) action();
                });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.MinHeight = 52;
            return button;
        }
        var actions = new StackPanel();
        if (file != null)
        {
            DismissDownload();
            if (apk)
            {
                var name = Label(AttachmentFiles.AndroidName(message.FileName), 16, Ink, true);
                name.TextWrapping = TextWrapping.Wrap;
                var warning = Label("请确认发送人和应用来源可信", 14, "#975010");
                warning.TextWrapping = TextWrapping.Wrap;
                warning.Margin = new(0, 6, 0, 10);
                actions.Children.Add(name);
                actions.Children.Add(warning);
                actions.Children.Add(Option("OpenApk", "使用系统安装器打开", "arrow", () => UseAttachment(message, true)));
            }
            actions.Children.Add(Option("SaveAttachment", "保存到下载", "download", () => UseAttachment(message, false)));
            if (apk)
            {
                ShowSheet("应用安装包", actions, bottom: true);
                return;
            }
        }
        var forward = Option("ForwardMessage", "转发给 CIM 联系人", "forward", () =>
        {
            CloseSheet();
            BeginShare(text, file == null ? [] : [file], false, null);
        });
        var other = Option("ShareOutside", "分享到其他应用", "shareTo", async () =>
        {
            CloseSheet();
            try { await _platform.ShareAsync(text, file); }
            catch (Exception) { Notify("无法分享，请检查文件和可用应用"); }
        });
        if (text != null)
        {
            if (selected is { } link)
            {
                actions.Children.Add(Option("CopyLink", "复制链接", "copy",
                    () => CopyText(text.Substring(link.Start, link.Length))));
                actions.Children.Add(Option("OpenLink", "打开链接", "arrow", () =>
                {
                    CloseSheet();
                    OpenWebLink(link.Uri);
                }));
            }
            actions.Children.Add(Option("CopyMessage", selected.HasValue ? "复制整条消息" : "复制", "copy",
                () => CopyText(text)));
        }
        actions.Children.Add(forward);
        actions.Children.Add(other);
        ShowSheet(file != null ? "分享" : selected.HasValue ? "网页链接" : "消息", actions);
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    // Exercise the Android-facing UI without using a native picker, sound device or external viewer.
    private sealed class Platform : IMobilePlatform
    {
        public Task<string?> Selection { get; set; } = Task.FromResult<string?>(null);
        public string? Opened { get; private set; }
        public int OpenAttempts { get; private set; }
        public int SoundWrites { get; private set; }
        public Func<Version, CancellationToken, Task<MobileUpdate?>> CheckUpdate { get; set; }
            = (_, _) => throw new InvalidOperationException("此测试未配置更新服务。");
        public Task<MobileUpdate?> CheckUpdateAsync(Version installed, CancellationToken token) =>
            CheckUpdate(installed, token);
        public bool NotificationSound { get; set { field = value; SoundWrites++; } } = true;
        public int Sounds { get; private set; }
        public Task<string?> PickAttachmentAsync() => Selection;
        public string? Clipboard { get; private set; }
        public List<Uri> Browser { get; } = [];
        public Task CopyTextAsync(string text) { Clipboard = text; return Task.CompletedTask; }
        public Task OpenWebLinkAsync(Uri uri) { Browser.Add(uri); return Task.CompletedTask; }
        public Task<string?> AvatarSelection { get; set; } = Task.FromResult<string?>(null);
        public Task<string?> PickAvatarAsync() => AvatarSelection;
        public string[] Media { get; set; } = [];
        public bool? WasCamera { get; private set; }
        public (string? Text, string? File) Shared { get; private set; }
        public Task<IReadOnlyList<string>> PickMediaAsync(bool camera)
        {
            WasCamera = camera;
            return Task.FromResult<IReadOnlyList<string>>(Media);
        }
        public Task ShareAsync(string? text, string? localPath)
        {
            Shared = (text, localPath);
            return Task.CompletedTask;
        }
        public Task OpenAttachmentAsync(string localPath) { OpenAttempts++; Opened = localPath; return Task.CompletedTask; }
        public bool NotificationsAllowed { get; set; } = true;
        public bool MissingViewer { get; set; }
        public bool FailWrite { get; set; }
        public int DownloadAttempts { get; private set; }
        public MobileDownload? OpenedDownload { get; private set; }
        public Dictionary<MobileDownload, byte[]> Downloads { get; } = [];
        public TaskCompletionSource? DelayDownload { get; set; }
        public async Task<MobileDownload> SaveDownloadAsync(string fileName, long size,
            Func<Stream, CancellationToken, Task> write, CancellationToken token)
        {
            DownloadAttempts++;
            using var target = new MemoryStream();
            if (DelayDownload != null) await DelayDownload.Task.WaitAsync(token);
            await write(target, token);
            if (target.Length != size || FailWrite) throw new IOException("模拟保存失败");
            var name = Downloads.Keys.Any(d => d.Name == fileName)
                ? $"{Path.GetFileNameWithoutExtension(fileName)} ({DownloadAttempts}){Path.GetExtension(fileName)}" : fileName;
            var result = new MobileDownload(name, $"content://downloads/{DownloadAttempts}", NotificationsAllowed);
            Downloads.Add(result, target.ToArray());
            return result;
        }
        public Task OpenDownloadAsync(MobileDownload download)
        {
            if (MissingViewer) throw new InvalidOperationException("没有可打开此文件的应用");
            if (!Downloads.ContainsKey(download)) throw new IOException("缺少下载");
            OpenedDownload = download;
            return Task.CompletedTask;
        }
        public void PlayNotification() => Sounds++;
        public List<(string Room, string Title, string Text, bool Priority)> Alerts { get; } = [];
        public void ShowMessageNotification(string room, string title, string text, bool priority) =>
            Alerts.Add((room, title, text, priority));
        public void ClearMessageNotifications(string room) => Alerts.RemoveAll(a => a.Room == room);
        public int NotificationSettingsOpened { get; private set; }
        public bool OpenNotificationSettings() { NotificationSettingsOpened++; return true; }
    }

    [STAThread]
    private static void Main()
    {
        AppBuilder.Configure<Application>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        Application.Current!.Styles.Add(new FluentTheme());
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        var directory = Directory.CreateTempSubdirectory("CIM-mobile-");
        try { Test(directory.FullName); }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("移动端无头联测通过");
    }

    private static void Test(string directory)
    {
        TestContactGroups(directory);
        TestProfiles(directory);
        TestMessageLinks(directory);
        int discovery;
        using (var probe = new UdpClient(0)) discovery = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var profile = Path.Combine(directory, "mobile");
        SeedHistory(profile);
        var transport = new DelayedTransport(profile);
        var node = new ChatNode(new ChatStore(profile), transport,
            (id, name, port) => new Discovery(id, name, port, discovery));
        var peer = LanClient.Create(Path.Combine(directory, "peer"), discovery);
        try
        {
            node.EnableAutoReceive();
            peer.EnableAutoReceive();
            node.Start("小夏");
            peer.Start("林晓悦");
            Wait(() => node.Online.ContainsKey(peer.Id) && peer.Online.ContainsKey(node.Id));
            Complete(peer.ChangeFriendshipAsync(node.Id, true));
            var create = node.CreateGroupAsync("首页改版评审", [peer.Id, new string('3', 64), new string('4', 64)]);
            Complete(create);
            var group = create.Result;
            Wait(() => peer.Groups.Any(g => g.Id == group.Id));
            Complete(peer.SendTextAsync(group.Id, "新版的配色已经定了，下午一起过一遍吧。"));
            Complete(peer.SendTextAsync(ChatNode.Lobby, "下午三点，大家在小会议室碰一下。"));
            Complete(peer.SendTextAsync(node.Id, "上周的访问数据整理好了吗？"));
            RunShell(node, peer, group, directory, transport);
            TestAttachmentActions(node, peer, directory);
            TestScreenViewing(node, peer, group, directory);
        }
        finally
        {
            Complete(peer.DisposeAsync().AsTask());
            Complete(node.DisposeAsync().AsTask());
        }
    }

    private static void RunShell(ChatNode node, ChatNode peer, ChatGroup group, string directory, DelayedTransport transport)
    {
        var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
        var platform = new Platform();
        using var shell = new MobileShell(node, platform);
        var window = new Window { Width = 390, Height = 812, Content = shell };
        IEnumerable<T> Visible<T>() where T : Control => window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        T Get<T>(string name) where T : Control => Visible<T>().FirstOrDefault(c => c.Name == name)
            ?? throw new Exception($"未显示 {name}");
        bool Has(string name) => Visible<Control>().Any(c => c.Name == name);
        bool Says(string value) => Visible<TextBlock>().Any(t => t.Text == value);
        void Click(string name)
        {
            var button = Get<Button>(name);
            if (!button.IsEnabled) throw new Exception($"控件不可用 {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        void Tap(string name)
        {
            var button = Get<Button>(name);
            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
                ?? throw new Exception("按钮不在当前窗口");
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        void OpenRow(string text)
        {
            var label = Visible<TextBlock>().Single(t => t.Text == text);
            label.GetVisualAncestors().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        void Options(string title)
        {
            Render();
            var label = Visible<TextBlock>().Single(t => t.Text == title);
            var point = label.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            if (!Has("PinChat")) throw new Exception("会话操作菜单未出现");
        }
        void Render(string? name = null)
        {
            window.MouseMove(new Point(-10, -10));
            using var settle = new CancellationTokenSource(110);
            Dispatcher.UIThread.MainLoop(settle.Token);
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("移动端截图失败");
            if (frame.PixelSize.Width != window.Width || frame.PixelSize.Height != window.Height)
                throw new Exception("移动端窗口实际尺寸不符");
            if (name == null || string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, $"mobile-{name}.png"));
        }
        void Send(string room, string expectedRoom, string text)
        {
            Get<TextBox>("Draft").Text = text;
            Click("SendButton");
            Wait(() => peer.History.Messages(expectedRoom).LastOrDefault()?.Text == text &&
                node.History.Messages(room).LastOrDefault()?.Delivery.State == DeliveryState.Delivered);
            if (!string.IsNullOrEmpty(Get<TextBox>("Draft").Text)) throw new Exception("成功发送后草稿未清空");
        }
        void CheckComposer()
        {
            foreach (var name in new[] { "Draft", "SendButton", "AttachmentMenu" })
            {
                var control = Get<Control>(name);
                var p = control.TranslatePoint(default, window) ?? throw new Exception("输入区未附加");
                if (p.X < 0 || p.Y < 0 || p.X + control.Bounds.Width > window.Width + 1 ||
                    p.Y + control.Bounds.Height > window.Height + 1 || control.Bounds.Height < 42)
                    throw new Exception($"输入区在 {window.Width}×{window.Height} 下溢出或过小，控件 {name}");
            }
        }
        void CheckSettings()
        {
            var general = Get<Button>("GeneralTab").TranslatePoint(default, window)!.Value;
            var about = Get<Button>("AboutTab").TranslatePoint(default, window)!.Value;
            if (window.Width >= 560 ? general.X != about.X || general.Y >= about.Y :
                general.Y != about.Y || general.X >= about.X)
                throw new Exception("设置标签未根据窗口宽度切换方向");
            foreach (var name in new[] { "GeneralTab", "AboutTab", "SaveSettings", "CancelSettings" })
            {
                var item = Get<Button>(name);
                var point = item.TranslatePoint(default, window)!.Value;
                if (point.X < 0 || point.Y < 0 || point.X + item.Bounds.Width > window.Width + 1 ||
                    point.Y + item.Bounds.Height > window.Height + 1 || item.Bounds.Height < 44)
                    throw new Exception($"设置控件 {name} 在 {window.Width}×{window.Height} 下被遮挡");
            }
        }
        try
        {
            window.Show();
            Render("list");
            if (!Has("LobbyButton") || Has("ChatTitle") || !Says(group.Name)) throw new Exception("手机初始会话列表异常");
            double Top(string name) => Visible<TextBlock>().Single(t => t.Text == name)
                .TranslatePoint(default, window)!.Value.Y;
            const string lobby = "局域网大厅";
            Options(group.Name);
            if (Has("RemarkAction")) throw new Exception("群聊误显示个人备注操作");
            Click("PinChat");
            Options(peer.Name);
            if (!Has("RemarkAction")) throw new Exception("私聊菜单缺少备注");
            Click("PinChat");
            Render("pinned");
            if (!(Top(peer.Name) < Top(group.Name) && Top(group.Name) < Top(lobby)) ||
                Visible<Control>().Count(c => c.Name == "PinnedBadge") != 2)
                throw new Exception("置顶顺序或标记异常");
            Options(peer.Name);
            Render("room-options");
            Click("PinChat");
            Options(group.Name);
            Click("PinChat");
            var noHistory = new string('D', 64);
            node.SetPinned(noHistory, true);
            Render();
            if (Top(noHistory[..8]) >= Top(lobby)) throw new Exception("无消息置顶联系人没有显示");
            node.SetPinned(noHistory, false);
            Render();
            if (Top(lobby) >= Top(peer.Name) || Says(noHistory[..8]))
                throw new Exception("取消置顶后大厅未恢复或仍显示空会话");
            Console.WriteLine("通过  长按操作菜单、多人置顶顺序、空私聊、恢复大厅及未读标记");
            Tap("Settings");
            Render("settings");
            CheckSettings();
            var nickname = Get<TextBox>("Nickname");
            nickname.Text = "暂存昵称";
            Get<ToggleSwitch>("NotificationSound").IsChecked = false;
            Click("NotificationSettings");
            if (platform.NotificationSettingsOpened != 1 || !Has("SaveSettings") || platform.SoundWrites != 0)
                throw new Exception("进入系统通知设置时误保存或关闭个人设置");
            Tap("AboutTab");
            Render("settings-about");
            if (Has("Nickname") || !Says("局域网权限") || !Says("文件和聊天记录") || !Says("安装应用") ||
                !Visible<TextBlock>().Any(t => t.Text?.Contains("卸载") == true && t.Text.Contains("删除聊天记录")) ||
                !Visible<TextBlock>().Any(t => t.Text?.Contains("系统请你确认安装") == true))
                throw new Exception("关于页缺少局域网权限、卸载影响或安装确认说明");
            window.Width = 320;
            window.Height = 480;
            Render();
            CheckSettings();
            Tap("GeneralTab");
            Render("settings-small");
            if (Get<TextBox>("Nickname") != nickname || nickname.Text != "暂存昵称" ||
                Get<ToggleSwitch>("NotificationSound").IsChecked != false)
                throw new Exception("切换设置页后草稿丢失");
            nickname.Focus();
            window.Height = 210;
            Render();
            CheckSettings();
            var body = nickname.GetVisualAncestors().OfType<ScrollViewer>().First();
            var inputTop = nickname.TranslatePoint(default, body)!.Value.Y;
            if (inputTop < -1 || inputTop + nickname.Bounds.Height > body.Viewport.Height + 1)
                throw new Exception("键盘缩小可用高度后昵称输入框被遮挡");
            Tap("CancelSettings");
            if (Has("SaveSettings") || node.Name != "小夏" || !platform.NotificationSound || platform.SoundWrites != 0)
                throw new Exception("取消设置后仍写入草稿");
            window.Width = 390;
            window.Height = 812;
            Render();
            Tap("TabContacts");
            Get<TextBox>("Search").Text = peer.Name;
            Wait(() => Says(peer.Name) && !Says("陈越"));
            if (!shell.GoBack() || Get<TextBox>("Search").Text != "") throw new Exception("系统返回未清除搜索");
            Click("TabGroups");
            if (!Says(group.Name)) throw new Exception("群聊列表缺少新群");
            Click("TabChats");
            OpenRow(peer.Name);
            Render();
            if (!Has("ChatBack") || Has("TabChats") || Get<Button>("FriendAction").Content as string != "同意")
                throw new Exception("手机详情页或好友申请入口异常");
            Tap("FriendAction");
            Wait(() => node.GetContact(peer.Id).Relation == Relationship.Friend &&
                peer.GetContact(node.Id).Relation == Relationship.Friend);
            if (!string.IsNullOrWhiteSpace(previews))
            {
                // Let the friendship toast finish before taking the chat pictures.
                using var toast = new CancellationTokenSource(3150);
                Dispatcher.UIThread.MainLoop(toast.Token);
            }
            Get<TextBox>("Draft").Text = "私聊草稿";
            Click("ChatBack");
            Click("LobbyButton");
            Send(ChatNode.Lobby, ChatNode.Lobby, "收到，三点见！");
            Get<TextBox>("Draft").Text = "大厅草稿";
            if (!shell.GoBack() || !Has("TabChats")) throw new Exception("系统返回未恢复会话列表");
            shell.OpenRoom(peer.Id);
            if (Get<TextBox>("Draft").Text != "私聊草稿") throw new Exception("切换会话后草稿丢失");
            Send(peer.Id, node.Id, "整理好了，周五的访问量比前一周高了不少。");
            Console.WriteLine("通过  真实双节点互通、好友申请、列表搜索、返回与独立草稿");

            var report = Path.Combine(directory, "每周访问数据.csv");
            File.WriteAllText(report, "星期,访问量\n一,6348\n二,6522\n三,7203\n四,7008\n五,8641\n");
            platform.Selection = Task.FromResult<string?>(report);
            Click("AttachmentMenu"); Click("FileButton"); Click("ShareSend");
            Wait(() => !File.Exists(report) && peer.History.Messages(node.Id).Last() is
                { FileName: "每周访问数据.csv", LocalPath: not null });
            var archived = node.History.Messages(peer.Id).Last().LocalPath;
            if (archived == null || !File.Exists(archived)) throw new Exception("清理临时文件时误删了本机存档");
            Click("Attachment");
            if (platform.Opened != archived) throw new Exception("文件卡片未指向本机存档");

            var picture = Path.Combine(directory, "周报图表.png");
            WriteChart(picture);
            Complete(peer.SendFileAsync(node.Id, picture));
            Wait(() => node.History.Messages(peer.Id).Last() is { LocalPath: not null, Delivery.State: DeliveryState.Saved });
            Render();
            Wait(() => Visible<Image>().Any(image => image.Source != null));
            var thumbnail = Visible<Image>().First(image => image.Source != null);
            thumbnail.GetVisualAncestors().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (platform.Opened != node.History.Messages(peer.Id).Last().LocalPath || Says("周报图表.png"))
                throw new Exception("图片打开路径或气泡标题异常");
            if (!shell.GoBack()) throw new Exception("返回列表失败");
            Render();
            if (thumbnail.Source != null) throw new Exception("会话隐藏后仍然占用图片资源");
            shell.OpenRoom(peer.Id);
            Render();
            Wait(() => Visible<Image>().Any(i => i.Source != null));
            Complete(peer.SendTextAsync(node.Id, "我画了张图，你看这样如何？"));
            Wait(() => Says("我画了张图，你看这样如何？") && platform.Sounds > 0);
            Send(peer.Id, node.Id, "看起来很清楚！就用这版。");
            Render("chat");
            CheckComposer();
            Get<TextBox>("Draft").Text = "尚未发送";
            Tap("FindHistory");
            Button[] Results() => Visible<Button>().Where(b => b.Name == "HistoryResult").ToArray();
            Wait(() => Results().Length == 6);
            Render("history");
            var type = Get<ComboBox>("HistoryKind");
            type.SelectedIndex = (int)HistoryKind.Files;
            Wait(() => Results().Length == 1 && Results()[0].Tag is ChatMessage { FileName: "每周访问数据.csv" });
            type.SelectedIndex = (int)HistoryKind.Media;
            Wait(() => Results().Length == 1 && Results()[0].Tag is ChatMessage { FileName: "周报图表.png" });
            var day = Get<CalendarDatePicker>("HistoryDate");
            day.SelectedDate = DateTime.Today.AddYears(-1);
            Wait(() => Says("没有匹配的聊天记录"));
            day.SelectedDate = node.History.Messages(peer.Id).First(m => m.FileName == "周报图表.png").Time.LocalDateTime.Date;
            Wait(() => Results().Length == 1);
            Click("HistoryReset");
            Wait(() => Results().Length == 6);
            if (!shell.GoBack() || Get<TextBox>("Draft").Text != "尚未发送")
                throw new Exception("退出查找未保留会话草稿");
            Get<TextBox>("Draft").Text = "";
            Console.WriteLine("通过  发送临时文件、自动接收图片、缩略图、模拟打开附件和消息提示");

            window.Width = 1120;
            window.Height = 760;
            Render("tablet");
            if (!Has("TabChats") || !Has("ChatTitle") || Has("ChatBack") ||
                Get<TextBlock>("ChatTitle").Text != peer.Name) throw new Exception("横屏未保留当前会话");
            CheckComposer();
            Tap("FindHistory");
            var chosen = node.History.Messages(peer.Id).Single(m => m.FileName == "每周访问数据.csv");
            var chosenDate = chosen.Time.LocalDateTime.Date;
            Get<CalendarDatePicker>("HistoryDate").SelectedDate = chosenDate;
            Get<TextBox>("HistoryQuery").Text = "访问";
            Wait(() => Results().Any(r => r.Tag is ChatMessage m && m.Id == chosen.Id)
                && Results().All(r => r.Tag is ChatMessage m && m.Time.LocalDateTime.Date == chosenDate &&
                    (m.Text.Contains("访问") || m.FileName?.Contains("访问") == true)));
            Render("history-tablet");
            Results().Single(r => r.Tag is ChatMessage m && m.Id == chosen.Id)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => Has("HistoryAnchor"));
            if (!shell.GoBack() || Get<CalendarDatePicker>("HistoryDate").SelectedDate != chosenDate ||
                Get<TextBox>("HistoryQuery").Text != "访问" || !shell.GoBack() || !Has("ChatTitle"))
                throw new Exception("平板日期和关键词查找返回后未保留筛选条件或原会话");
            Tap("Settings");
            Render("settings-tablet");
            CheckSettings();
            Get<TextBox>("Nickname").Text = "不保存";
            Tap("AboutTab");
            if (!shell.GoBack() || Has("SaveSettings") || node.Name != "小夏")
                throw new Exception("系统返回未取消平板设置");
            Click("Settings");
            Click("SaveSettings");
            if (platform.SoundWrites != 0) throw new Exception("未修改的设置不应重复写入");
            // Hold a real delivery acknowledgement until the sender's thumbnail is visible.
            var photo = Path.Combine(directory, "发送图表.png");
            File.Copy(picture, photo);
            platform.Selection = Task.FromResult<string?>(photo);
            var receipt = transport.HoldNext();
            Image sent;
            try
            {
                Click("AttachmentMenu"); Click("FileButton"); Click("ShareSend");
                Wait(() => receipt.Received.Task.IsCompleted);
                Render();
                Wait(() => Visible<Image>().Count(i => i.Source != null) >= 2);
                sent = Visible<Image>().Last(i => i.Source != null);
            }
            finally { receipt.Release.TrySetResult(); }
            var bitmap = sent.Source;
            Wait(() => !File.Exists(photo) && node.History.Messages(peer.Id).Last().Delivery.State == DeliveryState.Delivered);
            Render();
            if (sent.Source != bitmap || sent != Visible<Image>().Last())
                throw new Exception("送达回执不应重新创建图片或解码缩略图");

            shell.OpenRoom(group.Id);
            if (sent.Source != null) throw new Exception("离开聊天后仍保留了解码图片");
            Send(group.Id, group.Id, "请大家看一下这次调整的访问曲线。");
            if (Has("FriendAction") || Get<TextBlock>("ChatTitle").Text != group.Name)
                throw new Exception("群聊显示了私聊操作");
            shell.OpenRoom(ChatNode.Lobby);
            if (Get<TextBox>("Draft").Text != "大厅草稿") throw new Exception("旋转后大厅草稿丢失");
            window.Width = 720;
            window.Height = 340;
            Render();
            CheckComposer();
            if (Has("ChatBack") || !Has("TabChats")) throw new Exception("横屏临界宽度没有使用双栏");

            // Bring a row from below the viewport to the top while reading in the middle.
            var history = (IChatStore)node.History;
            var oldRoom = new string('1', 64);
            void AddMessage(string text) => history.Append(new ChatMessage(Guid.NewGuid().ToString("N"),
                oldRoom, oldRoom, "陈越", DateTimeOffset.Now, text), true);
            var tab = Get<Button>("TabChats");
            var list = Get<Button>("LobbyButton").GetVisualAncestors().OfType<ScrollViewer>().First();
            list.Offset = new Vector(0, 168);
            Render();
            TextBlock Anchor() => Visible<TextBlock>().Single(t => t.Text == "苏晴");
            var anchor = Anchor();
            var oldY = anchor.TranslatePoint(default, list)!.Value.Y;
            AddMessage("排期有变，晚点确认。");
            shell.OpenRoom(ChatNode.Lobby);
            Render();
            if (Anchor() != anchor || Get<Button>("TabChats") != tab ||
                Math.Abs(anchor.TranslatePoint(default, list)!.Value.Y - oldY) > 1)
                throw new Exception("会话更新重建了无关控件或移动了正在阅读的列表项");

            window.Width = 320;
            window.Height = 360;
            Render();
            CheckComposer();
            if (!Has("ChatBack") || Has("TabChats")) throw new Exception("小屏未恢复单栏");

            shell.OpenRoom(oldRoom);
            Render();
            var scroll = Get<ScrollViewer>("Transcript");
            scroll.ScrollToHome();
            Render();
            Click("Older");
            Render();
            if (scroll.Offset.Y <= 0 || scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 5)
                throw new Exception("加载历史消息时阅读位置丢失");
            var oldOffset = scroll.Offset;
            shell.SetActive(false);
            for (var i = 0; i < 45; i++) AddMessage($"暂停期间的新消息 {i}");
            shell.SetActive(true);
            Render();
            if (!Has("Latest") || scroll.Offset != oldOffset || !Says("历史消息 36"))
                throw new Exception("消息突发时未保留阅读位置");
            Click("Latest");
            Render();
            if (!Says("暂停期间的新消息 44") || scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y > 1)
                throw new Exception("无法从旧记录回到最新一页");
            Console.WriteLine("通过  群聊、平板双栏、小屏输入区与历史分页");

            Get<TextBox>("Draft").Text = "不覆盖草稿";
            var expected = history.Messages(oldRoom, 500).Select(m => m.Text).ToArray();
            var rows = Get<StackPanel>("ChatLines").Children;
            if (expected.Length < 300) throw new Exception("历史压力测试数据不足");
            void Traverse(string button, bool forward)
            {
                var seen = new HashSet<string>();
                for (int i = 0; i < 16; i++)
                {
                    if (forward) scroll.ScrollToEnd();
                    else scroll.ScrollToHome();
                    Render();
                    var current = rows.Select(c => c.GetVisualDescendants().OfType<TextBlock>()
                        .Single(t => t.FontSize == 16).Text!).ToArray();
                    if (current.Length > 128 || !current.SequenceEqual(expected.Skip(Array.IndexOf(expected, current[0])).Take(current.Length)))
                        throw new Exception("滚动过程中超出气泡上限，或消息有重复、遗漏");
                    seen.UnionWith(current);
                    if (!Has(button)) break;
                    var edge = rows[forward ? rows.Count - 1 : 0];
                    var before = edge.TranslatePoint(default, scroll)!.Value.Y;
                    Click(button);
                    Wait(() => edge != rows[forward ? rows.Count - 1 : 0]);
                    Render();
                    var after = edge.TranslatePoint(default, scroll)!.Value.Y;
                    if (Math.Abs(after - before) > 1)
                        throw new Exception($"翻页时锚点漂移 {button} 第 {i + 1} 页 {before} → {after}");
                }
                if (!seen.SetEquals(expected) || Get<TextBox>("Draft").Text != "不覆盖草稿")
                    throw new Exception("多页滚动后出现消息断层或草稿丢失");
            }
            Traverse("Older", false);
            Traverse("Newer", true);
            Console.WriteLine("通过  300 条变高消息连续双向翻页、128 行上限、锚点与草稿");
            Click("FindHistory");
            Wait(() => Has("HistoryNext"));
            if (Results().Length > 24 || !Says("暂停期间的新消息 44")) throw new Exception("结果未按最新一页显示");
            Click("HistoryNext");
            Wait(() => Has("HistoryPrev"));
            if (Says("暂停期间的新消息 44")) throw new Exception("查找下一页重复了首条消息");
            Click("HistoryPrev");
            Wait(() => Says("暂停期间的新消息 44"));
            Render();
            window.Width = 390;
            window.Height = 812;
            var query = Get<TextBox>("HistoryQuery");
            query.Text = "历史消息 35";
            query.Text = "历史消息 36";
            Wait(() => Results().Length == 1 && Says("历史消息 36"));
            Click("HistoryResult");
            Wait(() => Has("HistoryAnchor") && Has("ContextOlder") && Has("ContextNewer"));
            Render("history-context");
            var matchY = Get<Border>("HistoryAnchor").TranslatePoint(default, window)!.Value.Y;
            if (matchY < 0 || matchY >= window.Height || !Says("历史消息 37") || !Says("历史消息 35"))
                throw new Exception("命中消息或前后文未正确定位");
            Click("ContextOlder");
            Wait(() => Says("历史消息 65") && !Has("HistoryAnchor"));
            Click("ContextNewer");
            Wait(() => Says("历史消息 36"));
            if (!shell.GoBack() || Get<TextBox>("HistoryQuery").Text != "历史消息 36")
                throw new Exception("从上下文返回后搜索条件丢失");
            Click("HistoryLatest");
            Render();
            if (!Says("暂停期间的新消息 44") || Get<TextBox>("Draft").Text != "不覆盖草稿")
                throw new Exception("从查找回到最新页时会话或草稿异常");
            Click("FindHistory");
            Get<TextBox>("HistoryQuery").Text = "历史消息";
            shell.OpenRoom(peer.Id);
            Render();
            if (Has("HistoryQuery") || Has("HistoryResult")) throw new Exception("切换会话没有取消原查找");
            Console.WriteLine("通过  移动会话查找、日期和分类、结果分页、命中定位、前后文、草稿和取消");

            window.Width = 390;
            window.Height = 812;
            if (!shell.GoBack()) throw new Exception("无法返回会话");
            Render();
            Tap("Settings");
            Get<TextBox>("Nickname").Text = "   ";
            Get<ToggleSwitch>("NotificationSound").IsChecked = false;
            Click("AboutTab");
            Click("SaveSettings");
            if (!Has("Nickname") || node.Name != "小夏" || !platform.NotificationSound)
                throw new Exception("无效昵称应回到常规页并保留现有设置");
            Get<TextBox>("Nickname").Text = "  夏宁  ";
            Click("AboutTab");
            Click("SaveSettings");
            if (node.Name != "夏宁" || platform.NotificationSound || platform.SoundWrites != 1)
                throw new Exception("个人设置未生效");
            Console.WriteLine("通过  手机和平板设置分区、键盘布局、草稿、取消和保存");
            Click("NewGroup");
            Get<TextBox>("GroupName").Text = "产品设计小组";
            Visible<CheckBox>().Single(c => c.Content?.ToString()?.Contains(peer.Id[..8]) == true).IsChecked = true;
            Click("CreateGroup");
            Wait(() => Has("ChatTitle") && Get<TextBlock>("ChatTitle").Text == "产品设计小组"
                && peer.Groups.Any(g => g.Name == "产品设计小组"));
            if (!shell.GoBack()) throw new Exception("无法退出新群");

            // The only share in this test is a fresh, isolated folder with one generated file.
            var shared = Directory.CreateDirectory(Path.Combine(directory, "设计资料"));
            var child = shared.CreateSubdirectory("图表");
            var document = Path.Combine(child.FullName, "项目记录.txt");
            File.WriteAllText(document, "共享文件内容检查");
            peer.StartSharingFolder(shared.FullName);
            try
            {
                Click("TabShares");
                Wait(() => Says(shared.Name));
                OpenRow(shared.Name);
                Wait(() => Says(child.Name));
                OpenRow(child.Name);
                Wait(() => Says(Path.GetFileName(document)));
                var chatViewer = platform.Opened;
                Click("SharedFile");
                Wait(() => Has("OpenDownload"));
                var first = platform.Downloads.Single();
                if (!Says("下载完成") || first.Key.Name != Path.GetFileName(document) ||
                    !first.Value.SequenceEqual(File.ReadAllBytes(document)) || !first.Key.Notified ||
                    platform.OpenedDownload != null || platform.Opened != chatViewer)
                    throw new Exception("应完整保存到系统下载，等待用户点开");
                Render("download");
                Tap("OpenDownload");
                if (platform.OpenedDownload != first.Key || Has("OpenDownload")) throw new Exception("未打开正确的下载项");
                platform.MissingViewer = true;
                Click("SharedFile");
                if (!Says("没有可打开此文件的应用") || platform.DownloadAttempts != 1)
                    throw new Exception("已下载文件不应因缺少阅读器而重复下载");
                platform.MissingViewer = false;
                shell.GoBack();
                Wait(() => Says(child.Name));
                OpenRow(child.Name);
                Wait(() => Has("SharedFile"));
                platform.FailWrite = true;
                Click("SharedFile");
                Wait(() => Get<Button>("SharedFile").IsEnabled);
                if (platform.Downloads.Count != 1 || Has("OpenDownload")) throw new Exception("保存失败后误报下载完成");
                platform.FailWrite = false;
                platform.NotificationsAllowed = false;
                var release = platform.DelayDownload = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Click("SharedFile");
                if (Get<Button>("SharedFile").IsEnabled) throw new Exception("下载期间应合并重复点击");
                shell.GoBack();
                Wait(() => Says(child.Name));
                shell.GoBack();
                if (Has("SheetBack")) throw new Exception("共享目录返回异常");
                shell.SetActive(false);
                release.TrySetResult();
                Wait(() => Has("OpenDownload"));
                shell.SetActive(true);
                platform.DelayDownload = null;
                var next = platform.Downloads.Keys.Single(d => !d.Notified);
                if (next.Name == first.Key.Name || !Says(next.Name) || platform.OpenedDownload != first.Key)
                    throw new Exception("通知未授权或重名时应保留应用内打开入口和系统实际文件名");
                Click("OpenDownload");
                if (platform.OpenedDownload != next || platform.Opened != chatViewer)
                    throw new Exception("离开共享页再打开时目标错误");
                Console.WriteLine("通过  系统下载、同名保存、通知拒绝、后台恢复、失败重试与点击打开");

                // Delay one completed status reply while another announcement replaces it.
                var old = Directory.CreateDirectory(Path.Combine(directory, "旧目录"));
                var fresh = Directory.CreateDirectory(Path.Combine(directory, "新目录"));
                var held = transport.HoldNext();
                try
                {
                    peer.StartSharingFolder(old.FullName);
                    Wait(() => held.Received.Task.IsCompleted);
                    var inFlight = transport.Count;
                    Click("TabShares");
                    if (transport.Count != inFlight) throw new Exception("重复进入共享页时存在重复查询");
                    peer.StartSharingFolder(fresh.FullName);
                    Wait(() => Says(fresh.Name));
                }
                finally { held.Release.TrySetResult(); }
                Render();
                if (Says(old.Name) || !Says(fresh.Name)) throw new Exception("旧的共享响应覆盖了最新目录");

                shell.SetActive(false);
                var requests = transport.Count;
                int notifications = 0;
                void Changed(string id) { if (id == peer.Id) Interlocked.Increment(ref notifications); }
                node.ShareChanged += Changed;
                try
                {
                    peer.StopSharingFolder();
                    Wait(() => Volatile.Read(ref notifications) > 0);
                    Render();
                    if (transport.Count != requests) throw new Exception("后台仍在发起目录查询");
                    shell.SetActive(true);
                    Wait(() => Says("未开启共享"));
                    if (transport.Count != requests + 1) throw new Exception("恢复后共享状态重复查询");
                }
                finally { node.ShareChanged -= Changed; }
            }
            finally { peer.StopSharingFolder(); }
            Console.WriteLine("通过  移动端个人设置、选择好友建群、共享子目录和按需下载");

            Click("TabChats");
            shell.OpenRoom(peer.Id);
            var sounds = platform.Sounds;
            shell.SetActive(false);
            Complete(peer.SendTextAsync(node.Id, "回来后再确认。"));
            var unread = () => node.History.Conversations().Single(c => c.Last.Room == peer.Id).Unread;
            if (unread() == 0 || platform.Sounds != sounds) throw new Exception("后台错误标记已读或播放提示");
            shell.SetActive(true);
            Wait(() => unread() == 0 && Says("回来后再确认。"));
            Get<TextBox>("Draft").Text = "留在这里";
            Click("FindHistory");
            Get<TextBox>("HistoryQuery").Text = "测试清单";
            Get<ComboBox>("HistoryKind").SelectedIndex = (int)HistoryKind.Links;
            Get<ComboBox>("HistoryKind").SelectedIndex = (int)HistoryKind.Files;
            Wait(() => Says("没有匹配的聊天记录"));
            var incoming = Path.Combine(directory, "测试清单.txt");
            File.WriteAllText(incoming, "返回时保留筛选");
            var delayed = transport.HoldNext();
            try
            {
                Complete(peer.SendFileAsync(node.Id, incoming));
                Wait(() => delayed.Received.Task.IsCompleted && Results().Length == 1);
                Click("HistoryResult");
                Wait(() => Has("HistoryAnchor"));
                if (unread() != 1) throw new Exception("查找时收到了未显示在会话里的文件，却已标记为已读");
            }
            finally { delayed.Release.TrySetResult(); }
            Wait(() => node.History.Messages(peer.Id).Last().LocalPath != null);
            Render();
            Get<Border>("HistoryAnchor").GetVisualDescendants().OfType<Button>().Single(b => b.Name == "Attachment")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (platform.Opened != node.History.Messages(peer.Id).Last().LocalPath)
                throw new Exception("上下文中的文件接收完毕后未能打开");
            if (!shell.GoBack() || Get<TextBox>("HistoryQuery").Text != "测试清单" || !shell.GoBack())
                throw new Exception("查找期间收到文件，返回后筛选丢失");
            Wait(() => unread() == 0 && Get<TextBox>("Draft").Text == "留在这里");
            Console.WriteLine("通过  空结果等待时收到新文件、上下文接收状态、关闭查找和草稿保留");
            var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            platform.Selection = pending.Task;
            Click("AttachmentMenu"); Click("FileButton");
            shell.OpenRoom(ChatNode.Lobby);
            var stale = Path.Combine(directory, "已切换会话.txt");
            File.WriteAllText(stale, "不应发送");
            pending.SetResult(stale);
            Wait(() => !File.Exists(stale) && Get<Button>("AttachmentMenu").IsEnabled);
            if (new[] { ChatNode.Lobby, peer.Id }.Any(id =>
                node.History.Messages(id).Any(m => m.FileName == Path.GetFileName(stale))))
                throw new Exception("会话切换后误发了附件");
            Console.WriteLine("通过  后台恢复未读和切换会话后的临时文件清理");

            void Choose(string target)
            {
                Render();
                var item = Visible<Button>().Single(b => b.Name == "ShareRecipient" && Equals(b.Tag, target));
                item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                if (!Has("ShareSend")) throw new Exception("未进入发送确认页");
            }
            shell.OpenRoom(peer.Id);
            if (Says("会话已切换，未发送文件。")) throw new Exception("旧会话的提示遮挡新会话");
            Click("AttachmentMenu");
            Render("media-tray");
            if (!Has("AlbumButton") || !Has("CameraButton") || !Has("FileButton") ||
                !shell.GoBack() || Has("AlbumButton")) throw new Exception("附件托盘返回错误");
            platform.Media = [];
            Click("AttachmentMenu"); Click("AlbumButton");
            if (platform.WasCamera != false || Has("ShareSend")) throw new Exception("相册取消后仍有待发附件");
            var snap = Path.Combine(directory, "拍照.jpg");
            File.Copy(picture, snap);
            platform.Media = [snap];
            Click("AttachmentMenu"); Click("CameraButton");
            Render("camera");
            if (platform.WasCamera != true || !Has("ShareSend")) throw new Exception("相机确认异常");
            Click("ShareCancel");
            if (File.Exists(snap)) throw new Exception("取消拍照后未清理");
            var firstPic = Path.Combine(directory, "相册甲.png");
            var secondPic = Path.Combine(directory, "相册乙.png");
            File.Copy(picture, firstPic);
            File.Copy(picture, secondPic);
            platform.Media = [firstPic, secondPic];
            Click("AttachmentMenu"); Click("AlbumButton");
            if (!Says("相册甲.png") || !Says("相册乙.png")) throw new Exception("多图选择缺少文件");
            Click("ShareSend");
            Wait(() => !Has("ShareSend") && !File.Exists(firstPic) && !File.Exists(secondPic) &&
                peer.History.Messages(node.Id).Count(m => m.FileName?.StartsWith("相册") == true && m.LocalPath != null) == 2);
            Console.WriteLine("通过  手机相册多选、拍照确认、返回取消和临时文件清理");

            var apk = Path.Combine(directory, "base.apk");
            var shareDoc = Path.Combine(directory, "附件.txt");
            File.WriteAllText(apk, "验证 APK 类型的合成附件");
            File.WriteAllText(shareDoc, "共享文件");
            var prior = node.History.Messages(peer.Id).Last();
            shell.ReceiveShare(null, [apk, shareDoc]);
            Render("share");
            if (!Says("base.apk") || !Has("ShareSearch")) throw new Exception("系统导入没有显示待发文件");
            Get<TextBox>("ShareSearch").Text = "不存在的目标";
            Wait(() => Says("未找到联系人或群聊"));
            Get<TextBox>("ShareSearch").Text = group.Name;
            Wait(() => Visible<Button>().Count(b => b.Name == "ShareRecipient") == 1);
            Choose(group.Id);
            if (!shell.GoBack() || Get<TextBox>("ShareSearch").Text != group.Name) throw new Exception("返回未保留搜索");
            Get<TextBox>("ShareSearch").Text = peer.Id[..8];
            Wait(() => Visible<Button>().Any(b => b.Name == "ShareRecipient" && Equals(b.Tag, peer.Id)));
            Choose(peer.Id);
            if (node.History.Messages(peer.Id).Last() != prior) throw new Exception("未经确认发送了附件");
            Get<TextBox>("ShareNote").Text = "请查收";
            Render("share-confirm");
            Click("ShareSend");
            Wait(() => !Has("ShareSend") && peer.History.Messages(node.Id).Last().Text == "请查收" &&
                peer.History.Messages(node.Id).Count(m => m.FileName is "base.apk" or "附件.txt" && m.LocalPath != null) == 2);
            if (File.Exists(apk) || File.Exists(shareDoc) || Get<TextBox>("Draft").Text != "留在这里" ||
                peer.History.Messages(group.Id).Any(m => m.FileName == "base.apk"))
                throw new Exception("分享后有临时文件、草稿丢失或发错目标");
            var borrowed = node.History.Messages(peer.Id).Last(m => m.FileName == "附件.txt").LocalPath!;
            void FileActions()
            {
                Render();
                var label = Visible<TextBlock>().Last(b => b.Text == "附件.txt");
                var p = label.TranslatePoint(new Point(5, 5), window)!.Value;
                window.MouseDown(p, MouseButton.Right); window.MouseUp(p, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                if (!Has("ShareOutside")) throw new Exception("附件操作菜单未出现");
            }
            FileActions();
            Click("ShareOutside");
            if (platform.Shared != (null, borrowed)) throw new Exception("向系统分享的不是已保存文件");
            FileActions();
            Click("ForwardMessage");
            Choose(group.Id);
            Click("ShareSend");
            Wait(() => !Has("ShareSend") && peer.History.Messages(group.Id).Last() is { FileName: "附件.txt", LocalPath: not null });
            if (!File.Exists(borrowed)) throw new Exception("转发删除了原附件");
            shell.ReceiveShare("https://example.test/cim", []);
            Choose(ChatNode.Lobby);
            Click("ShareCancel");
            if (peer.History.Messages(ChatNode.Lobby).Any(m => m.Text == "https://example.test/cim"))
                throw new Exception("取消时误发到大厅");
            shell.ReceiveShare("https://example.test/cim", []);
            Choose(group.Id);
            Click("ShareSend");
            Wait(() => !Has("ShareSend") && peer.History.Messages(group.Id).Last().Text == "https://example.test/cim");
            var abandoned = Path.Combine(directory, "取消.txt");
            File.WriteAllText(abandoned, "cancel");
            shell.ReceiveShare(null, [abandoned]);
            if (!shell.GoBack() || File.Exists(abandoned)) throw new Exception("系统分享返回未清理");
            Console.WriteLine("通过  系统分享文件、APK、链接、选人、转发、群聊和确认前取消");

            for (var i = 0; i < 320; i++)
            {
                var remote = $"7777{i:X4}" + new string('A', 56);
                history.Append(new ChatMessage(Guid.NewGuid().ToString("N"), remote, remote, "访客",
                    DateTimeOffset.Now, $"访客会话 {i}"), false);
            }
            if (!shell.GoBack()) throw new Exception("无法返回长列表");
            Render();
            if (!Says("访客会话 319") || Says("访客会话 0") || list.GetVisualDescendants().OfType<Button>().Count() > 40)
                throw new Exception("首次展示长列表时创建了屏幕外的全部会话");
            list.Offset = new(0, list.Extent.Height / 2);
            Render();
            var middle = list.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.StartsWith("访客会话 ") == true &&
                t.TranslatePoint(default, list)!.Value.Y is > 20 and < 200);
            var y = middle.TranslatePoint(default, list)!.Value.Y;
            AddMessage("新会话置顶");
            Click("Settings");
            Click("SheetBack");
            Render();
            if (Says("新会话置顶") || Math.Abs(middle.TranslatePoint(default, list)!.Value.Y - y) > 1)
                throw new Exception("长列表重排导致阅读位置漂移");
            list.ScrollToEnd();
            Render();
            if (!Says("访客会话 0") || Says("访客会话 319")) throw new Exception("无法滑动到会话列表末尾");
            Get<TextBox>("Search").Text = "不存在的联系人";
            Wait(() => Says("没有匹配的结果"));
            Get<TextBox>("Search").Text = "7777013F";
            Wait(() => Says("访客会话 319"));
            if (!shell.GoBack()) throw new Exception("系统返回没有清除筛选");
            Render();
            if (list.Offset.Y != 0 || !Has("LobbyButton")) throw new Exception("清空筛选后列表未回到顶部");
            var search = Get<TextBox>("Search");
            var lobbyRow = Get<Button>("LobbyButton");
            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            const int rounds = 20;
            for (int i = 0; i < rounds; i++) search.RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));
            var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / rounds;
            if (Get<Button>("LobbyButton") != lobbyRow || allocated > 65536)
                throw new Exception($"未变化列表重复计算预览或重建控件，每轮分配 {allocated} B");
            Console.WriteLine($"性能  320 个会话重复刷新 {rounds} 轮，每轮 {allocated} B，平均 {watch.Elapsed.TotalMilliseconds / rounds:F2} ms");
            Console.WriteLine("通过  320 个会话懒加载、滚动与重排、空结果和清空筛选");

            Options(lobby);
            Click("PinChat");
            if (!node.IsPinned(ChatNode.Lobby)) throw new Exception("大厅无法置顶");
            platform.NotificationSound = true;
            sounds = platform.Sounds;
            platform.Alerts.Clear();
            shell.OpenRoom(peer.Id);
            var counts = node.History.Conversations().ToDictionary(c => c.Last.Room, c => c.Unread);
            shell.SetActive(false);
            Complete(peer.SendTextAsync(group.Id, "普通群聊消息"));
            Complete(peer.SendTextAsync(group.Id, "@" + node.Name + " 请确认这个时间。"));
            Complete(peer.SendTextAsync(node.Id, "联系你确认安排。"));
            Complete(peer.SendTextAsync(ChatNode.Lobby, "@全员 大家明天见。"));
            Wait(() => platform.Alerts.Count == 4);
            if (platform.Sounds != sounds || !platform.Alerts.Any(a => a.Room == group.Id &&
                a.Title == group.Name && !a.Priority && a.Text.Contains("普通群聊消息")))
                throw new Exception("普通群消息通知分类或后台提示音异常");
            foreach (var room in new[] { peer.Id, group.Id, ChatNode.Lobby })
                if (node.History.Conversations().Single(c => c.Last.Room == room).Unread != counts[room] +
                    (room == group.Id ? 2 : 1) || !platform.Alerts.Any(a => a.Room == room && a.Priority))
                    throw new Exception("后台私聊或提及未收到高优先级通知，或未读数丢失");
            shell.OpenNotification(group.Id);
            shell.SetActive(true);
            Wait(() => Says("普通群聊消息"));
            if (platform.Alerts.Count != 2 || platform.Alerts.Any(a => a.Room == group.Id) ||
                node.History.Conversations().Single(c => c.Last.Room == peer.Id).Unread != counts[peer.Id] + 1)
                throw new Exception("进入聊天时未按会话清理通知");
            Get<TextBox>("Draft").Text = "暂存输入";
            Complete(peer.SendTextAsync(node.Id, "点击提示查看私聊。"));
            Wait(() => platform.Sounds > sounds && Says(peer.Name + " 发来新消息"));
            Render("message-alert");
            var banner = Get<Border>("MessageToast");
            var tap = banner.TranslatePoint(new Point(12, 12), window)!.Value;
            window.MouseDown(tap, MouseButton.Left);
            window.MouseUp(tap, MouseButton.Left);
            Wait(() => Says("点击提示查看私聊。"));
            if (platform.Alerts.Count != 1 || platform.Alerts[0].Room != ChatNode.Lobby)
                throw new Exception("前台提示重复通知或跳转错误");
            shell.OpenRoom(group.Id);
            if (Get<TextBox>("Draft").Text != "暂存输入") throw new Exception("跳转通知丢失原会话草稿");
            Console.WriteLine("通过  后台私聊和提及优先、普通群消息低打扰、未读保留、点击通知跳转与草稿保留");
        }
        finally { window.Close(); }
    }

    private static void SeedHistory(string profile)
    {
        using var store = new ChatStore(profile);
        (string Name, string Text)[] chats =
        [
            ("陈越", "周五的评审资料我来整理。"), ("何知远", "明天上午十点方便吗？"),
            ("周然", "图标和配色都已更新。"), ("唐一宁", "好，稍后发你。"),
            ("苏晴", "新的交互稿已经放在共享目录里了。")
        ];
        for (int i = 0; i < chats.Length; i++)
        {
            var (name, text) = chats[i];
            var id = new string((char)('1' + i), 64);
            store.SaveContact(new Contact(id, name, Relationship.Friend));
            for (int row = i == 0 ? 257 : 0; row >= 0; --row)
                store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), id, id, name,
                    DateTimeOffset.Now.AddMinutes(-(chats.Length - i) * 13 - row),
                    row == 0 ? text : row > 65 && row % 3 == 0 ? $"历史消息 {row}\n补充说明\n第三行" : $"历史消息 {row}"),
                    row == 0 && i == 3);
        }
    }

    // A self-contained fixture for thumbnail decoding. No files from a user's library.
    private static void WriteChart(string path)
    {
        using var bitmap = new SKBitmap(720, 406);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(232, 241, 255));
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        canvas.DrawRoundRect(24, 24, 672, 358, 32, 32, paint);
        paint.TextSize = 66;
        paint.Color = new SKColor(30, 55, 94);
        canvas.DrawText("8,641", 62, 119, paint);
        paint.TextSize = 36;
        paint.Color = new SKColor(0, 162, 130);
        canvas.DrawText("+16.8%", 247, 115, paint);
        int[] heights = [72, 126, 96, 148, 119, 168, 202];
        for (int i = 0; i < heights.Length; i++)
        {
            paint.Color = i < 6 ? new SKColor(157, 195, 253) : new SKColor(33, 105, 245);
            canvas.DrawRoundRect(67 + i * 89, 336 - heights[i], 48, heights[i], 12, 12, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }

    private static void Complete(Task task)
    {
        Wait(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Wait(Func<bool> ready,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ready))] string? label = null)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Dispatcher.UIThread.RunJobs();
            if (timer.ElapsedMilliseconds > 10_000) throw new TimeoutException("移动端联测超时 " + label);
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }
}

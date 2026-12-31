using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    public static void Run(string directory)
    {
        AppBuilder.Configure<App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        TestScreenCodec();
        TestLinuxWindow(Path.Combine(directory, "linux-window"));
        TestContactProfiles(Path.Combine(directory, "contact-profiles"));
        TestRoomOptions(Path.Combine(directory, "room-options"));
        TestTextMenu(Path.Combine(directory, "message-links"));
        TestMeetingInvitations(Path.Combine(directory, "meeting-invites"));
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var node = LanClient.Create(Path.Combine(directory, "first"), port);
        var other = LanClient.Create(Path.Combine(directory, "second"), port);
        var window = new MainWindow(node);
        if (OperatingSystem.IsLinux()
            ? window.SystemDecorations != SystemDecorations.None
            : !window.ExtendClientAreaToDecorationsHint)
            throw new Exception("主窗口未按当前平台选择标题栏");
        // Exercise the desktop flow without a GitHub request, an installer or a UAC prompt.
        var installed = typeof(App).Assembly.GetName().Version!;
        var next = new Version(installed.Major, installed.Minor, installed.Build + 1);
        var update = new UpdateInfo(next, new UpdateManifest(next.ToString(), UpdateManifest.PackageName(next.ToString()),
            61_341_696, "", ""));
        var startupCheck = new TaskCompletionSource<UpdateInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var downloads = 0;
        CancellationToken downloadToken = default;
        window.ConfigureUpdates((version, _) =>
        {
            if (version != installed) throw new Exception("检查更新时没有传入已安装版本");
            return ++checks switch
            {
                1 => startupCheck.Task,
                2 => Task.FromException<UpdateInfo?>(new IOException("无法连接 GitHub")),
                3 => Task.FromResult<UpdateInfo?>(null),
                _ => Task.FromResult<UpdateInfo?>(update)
            };
        }, (candidate, progress, token) =>
        {
            if (candidate != update) throw new Exception("安装包与提示的版本不一致");
            if (++downloads == 1) return Task.FromException(new System.ComponentModel.Win32Exception(1223));
            downloadToken = token;
            progress.Report(37);
            return Task.Delay(Timeout.Infinite, token);
        });
        var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
        T Get<T>(string name) where T : Control =>
            window.FindControl<T>(name) ?? throw new Exception($"未找到控件 {name}");
        Button Row(string id) => window.GetVisualDescendants().OfType<Button>().First(b => b.Tag as string == id);

        void PressEnter()
        {
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        }

        void Render(string? image = null)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("窗口绘制失败");
            if (frame.PixelSize.Width != window.Width) throw new Exception("窗口宽度异常");
            if (image != null && !string.IsNullOrWhiteSpace(previews))
            {
                Directory.CreateDirectory(previews);
                frame.Save(Path.Combine(previews, image));
            }
        }

        try
        {
            var onboarding = new MainWindow(node);
            onboarding.ConfigureUpdates((_, _) => Task.FromResult<UpdateInfo?>(update),
                (_, _, _) => throw new Exception("不应自动下载"));
            bool onboardingClosed = false;
            onboarding.Closed += (_, _) => onboardingClosed = true;
            onboarding.Show();
            Dispatcher.UIThread.RunJobs();
            if (!onboarding.FindControl<Border>("UpdateDot")!.IsVisible || onboarding.FindControl<Grid>("UpgradeOverlay")!.IsVisible)
                throw new Exception("后台更新检查不应遮挡首次取名");
            Click(onboarding.FindControl<Button>("CloseButton")!);
            if (!onboardingClosed) throw new Exception("未进入大厅时关闭应直接退出");

            window.Show();
            Render("join.png");
            var name = Get<TextBox>("Nickname");
            name.Focus();
            name.Text = "小夏";
            PressEnter();
            Render("lobby.png");
            if (node.Name != name.Text || !Get<Grid>("Workspace").IsVisible)
                throw new Exception("未能进入局域网大厅");
            TestComposerResize(window, "desktop");
            if (!Get<Button>("CloseButton").IsEffectivelyVisible || !Get<Button>("MaxButton").IsEffectivelyVisible ||
                Get<Grid>("ConversationHeader").Height != 84 || Get<Border>("Frame").CornerRadius != new CornerRadius(16))
                throw new Exception("自绘标题栏按钮或窗口边框缺失");
            Click(Get<Button>("MaxButton"));
            if (window.WindowState != WindowState.Maximized || Get<Border>("Frame").CornerRadius != default)
                throw new Exception("最大化按钮失效或仍有圆角");
            Click(Get<Button>("MaxButton"));
            if (window.WindowState != WindowState.Normal || Get<Border>("Frame").CornerRadius != new CornerRadius(16))
                throw new Exception("还原按钮失效或圆角未恢复");
            var fakeStore = new StartupTests.MemoryStore();
            window.ConfigureStartup(new WindowsStartup(fakeStore, Path.Combine(directory, "CIM.Desktop.exe")), false);
            Click(Get<Button>("SettingsButton"));
            Render("settings.png");
            var newFolder = Path.Combine(directory, "新文件保存位置");
            var folder = Get<SelectableTextBlock>("ArchivePath");
            if (folder.Text != node.FilesDirectory) throw new Exception("设置没有显示文件保存位置");
            var tabs = Get<TabControl>("SettingsTabs");
            var edit = Get<TextBox>("EditName");
            if (tabs.ItemCount != 3 || tabs.SelectedIndex != 0 || !edit.IsEffectivelyVisible ||
                Get<TextBlock>("DialogText").IsVisible) throw new Exception("个人设置默认页异常");
            tabs.SelectedIndex = 1;
            folder.Text = @"D:\CIM\我的文件";
            Render("settings-files.png");
            if (!folder.IsEffectivelyVisible || !Get<Button>("ProfileFolder").IsEffectivelyVisible ||
                !Get<Button>("ArchiveFolder").IsEffectivelyVisible)
                throw new Exception("文件页缺少保存位置或资料目录");
            folder.Text = newFolder;
            edit.Text = "  ";
            tabs.SelectedIndex = 2;
            Render("settings-about.png");
            Click(Get<Button>("ConfirmButton"));
            if (!Get<Grid>("Overlay").IsVisible || tabs.SelectedIndex != 0 || node.FilesDirectory == newFolder)
                throw new Exception("跨页校验未定位昵称或错误保存目录");
            edit.Text = "小夏";
            Render();
            var startup = Get<ToggleSwitch>("LaunchAtLogin");
            if (!startup.IsEffectivelyVisible || startup.IsChecked != true) throw new Exception("登录自启默认值错误");
            startup.IsChecked = false;
            tabs.SelectedIndex = 2;
            Render();
            if (!Get<Button>("ProfileUpdates").IsEffectivelyVisible || Get<SelectableTextBlock>("ProfileId").Text != node.Id ||
                Get<TextBlock>("ProfileVersion").Text?.Contains(installed.ToString(3)) != true)
                throw new Exception("关于页缺少设备标识或版本");
            Uri? repository = null;
            window.BrowserLauncher = uri => { repository = uri; return Task.FromResult(true); };
            Click(Get<Button>("ProjectRepository"));
            if (repository?.AbsoluteUri != "https://github.com/zengcheng-dev/CIM")
                throw new Exception("关于页 GitHub 链接错误");
            window.BrowserLauncher = null;
            var overlay = Get<Grid>("UpgradeOverlay");
            var dot = Get<Border>("UpdateDot");
            var later = Get<Button>("UpdateLater");
            var install = Get<Button>("UpgradeAction");
            window.Hide();
            startupCheck.SetResult(update);
            WaitUntil(() => dot.IsVisible);
            if (window.IsVisible || overlay.IsVisible) throw new Exception("检查更新不能从托盘拉起窗口");
            window.RestoreWindow();
            Dispatcher.UIThread.RunJobs();
            if (overlay.IsVisible || !Get<Grid>("Overlay").IsVisible || checks != 1)
                throw new Exception("恢复窗口时不应重复检查或打断个人设置");
            Click(Get<Button>("ConfirmButton"));
            if (node.FilesDirectory != newFolder || !Directory.Exists(newFolder))
                throw new Exception("未能修改收发文件保存位置");
            if (fakeStore.Command != null || fakeStore.Preference != false) throw new Exception("关闭登录自启未生效");
            WaitUntil(() => overlay.IsVisible);
            if (Get<TextBlock>("UpdateTitle").Text?.Contains("是否更新") != true ||
                Get<TextBlock>("ReleaseVersion").Text != $"CIM {next}" ||
                !install.IsEffectivelyVisible || later.Content as string != "稍后" || downloads != 0)
                throw new Exception("缺少新版更新确认或在用户确认之前下载了安装包");
            // The previous invalid-name test may still have its validation toast on screen.
            Get<Border>("Toast").IsVisible = false;
            Render("updates.png");
            Click(later);
            if (overlay.IsVisible || !dot.IsVisible || downloads != 0) throw new Exception("稍后更新未保留提醒");
            Click(Get<Button>("SettingsButton"));
            if (tabs.SelectedIndex != 0) throw new Exception("再次打开个人设置未回到常规页");
            edit.Text = "未保存";
            tabs.SelectedIndex = 1;
            folder.Text = node.DefaultFilesDirectory;
            tabs.SelectedIndex = 2;
            Render();
            Click(Get<Button>("ProfileUpdates"));
            if (checks != 2 || Get<TextBlock>("UpgradeStatus").Text != "无法连接 GitHub" || install.IsVisible)
                throw new Exception("手动检查更新失败时应显示原因和重试入口");
            Click(Get<Button>("CheckUpdatesButton"));
            if (checks != 3 || dot.IsVisible || Get<TextBlock>("UpdateTitle").Text != "已是最新版本")
                throw new Exception("未显示最新版本结果");
            Click(later);
            if (!Get<Grid>("Overlay").IsVisible || tabs.SelectedIndex != 2 || edit.Text != "未保存")
                throw new Exception("从检查更新返回时丢失设置标签或未保存内容");
            Click(Get<Button>("AltButton"));
            if (node.Name != "小夏" || node.FilesDirectory != newFolder) throw new Exception("取消未丢弃跨标签的修改");
            Console.WriteLine("通过  个人设置分三页、跨页校验和保存、更新返回与取消");
            Click(Get<Button>("UpdateButton"));
            Click(install);
            if (checks != 4 || downloads != 1 || !window.IsVisible ||
                Get<TextBlock>("UpgradeStatus").Text?.Contains("已取消管理员授权") != true)
                throw new Exception("授权取消后应保留 CIM 窗口");
            Click(install);
            WaitUntil(() => Get<ProgressBar>("UpgradeProgress").Value == 37);
            Click(later);
            if (!downloadToken.IsCancellationRequested || overlay.IsVisible)
                throw new Exception("关闭下载弹窗没有取消更新");
            Console.WriteLine("通过  模拟 GitHub 正式版提示、稍后、重试、进度与授权取消");

            other.Start("小林");
            WaitUntil(() => node.Online.ContainsKey(other.Id) && other.Online.ContainsKey(node.Id));
            var draft = Get<TextBox>("Draft");
            draft.Focus();
            draft.Text = "你好，CIM！";
            PressEnter();
            WaitUntil(() => other.History.Messages(ChatNode.Lobby).SingleOrDefault()?.Text == "你好，CIM！");
            draft.Text = "还没写完";
            ShareUITests.Run(window, node, other, directory, port, previews);
            var request = Task.Run(() => other.ChangeFriendshipAsync(node.Id, true));
            WaitUntil(() => request.IsCompleted);
            request.GetAwaiter().GetResult();
            Click(Get<Button>("Friends"));
            Render();
            Click(Row(other.Id));
            Render();
            Click(window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "同意"));
            WaitUntil(() => node.GetContact(other.Id).Relation == Relationship.Friend);
            if (OperatingSystem.IsWindows())
            {
                WaitUntil(() => Get<Button>("AssistButton").IsEffectivelyVisible);
                Click(Get<Button>("AssistButton"));
                if (Get<TextBlock>("DialogTitle").Text != "远程控制") throw new Exception("远程协助缺少说明界面");
                var alt = Get<Button>("AltButton");
                if (Get<Button>("ConfirmButton").Content as string != "请求控制" ||
                    Get<TextBlock>("DialogText").Text?.Contains("选择窗口") != true)
                    throw new Exception("未说明独立控制流程");
                Click(alt);
                if (window.ActiveMeeting != null || other.History.Messages(node.Id).Count != 0)
                    throw new Exception("取消协助后不应发起会议或发送消息");
                AssistanceTests.RunDesktop(window, other, previews);
                Console.WriteLine("通过  好友独立远程控制入口、模拟共享、授权和停止控制");
            }
            Click(Get<Button>("Chats"));
            Render();
            Click(Row(ChatNode.Lobby));
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Render();
            if (draft.Text != "还没写完") throw new Exception("切换会话后草稿丢失");
            window.Width = 1060;
            window.Height = 708;
            TestMeetings(window, other, previews);
            var picture = Path.Combine(directory, "界面草图.png");
            using (var asset = Avalonia.Platform.AssetLoader.Open(new Uri("avares://CIM.Desktop/Images/login_left.png")))
            using (var output = File.Create(picture)) asset.CopyTo(output);
            var group = other.Groups.Single();
            var send = Task.Run(() => other.SendFileAsync(group.Id, picture));
            WaitUntil(() => send.IsCompleted);
            if (send.GetAwaiter().GetResult() != 1) throw new Exception("图片发送失败");
            WaitUntil(() => node.History.Messages(group.Id).Last() is { LocalPath: not null, Delivery.State: DeliveryState.Saved });
            WaitUntil(() => window.GetVisualDescendants().OfType<AttachmentThumbnail>()
                .Any(t => t.IsEffectivelyVisible && t.Child is Image { Source: not null }));
            Render("media.png");
            var thumbnail = window.GetVisualDescendants().OfType<AttachmentThumbnail>()
                .First(t => t.IsEffectivelyVisible && t.Child is Image);
            if (thumbnail.DataContext is not Bubble { Archived: true, ShowFileCard: false } photo ||
                !photo.Message.LocalPath!.StartsWith(newFolder)) throw new Exception("未使用自定义目录自动接收图片");
            var requestMenu = new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent };
            thumbnail.RaiseEvent(requestMenu);
            if (!requestMenu.Handled) throw new Exception("右键没有打开文件菜单");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            var commands = AttachmentMenuTests.Verify(window, photo, directory);
            commands["复制文件路径"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var copied = window.Clipboard!.TryGetTextAsync();
            WaitUntil(() => copied.IsCompleted);
            if (copied.Result != photo.Message.LocalPath) throw new Exception("文件路径复制错误");
            commands["复制文件"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var copiedFile = window.Clipboard!.TryGetFileAsync();
            WaitUntil(() => copiedFile.IsCompleted);
            if (copiedFile.Result?.TryGetLocalPath() != photo.Message.LocalPath)
                throw new Exception("剪贴板未包含可粘贴的文件");
            Get<Border>("Toast").IsVisible = false;
            commands["查看大图"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            WaitUntil(() => window.OwnedWindows.OfType<PictureWindow>().Any(w => w.IsVisible));
            window.OwnedWindows.OfType<PictureWindow>().Single(w => w.IsVisible).Close();
            Click(thumbnail.GetVisualAncestors().OfType<Button>().First());
            WaitUntil(() => window.OwnedWindows.OfType<PictureWindow>().Any(w => w.IsVisible));
            var gallery = window.OwnedWindows.OfType<PictureWindow>().Single();
            using (var frame = gallery.CaptureRenderedFrame() ?? throw new Exception("图片查看器没有渲染"))
                if (!string.IsNullOrWhiteSpace(previews)) frame.Save(Path.Combine(previews, "picture.png"));
            Click(gallery.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "100%"));
            gallery.Close();
            Console.WriteLine("通过  附件右键菜单、图片名称隐藏、下载状态、普通文件打开限制与左右键图片预览");
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CIM_TEST_VIDEO") is { } sample)
            {
                var video = Task.Run(() => other.SendFileAsync(group.Id, sample));
                WaitUntil(() => video.IsCompleted);
                if (video.GetAwaiter().GetResult() != 1) throw new Exception("视频发送失败");
                WaitUntil(() => window.GetVisualDescendants().OfType<AttachmentThumbnail>().Any(t =>
                    t.DataContext is Bubble { IsVideo: true } && t.Child is Image { Source: not null }));
                Render("video.png");
                var clip = window.GetVisualDescendants().OfType<AttachmentThumbnail>()
                    .First(t => t.DataContext is Bubble { IsVideo: true });
                Click(clip.GetVisualAncestors().OfType<Button>().First());
                WaitUntil(() => window.OwnedWindows.OfType<VideoPreviewWindow>().Any(w => w.IsVisible));
                var playback = window.OwnedWindows.OfType<VideoPreviewWindow>().Single();
                var surface = playback.FindControl<Image>("Surface")!;
                var toggle = playback.FindControl<Button>("ToggleButton")!;
                var progress = playback.FindControl<Slider>("SeekBar")!;
                var diagnostic = playback.FindControl<TextBlock>("Error")!;
                WaitUntil(() => diagnostic.IsVisible ||
                    surface.Source != null && toggle.IsEnabled && progress.IsEnabled && progress.Value > 0);
                if (diagnostic.IsVisible) throw new Exception(diagnostic.Text);
                Click(toggle);
                WaitUntil(() => toggle.Content as string == "播放");
                using (var frame = playback.CaptureRenderedFrame() ?? throw new Exception("视频未显示"))
                    if (!string.IsNullOrWhiteSpace(previews)) frame.Save(Path.Combine(previews, "playback.png"));
                progress.Value = Math.Max(0.1, progress.Maximum - 0.75);
                Thread.Sleep(120);
                Dispatcher.UIThread.RunJobs();
                Click(toggle);
                WaitUntil(() => toggle.Content as string == "重播");
                Click(toggle);
                WaitUntil(() => toggle.Content as string == "暂停" && progress.Value > 0 && progress.Value < progress.Maximum);
                playback.Close();
                Console.WriteLine("通过  群聊自动接收视频、显示封面、点击播放、暂停、跳转和重播");
            }
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CIM_TEST_SHARED_VIDEO") is { } large)
                SharedVideoTests.Run(window, node, other, directory, large);
            var wave = Path.Combine(directory, "项目讨论.wav");
            File.WriteAllBytes(wave, [.. "RIFF"u8, 40,0,0,0, .. "WAVEfmt "u8, 16,0,0,0, 1,0,1,0,
                128,62,0,0, 0,125,0,0, 2,0,16,0, .. "data"u8, 4,0,0,0, 0,0,0,0]);
            var audio = Task.Run(() => other.SendFileAsync(group.Id, wave));
            WaitUntil(() => audio.IsCompleted);
            if (audio.GetAwaiter().GetResult() != 1) throw new Exception("音频发送失败");
            WaitUntil(() => node.History.Messages(group.Id).Last() is { FileName: "项目讨论.wav", LocalPath: not null });
            if (AudioBubble.IsSupported)
            {
                WaitUntil(() => window.GetVisualDescendants().OfType<AudioBubble>().Any(b =>
                    b.IsEffectivelyVisible && b.Child is Grid && b.DataContext is Bubble { IsAudio: true, ShowFileCard: false }));
                Render("audio.png");
            }

            // Raise real routed events over the editor. A cancelled drop must never transmit.
            var secondPath = Path.Combine(directory, "项目大纲.txt");
            File.WriteAllText(secondPath, "提纲");
            using var data = new DataTransfer();
            foreach (var path in new[] { picture, secondPath })
            {
                var item = window.StorageProvider.TryGetFileFromPathAsync(path);
                WaitUntil(() => item.IsCompleted);
                data.Add(DataTransferItem.CreateFile(item.Result ?? throw new Exception("无法定位拖入文件")));
            }
            void Drop(RoutedEvent<DragEventArgs> routed)
            {
                var drag = new DragEventArgs(routed, data, draft, new Point(8,8), KeyModifiers.None)
                    { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
                draft.RaiseEvent(drag);
                if (!drag.Handled || drag.DragEffects != DragDropEffects.Copy) throw new Exception("文件拖入不可用");
            }
            var previous = other.History.Messages(group.Id).Count;
            Drop(DragDrop.DragOverEvent);
            if (!Get<Border>("DropHint").IsVisible) throw new Exception("文件拖入缺少目标提示");
            Render("drop.png");
            Drop(DragDrop.DropEvent);
            if (Get<Border>("DropHint").IsVisible || !Get<TextBlock>("DialogText").Text!.Contains("项目大纲.txt"))
                throw new Exception("文件拖放确认错误");
            Render("send-files.png");
            Click(Get<Button>("AltButton"));
            if (other.History.Messages(group.Id).Count != previous) throw new Exception("取消后仍发送了文件");
            other.EnableAutoReceive();
            Drop(DragDrop.DropEvent);
            Click(Get<Button>("ConfirmButton"));
            WaitUntil(() => other.History.Messages(group.Id).Count == previous + 2 &&
                other.History.Messages(group.Id).TakeLast(2).All(m => m.LocalPath != null));
            if (File.ReadAllText(other.History.Messages(group.Id).Last().LocalPath!) != "提纲")
                throw new Exception("批量拖入后文件内容错误");
            Console.WriteLine("通过  自动接收多媒体、复制路径、目录设置、拖入取消和批量发送");
            TestNotifications(window, node, other, previews);
        }
        finally
        {
            window.Close();
            Task.Run(async () =>
            {
                await other.DisposeAsync();
                await node.DisposeAsync();
            }).GetAwaiter().GetResult();
        }
        if (!string.IsNullOrWhiteSpace(previews))
            Preview.Capture(Path.Combine(directory, "preview"), previews);
    }

    private static void TestMeetings(MainWindow window, ChatNode other, string? previews)
    {
        static Button ButtonIn(Window target, string name) =>
            target.FindControl<Button>(name) ?? throw new Exception($"未找到按钮 {name}");

        T Owned<T>() where T : Window
        {
            WaitUntil(() => window.OwnedWindows.OfType<T>().Any(w => w.IsVisible));
            return window.OwnedWindows.OfType<T>().Single(w => w.IsVisible);
        }

        static void Leave(MeetingWindow meeting, string expected)
        {
            Click(ButtonIn(meeting, "LeaveButton"));
            var accept = ButtonIn(meeting, "AcceptPrompt");
            // Never accept a capture, microphone or playback prompt in a headless test.
            if (!accept.IsEffectivelyVisible || accept.Content as string != expected)
                throw new Exception($"缺少{expected}确认提示");
            Click(accept);
            WaitUntil(() => meeting.Session.IsClosed && !meeting.IsVisible);
        }

        Click(ButtonIn(window, "Groups"));
        Click(ButtonIn(window, "CreateGroupButton"));
        var dialog = Owned<GroupDialog>();
        const string groupName = "首页改版评审";
        dialog.FindControl<TextBox>("GroupName")!.Text = groupName;
        var member = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Tag as string == other.Id);
        member.IsChecked = true;
        if (!string.IsNullOrWhiteSpace(previews))
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = dialog.CaptureRenderedFrame() ?? throw new Exception("创建群聊窗口绘制失败");
            frame.Save(Path.Combine(previews, "create-group.png"));
        }
        Click(ButtonIn(dialog, "CreateButton"));
        WaitUntil(() => !dialog.IsVisible && window.FindControl<TextBlock>("RoomName")!.Text == groupName &&
            other.Groups.Any(group => group.Name == groupName));
        var group = other.Groups.Single(g => g.Name == groupName);
        var meet = ButtonIn(window, "Meet");
        if (!meet.IsEffectivelyVisible) throw new Exception("建群后未显示发起会议入口");
        Click(meet);
        WaitUntil(() => window.ActiveMeeting?.IsVisible == true);
        var host = window.ActiveMeeting!;
        Click(ButtonIn(window, "UpdateButton"));
        Click(ButtonIn(window, "UpgradeAction"));
        if (window.FindControl<TextBlock>("UpgradeStatus")!.Text?.Contains("请先退出会议") != true)
            throw new Exception("会议期间应阻止安装更新");
        Click(ButtonIn(window, "UpdateLater"));
        Click(ButtonIn(window, "CloseButton"));
        window.Hide();
        if (!host.IsVisible || host.Session.IsClosed) throw new Exception("收起主窗口不应隐藏或结束会议");
        window.RestoreWindow();
        WaitUntil(() => other.Meetings.Any(m => m.Id == host.Session.Id && m.Room == group.Id));
        var joining = other.JoinMeetingAsync(other.Meetings.Single(m => m.Id == host.Session.Id));
        WaitUntil(() => joining.IsCompleted);
        var guest = joining.GetAwaiter().GetResult();
        WaitUntil(() => host.Session.Members.Count == 2 && guest.Members.Count == 2);
        Sketch(host.Session, guest);
        Dispatcher.UIThread.RunJobs();
        using (var frame = host.CaptureRenderedFrame() ?? throw new Exception("会议窗口绘制失败"))
        {
            if (!string.IsNullOrWhiteSpace(previews)) frame.Save(Path.Combine(previews, "meeting.png"));
        }
        if (OperatingSystem.IsWindows())
        {
            Click(ButtonIn(host, "ShareButton"));
            var accept = ButtonIn(host, "AcceptPrompt");
            if (!accept.IsEffectivelyVisible || accept.Content as string != "开始共享" || host.Session.PresenterId != null)
                throw new Exception("共享屏幕前缺少确认提示");
            Click(ButtonIn(host, "CancelPrompt"));
            if (accept.IsEffectivelyVisible || host.Session.PresenterId != null)
                throw new Exception("取消屏幕共享失败");
        }
        var board = host.FindControl<BoardSurface>("Board")!;
        var point = board.TranslatePoint(new Point(110, 180), host)!.Value;
        var count = guest.Strokes.Count;
        host.MouseDown(point, MouseButton.Left);
        host.MouseMove(point + new Vector(18, 22));
        // Run the platform timer loop while the pointer is down, not just queued dispatcher work.
        using (var hold = new CancellationTokenSource(180)) Dispatcher.UIThread.MainLoop(hold.Token);
        WaitUntil(() => guest.Strokes.Count == count + 1 && guest.Strokes[^1].Points.Count >= 2);
        var points = guest.Strokes[^1].Points.Count;
        host.MouseUp(point + new Vector(30, 27), MouseButton.Left);
        WaitUntil(() => guest.Strokes.Count == count + 1 && guest.Strokes[^1].Points.Count > points);
        Console.WriteLine("通过  白板在松开鼠标前已同步并合并实时笔迹");
        // This peer owns no UI or capture adapter. Send only a fixed 1x1 JPEG fixture.
        guest.StartSharing();
        var frameView = host.FindControl<Image>("DisplayFrame")!;
        WaitUntil(() => guest.PresenterId == other.Id && frameView.IsEffectivelyVisible);
        guest.SendScreen(Convert.FromBase64String(MeetingTests.BlackPixel));
        WaitUntil(() => frameView.Source?.Size.Width == 1);
        if (ButtonIn(host, "ControlButton").IsEffectivelyVisible) throw new Exception("群会不应提供控制入口");
        var metrics = host.FindControl<Border>("ScreenMetrics")!;
        var quality = host.FindControl<TextBlock>("ScreenQuality")!;
        if (!metrics.IsVisible || quality.Text != "1 FPS")
            throw new Exception("观看端应仅显示真实帧率");
        Click(ButtonIn(host, "BoardTab"));
        WaitUntil(() => frameView.Source == null && !metrics.IsVisible);
        Click(ButtonIn(host, "ScreenTab"));
        WaitUntil(() => frameView.Source?.Size.Width == 1 && metrics.IsVisible);
        using (var snapshot = new SkiaSharp.SKBitmap(1920, 1080))
        {
            using var canvas = new SkiaSharp.SKCanvas(snapshot);
            canvas.Clear(SkiaSharp.SKColors.White);
            using var shape = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(33, 105, 245), IsAntialias = true };
            canvas.DrawRoundRect(130, 130, 1660, 820, 70, 70, shape);
            shape.Color = SkiaSharp.SKColors.White;
            shape.TextSize = 120;
            shape.TextAlign = SkiaSharp.SKTextAlign.Center;
            canvas.DrawText("CIM    /    1080p", 960, 580, shape);
            using var jpeg = snapshot.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80);
            guest.SendScreen(jpeg.ToArray());
            WaitUntil(() => frameView.Source?.Size.Width == 1920);
            using (var tick = new CancellationTokenSource(1150)) Dispatcher.UIThread.MainLoop(tick.Token);
            if (!System.Text.RegularExpressions.Regex.IsMatch(quality.Text ?? "", @"^\d+ FPS$"))
                throw new Exception("帧率旁不应显示通道、分辨率或刷新提示");
            using var preview = host.CaptureRenderedFrame() ?? throw new Exception("高清投屏显示失败");
            if (!string.IsNullOrWhiteSpace(previews)) preview.Save(Path.Combine(previews, "screen-hd.png"));
        }
        TestSharedScreenView(host, guest.SendScreen, frameView, previews);
        guest.StopSharing();
        WaitUntil(() => frameView.Source == null && board.IsEffectivelyVisible && !metrics.IsVisible);
        if (host.WindowState == WindowState.FullScreen || !ButtonIn(host, "BoardTab").IsEffectivelyVisible)
            throw new Exception("停止共享后未恢复会议界面");
        Leave(host, "结束会议");
        WaitUntil(() => guest.IsClosed && other.Meetings.Count == 0);

        var remote = other.StartMeetingAsync(group.Id).GetAwaiter().GetResult();
        var join = ButtonIn(window, "JoinButton");
        WaitUntil(() => join.IsEffectivelyVisible && join.Content as string == "加入会议");
        if (!string.IsNullOrWhiteSpace(previews))
        {
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("加入会议入口绘制失败");
            frame.Save(Path.Combine(previews, "group.png"));
        }
        Click(join);
        WaitUntil(() => window.ActiveMeeting?.IsVisible == true);
        var participant = window.ActiveMeeting!;
        if (participant.Session.Id != remote.Id || participant.Session.HostId != other.Id)
            throw new Exception("群内会议入口加入了错误的会议");
        Leave(participant, "离开会议");
        WaitUntil(() => remote.Members.Count == 1);
        remote.Leave();
        WaitUntil(() => meet.IsEffectivelyVisible);
    }

    private static void TestNotifications(MainWindow window, ChatNode node, ChatNode other, string? previews)
    {
        void Send(string room, string text)
        {
            var sending = Task.Run(() => other.SendTextAsync(room, text));
            WaitUntil(() => sending.IsCompleted);
            if (sending.GetAwaiter().GetResult() == 0) throw new Exception("未送达测试消息");
        }

        // Use synthetic headless windows only. The real Windows tray is attached by App.Main.
        _ = MainWindow.CreateUnreadIcon();
        var room = window.FindControl<TextBlock>("RoomName")!;
        var draft = window.FindControl<TextBox>("Draft")!;
        var group = other.Groups.Single();
        void ExpectChat(string title, WindowState state = WindowState.Normal)
        {
            WaitUntil(() => window.IsVisible && window.IsActive && window.WindowState == state && room.Text == title);
            if (window.Topmost || !window.ShowActivated || window.Alert?.IsVisible == true || !draft.IsFocused)
                throw new Exception("消息应将聊天输入框带到前面，不能留下置顶状态或重复提示");
        }
        draft.Text = "群聊里还没写完的草稿";
        var closed = false;
        window.Closed += (_, _) => closed = true;
        Click(window.FindControl<Button>("CloseButton")!);
        if (closed || (window.IsVisible && window.WindowState != WindowState.Minimized))
            throw new Exception("未提供托盘时关闭主窗口应最小化");
        window.Hide();
        Send(group.Id, "新版首页的原型已经更新");
        WaitUntil(() => window.Alert is { IsVisible: true });
        var alert = window.Alert!;
        if (window.IsVisible || alert.ShowActivated || alert.Room != group.Id ||
            node.History.Conversations().Single(c => c.Last.Room == group.Id).Unread == 0)
            throw new Exception("群聊普通消息应保留未读，只显示不抢焦点的小窗");
        if (!string.IsNullOrWhiteSpace(previews))
        {
            using var frame = alert.CaptureRenderedFrame() ?? throw new Exception("新消息提示绘制失败");
            frame.Save(Path.Combine(previews, "notification.png"));
        }
        Click(alert.FindControl<Button>("ViewMessage")!);
        WaitUntil(() => window.IsVisible && !alert.IsVisible && room.Text == group.Name);

        window.Hide();
        Send(node.Id, "私聊提醒");
        ExpectChat(other.Name);
        draft.Text = "尚未发送的私聊";
        window.WindowState = WindowState.Maximized;
        window.WindowState = WindowState.Minimized;
        Send(group.Id, "@小夏 请看一下原型");
        ExpectChat(group.Name, WindowState.Maximized);
        window.WindowState = WindowState.Normal;
        if (draft.Text != "群聊里还没写完的草稿" || alert.IsVisible)
            throw new Exception("提及提醒应恢复原草稿且不重复提示");

        // A visible but inactive window simulates another application covering this conversation.
        window.Hide();
        Dispatcher.UIThread.RunJobs();
        window.ShowActivated = false;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        if (window.IsActive) throw new Exception("模拟后台窗口失败");
        Send(group.Id, "@其他人 普通消息");
        WaitUntil(() => alert.IsVisible);
        if (window.IsActive || window.Topmost) throw new Exception("提及其他人时不应抢前台");
        Send(group.Id, "@全员 来开会");
        ExpectChat(group.Name);
        if (draft.Text != "群聊里还没写完的草稿") throw new Exception("原会话唤起后草稿丢失");

        Click(window.FindControl<Button>("SettingsButton")!);
        Send(node.Id, "设置打开时的私聊");
        if (!window.FindControl<Grid>("Overlay")!.IsVisible || room.Text != group.Name)
            throw new Exception("私聊提醒不应打断设置或切换确认操作的对象");
        Click(window.FindControl<Button>("AltButton")!);
        ExpectChat(other.Name);
        if (draft.Text != "尚未发送的私聊") throw new Exception("关闭设置后应恢复私聊草稿");
        window.Hide();
        Send(ChatNode.Lobby, "普通大厅消息");
        WaitUntil(() => alert.IsVisible && alert.Room == ChatNode.Lobby);
        if (window.IsVisible) throw new Exception("普通大厅消息不能拉起主窗口");
        Send(ChatNode.Lobby, "@全员 下午开会");
        ExpectChat("局域网大厅");
        TestHistoryPaging(window, node, text => Send(ChatNode.Lobby, text));
        TestHistorySearch(window, node, previews, text => Send(ChatNode.Lobby, text));
        TestConversationOrder(window, (IChatStore)node.History);
        Click(window.FindControl<Button>("SettingsButton")!);
        var quit = window.FindControl<Button>("ExitButton")!;
        if (!quit.IsEffectivelyVisible) throw new Exception("设置中缺少退出入口");
        Click(quit);
        if (!closed) throw new Exception("主动退出应关闭主窗口");
    }

    private static void TestHistorySearch(MainWindow window, ChatNode node, string? previews, Action<string> send)
    {
        var store = (IChatStore)node.History;
        var day = DateOnly.FromDateTime(DateTime.Today);
        var time = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)));
        var peer = new string('B', 64);
        for (int i = 0; i < 480; i++)
        {
            var body = i switch
            {
                245 => "原型评审安排在周三下午，记得带上平板。",
                244 => "会议室已经预订好了。",
                246 => "好的，我把演示文件也带上。",
                247 => "https://example.org/prototype",
                _ => $"周会记录 {i}"
            };
            store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), ChatNode.Lobby,
                i % 2 == 0 ? node.Id : peer, i % 2 == 0 ? node.Name : "小林", time.AddSeconds(i * 3), body), false);
        }

        void Render(string name)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("历史界面无法绘制");
            if (!string.IsNullOrEmpty(previews)) frame.Save(Path.Combine(previews, name + ".png"));
        }
        T Main<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var draft = Main<TextBox>("Draft");
        draft.Text = "尚未发送的草稿";
        Click(Main<Button>("DetailsButton"));
        Click(Main<Button>("DetailsHistory"));
        var overlay = Main<Border>("HistoryOverlay");
        var panel = (HistoryPanel)overlay.Child!;
        T Find<T>(string name) where T : Control => panel.FindControl<T>(name)!;
        var hits = Find<ItemsControl>("Hits");
        var query = Find<TextBox>("Query");
        ChatMessage[] Matches() => hits.Items.OfType<HistoryResult>().Select(h => h.Message).ToArray();
        WaitUntil(() => hits.IsEnabled && Matches().Length == 24);
        var last = Matches()[^1];
        Click(Find<Button>("Next"));
        WaitUntil(() => hits.IsEnabled && Matches().First().Text == "周会记录 455");
        if (Matches().Contains(last)) throw new Exception("聊天记录搜索分页重复");
        Click(Find<Button>("Previous"));
        WaitUntil(() => hits.IsEnabled && Matches().Last() == last);
        Click(Find<Button>("Links"));
        WaitUntil(() => hits.IsEnabled && Matches() is [{ Text: "https://example.org/prototype" }]);
        Click(Find<Button>("All"));
        Click(Find<Button>("ChooseDay"));
        var days = Find<UniformGrid>("Days");
        WaitUntil(() => days.Children.OfType<Button>().Any(b => b.IsEnabled && b.Tag is DateOnly d && d == day));
        Render("history-dates");
        Click(days.Children.OfType<Button>().Single(b => b.Tag is DateOnly d && d == day));
        query.Text = "不应显示此过期搜索结果";
        Dispatcher.UIThread.RunJobs();
        query.Text = "原型评审";
        WaitUntil(() => hits.IsEnabled && Matches().Length == 1 && Matches()[0].Text.Contains("原型评审"));
        Render("history-search");
        Click(hits.GetVisualDescendants().OfType<Button>().Single(b => b.Tag is ChatMessage));
        var list = Main<ItemsControl>("Messages");
        Bubble[] Rows() => list.Items.OfType<Bubble>().ToArray();
        WaitUntil(() => !overlay.IsVisible && Rows().Any(b => b.Located));
        // The first layout measures variable-height rows. Capture after the retained row is centered.
        using (window.CaptureRenderedFrame()) { }
        Render("history-jump");
        var selected = Rows().Single(b => b.Located);
        var scroll = Main<ScrollViewer>("Transcript");
        var top = list.ContainerFromItem(selected)!.TranslatePoint(default, scroll)!.Value.Y;
        if (top < 0 || top > scroll.Viewport.Height || !selected.Message.Text.Contains("原型评审"))
            throw new Exception($"定位结果未出现在可视区域 {top} / {scroll.Viewport.Height}");
        if (!Main<Button>("Older").IsVisible || !Main<Button>("Newer").IsVisible || Rows().Length != 51)
            throw new Exception("缺少消息前后文");
        send("查看过去记录时收到的消息");
        if (!Rows().Contains(selected) || Math.Abs(top -
            list.ContainerFromItem(selected)!.TranslatePoint(default, scroll)!.Value.Y) > 2)
            throw new Exception("新消息打断历史阅读");
        for (int i = 0; i < 4; i++) { Click(Main<Button>("Older")); Dispatcher.UIThread.RunJobs(); }
        if (Rows().Length > 200 || !Main<Button>("Newer").IsVisible) throw new Exception("历史窗口过大或丢失向后翻页");
        string end = Rows()[^1].Message.Id;
        Click(Main<Button>("Newer"));
        WaitUntil(() => Rows().Last().Message.Id != end);
        if (Rows().Length > 200 || Rows().Select(r => r.Message.Id).Distinct().Count() != Rows().Length)
            throw new Exception("向后翻页超出窗口或重复");
        Click(Main<Button>("Latest"));
        Dispatcher.UIThread.RunJobs();
        if (Rows().Last().Message.Text != "查看过去记录时收到的消息" || Rows().Any(r => r.Located) ||
            draft.Text != "尚未发送的草稿") throw new Exception("返回最新消息丢失内容或草稿");
        Click(Main<Button>("FindHistory"));
        var again = (HistoryPanel)overlay.Child!;
        again.FindControl<TextBox>("Query")!.Text = "关闭立即取消查询";
        Click(again.FindControl<Button>("CloseHistory")!);
        if (overlay.Child != null || overlay.IsVisible) throw new Exception("关闭查找后仍保留结果页");
        Console.WriteLine("通过  会话内查找、日期与类型、翻页、跳转高亮、来信和返回最新");
    }

    private static void TestConversationOrder(MainWindow window, IChatStore store)
    {
        var list = window.FindControl<ItemsControl>("People")!;
        string[] rooms = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")).ToArray();
        void Add(string id, string text) => store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), id, id,
            "伙伴", DateTimeOffset.Now, text), true);
        Button Find(string id) => list.GetVisualDescendants().OfType<Button>().Single(b => b.Tag as string == id);
        void Refresh()
        {
            Click(window.FindControl<Button>("Chats")!);
            Dispatcher.UIThread.RunJobs();
        }

        foreach (var room in rooms) Add(room, "你好");
        Refresh();
        var untouched = Find(rooms[4]);
        Add(rooms[0], "新消息");
        Refresh();
        var rows = list.Items.OfType<PersonRow>().ToArray();
        if (Find(rooms[4]) != untouched || !rows[0].IsLobby || !rows[0].Current ||
            rows[1].Id != rooms[0] || rows[1].Summary != "新消息" || rows[1].Count != 2 ||
            !rows.Skip(2).Take(7).Select(r => r.Id).SequenceEqual(rooms.Skip(1).Reverse()))
            throw new Exception("新会话排序或未读异常，或重建了无关的会话行");
        Add(rooms[0], "又一条");
        Refresh();
        if (Find(rooms[4]) != untouched || Find(rooms[0]).DataContext is not PersonRow { Count: 3, Summary: "又一条" })
            throw new Exception("会话重复更新时重建了无关行或未刷新摘要");
        store.ClearHistory(rooms[0]);
        Refresh();
        if (Find(rooms[4]) != untouched || list.Items.OfType<PersonRow>().Any(r => r.Id == rooms[0]))
            throw new Exception("删除会话影响了其他会话行");
        Console.WriteLine("通过  会话前移、重复更新、删除、未读和未改变控件复用");
    }

    private static void TestHistoryPaging(MainWindow window, ChatNode node, Action<string> send)
    {
        // Seed the isolated database in one burst. Peer messages trigger normal refreshes.
        var store = (IChatStore)node.History;
        for (var i = 0; i < 151; i++)
            store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), ChatNode.Lobby, node.Id, node.Name,
                DateTimeOffset.Now, $"历史消息 {i}"), false);
        var list = window.FindControl<ItemsControl>("Messages")!;
        var older = window.FindControl<Button>("Older")!;
        var scroll = window.FindControl<ScrollViewer>("Transcript")!;
        IEnumerable<ChatMessage> Rows() => list.Items.Cast<Bubble>().Select(b => b.Message);
        void CheckRows(int count)
        {
            if (!Rows().SequenceEqual(store.Messages(ChatNode.Lobby, count)))
                throw new Exception("历史分页出现错序、重复或缺失");
        }

        send("保留可见气泡");
        WaitUntil(() => Rows().LastOrDefault()?.Text == "保留可见气泡");
        CheckRows(50);
        var retained = list.GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.Text == "保留可见气泡");
        for (var i = 0; i < 3; i++)
        {
            if (!older.IsVisible) throw new Exception("历史记录分页入口提前消失");
            scroll.ScrollToHome();
            Click(older);
            Dispatcher.UIThread.RunJobs();
        }
        CheckRows(200);
        scroll.ScrollToEnd();
        Dispatcher.UIThread.RunJobs();
        send("回到最新消息");
        WaitUntil(() => Rows().LastOrDefault()?.Text == "回到最新消息");
        CheckRows(50);
        if (!retained.IsAttachedToVisualTree() || !older.IsVisible)
            throw new Exception("收起历史时重建了最新气泡或丢失历史入口");
        Click(older);
        Dispatcher.UIThread.RunJobs();
        CheckRows(100);
        var lobby = window.FindControl<ItemsControl>("People")!.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Tag as string == ChatNode.Lobby);
        Click(lobby);
        Dispatcher.UIThread.RunJobs();
        CheckRows(50);
        if (!retained.IsAttachedToVisualTree()) throw new Exception("再次选中当前会话时重建了可见消息");

        // Simulate a delayed acknowledgement after the outgoing image has been decoded.
        var file = Path.Combine(Directory.CreateDirectory(node.FilesDirectory).FullName, "回执测试.png");
        using (var input = Avalonia.Platform.AssetLoader.Open(new Uri("avares://CIM.Desktop/Images/login_left.png")))
        using (var output = File.Create(file)) input.CopyTo(output);
        var photo = new ChatMessage(Guid.NewGuid().ToString("N"), ChatNode.Lobby, node.Id, node.Name,
            DateTimeOffset.Now, "", Path.GetFileName(file), new FileInfo(file).Length, file, new Delivery(DeliveryState.Sending));
        store.Append(photo, false);
        Click(lobby);
        AttachmentThumbnail? Photo() => list.GetVisualDescendants().OfType<AttachmentThumbnail>()
            .SingleOrDefault(t => t.DataContext is Bubble b && b.Message.Id == photo.Id);
        WaitUntil(() => Photo()?.Child is Image { Source: not null });
        var thumbnail = Photo()!;
        var source = ((Image)thumbnail.Child!).Source;
        store.Update(node.Id, photo.Id, new Delivery(DeliveryState.Delivered, 1, 1));
        send("图片已收到");
        WaitUntil(() => Rows().LastOrDefault()?.Text == "图片已收到");
        if (!thumbnail.IsAttachedToVisualTree() || thumbnail.Child is not Image image || image.Source != source ||
            thumbnail.DataContext is not Bubble row || !row.Detail.Contains("已送达 1/1 人"))
            throw new Exception("收到图片回执后重新解码了缩略图或未更新送达状态");
        Console.WriteLine("通过  突发消息、历史分页、重复选中会话与图片回执时复用消息控件");
    }

    private static void Sketch(MeetingSession host, MeetingSession guest)
    {
        // Sketch the same dashboard at desktop and mobile sizes. The guest adds the transition arrow.
        const string ink = "#344760", grey = "#A4B3C6", blue = "#2169F5", green = "#12A77C";
        void Line(string color, double width, params (double X, double Y)[] points) =>
            host.Draw(new BoardStroke(color, width, points.Select(p => new BoardPoint(p.X, p.Y)).ToArray()));

        Line(ink, 4, (.11,.20), (.52,.20), (.53,.22), (.53,.76), (.52,.78), (.10,.78), (.09,.76), (.09,.22), (.10,.20), (.12,.20));
        Line(ink, 3, (.09,.30), (.53,.30));
        foreach (var x in new[] { .12, .14, .16 }) Line(grey, 7, (x,.25));
        Line(ink, 3, (.21,.30), (.21,.78));
        Line(blue, 7, (.12,.39), (.18,.39));
        Line(grey, 5, (.12,.48), (.17,.48));
        Line(grey, 5, (.12,.57), (.16,.57));
        Line(ink, 6, (.25,.39), (.34,.39));
        Line(grey, 3, (.25,.49), (.25,.69), (.49,.69));
        Line(green, 5, (.26,.64), (.30,.57), (.34,.60), (.40,.46), (.44,.51), (.49,.39));
        Line(green, 10, (.49,.39));
        Line(ink, 4, (.73,.15), (.87,.15), (.89,.18), (.89,.81), (.87,.84), (.72,.84), (.70,.81), (.70,.18), (.72,.15), (.74,.15));
        Line(ink, 4, (.775,.20), (.815,.20));
        Line(blue, 6, (.73,.30), (.80,.30));
        Line(green, 4, (.73,.50), (.76,.44), (.78,.47), (.81,.39), (.83,.42), (.86,.35));
        Line(grey, 4, (.73,.59), (.86,.59));
        Line(grey, 4, (.73,.66), (.82,.66));
        Line(ink, 4, (.775,.78), (.815,.78));
        int count = host.Strokes.Count;
        WaitUntil(() => guest.Strokes.Count == count);
        guest.Draw(new BoardStroke(blue, 5, [new(.57,.50), new(.60,.48), new(.63,.48), new(.66,.50)]));
        guest.Draw(new BoardStroke(blue, 5, [new(.64,.45), new(.66,.50), new(.63,.53)]));
        WaitUntil(() => host.Strokes.Count == count + 2 && guest.Strokes.Count == count + 2);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void WaitUntil(Func<bool> predicate,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? expression = null)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException($"等待界面联测超时 {expression}");
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }
}

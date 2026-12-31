using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

internal static class ShareUITests
{
    internal static void Run(MainWindow window, ChatNode node, ChatNode other, string directory, int port, string? previews)
    {
        T Get<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new Exception(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Press(string name) => Click(Get<Button>(name));
        void Render(string name)
        {
            Dispatcher.UIThread.RunJobs();
            using var image = window.CaptureRenderedFrame() ?? throw new Exception("共享文件夹绘制失败");
            if (!string.IsNullOrWhiteSpace(previews)) image.Save(Path.Combine(previews, name + ".png"));
        }
        var list = Get<ItemsControl>("ShareFiles");
        var peers = Get<ItemsControl>("SharePeers");
        SharedItem[] Entries() => list.ItemsSource as SharedItem[] ?? [];
        SharePerson? Peer() => peers.Items.OfType<SharePerson>().FirstOrDefault(p => p.Id == other.Id);
        void Open(string name) => Click(list.GetVisualDescendants().OfType<Button>()
            .First(b => b.Tag is SharedItem item && item.Entry.Name == name && b.Content is Grid));
        int Received() => Directory.Exists(node.FilesDirectory)
            ? Directory.EnumerateFiles(node.FilesDirectory, "*", SearchOption.AllDirectories).Count() : 0;

        // Neither node ever points at a real user folder. Create disposable sibling directories
        // outside both temporary profiles, with one packaged image and synthetic file metadata.
        var local = Directory.CreateDirectory(Path.Combine(directory, "项目草稿")).FullName;
        File.WriteAllText(Path.Combine(local, "需求讨论.txt"), "讨论草稿");
        var root = Directory.CreateDirectory(Path.Combine(directory, "项目资料")).FullName;
        var slides = Directory.CreateDirectory(Path.Combine(root, "会议纪要")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "设计源文件"));
        for (int i = 0; i < 51; i++) File.WriteAllText(Path.Combine(slides, $"第 {i:00} 周.txt"), "研究讨论");
        var notes = Path.Combine(root, "交付清单.txt");
        File.WriteAllText(notes, "开发联调\n测试验收");
        foreach (var (name, size) in new[] { ("产品演示.mp4", 8_200_000), ("上线计划.xlsx", 56_000),
                     ("交互说明.pdf", 164_000), ("评审记录.docx", 30_000) })
        {
            using var output = File.Create(Path.Combine(root, name));
            output.SetLength(size);
        }
        using (var asset = AssetLoader.Open(new Uri("avares://CIM.Desktop/Images/login_left.png")))
        using (var output = File.Create(Path.Combine(root, "登录页插画.png"))) asset.CopyTo(output);

        var received = Received();
        var draft = Get<TextBox>("Draft").Text;
        Render("composer");
        if (Math.Abs(Get<Border>("Composer").Bounds.Height - 152) > 1)
            throw new Exception("进入共享前的聊天输入区未保持默认高度");
        var inactive = LanClient.Create(Path.Combine(directory, "unshared"), port);
        try
        {
            inactive.Start("陈越");
            Press("Shares");
            Wait(() => Peer() is { Active: false, Pending: false, Failed: false } &&
                peers.Items.OfType<SharePerson>().Any(p => p.Id == inactive.Id && !p.Pending && !p.Active && !p.Failed));
            if (Get<Grid>("ConversationPane").IsVisible || !Get<Button>("ChooseShare").IsEffectivelyVisible)
                throw new Exception("共享页未显示或缺少选择目录入口");
            window.ConfirmShareFolder(local);
            if (node.SharedDirectory != null || Get<TextBlock>("DialogText").Text?.Contains("非好友") != true)
                throw new Exception("未在共享前明确说明范围");
            Press("AltButton");
            if (node.SharedDirectory != null) throw new Exception("取消后开启了共享");
            window.ConfirmShareFolder(local);
            Press("ConfirmButton");
            Wait(() => node.SharedDirectory != null && Get<Button>("StopShare").IsEffectivelyVisible &&
                Get<TextBlock>("ShareTitle").Text == "项目草稿" && Entries().Length == 1);
            Render("shares-mine");
            Press("StopShare");
            Wait(() => node.SharedDirectory == null && !Get<Border>("SharingDot").IsVisible);

            other.StartSharingFolder(root);
            Wait(() => Peer()?.Folder?.Name == "项目资料");
            Get<TextBox>("Search").Text = "项目资料";
            Wait(() => peers.Items.Count == 1 && Peer()?.Active == true);
            Press("ClearSearch");
            Wait(() => peers.Items.Count == 2);
            Dispatcher.UIThread.RunJobs();
            Click(peers.GetVisualDescendants().OfType<Button>().First(b => b.Tag as string == other.Id));
            Wait(() => Entries().Length == 8);
            if (Received() != received || !Get<TextBlock>("ShareDateHeader").IsVisible)
                throw new Exception("浏览目录时下载了文件或宽屏下缺少修改时间");

            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Render("shares-small");
            if (Get<TextBlock>("ShareDateHeader").IsVisible || Entries().Any(i => i.ShowDate))
                throw new Exception("窄窗口未隐藏日期列");
            window.Width = 1060;
            window.Height = 708;
            Render("shares");
            Open("会议纪要");
            Wait(() => Entries().Length == 48 && Get<Button>("ShareNext").IsVisible);
            Press("ShareNext");
            Wait(() => Entries().Length == 3 && Get<Button>("SharePrevious").IsVisible);
            Press("SharePrevious");
            Wait(() => Entries().Length == 48);
            Press("ShareBack");
            Wait(() => Entries().Length == 8);
            Dispatcher.UIThread.RunJobs();
            Open("登录页插画.png");
            Wait(() => window.OwnedWindows.OfType<PictureWindow>().Any(w => w.IsVisible));
            window.OwnedWindows.OfType<PictureWindow>().Single(w => w.IsVisible).Close();
            if (Received() != received) throw new Exception("预览图片创建了本机归档");

            var item = Entries().Single(i => i.Entry.Name == "交付清单.txt");
            var destination = Path.Combine(directory, "另存的清单.txt");
            var save = window.SaveSharedAsync(item, destination);
            Wait(() => save.IsCompleted);
            save.GetAwaiter().GetResult();
            if (!File.Exists(destination) || File.ReadAllText(destination) != File.ReadAllText(notes))
                throw new Exception("按需另存内容错误");
            other.StopSharingFolder();
            Wait(() => Peer() is { Active: false } && Entries().Length == 0);
            var stale = Path.Combine(directory, "过期清单.txt");
            window.SaveSharedAsync(item, stale).GetAwaiter().GetResult();
            if (File.Exists(stale)) throw new Exception("旧目录条目仍可下载");
            Press("Chats");
            if (!Get<Grid>("ConversationPane").IsVisible || Get<TextBox>("Draft").Text != draft)
                throw new Exception("浏览共享后没有恢复草稿");
            Get<TextBox>("Search").Text = other.Name;
            Wait(() => Get<ItemsControl>("People").Items.OfType<PersonRow>().Any(p => p.Id == other.Id));
            Press("ClearSearch");
            Get<Border>("Toast").IsVisible = false;
            Console.WriteLine("通过  共享确认、状态、分页、图片按需预览、另存、停用及聊天布局");
        }
        finally
        {
            node.StopSharingFolder();
            other.StopSharingFolder();
            inactive.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void Wait(Func<bool> predicate,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? expression = null)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            if (clock.ElapsedMilliseconds > 12_000) throw new TimeoutException($"共享页联测超时 {expression}");
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    private static void TestMessageLinks(string directory)
    {
        var profile = Path.Combine(directory, "link-actions");
        var store = new ChatStore(profile);
        var network = new ContactNetwork();
        var id = new string('B', 64);
        const string name = "林晓悦";
        const string plain = "周五下午三点见。\n资料我带过去。";
        const string first = "https://example.org/notes?week=3";
        const string second = "www.example.org/demo";
        const string mixed = "会议资料：" + first + "，\n演示页面：" + second + "。";
        const string blocked = "javascript:bad() file:///tmp/doc";
        store.SaveContact(new Contact(id, name, Relationship.Friend));
        var node = new ChatNode(store, network, (_, _, _) => network);
        var platform = new Platform();
        var window = new Window { Width = 360, Height = 760 };
        IEnumerable<T> Visible<T>() where T : Control =>
            window.GetVisualDescendants().OfType<T>().Where(view => view.IsEffectivelyVisible);
        void Render(string? label = null)
        {
            window.MouseMove(new Point(-5, -5));
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("手机网页链接未渲染");
            var path = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
            if (label == null || string.IsNullOrEmpty(path)) return;
            Directory.CreateDirectory(path);
            frame.Save(Path.Combine(path, $"mobile-{label}.png"));
        }
        void Choose(string name)
        {
            var button = Visible<Button>().SingleOrDefault(x => x.Name == name)
                ?? throw new Exception($"消息菜单未显示 {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Render();
        }
        Point Position(TextBlock body, int index)
        {
            var box = body.TextLayout.HitTestTextPosition(index);
            return body.TranslatePoint(new Point(box.X + 1, box.Y + box.Height / 2), window)!.Value;
        }
        void Press(Point point, MouseButton button = MouseButton.Right)
        {
            window.MouseDown(point, button);
            window.MouseUp(point, button);
            Render();
        }
        try
        {
            node.Start("小夏");
            foreach (var text in new[] { plain, mixed })
                store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), id, id, name,
                    DateTimeOffset.Now, text), false);
            using var shell = new MobileShell(node, platform);
            window.Content = shell;
            window.Show();
            shell.OpenRoom(id);
            Render("links");
            var body = Visible<TextBlock>().Single(t => t.Name == "LinkedText");
            var runs = body.Inlines!.OfType<Run>().ToArray();
            if (string.Concat(runs.Select(run => run.Text)) != mixed ||
                !runs.Where(run => run.TextDecorations == TextDecorations.Underline &&
                    run.Foreground is ISolidColorBrush b && b.Color == Color.Parse("#105BCB"))
                    .Select(run => run.Text).SequenceEqual([first, second]))
                throw new Exception("混合链接的文案、蓝色或下划线不正确");
            var start = Position(body, mixed.IndexOf(first, StringComparison.Ordinal) + 2);
            var end = Position(body, mixed.IndexOf(second, StringComparison.Ordinal) + 3);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            Press(Position(body, 1), MouseButton.Left);
            if (platform.Browser.Count != 0) throw new Exception("拖动或普通文字误打开网页");
            Press(start, MouseButton.Left);
            if (platform.Browser.Single().AbsoluteUri != first) throw new Exception("轻点未打开所选链接");
            Press(end);
            Render("link-actions");
            if (platform.Browser.Count != 1) throw new Exception("长按时误打开网页");
            Choose("CopyLink");
            if (platform.Clipboard != second) throw new Exception("链接复制未保留原文或包含了标点");
            Press(end);
            Choose("OpenLink");
            if (platform.Browser.Count != 2 || platform.Browser.Last().AbsoluteUri != "https://" + second)
                throw new Exception("未打开所选 www 网页");
            Press(start);
            Choose("CopyMessage");
            if (platform.Clipboard != mixed) throw new Exception("整条复制丢失内容");
            Press(Position(Visible<TextBlock>().Single(t => t.Text == plain), 1));
            if (Visible<Button>().Any(x => x.Name == "OpenLink")) throw new Exception("普通文本出现链接选项");
            Choose("CopyMessage");
            if (platform.Clipboard != plain) throw new Exception("普通文本复制丢失换行");
            store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), id, id, name,
                DateTimeOffset.Now, blocked), false);
            shell.OpenRoom(id);
            Render();
            Press(Position(Visible<TextBlock>().Single(t => t.Text == blocked), 2), MouseButton.Left);
            if (platform.Browser.Count != 2) throw new Exception("危险协议误打开网页");
            Console.WriteLine("通过  移动消息复制、混合链接蓝色下划线、点按与拖动、逐条复制及网页打开");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

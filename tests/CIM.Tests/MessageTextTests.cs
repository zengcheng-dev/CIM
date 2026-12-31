using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestTextMenu(string directory)
    {
        const string plain = "下午三点开会。";
        const string first = "https://example.org/docs?q=5";
        const string second = "www.example.org/files";
        const string text = "会议资料：" + first + "，\n演示链接：" + second + "。";
        var network = new Preview.PreviewNetwork([]) { Id = new string('A', 64) };
        var store = new ChatStore(directory) { Name = "小夏" };
        foreach (var value in new[] { plain, text, "file:///test" })
            store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), ChatNode.Lobby, new string('B', 64),
                "林晓", DateTimeOffset.Now, value), false);
        var node = new ChatNode(store, network, (_, _, _) => network);
        var window = new MainWindow(node);
        var opened = new List<Uri>();
        window.BrowserLauncher = uri => { opened.Add(uri); return Task.FromResult(true); };
        ContextMenu? menu = null;
        using var subscription = MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((sender, _) => menu = sender);
        void Draw()
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("未绘制链接消息");
        }
        void Press(Point at, MouseButton button)
        {
            window.MouseMove(at);
            window.MouseDown(at, button);
            window.MouseUp(at, button);
            Draw();
        }
        static Point At(MessageTextBlock body, int offset, MainWindow window) =>
            body.TranslatePoint(body.TextLayout.HitTestTextPosition(offset).Center, window)!.Value;
        void Copy(Point at, string header, string expected)
        {
            menu = null;
            Press(at, MouseButton.Right);
            var item = menu?.Items.OfType<MenuItem>().SingleOrDefault(m => (string?)m.Header == header)
                ?? throw new Exception("右键菜单缺少" + header);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu!.Close();
            Draw();
            var result = window.Clipboard!.TryGetTextAsync();
            WaitUntil(() => result.IsCompleted);
            if (result.Result != expected) throw new Exception("消息复制内容不完整");
        }
        try
        {
            window.Show();
            Draw();
            var bodies = window.GetVisualDescendants().OfType<MessageTextBlock>().ToArray();
            var rich = bodies[1];
            var runs = rich.Inlines!.OfType<Run>().Where(r => r.TextDecorations == TextDecorations.Underline).ToArray();
            if (runs.Length != 2 || runs[0].Text != first || runs[1].Text != second ||
                runs.Any(r => r.Foreground?.ToString() != Brush.Parse("#105BCB").ToString()))
                throw new Exception("文字和网页链接没有分开显示");
            var one = At(rich, 9, window);
            var two = At(rich, text.IndexOf(second, StringComparison.Ordinal) + 5, window);
            Press(At(bodies[2], 2, window), MouseButton.Left);
            Press(At(rich, 1, window), MouseButton.Left);
            if (opened.Count != 0) throw new Exception("不应启动普通文字或本地文件地址");
            Press(one, MouseButton.Left);
            Press(two, MouseButton.Left);
            if (!opened.Select(uri => uri.AbsoluteUri).SequenceEqual([first, "https://" + second]))
                throw new Exception("点击链接未正确调用浏览器");
            window.MouseDown(one, MouseButton.Left);
            window.MouseMove(two, RawInputModifiers.LeftMouseButton);
            window.MouseUp(two, MouseButton.Left);
            Draw();
            Copy(At(bodies[0], 2, window), "复制", plain);
            Copy(two, "复制链接", second);
            Copy(one, "复制", text);
            if (opened.Count != 2) throw new Exception("选择或复制时误开了浏览器");
            Console.WriteLine("通过  桌面右键复制、混排网页链接和换行定位、点击浏览器、拖选防误触");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

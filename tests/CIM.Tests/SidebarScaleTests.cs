using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestSidebarScale(string directory)
    {
        const int count = 360;
        var store = new ChatStore(directory) { Name = "小夏" };
        static string Room(int i) => i.ToString("X8") + new string('A', 56);
        void Append(int i) => store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), Room(i), Room(i),
            $"同事 {i}", DateTimeOffset.Now, "今日计划已更新，请大家查收。"), true);
        for (int i = 0; i < count; i++)
        {
            store.SaveContact(new Contact(Room(i), $"同事 {i}", Relationship.Friend));
            Append(i);
        }
        var network = new Preview.PreviewNetwork([]);
        var node = new ChatNode(store, network, (_, _, _) => network);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        var window = new MainWindow(node);
        try
        {
            var list = window.FindControl<ItemsControl>("People")!;
            var scroll = window.FindControl<ScrollViewer>("PeopleScroll")!;
            void Render()
            {
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame() ?? throw new Exception("会话列表未绘制");
            }
            window.Show();
            Render();
            var firstMs = timer.Elapsed.TotalMilliseconds;
            var allocation = GC.GetAllocatedBytesForCurrentThread() - start;
            var rendered = list.GetVisualDescendants().OfType<Button>().Count();
            if (rendered is < 1 or > 48 || list.ItemCount != count + 1)
                throw new Exception("长列表没有按视口加载会话");
            start = GC.GetAllocatedBytesForCurrentThread();
            timer.Restart();
            for (int i = 0; i < 12; i++)
            {
                Append(i);
                Click(window.FindControl<Button>("Chats")!);
                Dispatcher.UIThread.RunJobs();
            }
            Console.WriteLine($"会话 {count} 个，首屏 {rendered} 行，{firstMs:F0} ms，UI 线程分配 {allocation / 1048576.0:F1} MiB，" +
                $"连续刷新 12 次 {timer.Elapsed.TotalMilliseconds:F0} ms，{(GC.GetAllocatedBytesForCurrentThread() - start) / 1048576.0:F1} MiB");
            scroll.ScrollToEnd();
            Render();
            Button? Row(string id) => list.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, id));
            if (Row(Room(12)) is not { } last || !last.Focus())
                throw new Exception("无法滚动到会话列表末尾");
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Render();
            if (window.FindControl<TextBlock>("RoomName")!.Text != "同事 12")
                throw new Exception("键盘选择了错误的会话");
            var search = window.FindControl<TextBox>("Search")!;
            search.Text = "同事 105";
            Render();
            if (scroll.Offset.Y > 1 || Row(Room(105)) == null || list.ItemCount != 1)
                throw new Exception("长列表搜索结果未回到顶部");
            search.Text = "";
            Render();
            list.ScrollIntoView(list.Items.OfType<PersonRow>().Single(r => r.Current));
            Render();
            if (Row(Room(12))?.DataContext is not PersonRow { Current: true })
                throw new Exception("无法重新定位到选中会话");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

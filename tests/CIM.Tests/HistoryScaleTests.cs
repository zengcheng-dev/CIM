using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

public static partial class DesktopTests
{
    // Opt-in regression. Test actual controls and database cursors without timing assertions
    // or network access. Generate a long conversation in one transaction in a fresh profile.
    public static void RunHistoryScale(string directory)
    {
        AppBuilder.Configure<App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        TestSidebarScale(Path.Combine(directory, "sidebar"));
        using (var init = new ChatStore(directory)) init.Name = "本机";
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "chat.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = """
                WITH RECURSIVE sample(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM sample WHERE n<120000)
                INSERT INTO messages(id,room,sender_id,sender_name,sent_at,body,size,status,reached,total)
                SELECT printf('%032x',n),'lobby',printf('%064x',n%16),'成员'||(n%16),
                strftime('%Y-%m-%d %H:%M:%S','2024-01-01','+'||(n*180)||' seconds')||'.9876543+08:00',
                CASE WHEN n=1723 THEN '专项核查唯一结果' ELSE '第 '||n||' 条记录' END,0,0,0,0 FROM sample;
                INSERT INTO rooms(room,latest,unread) SELECT 'lobby',max(seq),0 FROM messages;
                """;
            seed.ExecuteNonQuery();
        }

        var network = new Preview.PreviewNetwork([]);
        var node = new ChatNode(new ChatStore(directory), network, (_, _, _) => network);
        var window = new MainWindow(node);
        var list = window.FindControl<ItemsControl>("Messages")!;
        Bubble[] Rows() => list.Items.Cast<Bubble>().ToArray();
        void Draw()
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("未能渲染长会话");
        }

        try
        {
            window.Show();
            for (int page = 0; page < 8; page++)
            {
                if (page != 0) Click(window.FindControl<Button>("Older")!);
                Draw();
                var rows = Rows();
                var first = 119951 - 50 * page;
                var expected = Enumerable.Range(first, Math.Min(200, (page + 1) * 50)).Select(i => $"第 {i} 条记录");
                if (!rows.Select(b => b.Message.Text).SequenceEqual(expected))
                    throw new Exception("长会话分页错误或超出气泡数量上限");
                Console.WriteLine($"第 {page + 1} 页，显示 {rows.Length} 条，从 {first} 到 {first + rows.Length - 1}");
            }

            Click(window.FindControl<Button>("FindHistory")!);
            var panel = (HistoryPanel)window.FindControl<Border>("HistoryOverlay")!.Child!;
            var hits = panel.FindControl<ItemsControl>("Hits")!;
            panel.FindControl<TextBox>("Query")!.Text = "专项核查";
            WaitUntil(() => hits.Items.Count == 1 && hits.IsEnabled);
            Draw();
            Click(hits.GetVisualDescendants().OfType<Button>().Single(b => b.Tag is ChatMessage));
            WaitUntil(() => Rows().Any(b => b.Located));
            Draw();
            var context = Rows();
            if (context.Length != 51 || !context[25].Located || context[25].Message.Text != "专项核查唯一结果")
                throw new Exception("命中项位置或上下文数量错误");
            Click(window.FindControl<Button>("Latest")!);
            Draw();
            if (Rows().Length != 50 || Rows()[^1].Message.Text != "第 120000 条记录")
                throw new Exception("未能返回实时尾页");
            var chat = window.FindControl<ScrollViewer>("Transcript")!;
            var editor = window.FindControl<Border>("Composer")!;
            chat.ScrollToEnd();
            Draw();
            editor.Height += 96;
            Draw();
            if (chat.Extent.Height - chat.Viewport.Height - chat.Offset.Y > 1)
                throw new Exception("上拉输入框后最新消息被挡住");
            chat.Offset = new Vector(0, 360);
            Draw();
            var reading = chat.Offset.Y;
            editor.Height -= 70;
            Draw();
            if (reading < 1 || Math.Abs(chat.Offset.Y - reading) > 1)
                throw new Exception("调整输入框时打断了历史阅读位置");
            Console.WriteLine("通过  调整输入框后最新消息可见、阅读旧消息不跳动");
            Console.WriteLine("通过  12 万条消息，定位第 1723 条，显示 51 条上下文，返回最新 50 条");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

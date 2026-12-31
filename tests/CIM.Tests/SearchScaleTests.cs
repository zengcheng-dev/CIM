using System.Diagnostics;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

internal static class SearchScaleTests
{
    // Real store and SQLite paging. Timings are diagnostic, not pass/fail thresholds.
    internal static async Task RunAsync(string directory)
    {
        using (var seed = new ChatStore(directory)) { }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "chat.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH RECURSIVE users(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM users WHERE n<1200)
                INSERT INTO remarks(id,remark) SELECT printf('%064X',n),'联系人'||n FROM users;
                WITH RECURSIVE log(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM log WHERE n<120000)
                INSERT INTO messages(id,room,sender_id,sender_name,sent_at,body,size,status,reached,total)
                SELECT n,'lobby',printf('%064X',1+n%1200),'成员'||(1+n%1200),'2025-01-15 16:00:00+08:00',
                    CASE WHEN n%10000=0 THEN '年度采购合同'||n ELSE '这是第'||n||'条工作消息' END,0,0,0,0 FROM log;
                """;
            cmd.ExecuteNonQuery();
        }
        using var store = new ChatStore(directory);
        async Task<double> Measure(string term, int count)
        {
            var timer = Stopwatch.StartNew();
            var page = await store.SearchAsync(ChatNode.Lobby, term, HistoryKind.All, null, null, 50, default);
            var elapsed = timer.Elapsed.TotalMilliseconds;
            if (page.HasMore || page.Items.Count != count || page.Items.Any(m => !m.Text.Contains(term)))
                throw new InvalidOperationException($"检索 {term} 时存在遗漏或无关消息");
            return elapsed;
        }
        var first = new List<double>();
        var refined = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            first.Add(await Measure("年度采购", 12));
            refined.Add(await Measure("年度采购合同", 12));
            refined.Add(await Measure("年度采购合同1", 4));
            refined.Add(await Measure("年度采购合同12", 1));
        }
        Console.WriteLine($"12 万条消息、1200 个备注，首次搜索中位数 {first.Order().ElementAt(2):F1} ms，" +
            $"连续细化中位数 {refined.Order().ElementAt(7):F1} ms，15 次细化共 {refined.Sum():F1} ms");
    }
}

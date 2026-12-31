using System.Runtime.CompilerServices;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

public static class StorageTests
{
    public static void Run(string directory)
    {
        var first = new ChatMessage("1", "大厅", "a", "小林", DateTimeOffset.Now, "文件",
            "设计图.png", 5_000_000_000, "设计图.png", new Delivery(DeliveryState.Sending));
        // Same wire ID, different sender and an earlier timestamp.
        var second = new ChatMessage("1", "大厅", "b", "小吴", DateTimeOffset.UtcNow.AddDays(-1), "收到 👍");
        var direct = second with { Id = "2", Room = "b" };
        var friend = new Contact("b", "小吴", Relationship.Friend);

        using (var store = new ChatStore(directory))
        {
            Check(store.Name is null && store.Contacts().Count == 0 && store.Conversations().Count == 0);
            store.Name = "小林";
            store.SaveContact(friend with { Relation = Relationship.Incoming });
            store.SaveContact(friend);

            Check(store.Append(first, false));
            Check(!store.Append(first, true));
            Check(store.Conversations().Single().Unread == 0);
            Check(store.Append(second, true));
            Check(store.Append(direct, true));
            Check(!store.Append(second with { Room = "elsewhere" }, true));
            Check(store.Messages("大厅").SequenceEqual([first, second]));
            Check(store.Messages("大厅", 1).Single() == second);
            Check(store.Messages("大厅", 1, "1", "b").Single() == first);
            Check(store.Messages("大厅", 1, "1", "a").Count == 0);
            Check(store.Messages("大厅", 1, "missing").Count == 0);
            Check(store.Conversations().First() == new Conversation(direct, 1));
            Check(store.Conversations().Last() == new Conversation(second, 1));

            var delivered = new Delivery(DeliveryState.Delivered, 2, 3);
            store.Update("a", "1", delivered);
            Check(store.Messages("大厅").First() == first with { Delivery = delivered });
            Check(store.Messages("大厅").Last() == second);
            store.MarkRead("大厅");
        }

        using var reopened = new ChatStore(directory);
        Check(reopened.Name == "小林");
        Check(reopened.Contacts().Single() == friend);
        Check(reopened.Conversations().Last() == new Conversation(second, 0));
        reopened.ClearHistory("大厅");
        Check(reopened.Messages("大厅").Count == 0);
        Check(reopened.Conversations().Single() == new Conversation(direct, 1));

        Parallel.For(0, 48, i =>
        {
            var item = second with { Id = $"thread-{i}" };
            Check(reopened.Append(item, true));
            Check(!reopened.Append(item, true));
        });
        Check(reopened.Conversations().First().Unread == 48);
        var page = reopened.Messages("大厅", 30);
        Check(page.Count == 30);
        Check(reopened.Messages("大厅", 30, page[0].Id).Count == 18);
        VerifySnapshots(Path.Combine(directory, "snapshots"));
        VerifyRoomSwitches(Path.Combine(directory, "switches"));
        VerifyRecovery(Path.Combine(directory, "recovery"));
        VerifyHistoryAsync(Path.Combine(directory, "history")).GetAwaiter().GetResult();
        VerifyMissesAsync(Path.Combine(directory, "misses")).GetAwaiter().GetResult();
    }

    private static async Task VerifyMissesAsync(string directory)
    {
        using var store = new ChatStore(directory);
        var original = new ChatMessage("one", "a", "sender", "中文名字", DateTimeOffset.UtcNow, "正文 abc_%~");
        var other = original with { Room = "b", SenderId = "other", Text = "新关键词" };
        Check(store.Append(original, false) && store.Append(other, true));
        Task<HistoryPage> Search(string text, string room = "a", HistoryKind kind = HistoryKind.All) =>
            store.SearchAsync(room, text, kind, null, null, 3, default);
        Check((await Search("abc_%~", kind: HistoryKind.Audio)).Items.Count == 0);
        Check((await Search("ABC_%~")).Items.Single() == original);
        Check((await Search("关键词")).Items.Count == 0 && (await Search("新关键词")).Items.Count == 0);
        Check((await Search("新关键词", "b")).Items.Single() == other);
        var older = original with { Id = "two", Text = "新关键词", Time = original.Time.AddYears(-1) };
        Check(store.Append(older, true) && (await Search("新关键词")).Items.Single() == older);
        Check((await Search("同刻")).Items.Count == 0);
        var same = older with { Id = "three", Text = "同刻抵达" };
        Check(store.Append(same, true) && (await Search("同刻抵达")).Items.Single() == same);

        Check((await Search("外部")).Items.Count == 0);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "chat.db"), Pooling = false
        }.ToString()))
        {
            db.Open();
            using var edit = db.CreateCommand();
            edit.CommandText = "UPDATE messages SET body='外部改动' WHERE room='a' AND id='one'";
            Check(edit.ExecuteNonQuery() == 1);
        }
        Check((await Search("外部改动")).Items.Single() == original with { Text = "外部改动" });
        Check((await Search("清空后")).Items.Count == 0);
        store.ClearHistory("a");
        var reset = original with { Text = "清空后出现" };
        Check(store.Append(reset, true) && store.Append(original with { Id = "reuse" }, false));
        // The last sequence number now equals the old upper bound again.
        Check((await Search("清空后出现")).Items.Single() == reset);
        Check((await Search("外部改动")).Items.Count == 0);

        // A complete positive match can narrow the next query but must include
        // arrivals and read the current delivery status, even with an older timestamp.
        var incoming = reset with { Id = "later", Time = reset.Time.AddDays(-1) };
        Check((await Search("清空")).Items.Count == 1 && store.Append(incoming, true));
        var saved = new Delivery(DeliveryState.Saved);
        store.Update(reset.SenderId, reset.Id, saved, "saved.txt");
        Check((await Search("清空后")).Items.SequenceEqual([incoming, reset with { Delivery = saved, LocalPath = "saved.txt" }]));
        Check((await Search("清空后出现")).Items.Count == 2);
        using (var external = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "chat.db"), Pooling = false }.ToString()))
        {
            external.Open();
            using var change = external.CreateCommand();
            change.CommandText = "UPDATE messages SET body='清空后出现三' WHERE room='a' AND id='reuse'";
            Check(change.ExecuteNonQuery() == 1);
        }
        Check((await Search("清空后出现三")).Items.Single().Id == "reuse");
        // Truncation must never turn a partial page into the entire candidate set.
        for (int i = 0; i < 5; i++)
            Check(store.Append(reset with { Id = "f" + i, Text = i == 0 ? "短语目标" : "短语" }, false));
        Check((await Search("短语")).HasMore);
        Check((await Search("短语目标")).Items.Single().Id == "f0");
        store.ClearHistory("a");
        Check(store.Append(reset with { Id = "new", Text = "短语目标新" }, false));
        Check((await Search("短语目标新")).Items.Single().Id == "new");
    }

    private static async Task VerifyHistoryAsync(string directory)
    {
        var day = new DateOnly(2024, 2, 29);
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
        var end = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
        var text = new ChatMessage("same", "room", "a", "阿鸣", start.AddTicks(-1).ToOffset(TimeSpan.FromHours(14)),
            "先发的消息，进度 50%_~");
        var file = text with
        {
            SenderId = "b", SenderName = "小明", Time = start.ToOffset(TimeSpan.FromHours(-10)),
            Text = "", FileName = "报告.DOCX", Size = 750
        };
        var sound = file with { Id = "2", Time = end.AddTicks(-1), FileName = "Music.FlAc" };
        var clip = file with { Id = "3", FileName = "录像.WebM" };
        var photo = file with { Id = "4", FileName = "照片.JPEG" };
        var link = text with { Id = "5", Time = end, Text = "网站 HTTPS://example.com/doc" };
        var latest = text with { Id = "6", Time = start, Text = "更早的时间戳，最后插入" };
        var items = new[] { text, file, sound, clip, photo, link, latest };
        using (var seed = new ChatStore(directory))
        {
            foreach (var item in items) Check(seed.Append(item, true));
            Check(seed.Append(file with { Room = "other", Id = "different" }, false));
        }
        // Upgrade an existing database without changing the on-disk timestamp format.
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "chat.db"), Pooling = false
        }.ToString());
        db.Open();
        using var plan = db.CreateCommand();
        plan.CommandText = "DROP INDEX history_time; DROP INDEX history_files";
        plan.ExecuteNonQuery();
        using var store = new ChatStore(directory);
        IChatHistory history = store;
        var live = history.Messages("room");
        var recent = history.Conversations();
        Task<HistoryPage> Search(string query = "", HistoryKind kind = HistoryKind.All, DateOnly? date = null,
            ChatMessage? before = null, int limit = 50) =>
            history.SearchAsync("room", query, kind, date, before, limit, default);
        var first = await Search(limit: 3);
        Check(first.HasMore && first.Items.SequenceEqual([latest, link, photo]));
        var next = await Search(before: first.Items[^1], limit: 3);
        Check(next.HasMore && next.Items.SequenceEqual([clip, sound, file]));
        var tail = await Search(before: file, limit: 1);
        Check(!tail.HasMore && tail.Items.Single() == text);
        Check(!(await Search(before: text)).Items.Any());
        var newer = await history.NewerAsync("room", text, 2, default);
        Check(newer.HasMore && newer.Items.SequenceEqual([file, sound]));
        newer = await history.NewerAsync("room", photo, 2, default);
        Check(!newer.HasMore && newer.Items.SequenceEqual([link, latest]));
        Check((await Search("50%_~")).Items.Single() == text);
        Check((await Search("50%a")).Items.Count == 0 && (await Search("_")).Items.Single() == text);
        Check((await Search("小明")).Items.SequenceEqual([photo, clip, sound, file]));
        Check((await Search("报告.docx", HistoryKind.Files)).Items.Single() == file);
        Check((await Search(kind: HistoryKind.Files)).Items.Single() == file);
        Check((await Search(kind: HistoryKind.Media)).Items.SequenceEqual([photo, clip]));
        Check((await Search(kind: HistoryKind.Audio)).Items.Single() == sound);
        Check((await Search("ExAmPle", HistoryKind.Links)).Items.Single() == link);
        Check((await Search(date: day)).Items.SequenceEqual([latest, photo, clip, sound, file]));
        Check((await Search("小明", HistoryKind.Media, day, photo)).Items.Single() == clip);
        Check((await history.HistoryDaysAsync("room", 2024, 2, default)).SetEquals([28, 29]));
        Check((await history.HistoryDaysAsync("room", 2024, 3, default)).SetEquals([1]));
        Check((await history.HistoryDaysAsync("other", 2024, 2, default)).SetEquals([29]));
        Check(await history.LocateAsync("other", file, default) == null);
        Check(ReferenceEquals(live, history.Messages("room")) && ReferenceEquals(recent, history.Conversations()));
        var saved = file with { Delivery = new Delivery(DeliveryState.Saved), LocalPath = "副本.docx" };
        store.Update(file.SenderId, file.Id, saved.Delivery, saved.LocalPath);
        Check(await history.LocateAsync("room", file, default) == saved && live[1] == file);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            await history.SearchAsync("room", "", HistoryKind.All, null, null, 1, stop.Token);
            throw new Exception("已取消的搜索不应返回结果");
        }
        catch (OperationCanceledException) { }
        store.ClearHistory("room");
        Check(store.Append(text with { Id = "new" }, false));
        Check(await history.LocateAsync("room", file, default) == null);
        Check((await Search(before: file)).Items.Count == 0);
        Check((await history.NewerAsync("room", file, 2, default)).Items.Count == 0);
        Check((await history.HistoryDaysAsync("room", 2024, 3, default)).Count == 0);
        // Refresh this observer's schema after the store recreated both indexes.
        plan.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('history_time','history_files')";
        Check(plan.ExecuteScalar() is 2L);
        plan.CommandText = "EXPLAIN QUERY PLAN " + ChatStore.HistoryDaySql;
        plan.Parameters.AddWithValue("$room", "room");
        plan.Parameters.AddWithValue("$start", start.ToUnixTimeSeconds());
        plan.Parameters.AddWithValue("$end", end.ToUnixTimeSeconds());
        using var steps = plan.ExecuteReader();
        bool indexed = false;
        while (steps.Read()) indexed |= steps.GetString(3).Contains("history_time", StringComparison.Ordinal);
        Check(indexed);
    }

    private static void VerifyRoomSwitches(string directory)
    {
        using var store = new ChatStore(directory);
        var a = new ChatMessage("1", "a", "a", "甲", DateTimeOffset.UtcNow, "", "资料.pdf", 120);
        var b = a with { Room = "b", SenderId = "b" };
        Check(store.Append(a, true) && store.Append(b, false));
        var first = store.Messages("a", 2);
        var second = store.Messages("b", 2);
        Check(ReferenceEquals(first, store.Messages("a", 2)));
        Check(ReferenceEquals(second, store.Messages("b", 2)));

        // Append and finish a download in the background room, with a duplicate
        // wire ID in the foreground. Previously returned snapshots stay immutable.
        var next = a with { Id = "2", Text = "下一条", FileName = null, Size = 0 };
        Check(store.Append(next, true));
        var saved = a with { LocalPath = "资料.pdf", Delivery = new(DeliveryState.Saved) };
        store.Update(a.SenderId, a.Id, saved.Delivery, saved.LocalPath);
        Check(store.Messages("a", 2).SequenceEqual([saved, next]) && first.Single() == a);
        Check(ReferenceEquals(second, store.Messages("b", 2)) && second.Single() == b);
        Check(store.Messages("a", 1, next.Id, next.SenderId).Single() == saved);
        Check(ReferenceEquals(second, store.Messages("b", 2)));
        Check(store.Messages("a", 1).Single() == next);
        store.ClearHistory("a");
        Check(store.Messages("a", 1).Count == 0 && ReferenceEquals(second, store.Messages("b", 2)));

        // The combined capacity is bounded even for pages that are not full yet.
        // Re-reading b makes it more recent than c when the next page needs space.
        var c = b with { Room = "c", SenderId = "c" };
        Check(store.Append(c, false));
        var old = store.Messages("c", 250);
        Check(ReferenceEquals(second, store.Messages("b", 2)));
        store.Messages("d", 250);
        Check(ReferenceEquals(second, store.Messages("b", 2)));
        var reloaded = store.Messages("c", 250);
        Check(!ReferenceEquals(old, reloaded) && reloaded.Single() == c);
    }

    private static void VerifyRecovery(string directory)
    {
        var sent = new ChatMessage("1", "room", "me", "本机", DateTimeOffset.UtcNow, "已发送",
            Delivery: new Delivery(DeliveryState.Delivered, 1, 1));
        var pending = sent with { Id = "2", Text = "仍在发送", Delivery = new(DeliveryState.Sending) };
        using (var seed = new ChatStore(directory))
        {
            seed.Name = "本机";
            Check(seed.Append(sent, false) && seed.Append(pending, false));
        }
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "chat.db"), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        // Simulate an existing database created before the recovery index was added.
        command.CommandText = "DROP INDEX pending_sends";
        command.ExecuteNonQuery();
        for (int round = 0; round < 2; round++)
        {
            using var store = new ChatStore(directory);
            Check(store.Messages("room").SequenceEqual([sent, pending with { Delivery = new(DeliveryState.Unconfirmed) }]));
            Check(store.Conversations().Single().Last.Delivery.State == DeliveryState.Unconfirmed);
            command.CommandText = "PRAGMA data_version";
            var before = command.ExecuteScalar();
            store.Name = "本机";
            Check(Equals(command.ExecuteScalar(), before));
            if (round == 0)
            {
                store.Name = "新昵称";
                Check(!Equals(command.ExecuteScalar(), before));
                store.Name = "本机";
            }
        }
        // Refresh the observer connection's schema after another connection recreated the index.
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'pending_sends'";
        Check(command.ExecuteScalar() is 1L);
        command.CommandText = "EXPLAIN QUERY PLAN " + ChatStore.RecoverPendingSql;
        command.Parameters.AddWithValue("$unknown", (int)DeliveryState.Unconfirmed);
        using var plan = command.ExecuteReader();
        var steps = new List<string>();
        while (plan.Read()) steps.Add(plan.GetString(3));
        Console.WriteLine("Recovery query plan: " + string.Join(" / ", steps));
        Check(steps.Any(step => step.Contains("pending_sends", StringComparison.Ordinal)));
    }

    private static void VerifySnapshots(string directory)
    {
        using var store = new ChatStore(directory);
        var contacts = store.Contacts();
        store.SaveContact(new Contact("a", "小林", Relationship.Friend));
        Check(contacts.Count == 0 && store.Contacts().Count == 1);
        Check(ReferenceEquals(store.Contacts(), store.Contacts()));
        var first = new ChatMessage("1", "a", "a", "小林", DateTimeOffset.UtcNow, "第一条");
        var second = first with { Id = "2", Text = "第二条" };
        var third = first with { Id = "3", Text = "", FileName = "资料.pdf" };
        var blank = store.Messages("a", 2);
        store.Append(first, true);
        store.Append(second, true);
        var page = store.Messages("a", 2);
        var sidebar = store.Conversations();
        Check(blank.Count == 0 && page.SequenceEqual([first, second]));
        Check(ReferenceEquals(page, store.Messages("a", 2)) && ReferenceEquals(sidebar, store.Conversations()));

        store.Append(first with { Room = "b", SenderId = "b" }, true);
        Check(store.Conversations()[0].Last.Room == "b");
        Check(ReferenceEquals(page, store.Messages("a", 2)));
        store.Append(third, true);
        Check(!store.Append(third, true));
        Check(store.Conversations()[0] == new Conversation(third, 3));
        Check(store.Messages("a", 2).SequenceEqual([second, third]));
        Check(store.Messages("a", 2, "2", "a").Single() == first);
        Check(store.Messages("a", 2).SequenceEqual([second, third]));
        var saved = new Delivery(DeliveryState.Saved);
        store.Update("a", "3", saved, "file.pdf");
        store.MarkRead("a");
        var latest = third with { Delivery = saved, LocalPath = "file.pdf" };
        Check(store.FindMessage("a", "3") == latest);
        Check(store.Messages("a", 2)[^1] == latest);
        Check(store.Conversations()[0] == new Conversation(latest, 0));
        Check(page.SequenceEqual([first, second]) && sidebar.Single() == new Conversation(second, 2));
        store.ClearHistory("a");
        Check(store.Messages("a", 2).Count == 0 && store.FindMessage("a", "3") == null);
        Check(store.Conversations().Single().Last.Room == "b");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException($"ChatStore assertion failed: {expression}");
    }
}

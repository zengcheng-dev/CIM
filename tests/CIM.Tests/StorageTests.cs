using System.Runtime.CompilerServices;
using CIM.Core;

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

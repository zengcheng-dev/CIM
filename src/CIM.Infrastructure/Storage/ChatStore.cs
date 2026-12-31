using System.Collections.Immutable;
using System.Text.Json;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Infrastructure;

public sealed partial class ChatStore : IChatStore
{
    private readonly Lock _gate = new();
    private readonly SqliteConnection _db;
    // Each profile has one writer. Publish immutable snapshots only after successful SQL writes.
    private IReadOnlyList<Contact>? _contacts;
    private ImmutableList<Conversation>? _recent;
    // Share the previous single-page row budget between recently viewed rooms.
    // Reserve each page's full limit so future appends cannot exceed the budget.
    private const int MaxPageRows = 500;
    private const int MaxRooms = 6;
    private sealed record Page(string Room, int Limit, ImmutableList<ChatMessage> Items);
    private readonly List<Page> _pages = new(MaxRooms);
    public string FilesDirectory { get; }

    static ChatStore()
    {
        // The Android linker cannot infer Microsoft.Data.Sqlite's reflective provider load.
        if (OperatingSystem.IsAndroid()) SQLitePCL.Batteries_V2.Init();
    }

    // Keep the predicate identical to the partial index, including on older SQLite engines.
    private const int Sending = (int)DeliveryState.Sending;
    internal static readonly string RecoverPendingSql =
        $"UPDATE messages SET status = $unknown WHERE status = {Sending}";

    public ChatStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        FilesDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "Files");
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Path.GetFullPath(dataDirectory), "chat.db"),
            Pooling = false
        };
        _db = new SqliteConnection(connection.ToString());
        connection.Mode = SqliteOpenMode.ReadOnly;
        connection.DefaultTimeout = 2;
        _historyConnection = connection.ToString();

        try
        {
            _db.Open();
            using var init = Command($"""
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;
                CREATE TABLE IF NOT EXISTS profile (
                    id INTEGER PRIMARY KEY CHECK (id = 1), name TEXT
                );
                CREATE TABLE IF NOT EXISTS contacts (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, relation INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS room_settings (
                    room TEXT PRIMARY KEY, pinned INTEGER NOT NULL, muted INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS remarks (
                    id TEXT PRIMARY KEY, remark TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS avatars (
                    id TEXT PRIMARY KEY, jpeg BLOB NOT NULL CHECK(length(jpeg) BETWEEN 1 AND 24576)
                );
                CREATE TABLE IF NOT EXISTS messages (
                    seq INTEGER PRIMARY KEY,
                    id TEXT NOT NULL, room TEXT NOT NULL,
                    sender_id TEXT NOT NULL, sender_name TEXT NOT NULL,
                    sent_at TEXT NOT NULL, body TEXT NOT NULL,
                    file_name TEXT, size INTEGER NOT NULL, local_path TEXT, status INTEGER NOT NULL,
                    reached INTEGER NOT NULL, total INTEGER NOT NULL,
                    UNIQUE (sender_id, id)
                );
                CREATE INDEX IF NOT EXISTS history ON messages(room, seq);
                CREATE INDEX IF NOT EXISTS history_time ON messages(room, {HistoryTime});
                CREATE INDEX IF NOT EXISTS history_files ON messages(room, seq) WHERE file_name IS NOT NULL;
                CREATE INDEX IF NOT EXISTS cursor_id ON messages(room, id);
                CREATE INDEX IF NOT EXISTS pending_sends ON messages(status) WHERE status = {Sending};
                CREATE TABLE IF NOT EXISTS rooms (
                    room TEXT PRIMARY KEY, latest INTEGER NOT NULL, unread INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS chat_groups (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, owner_id TEXT NOT NULL, members TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS file_offers (
                    owner TEXT NOT NULL, message_id TEXT NOT NULL, recipient TEXT NOT NULL,
                    digest TEXT NOT NULL, modified INTEGER NOT NULL,
                    PRIMARY KEY (owner, message_id, recipient),
                    FOREIGN KEY (owner, message_id) REFERENCES messages(sender_id, id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS pending_receives (
                    sender TEXT NOT NULL, message_id TEXT NOT NULL, receiver TEXT NOT NULL,
                    attempts INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (sender, message_id, receiver),
                    FOREIGN KEY (sender, message_id) REFERENCES messages(sender_id, id) ON DELETE CASCADE
                );
                CREATE TRIGGER IF NOT EXISTS finish_receive AFTER UPDATE OF local_path ON messages
                WHEN NEW.local_path IS NOT NULL AND OLD.local_path IS NULL
                BEGIN
                    DELETE FROM pending_receives WHERE sender = NEW.sender_id AND message_id = NEW.id;
                END;
                """);
            init.ExecuteNonQuery();
            using var recover = Command(RecoverPendingSql, ("$unknown", (int)DeliveryState.Unconfirmed));
            recover.ExecuteNonQuery();
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    public string? Name
    {
        get
        {
            lock (_gate)
            {
                using var query = Command("SELECT name FROM profile WHERE id = 1");
                return query.ExecuteScalar() as string;
            }
        }
        set
        {
            lock (_gate)
            {
                using var save = Command("""
                    INSERT INTO profile(id, name) VALUES (1, $name)
                    ON CONFLICT(id) DO UPDATE SET name = excluded.name WHERE name IS NOT excluded.name
                    """, ("$name", value));
                save.ExecuteNonQuery();
            }
        }
    }

    public IReadOnlyList<Contact> Contacts()
    {
        lock (_gate)
        {
            if (_contacts != null) return _contacts;
            using var query = Command("SELECT id, name, relation FROM contacts ORDER BY name, id");
            using var reader = query.ExecuteReader();
            var contacts = new List<Contact>();
            while (reader.Read())
                contacts.Add(new Contact(reader.GetString(0), reader.GetString(1), (Relationship)reader.GetInt32(2)));
            return _contacts = contacts.AsReadOnly();
        }
    }

    public void SaveContact(Contact contact)
    {
        lock (_gate)
        {
            using var save = Command("""
                INSERT INTO contacts(id, name, relation) VALUES($id, $name, $relation)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, relation = excluded.relation
                """, ("$id", contact.Id), ("$name", contact.Name), ("$relation", (int)contact.Relation));
            save.ExecuteNonQuery();
            _contacts = null;
        }
    }

    public IReadOnlyList<ChatGroup> Groups()
    {
        lock (_gate)
        {
            using var query = Command("SELECT id, name, owner_id, members FROM chat_groups ORDER BY name, id");
            using var reader = query.ExecuteReader();
            var groups = new List<ChatGroup>();
            while (reader.Read())
            {
                var members = JsonSerializer.Deserialize<Contact[]>(reader.GetString(3)) ?? [];
                groups.Add(new ChatGroup(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    Array.AsReadOnly(members)));
            }
            return groups;
        }
    }

    public void SaveGroup(ChatGroup group)
    {
        lock (_gate)
        {
            using var save = Command("""
                INSERT INTO chat_groups(id, name, owner_id, members) VALUES($id, $name, $owner, $members)
                """, ("$id", group.Id), ("$name", group.Name), ("$owner", group.OwnerId),
                ("$members", JsonSerializer.Serialize(group.Members)));
            save.ExecuteNonQuery();
        }
    }

    public bool Append(ChatMessage message, bool unread, IReadOnlyCollection<string>? recipients = null,
        string? digest = null, string? pendingReceiver = null)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var insert = Command("""
                INSERT INTO messages(id, room, sender_id, sender_name, sent_at, body, file_name, size, local_path, status, reached, total)
                VALUES($id, $room, $sender, $name, $time, $text, $file, $size, $path, $status, $reached, $total)
                ON CONFLICT(sender_id, id) DO NOTHING
                """, ("$id", message.Id), ("$room", message.Room), ("$sender", message.SenderId),
                ("$name", message.SenderName), ("$time", message.Time), ("$text", message.Text),
                ("$file", message.FileName), ("$size", message.Size), ("$path", message.LocalPath),
                ("$status", (int)message.Delivery.State), ("$reached", message.Delivery.Reached), ("$total", message.Delivery.Total));
            insert.Transaction = transaction;
            if (insert.ExecuteNonQuery() == 0)
                return false;

            // Keep the sidebar query proportional to the number of rooms, even for long histories.
            using var update = Command("""
                INSERT INTO rooms(room, latest, unread) VALUES($room, last_insert_rowid(), $unread)
                ON CONFLICT(room) DO UPDATE SET latest = excluded.latest, unread = rooms.unread + excluded.unread
                """, ("$room", message.Room), ("$unread", unread));
            update.Transaction = transaction;
            update.ExecuteNonQuery();
            if (pendingReceiver != null)
            {
                // Committing the queue entry and the invitation together closes the crash window before the ACK.
                using var track = Command("""
                    INSERT INTO pending_receives(sender, message_id, receiver) VALUES($sender, $id, $receiver)
                    """, ("$sender", message.SenderId), ("$id", message.Id), ("$receiver", pendingReceiver));
                track.Transaction = transaction;
                track.ExecuteNonQuery();
            }
            if (recipients != null)
            {
                // Commit file access grants together with the outbound message. Clearing it revokes them.
                using var grant = Command("""
                    INSERT INTO file_offers(owner, message_id, recipient, digest, modified)
                    VALUES($sender, $id, $recipient, $digest, $modified)
                    """, ("$sender", message.SenderId), ("$id", message.Id), ("$digest", digest),
                    ("$modified", File.GetLastWriteTimeUtc(message.LocalPath!).Ticks));
                grant.Transaction = transaction;
                var target = grant.Parameters.Add("$recipient", SqliteType.Text);
                foreach (var recipient in recipients)
                {
                    target.Value = recipient;
                    grant.ExecuteNonQuery();
                }
            }
            transaction.Commit();
            RecordAppend(message, unread);
            return true;
        }
    }

    private void RecordAppend(ChatMessage message, bool unread)
    {
        if (_recent != null)
        {
            var index = _recent.FindIndex(c => c.Last.Room == message.Room);
            int count = index >= 0 ? _recent[index].Unread : 0;
            var entry = new Conversation(message, count + (unread ? 1 : 0));
            if (index > 0) _recent = _recent.RemoveAt(index);
            _recent = index == 0 ? _recent.SetItem(0, entry) : _recent.Insert(0, entry);
        }
        var slot = PageIndex(message.Room);
        if (slot >= 0)
        {
            var page = _pages[slot];
            var items = page.Items;
            if (items.Count == page.Limit) items = items.RemoveAt(0);
            _pages[slot] = page with { Items = items.Add(message) };
        }
    }

    public FileOffer? FindOffer(string owner, string messageId, string recipient)
    {
        lock (_gate)
        {
            using var query = Command("""
                SELECT m.local_path, m.size, f.digest, f.modified FROM file_offers f
                JOIN messages m ON m.sender_id = f.owner AND m.id = f.message_id
                WHERE f.owner = $owner AND f.message_id = $id AND f.recipient = $recipient
                """, ("$owner", owner), ("$id", messageId), ("$recipient", recipient));
            using var reader = query.ExecuteReader();
            return reader.Read() ? new FileOffer(reader.GetString(0), reader.GetInt64(1),
                reader.GetString(2), reader.GetInt64(3)) : null;
        }
    }

    private const string MessageColumns = """
        m.id, m.room, m.sender_id, m.sender_name, m.sent_at, m.body, m.file_name, m.size, m.local_path, m.status, m.reached, m.total
        """;

    private static ChatMessage ReadMessage(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
        row.GetDateTimeOffset(4), row.GetString(5), row.IsDBNull(6) ? null : row.GetString(6),
        row.GetInt64(7), row.IsDBNull(8) ? null : row.GetString(8),
        new Delivery((DeliveryState)row.GetInt32(9), row.GetInt32(10), row.GetInt32(11)));

    public IReadOnlyList<(ChatMessage Message, int Attempts)> PendingReceives(string receiver, int limit)
    {
        lock (_gate)
        {
            // Never infer intent from an empty path. Old and explicitly cancelled offers have no marker.
            using var query = Command($"""
                SELECT {MessageColumns}, p.attempts FROM pending_receives p
                JOIN messages m ON m.sender_id = p.sender AND m.id = p.message_id
                WHERE p.receiver = $receiver AND p.sender <> $receiver AND m.local_path IS NULL
                    AND m.file_name IS NOT NULL AND m.status = $received
                ORDER BY p.rowid LIMIT $limit
                """, ("$receiver", receiver), ("$received", (int)DeliveryState.Received), ("$limit", Math.Max(0, limit)));
            using var reader = query.ExecuteReader();
            var pending = new List<(ChatMessage, int)>();
            while (reader.Read()) pending.Add((ReadMessage(reader), reader.GetInt32(12)));
            return pending;
        }
    }

    public void TrackReceive(string receiver, ChatMessage message, int? attempts)
    {
        lock (_gate)
        {
            using var change = Command(attempts == null
                ? "DELETE FROM pending_receives WHERE sender = $sender AND message_id = $id AND receiver = $receiver"
                : """
                  INSERT INTO pending_receives(sender, message_id, receiver, attempts)
                  VALUES($sender, $id, $receiver, $attempts)
                  ON CONFLICT(sender, message_id, receiver) DO UPDATE SET attempts = excluded.attempts
                  """, ("$sender", message.SenderId), ("$id", message.Id), ("$receiver", receiver));
            if (attempts != null) change.Parameters.AddWithValue("$attempts", attempts.Value);
            change.ExecuteNonQuery();
        }
    }

    public ChatMessage? FindMessage(string senderId, string id)
    {
        lock (_gate)
        {
            // A freshly received invitation normally already heads the sidebar.
            if (_recent is { Count: > 0 } && _recent[0].Last is var last && last.SenderId == senderId && last.Id == id)
                return last;
            using var query = Command($"""
                SELECT {MessageColumns} FROM messages m WHERE sender_id = $sender AND id = $id
                """, ("$sender", senderId), ("$id", id));
            using var reader = query.ExecuteReader();
            return reader.Read() ? ReadMessage(reader) : null;
        }
    }

    private int PageIndex(string room)
    {
        for (int i = 0; i < _pages.Count; i++)
            if (_pages[i].Room == room) return i;
        return -1;
    }

    // Local insertion order is stable even when peers' clocks disagree.
    public IReadOnlyList<ChatMessage> Messages(string room, int limit = 100, string? beforeId = null,
        string? beforeSenderId = null)
    {
        lock (_gate)
        {
            limit = Math.Clamp(limit, 0, MaxPageRows);
            if (limit == 0) return Array.Empty<ChatMessage>();
            // Historical cursor reads always use the index and do not displace a live page.
            var slot = beforeId == null ? PageIndex(room) : -1;
            if (slot >= 0 && _pages[slot].Limit == limit)
            {
                var page = _pages[slot];
                if (slot > 0)
                {
                    _pages.RemoveAt(slot);
                    _pages.Insert(0, page);
                }
                return page.Items;
            }
            using var query = Command($"""
                SELECT {MessageColumns} FROM messages m
                WHERE m.room = $room AND m.seq < CASE WHEN $before IS NULL THEN $end ELSE (
                    SELECT MAX(seq) FROM messages WHERE room = $room AND id = $before
                    AND ($sender IS NULL OR sender_id = $sender)
                ) END
                ORDER BY m.seq DESC LIMIT $limit
                """, ("$room", room), ("$before", beforeId), ("$sender", beforeSenderId),
                ("$end", long.MaxValue), ("$limit", limit));
            using var reader = query.ExecuteReader();
            var messages = new List<ChatMessage>();
            while (reader.Read())
                messages.Add(ReadMessage(reader));
            messages.Reverse();
            if (beforeId != null) return messages;
            if (slot >= 0) _pages.RemoveAt(slot);
            while (_pages.Count >= MaxRooms || limit + _pages.Sum(p => p.Limit) > MaxPageRows)
                _pages.RemoveAt(_pages.Count - 1);
            var items = messages.ToImmutableList();
            _pages.Insert(0, new Page(room, limit, items));
            return items;
        }
    }

    public IReadOnlyList<Conversation> Conversations()
    {
        lock (_gate)
        {
            if (_recent != null) return _recent;
            using var query = Command($"""
                SELECT {MessageColumns}, r.unread FROM rooms r
                JOIN messages m ON m.seq = r.latest ORDER BY r.latest DESC
                """);
            using var reader = query.ExecuteReader();
            var rooms = new List<Conversation>();
            while (reader.Read())
                rooms.Add(new Conversation(ReadMessage(reader), reader.GetInt32(12)));
            return _recent = rooms.ToImmutableList();
        }
    }

    public void MarkRead(string room)
    {
        lock (_gate)
        {
            int index = _recent?.FindIndex(c => c.Last.Room == room) ?? -1;
            if (_recent != null && (index < 0 || _recent[index].Unread == 0)) return;
            using var mark = Command("UPDATE rooms SET unread = 0 WHERE room = $room AND unread > 0", ("$room", room));
            mark.ExecuteNonQuery();
            if (_recent != null) _recent = _recent.SetItem(index, _recent[index] with { Unread = 0 });
        }
    }

    public void Update(string senderId, string id, Delivery delivery, string? localPath = null)
    {
        lock (_gate)
        {
            using var update = Command("""
                UPDATE messages SET status = $status, reached = $reached, total = $total, local_path = COALESCE($path, local_path)
                WHERE sender_id = $sender AND id = $id
                """, ("$status", (int)delivery.State), ("$reached", delivery.Reached), ("$total", delivery.Total),
                ("$path", localPath), ("$sender", senderId), ("$id", id));
            if (update.ExecuteNonQuery() == 0) return;

            bool Match(ChatMessage item) => item.SenderId == senderId && item.Id == id;
            ChatMessage Updated(ChatMessage item) => item with { Delivery = delivery, LocalPath = localPath ?? item.LocalPath };
            if (_recent != null)
            {
                int index = _recent.FindIndex(c => Match(c.Last));
                if (index >= 0)
                    _recent = _recent.SetItem(index, _recent[index] with { Last = Updated(_recent[index].Last) });
            }
            for (int i = 0; i < _pages.Count; i++)
            {
                var page = _pages[i];
                int index = page.Items.FindLastIndex(Match);
                if (index < 0) continue;
                _pages[i] = page with { Items = page.Items.SetItem(index, Updated(page.Items[index])) };
                break; // (sender_id, id) is unique across all rooms.
            }
        }
    }

    public void ClearHistory(string room)
    {
        lock (_gate)
        {
            using var transaction = _db.BeginTransaction();
            using var clear = Command("""
                DELETE FROM messages WHERE room = $room;
                DELETE FROM rooms WHERE room = $room;
                """, ("$room", room));
            clear.Transaction = transaction;
            clear.ExecuteNonQuery();
            transaction.Commit();
            Interlocked.Increment(ref _historyGeneration);
            Volatile.Write(ref _lastSearch, null);
            _pages.RemoveAll(p => p.Room == room);
            if (_recent != null) _recent = _recent.RemoveAll(c => c.Last.Room == room);
        }
    }

    private SqliteCommand Command(string sql, params (string Key, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    public void Dispose()
    {
        _historyStop.Cancel();
        Volatile.Write(ref _lastSearch, null);
        lock (_gate)
        {
            _contacts = null;
            _recent = null;
            _pages.Clear();
            _db.Dispose();
        }
    }
}

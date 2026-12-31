using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Infrastructure;

public sealed partial class ChatStore
{
    // Microsoft.Data.Sqlite stores DateTimeOffset as ISO text with an explicit offset.
    // Drop fractional seconds before indexing to avoid SQLite rounding 23:59:59.9999999
    // into tomorrow. UTC seconds remain valid if the user changes local time zones.
    private const string HistoryTime = """
        unixepoch(substr(sent_at, 1, 19) || CASE WHEN substr(sent_at, -6, 1) IN ('+', '-')
        THEN substr(sent_at, -6) ELSE '' END)
        """;
    private const string DayRange = $"{HistoryTime} >= $start AND {HistoryTime} < $end";
    internal const string HistoryDaySql = $"SELECT EXISTS(SELECT 1 FROM messages WHERE room = $room AND {DayRange})";
    private const string Media = """
        (lower(substr(m.file_name, -4)) IN ('.jpg','.png','.gif','.bmp','.mp4','.mov','.m4v','.mkv','.avi','.3gp')
         OR lower(substr(m.file_name, -5)) IN ('.jpeg','.webp','.heic','.heif','.webm'))
        """;
    private const string Audio = """
        (lower(substr(m.file_name, -4)) IN ('.mp3','.wav','.m4a','.aac','.ogg','.wma')
         OR lower(substr(m.file_name, -5)) IN ('.flac','.opus'))
        """;

    private readonly string _historyConnection;
    private readonly SemaphoreSlim _historySlots = new(2);
    private readonly CancellationTokenSource _historyStop = new();
    private long _historyGeneration;
    // Keep one complete set of matches (at most one page of sequence IDs). No
    // message bodies or mutable delivery data are retained. A partial page is
    // never a valid basis for narrowing a query.
    private sealed record CompleteSearch(string Room, string Term, long Through, long Generation,
        long ExternalVersion, long[] Matches);
    private CompleteSearch? _lastSearch;

    private long? ExternalVersion()
    {
        // data_version must be compared on the same connection. Our own appends do not
        // change it, but an external edit of an existing row must invalidate a cached search.
        if (!_gate.TryEnter()) return null; // Bypass the shortcut instead of waiting behind a writer.
        try
        {
            _historyStop.Token.ThrowIfCancellationRequested();
            using var query = Command("PRAGMA data_version");
            return (long)query.ExecuteScalar()!;
        }
        finally { _gate.Exit(); }
    }

    // Separate read-only WAL connections keep scans off the UI thread and the writer's lock.
    // SQLite runs synchronous statements, so cancellation must also stop the native scan.
    private async Task<T> ReadHistoryAsync<T>(Func<SqliteConnection, T> read, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _historyStop.Token);
        var ct = stop.Token;
        await _historySlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var db = new SqliteConnection(_historyConnection);
                db.Open();
                // Let SQLite page in up to 64 MiB on demand for substring scans. This is
                // connection-local and SQLite ignores it on builds without mmap support.
                using var map = db.CreateCommand();
                map.CommandText = "PRAGMA mmap_size = 67108864";
                map.ExecuteScalar();
                SQLitePCL.raw.sqlite3_progress_handler(db.Handle!, 512,
                    static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, ct);
                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var generation = Volatile.Read(ref _historyGeneration);
                        var result = read(db);
                        ct.ThrowIfCancellationRequested();
                        // A WAL reader can outlive a successful clear. Discard its old snapshot.
                        if (generation == Volatile.Read(ref _historyGeneration)) return result;
                    }
                }
                catch (SqliteException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                finally { SQLitePCL.raw.sqlite3_progress_handler(db.Handle!, 0, null!, null!); }
            }, ct).ConfigureAwait(false);
        }
        finally { _historySlots.Release(); }
    }

    public Task<HistoryPage> SearchAsync(string room, string query, HistoryKind kind, DateOnly? day,
        ChatMessage? before, int limit, CancellationToken token) =>
        ReadHistoryAsync(db => ReadPage(db, room, before, limit, false, query.Trim(), kind, day), token);

    public Task<HistoryPage> NewerAsync(string room, ChatMessage after, int limit, CancellationToken token) =>
        ReadHistoryAsync(db => ReadPage(db, room, after, limit, true, "", HistoryKind.All, null), token);

    private HistoryPage ReadPage(SqliteConnection db, string room, ChatMessage? cursor, int limit,
        bool newer, string query, HistoryKind kind, DateOnly? day)
    {
        if (limit < 1 || cursor != null && cursor.Room != room || query.Length > 8000) return new([], false);
        limit = Math.Min(limit, MaxPageRows);
        using var command = db.CreateCommand();
        var where = new List<string> { "m.room = $room" };
        command.Parameters.AddWithValue("$room", room);
        var generation = Volatile.Read(ref _historyGeneration);
        CompleteSearch? scanned = null;
        bool byRowId = false;
        if (cursor == null && kind == HistoryKind.All && day == null && query.Length != 0 &&
            ExternalVersion() is long external)
        {
            // Sample before scanning. Concurrent appends can only make the bound conservative.
            // A clear can reuse sequence numbers and invalidates all prior bounds.
            using var latest = db.CreateCommand();
            latest.CommandText = "SELECT max(seq) FROM messages WHERE room = $room";
            latest.Parameters.AddWithValue("$room", room);
            if (latest.ExecuteScalar() is not long through) return new([], false);
            scanned = new CompleteSearch(room, query, through, generation, external, []);
            if (Volatile.Read(ref _lastSearch) is { } last && last.Generation == generation &&
                last.ExternalVersion == external && last.Room == room && last.Through <= through &&
                query.Contains(last.Term, StringComparison.Ordinal))
            {
                if (last.Matches.Length == 0)
                {
                    if (last.Through == through) return new([], false);
                    where.Add("m.seq > $through");
                    command.Parameters.AddWithValue("$through", last.Through);
                }
                else
                {
                    // Use primary-key lookups instead of filtering every row of the room index.
                    // Include arrivals since the previous scan, regardless of sender timestamps.
                    var keys = new string[last.Matches.Length];
                    for (int i = 0; i < keys.Length; i++)
                    {
                        keys[i] = "$hit" + i;
                        command.Parameters.AddWithValue(keys[i], last.Matches[i]);
                    }
                    string ids = string.Join(",", keys);
                    if (through > last.Through)
                    {
                        ids = $"SELECT seq FROM messages WHERE seq IN ({ids}) UNION ALL " +
                            "SELECT seq FROM messages WHERE room = $room AND seq > $through";
                        command.Parameters.AddWithValue("$through", last.Through);
                    }
                    where.Add($"m.seq IN ({ids})");
                    byRowId = true;
                }
            }
        }
        if (cursor != null)
        {
            where.Add($"""
                m.seq {(newer ? ">" : "<")} (SELECT seq FROM messages
                WHERE room = $room AND sender_id = $sender AND id = $id)
                """);
            command.Parameters.AddWithValue("$sender", cursor.SenderId);
            command.Parameters.AddWithValue("$id", cursor.Id);
        }
        if (day.HasValue)
        {
            where.Add(DayRange);
            command.Parameters.AddWithValue("$start", Midnight(day.Value));
            command.Parameters.AddWithValue("$end", EndOfDay(day.Value));
        }
        if (kind != HistoryKind.All)
        {
            where.Add(kind switch
            {
                HistoryKind.Files => $"m.file_name IS NOT NULL AND NOT {Media} AND NOT {Audio}",
                HistoryKind.Media => $"m.file_name IS NOT NULL AND {Media}",
                HistoryKind.Audio => $"m.file_name IS NOT NULL AND {Audio}",
                HistoryKind.Links => "(m.body LIKE '%https://%' OR m.body LIKE '%http://%' OR m.body LIKE '%www.%')",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            });
        }
        if (query.Length != 0 && !query.Any(char.IsAsciiLetter))
        {
            // SQLite LIKE folds only ASCII letters. Most Chinese queries can use
            // literal substring matching directly, including %, _ and ~.
            where.Add("""
                (instr(m.body, $text) OR instr(m.sender_name, $text) OR instr(m.file_name, $text)
                 OR m.sender_id IN (SELECT id FROM remarks WHERE instr(remark, $text)))
                """);
            command.Parameters.AddWithValue("$text", query);
        }
        else if (query.Length != 0)
        {
            where.Add("""
                (m.body LIKE $text ESCAPE '~' OR m.file_name LIKE $text ESCAPE '~'
                 OR m.sender_name LIKE $text ESCAPE '~'
                 OR m.sender_id IN (SELECT id FROM remarks WHERE remark LIKE $text ESCAPE '~'))
                """);
            var literal = query.Replace("~", "~~").Replace("%", "~%").Replace("_", "~_");
            command.Parameters.AddWithValue("$text", "%" + literal + "%");
        }
        command.CommandText = $"""
            SELECT {MessageColumns}, m.seq FROM messages m {(byRowId ? "NOT INDEXED" : day.HasValue ? "INDEXED BY history_time" : "")}
            WHERE {string.Join(" AND ", where)} ORDER BY m.seq {(newer ? "ASC" : "DESC")} LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);
        var messages = new List<ChatMessage>(limit);
        using var rows = command.ExecuteReader();
        List<long>? matches = scanned == null ? null : new(limit);
        while (messages.Count < limit && rows.Read())
        {
            messages.Add(ReadMessage(rows));
            matches?.Add(rows.GetInt64(12));
        }
        bool hasMore = messages.Count == limit && rows.Read();
        if (!hasMore && scanned != null && generation == Volatile.Read(ref _historyGeneration))
            Volatile.Write(ref _lastSearch, scanned with { Matches = matches!.ToArray() });
        return new(messages.AsReadOnly(), hasMore);
    }

    public Task<ChatMessage?> LocateAsync(string room, ChatMessage hit, CancellationToken token) =>
        ReadHistoryAsync(db =>
        {
            if (hit.Room != room) return null;
            using var command = db.CreateCommand();
            command.CommandText = $"""
                SELECT {MessageColumns} FROM messages m
                WHERE m.sender_id = $sender AND m.id = $id AND m.room = $room
                """;
            command.Parameters.AddWithValue("$room", room);
            command.Parameters.AddWithValue("$sender", hit.SenderId);
            command.Parameters.AddWithValue("$id", hit.Id);
            using var rows = command.ExecuteReader();
            return rows.Read() ? ReadMessage(rows) : null;
        }, token);

    public Task<IReadOnlySet<int>> HistoryDaysAsync(string room, int year, int month, CancellationToken token) =>
        ReadHistoryAsync<IReadOnlySet<int>>(db =>
        {
            using var command = db.CreateCommand();
            command.CommandText = HistoryDaySql;
            command.Parameters.AddWithValue("$room", room);
            var start = command.Parameters.Add("$start", SqliteType.Integer);
            var end = command.Parameters.Add("$end", SqliteType.Integer);
            command.Prepare();
            var result = new HashSet<int>();
            int days = DateTime.DaysInMonth(year, month);
            // One index probe per day regardless of how many messages it contains.
            for (int number = 1; number <= days; number++)
            {
                var day = new DateOnly(year, month, number);
                start.Value = Midnight(day);
                end.Value = EndOfDay(day);
                if (command.ExecuteScalar() is 1L) result.Add(number);
            }
            return result;
        }, token);

    private static long EndOfDay(DateOnly day) => day == DateOnly.MaxValue ? long.MaxValue : Midnight(day.AddDays(1));

    private static long Midnight(DateOnly day)
    {
        var date = day.ToDateTime(TimeOnly.MinValue);
        var zone = TimeZoneInfo.Local;
        var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
        return (date.Ticks - DateTime.UnixEpoch.Ticks - offset.Ticks) / TimeSpan.TicksPerSecond;
    }
}

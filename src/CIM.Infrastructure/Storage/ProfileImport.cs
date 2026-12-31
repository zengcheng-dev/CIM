using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CIM.Infrastructure;

// Called only while the source profile is locked. All writes are confined to the unpublished copy.
internal static class ProfileImport
{
    public static void RequireDatabase(string folder)
    {
        // ChatStore initializes missing tables. On an existing profile that could hide a replaced DB.
        using var db = Connection(folder, SqliteOpenMode.ReadOnly);
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT count(*) FROM sqlite_schema
            WHERE type = 'table' AND name IN ('messages', 'contacts', 'rooms', 'profile')
            """;
        if (!Equals(query.ExecuteScalar(), 4L)) throw new IOException($"聊天数据库不完整。{folder}");
    }

    public static void Copy(string source, string stage, string target, string identity)
    {
        CopyTree(new DirectoryInfo(source), stage, root: true);
        CopyDatabase(source, stage, target);
        var preferences = Path.Combine(stage, "file-locations.json");
        var config = File.Exists(preferences)
            ? JsonNode.Parse(File.ReadAllBytes(preferences))?.AsObject() ?? throw new InvalidDataException("文件夹设置损坏。")
            : new JsonObject();
        string Relocate(string path)
        {
            if (string.Equals(path, source, StringComparison.OrdinalIgnoreCase)) return target;
            return path.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? target + path[source.Length..] : path;
        }
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(target, "Files") };
        if (config["Roots"] is { } saved)
            foreach (var item in saved.AsArray())
                roots.Add(Relocate(item?.GetValue<string>() ?? throw new InvalidDataException("附件位置损坏。")));
        if (config["Selected"] is { } choice)
        {
            var selected = Relocate(choice.GetValue<string>());
            config["Selected"] = selected;
            roots.Add(selected);
        }
        // Pre-migration builds could also store archives alongside the executable.
        var install = Directory.GetParent(target)!.Parent!.FullName;
        var previous = Path.Combine(install, "Files", identity[..12]);
        if (Directory.Exists(previous)) roots.Add(previous);
        config["Roots"] = JsonSerializer.SerializeToNode(roots);
        File.WriteAllBytes(preferences, JsonSerializer.SerializeToUtf8Bytes(config));
    }

    private static void CopyTree(DirectoryInfo source, string destination, bool root)
    {
        foreach (var item in source.EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"资料包含文件或目录链接，已停止迁移。{item.FullName}");
            if (root && item.Name.ToLowerInvariant() is "chat.db" or "chat.db-shm" or "chat.db-wal" or
                "chat.db-journal" or "profile.lock" or "profile-ready.json" or "profile-location.json") continue;
            var path = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo directory)
            {
                Directory.CreateDirectory(path);
                CopyTree(directory, path, root: false);
                continue;
            }
            // Create each copy with the new directory's inherited ACL. File offers also check the timestamp.
            using (var input = File.Open(item.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.SetLastWriteTimeUtc(path, item.LastWriteTimeUtc);
        }
    }

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(path, "chat.db"), Mode = mode, Pooling = false
        }.ToString());

    private static void CopyDatabase(string source, string stage, string target)
    {
        // A read-only SQLite snapshot incorporates committed WAL pages without checkpointing the original.
        using var original = Connection(source, SqliteOpenMode.ReadOnly);
        using var copy = Connection(stage, SqliteOpenMode.ReadWriteCreate);
        original.Open();
        copy.Open();
        original.BackupDatabase(copy);
        using var command = copy.CreateCommand();
        command.CommandText = """
            UPDATE messages SET local_path = $new || substr(local_path, length($old) + 1)
            WHERE substr(local_path, 1, length($old)) = $old COLLATE NOCASE
            """;
        command.Parameters.AddWithValue("$old", source + Path.DirectorySeparatorChar);
        command.Parameters.AddWithValue("$new", target + Path.DirectorySeparatorChar);
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA quick_check";
        if (!Equals(command.ExecuteScalar(), "ok")) throw new InvalidDataException("迁移后的聊天记录校验失败。");
    }
}

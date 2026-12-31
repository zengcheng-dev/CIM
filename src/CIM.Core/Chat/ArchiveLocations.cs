using System.Text.Json;

namespace CIM.Core;

// New transfers take one snapshot of Current. A prior offer is still shareable only from
// its original, locally allocated subdirectory and only with its original recipients.
internal sealed class ArchiveLocations
{
    private sealed record Settings(string? Selected, string[] Roots);
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _preferences;
    private readonly Lock _gate = new();
    private Settings _settings;
    public string Default { get; private set; }
    public string Current { get { lock (_gate) return _settings.Selected ?? Default; } }

    internal ArchiveLocations(string legacy)
    {
        Default = Path.GetFullPath(legacy);
        _preferences = Path.Combine(Path.GetDirectoryName(Default)!, "file-locations.json");
        _settings = new(null, [Default]);
        if (!File.Exists(_preferences)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(_preferences));
            if (saved is { Roots: not null } && saved.Roots.All(IsLocal) &&
                (saved.Selected == null || saved.Roots.Contains(saved.Selected, Paths)))
                _settings = saved with { Roots = saved.Roots.Append(Default).Distinct(Paths).ToArray() };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    internal void ConfigureDefault(string directory)
    {
        lock (_gate)
        {
            try
            {
                var path = Normalize(directory);
                if (_settings.Selected == null) Probe(path);
                if (!_settings.Roots.Contains(path, Paths))
                    Save(new(_settings.Selected, [.. _settings.Roots, path]));
                Default = path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Read-only program directory. Keep the original per-user default.
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
    }

    internal void Set(string directory)
    {
        var path = Normalize(directory);
        Probe(path);
        lock (_gate)
        {
            Save(new(Paths.Equals(path, Default) ? null : path,
                _settings.Roots.Append(path).Distinct(Paths).ToArray()));
        }
    }

    private void Save(Settings next)
    {
        var temporary = _preferences + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temporary, _preferences, overwrite: true);
            _settings = next;
        }
        finally { File.Delete(temporary); }
    }

    private static bool IsLocal(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") &&
        !path.StartsWith("//") && (!OperatingSystem.IsWindows() ||
            (char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':')));

    private static string Normalize(string directory)
    {
        if (!IsLocal(directory)) throw new IOException("请选择本机文件夹。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Path.GetDirectoryName(full) == null) throw new IOException("请新建一个文件夹，不要直接使用磁盘根目录。");
        return full;
    }

    private static void CheckPath(DirectoryInfo folder)
    {
        if (folder.Parent is not { } parent) return;
        CheckPath(parent);
        if (folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("文件保存路径不能包含目录链接。");
    }

    internal static DirectoryInfo EnsureDirectory(string directory)
    {
        var folder = new DirectoryInfo(Normalize(directory));
        if (OperatingSystem.IsWindows() && new DriveInfo(folder.Root.FullName).DriveType is not
            (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new IOException("请选择本地磁盘上的文件夹。");
        CheckPath(folder);
        folder.Create();
        folder.Refresh();
        CheckPath(folder);
        return folder;
    }

    private static void Probe(string directory)
    {
        var folder = EnsureDirectory(directory);
        using var test = new FileStream(Path.Combine(folder.FullName, ".cim-" + Guid.NewGuid().ToString("N")),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal bool Contains(FileInfo file)
    {
        if (file.Directory is not { Parent: { } root } parent || !Guid.TryParseExact(parent.Name, "N", out _))
            return false;
        lock (_gate)
            if (!_settings.Roots.Contains(root.FullName, Paths)) return false;
        try
        {
            CheckPath(parent);
            return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

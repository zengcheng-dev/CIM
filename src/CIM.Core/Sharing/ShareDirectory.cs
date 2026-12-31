using System.IO.Enumeration;

namespace CIM.Core;

public sealed record SharedFolder(string Id, string Name);
public sealed record ShareEntry(string Name, string RelativePath, bool IsDirectory, long Size, DateTimeOffset Modified);
public sealed record SharePage(IReadOnlyList<ShareEntry> Entries, int? NextOffset);

internal sealed class ShareDirectory
{
    internal const int PageSize = 48;
    internal const int MaxEntries = 100_000;
    private const FileAttributes Excluded = FileAttributes.Hidden | FileAttributes.System |
        FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
    private readonly ShareHandle.Identity _key;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _indexLock = new();
    private sealed record Index(string Path, ShareHandle.Identity Directory, DateTimeOffset Modified,
        long Created, List<Child> Children);
    private readonly record struct Child(string Name, bool Directory);
    private Index? _index;
    internal CancellationToken Token { get; }
    internal string Root { get; }
    internal SharedFolder Folder { get; }

    internal ShareDirectory(string directory, string profile)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\") || directory.StartsWith("//") ||
            OperatingSystem.IsWindows() && (!char.IsAsciiLetter(directory[0]) || directory[1] != ':' ||
                directory.AsSpan(2).Contains(':')))
            throw new IOException("请选择本机磁盘中的普通文件夹。");
        static string LocalPath(string path) => OperatingSystem.IsMacOS() &&
            path.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + path : path;
        Root = LocalPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        var folder = new DirectoryInfo(Root);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CIM");
        static bool Contains(string parent, string child) => parent.Length != 0 &&
            (parent.Equals(child, StringComparison.OrdinalIgnoreCase) ||
             child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (folder.Parent == null || !ValidName(folder.Name) || Contains(Root, home) ||
            Contains(Root, LocalPath(profile)) || Contains(LocalPath(profile), Root) ||
            Contains(Root, LocalPath(legacy)) || Contains(LocalPath(legacy), Root))
            throw new IOException("请单独创建共享文件夹，不能共享磁盘根目录、用户主目录或 CIM 资料目录。");

        var drive = OperatingSystem.IsWindows() ? new DriveInfo(folder.Root.FullName) :
            DriveInfo.GetDrives().Where(d => d.Name == "/" || Contains(Path.TrimEndingDirectorySeparator(d.Name), Root))
                .MaxBy(d => d.Name.Length);
        if (drive == null || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram) ||
            Path.TrimEndingDirectorySeparator(drive.Name) == Root)
            throw new IOException("不能共享网络磁盘或挂载点。");
        CheckAncestors(folder);
        if ((folder.Attributes & Excluded) != 0) throw ShareHandle.Denied();
        using var root = new ShareHandle(Root, true);
        _key = root.Key;
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            using var parent = new ShareHandle(folder.Parent.FullName, true);
            if (_key.Volume != parent.Key.Volume) throw ShareHandle.Denied();
        }
        Token = _stop.Token;
        Folder = new SharedFolder(Guid.NewGuid().ToString("N"), folder.Name);
    }

    private static void CheckAncestors(DirectoryInfo folder)
    {
        if (folder.Parent == null) return;
        CheckAncestors(folder.Parent);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw ShareHandle.Denied();
    }

    internal static bool ValidName(string? name) => Wire.ValidFileName(name) && name![0] != '.' &&
        !name.StartsWith("chat.db", StringComparison.OrdinalIgnoreCase) &&
        name.ToLowerInvariant() is not ("identity.pfx" or "profile.lock" or "profile-ready.json" or
            "profile-location.json" or "file-locations.json" or "message-sound.json" or "release-v1.dpapi");

    internal static void ValidatePath(string path)
    {
        if (path is not { Length: <= 1024 } || path.Length > 0 &&
            (path.Count(c => c == '/') >= 48 || !path.Split('/').All(ValidName))) throw ShareHandle.Denied();
    }

    private ShareHandle Inspect(string path, bool directory, bool contents = false)
    {
        // Windows metadata-only opens already check these attributes on the
        // non-following handle. Keep the preflight before opening file contents.
        if ((contents || !OperatingSystem.IsWindows()) && (File.GetAttributes(path) & Excluded) != 0)
            throw ShareHandle.Denied();
        var opened = new ShareHandle(path, directory, contents);
        if (opened.Key.Volume == _key.Volume && (path != Root || opened.Key == _key)) return opened;
        opened.Dispose();
        throw ShareHandle.Denied();
    }

    private ShareHandle OpenDirectory(string relative, out string path)
    {
        ValidatePath(relative);
        Token.ThrowIfCancellationRequested();
        CheckAncestors(new DirectoryInfo(Root));
        path = Root;
        var current = Inspect(path, true);
        try
        {
            if (relative.Length > 0)
                foreach (var segment in relative.Split('/'))
                {
                    path = Path.Combine(path, segment);
                    var child = Inspect(path, true);
                    current.Dispose();
                    current = child;
                }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    internal ShareHandle OpenFile(ShareEntry file)
    {
        ValidatePath(file.RelativePath);
        var split = file.RelativePath.LastIndexOf('/');
        if (file.IsDirectory || !ValidName(file.Name) || file.RelativePath[(split + 1)..] != file.Name)
            throw ShareHandle.Denied();
        using var directory = OpenDirectory(split < 0 ? "" : file.RelativePath[..split], out var path);
        var opened = Inspect(Path.Combine(path, file.Name), false, true);
        if (file.Size == opened.Length && file.Modified == opened.Modified && !Token.IsCancellationRequested)
            return opened;
        opened.Dispose();
        throw ShareHandle.Denied();
    }

    // Keep just one directory's sorted names, never open handles or file contents.
    // First-page refreshes always rescan. Each displayed row is checked live again.
    private List<Child> GetChildren(ShareHandle directory, string path, bool firstPage, CancellationToken token)
    {
        lock (_indexLock)
        {
            token.ThrowIfCancellationRequested();
            Token.ThrowIfCancellationRequested();
            if (!firstPage && _index is { } index && index.Path == path && index.Directory == directory.Key &&
                index.Modified == directory.Modified && Environment.TickCount64 - index.Created < 10_000)
                return index.Children;
            var children = new List<Child>();
            var entries = new FileSystemEnumerable<Child>(path, static (ref FileSystemEntry entry) =>
                (entry.Attributes & Excluded) == 0 ? new Child(entry.FileName.ToString(), entry.IsDirectory)
                    : new Child("", false), new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            int scanned = 0;
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                Token.ThrowIfCancellationRequested();
                if (++scanned > MaxEntries) throw new IOException("单个文件夹中的项目太多，请分到子文件夹中。");
                if (ValidName(item.Name)) children.Add(item);
            }
            children.Sort(static (x, y) => x.Directory != y.Directory
                ? x.Directory ? -1 : 1 : StringComparer.Ordinal.Compare(x.Name, y.Name));
            _index = new(path, directory.Key, directory.Modified, Environment.TickCount64, children);
            return children;
        }
    }

    internal SharePage Browse(string relative, int offset, CancellationToken token)
    {
        if (offset is < 0 or >= MaxEntries) throw ShareHandle.Denied();
        using var directory = OpenDirectory(relative, out var path);
        var candidates = GetChildren(directory, path, offset == 0, token);
        var entries = new List<ShareEntry>();
        while (offset < candidates.Count)
        {
            token.ThrowIfCancellationRequested();
            Token.ThrowIfCancellationRequested();
            var item = candidates[offset++];
            string child = relative.Length == 0 ? item.Name : relative + "/" + item.Name;
            try
            {
                ValidatePath(child);
                using var handle = Inspect(Path.Combine(path, item.Name), item.Directory);
                // A trailing run of hidden or linked files must not create an empty page.
                if (entries.Count == PageSize) return new(entries, offset - 1);
                entries.Add(new(item.Name, child, item.Directory, handle.Length, handle.Modified));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return new(entries, null);
    }

    internal void Close()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

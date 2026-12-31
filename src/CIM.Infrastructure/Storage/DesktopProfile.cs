using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;

namespace CIM.Infrastructure;

// Keep the old profile lock for the whole session. This also excludes older clients
// while a profile is being copied, and serializes launches from different installations.
public sealed class DesktopProfile : IDisposable
{
    private const string Pointer = "profile-location.json";
    private const string Receipt = "profile-ready.json";
    private sealed record Location(string Directory, string Identity, Guid Generation, Guid? Previous);
    private readonly List<FileStream> _locks = [];
    public string Folder { get; private set; }
    public string? Notice { get; private set; }

    private DesktopProfile(string path) => Folder = path;

    // Only predict whether to show progress. Open still validates the pointer, locks and ACLs.
    public static bool NeedsMigrationProgress(string directory, string installation)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!File.Exists(Path.Combine(directory, Pointer))) return File.Exists(Path.Combine(directory, "chat.db"));
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User == null || !Directory.Exists(Path.Combine(installation, "Data", identity.User.Value));
    }

    public static DesktopProfile Open(string legacyDirectory, string? installationDirectory, string? customDirectory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDirectory ?? legacyDirectory));
        var profile = new DesktopProfile(path);
        try
        {
            Directory.CreateDirectory(path);
            profile.Hold(path);
            if (OperatingSystem.IsWindows() && customDirectory == null)
                profile.SelectWindowsProfile(installationDirectory);
            return profile;
        }
        catch
        {
            profile.Dispose();
            throw;
        }
    }

    private void Hold(string directory)
    {
        string path = Path.Combine(directory, "profile.lock");
        Exists(path);
        _locks.Add(File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }

    // File.Exists would treat access denied as an absent file, permitting an unsafe fallback.
    internal static bool Exists(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"资料路径包含链接，已停止迁移。{path}");
        return true;
    }

    [SupportedOSPlatform("windows")]
    private void SelectWindowsProfile(string? install)
    {
        var legacy = Folder;
        var pointer = Path.Combine(legacy, Pointer);
        var current = Exists(pointer) ? ReadLocation(pointer) : null;
        if (install == null && current == null) return;

        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new IOException("无法确定当前 Windows 用户。");
        var target = install == null ? current!.Directory : Path.Combine(Path.GetFullPath(install), "Data", sid.Value);
        var data = CheckLocation(target, sid);
        var source = current?.Directory ?? legacy;
        if (current != null) CheckLocation(source, sid);
        if (Exists(target))
        {
            var saved = OpenInstalled(target, sid);
            if (saved != current)
            {
                // Publication is atomic within Data. The process may have exited just before
                // replacing the pointer on a different volume. Only finish that exact transition.
                if (saved.Previous != current?.Generation ||
                    (current != null && saved.Identity != current.Identity) ||
                    (current == null && Exists(Path.Combine(legacy, "identity.pfx")) &&
                     ReadIdentity(legacy) != saved.Identity))
                    throw new IOException($"此目录与上次使用的资料不一致，未覆盖任何记录。上次资料位于 {source}");
                WriteLocation(pointer, saved);
            }
            Folder = target;
            return;
        }

        if (current != null)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(source, target) || !Exists(source))
                throw new IOException($"上次使用的资料目录不可用。请恢复该目录后重新启动。{source}");
            if (OpenInstalled(source, sid) != current)
                throw new IOException($"上次使用的资料标记不一致，已停止迁移。{source}");
        }
        if (Inside(source, target) || Inside(target, source))
            throw new IOException("资料目录与安装目录重叠，无法安全迁移。");

        var stage = Path.Combine(data, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(data);
            CreatePrivate(stage, sid);
        }
        catch (UnauthorizedAccessException) when (current == null)
        {
            // No install profile has ever been selected. Only this first run may use the legacy path.
            ValidatePair(legacy);
            Notice = $"安装目录不可写，继续使用本机资料目录。{legacy}";
            return;
        }
        try
        {
            var previous = ValidatePair(source);
            if (previous != null)
                ProfileImport.Copy(source, stage, target, previous);
            // Construct the actual store and device without starting any network activity.
            var node = LanClient.Create(stage);
            try
            {
                if (previous != null && previous != node.Id) throw new IOException("迁移后设备身份不一致。");
            }
            finally { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            var next = new Location(target, node.Id, Guid.NewGuid(), current?.Generation);
            WriteLocation(Path.Combine(stage, Receipt), next);
            Directory.Move(stage, target);
            Hold(target);
            WriteLocation(pointer, next);
            Folder = target;
        }
        catch
        {
            // Only our own private, unpublished staging area can be removed. Never delete the source
            // or a published profile, even if updating the location record failed.
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static bool Inside(string child, string parent) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        StringComparer.OrdinalIgnoreCase.Equals(child, parent);

    private static string? ValidatePair(string directory)
    {
        var database = Path.Combine(directory, "chat.db");
        if (!Exists(database) && !Exists(Path.Combine(directory, "identity.pfx")) &&
            !Directory.EnumerateFileSystemEntries(directory).Any(p => Path.GetFileName(p) != "profile.lock"))
            return null;
        if (!Exists(database) || new FileInfo(database).Length == 0 || !Exists(Path.Combine(directory, "identity.pfx")))
            throw new IOException($"资料缺少完整的聊天数据库或设备证书，已停止启动。{directory}");
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" }) Exists(database + suffix);
        ProfileImport.RequireDatabase(directory);
        return ReadIdentity(directory);
    }

    private static string ReadIdentity(string directory)
    {
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, "identity.pfx"),
            null, X509KeyStorageFlags.EphemeralKeySet);
        if (!certificate.HasPrivateKey) throw new IOException("设备证书缺少私钥。");
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private static Location ReadLocation(string path)
    {
        if (!Exists(path) || JsonSerializer.Deserialize<Location>(File.ReadAllBytes(path)) is not
            { Directory.Length: > 0, Identity.Length: 64 } value || value.Generation == Guid.Empty)
            throw new IOException($"资料位置记录缺失或不完整。{path}");
        return value;
    }

    private static void WriteLocation(string path, Location value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    [SupportedOSPlatform("windows")]
    private static string CheckLocation(string directory, SecurityIdentifier sid)
    {
        var info = new DirectoryInfo(directory);
        if (!Path.IsPathFullyQualified(directory) || !char.IsAsciiLetter(directory[0]) || directory[1] != ':' ||
            !StringComparer.OrdinalIgnoreCase.Equals(info.FullName, directory) ||
            info.Name != sid.Value || info.Parent is not { Name: "Data" } parent)
            throw new IOException("资料目录不属于当前用户。");
        for (var item = parent; item != null; item = item.Parent) Exists(item.FullName);
        return parent.FullName;
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivate(string path, SecurityIdentifier sid)
    {
        var permissions = new DirectorySecurity();
        permissions.SetOwner(sid);
        permissions.SetAccessRuleProtection(true, false);
        foreach (var user in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            permissions.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(permissions);
        CheckPrivate(path, sid);
    }

    [SupportedOSPlatform("windows")]
    private static void CheckPrivate(string path, SecurityIdentifier sid)
    {
        if (!Exists(path)) throw new IOException("找不到资料目录。");
        var permissions = new DirectoryInfo(path).GetAccessControl();
        if (!sid.Equals(permissions.GetOwner(typeof(SecurityIdentifier))) || !permissions.AreAccessRulesProtected)
            throw new IOException($"资料目录的所有者或访问权限不正确。{path}");
        foreach (FileSystemAccessRule rule in permissions.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !sid.Equals(rule.IdentityReference) &&
                !((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.LocalSystemSid))
                throw new IOException($"资料目录允许其他账户访问，已停止启动。{path}");
    }

    [SupportedOSPlatform("windows")]
    private Location OpenInstalled(string directory, SecurityIdentifier sid)
    {
        CheckPrivate(directory, sid);
        Hold(directory);
        var marker = ReadLocation(Path.Combine(directory, Receipt));
        if (!StringComparer.OrdinalIgnoreCase.Equals(marker.Directory, directory) || ValidatePair(directory) != marker.Identity)
            throw new IOException($"资料目录与设备身份不一致。{directory}");
        return marker;
    }

    public void Dispose()
    {
        foreach (var handle in _locks) handle.Dispose();
        _locks.Clear();
    }
}

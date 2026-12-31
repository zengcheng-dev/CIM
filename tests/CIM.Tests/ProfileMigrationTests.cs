using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using CIM.Core;
using Microsoft.Data.Sqlite;

namespace CIM.Tests;

public static class ProfileMigrationTests
{
    public static void Run(string directory)
    {
        CheckIdentityRestart(Path.Combine(directory, "identity-restart"));
        var legacy = Path.Combine(directory, "CIM", "Lan");
        var installation = Path.Combine(directory, "应用程序");
        var custom = Path.Combine(directory, "explicit-profile");
        using (var user = DesktopProfile.Open(legacy, installation, custom))
        {
            Check(user.Folder == custom && !Directory.Exists(legacy) && !Directory.Exists(installation));
            Refuses(() => DesktopProfile.Open(legacy, installation, custom));
        }
        using (var dev = DesktopProfile.Open(legacy, null, null)) Check(dev.Folder == legacy);
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(installation);
        VerifyMigration(directory, legacy, installation);
        VerifyFailureModes(directory);
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyMigration(string directory, string legacy, string installation)
    {
        using var current = WindowsIdentity.GetCurrent();
        var user = current.User!;
        var target = Path.Combine(installation, "Data", user.Value);
        Check(!DesktopProfile.NeedsMigrationProgress(legacy, installation));
        var custom = Path.Combine(directory, "自选附件");
        var id = UseNode(legacy, node =>
        {
            node.ConfigureArchiveDefault(Path.Combine(installation, "Files", node.Id[..12]));
            node.ChangeFilesDirectory(custom);
        });
        var outside = Path.Combine(installation, "Files", id[..12]);
        Check(DesktopProfile.NeedsMigrationProgress(legacy, installation));
        File.WriteAllText(Path.Combine(legacy, "message-sound.json"), "false");
        string Archive(string root)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
            var path = Path.Combine(folder.FullName, "讨论图.png");
            File.WriteAllBytes(path, [1, 3, 5]);
            return path;
        }
        var old = Archive(Path.Combine(legacy, "Files"));
        var alreadyInstalled = Archive(outside);
        var selected = Archive(custom);
        var peer = new Contact(new string('C', 64), "小林", Relationship.Friend);
        var group = new ChatGroup($"group:{id}:{Guid.NewGuid():N}", "设计小组", id,
            [new Contact(id, "小陈", Relationship.None), peer with { Relation = Relationship.None }]);
        var sent = new ChatMessage(Guid.NewGuid().ToString("N"), peer.Id, id, "小陈", DateTimeOffset.Now, "",
            Path.GetFileName(old), 3, old, new Delivery(DeliveryState.Delivered, 1, 1));
        var pending = sent with { Id = Guid.NewGuid().ToString("N"), SenderId = peer.Id,
            SenderName = peer.Name, LocalPath = null, Delivery = default };
        using (var original = new ChatStore(legacy))
        {
            original.Name = "小陈";
            original.SaveContact(peer);
            original.SaveGroup(group);
            Check(original.Append(sent, false, [peer.Id], Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(old)))));
            Check(original.Append(sent with { Id = "installed", LocalPath = alreadyInstalled }, false));
            Check(original.Append(sent with { Id = "selected", LocalPath = selected }, false));
            Check(original.Append(pending, true, pendingReceiver: id));
        }
        foreach (var sibling in new[] { "Updates", "ReleaseKeys" })
        {
            var path = Directory.CreateDirectory(Path.Combine(directory, "CIM", sibling));
            File.WriteAllText(Path.Combine(path.FullName, "unrelated.txt"), "unrelated");
        }
        var db = Path.Combine(legacy, "chat.db");
        var certificate = File.ReadAllBytes(Path.Combine(legacy, "identity.pfx"));
        using (File.Open(Path.Combine(legacy, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Refuses(() => DesktopProfile.Open(legacy, installation, null));
        Check(!Directory.Exists(target));

        // Leave a committed update only in the WAL while the migration reads a consistent snapshot.
        using (var wal = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            wal.Open();
            using var update = wal.CreateCommand();
            update.CommandText = "PRAGMA wal_autocheckpoint=0; UPDATE profile SET name = '新昵称' WHERE id = 1";
            update.ExecuteNonQuery();
            static byte[] Digest(string path)
            {
                using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SHA256.HashData(input);
            }
            var databaseBytes = Digest(db);
            var logBytes = Digest(db + "-wal");
            Check(new FileInfo(db + "-wal").Length > 0);
            using var migrated = DesktopProfile.Open(legacy, installation, null);
            Check(migrated.Folder == target && migrated.Notice == null);
            Check(databaseBytes.SequenceEqual(Digest(db)) && logBytes.SequenceEqual(Digest(db + "-wal")));
            Check(certificate.SequenceEqual(File.ReadAllBytes(Path.Combine(target, "identity.pfx"))));
            Check(File.Exists(old) && !Directory.Exists(Path.Combine(target, "Updates")) &&
                !Directory.Exists(Path.Combine(target, "ReleaseKeys")));
            var acl = new DirectoryInfo(target).GetAccessControl();
            Check(acl.AreAccessRulesProtected && user.Equals(acl.GetOwner(typeof(SecurityIdentifier))));
            Refuses(() => DesktopProfile.Open(legacy, installation, null));
            var newFile = Path.Combine(target, Path.GetRelativePath(legacy, old));
            Check(UseNode(target, node =>
            {
                Check(node.Name == "新昵称" && node.FilesDirectory == custom);
                Check(node.DefaultFilesDirectory == Path.Combine(target, "Files"));
                Check(node.GetContact(peer.Id) == peer && node.Groups.Single().Id == group.Id);
                Check(node.History.Conversations().Single().Unread == 1);
                var files = node.History.Messages(peer.Id).Where(m => m.LocalPath != null).ToArray();
                Check(files.Select(m => m.LocalPath).SequenceEqual([newFile, alreadyInstalled, selected]));
                foreach (var file in files)
                    Check(node.ReceiveFileAsync(file).GetAwaiter().GetResult() == file.LocalPath);
                node.EnableAutoReceive();
                Check(node.IsAwaitingReceive(pending));
                node.Rename("迁移后更名");
            }) == id);
            using var copy = new ChatStore(target);
            var offer = copy.FindOffer(id, sent.Id, peer.Id)!;
            Check(offer.Path == newFile && File.GetLastWriteTimeUtc(newFile).Ticks == offer.LastWriteTicks);
            Check(File.ReadAllBytes(old).SequenceEqual(File.ReadAllBytes(newFile)));
            Check(copy.FindOffer(id, sent.Id, new string('D', 64)) == null);
        }

        // Reopening, moving to a fresh installation, and losing access must never revive the old copy.
        using (var original = new ChatStore(legacy)) Check(original.Name == "新昵称");
        using (var again = DesktopProfile.Open(legacy, installation, null))
        using (var dbAgain = new ChatStore(again.Folder)) Check(dbAgain.Name == "迁移后更名");
        var relocated = Directory.CreateDirectory(Path.Combine(directory, "新安装目录")).FullName;
        Check(!DesktopProfile.NeedsMigrationProgress(legacy, installation));
        Check(DesktopProfile.NeedsMigrationProgress(legacy, relocated));
        string active;
        using (var moved = DesktopProfile.Open(legacy, relocated, null))
        {
            active = moved.Folder;
            Check(!DesktopProfile.NeedsMigrationProgress(legacy, relocated));
            Check(File.ReadAllText(Path.Combine(active, "message-sound.json")) == "false");
            using var dbMoved = new ChatStore(active);
            Check(dbMoved.Name == "迁移后更名" && dbMoved.FindOffer(id, sent.Id, peer.Id)!.Path.StartsWith(active));
            Check(dbMoved.FindMessage(id, "selected")!.LocalPath == selected);
        }
        Refuses(() => DesktopProfile.Open(legacy, installation, null));
        using (File.Open(Path.Combine(active, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Refuses(() => DesktopProfile.Open(legacy, relocated, null));
        Directory.Move(active, active + ".missing");
        Refuses(() => DesktopProfile.Open(legacy, relocated, null));
        Check(!Directory.Exists(active));
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyFailureModes(string directory)
    {
        using var current = WindowsIdentity.GetCurrent();
        var sid = current.User!;
        var install = Path.Combine(directory, "readonly");
        var data = Directory.CreateDirectory(Path.Combine(install, "Data"));
        var legacy = Path.Combine(directory, "fresh");
        var denied = data.GetAccessControl();
        var rule = new FileSystemAccessRule(sid, FileSystemRights.CreateDirectories, AccessControlType.Deny);
        denied.AddAccessRule(rule);
        data.SetAccessControl(denied);
        try
        {
            using var fallback = DesktopProfile.Open(legacy, install, null);
            Check(fallback.Folder == legacy && fallback.Notice != null);
        }
        finally
        {
            denied.RemoveAccessRuleSpecific(rule);
            data.SetAccessControl(denied);
        }
        // The installer's common Data folder permits creating directories, not writing arbitrary files.
        var permissions = data.GetAccessControl();
        var saved = permissions.GetSecurityDescriptorBinaryForm();
        permissions.SetAccessRuleProtection(true, false);
        permissions.SetAccessRule(new FileSystemAccessRule(sid,
            FileSystemRights.ReadAndExecute | FileSystemRights.CreateDirectories | FileSystemRights.ChangePermissions,
            AccessControlType.Allow));
        data.SetAccessControl(permissions);
        try
        {
            using (var fresh = DesktopProfile.Open(legacy, install, null))
            {
                Check(fresh.Folder == Path.Combine(data.FullName, sid.Value));
                Check(File.Exists(Path.Combine(fresh.Folder, "identity.pfx")));
            }
            using var reopened = DesktopProfile.Open(legacy, install, null);
            Check(reopened.Notice == null);
        }
        finally
        {
            permissions.SetSecurityDescriptorBinaryForm(saved, AccessControlSections.Access);
            data.SetAccessControl(permissions);
        }
        var database = Path.Combine(data.FullName, sid.Value, "chat.db");
        File.Move(database, database + ".backup");
        using (var empty = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            empty.Open();
            using var unrelated = empty.CreateCommand();
            unrelated.CommandText = "CREATE TABLE unrelated (id INTEGER)";
            unrelated.ExecuteNonQuery();
        }
        Refuses(() => DesktopProfile.Open(legacy, install, null));
        var broken = Directory.CreateDirectory(Path.Combine(directory, "broken")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(directory, "second")).FullName;
        File.WriteAllText(Path.Combine(broken, "chat.db"), "incomplete");
        Refuses(() => DesktopProfile.Open(broken, second, null));
        Check(File.ReadAllText(Path.Combine(broken, "chat.db")) == "incomplete");
        Check(!File.Exists(Path.Combine(broken, "identity.pfx")) && !File.Exists(Path.Combine(broken, "profile-location.json")));
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(second, "Data")).Any());
    }

    private static void CheckIdentityRestart(string path)
    {
        var id = UseNode(path, _ => { });
        var file = Path.Combine(path, "identity.pfx");
        Check(new FileInfo(file).Length > 0);
        Check(!Directory.EnumerateFiles(path).Any(
            name => Path.GetFileName(name).StartsWith("identity.pfx.", StringComparison.OrdinalIgnoreCase)));
        Check(UseNode(path, _ => { }) == id);

        // A partial write in an existing profile must not silently give the
        // same chat history a different device identity.
        var damaged = Directory.CreateDirectory(Path.Combine(path, "incomplete")).FullName;
        var broken = Path.Combine(damaged, "identity.pfx");
        byte[] truncated = [0x30, 0x82, 0x01];
        File.WriteAllBytes(broken, truncated);
        try { UseNode(damaged, _ => { }); }
        catch (CryptographicException)
        {
            Check(File.ReadAllBytes(broken).SequenceEqual(truncated));
            return;
        }
        throw new Exception("未拒绝或替换了不完整的设备身份。");
    }

    private static string UseNode(string path, Action<ChatNode> test)
    {
        var node = LanClient.Create(path);
        try { test(node); return node.Id; }
        finally { node.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void Refuses(Func<DesktopProfile> open)
    {
        try { using var profile = open(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        throw new Exception("不应打开旧资料或不安全的目录。");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }
}

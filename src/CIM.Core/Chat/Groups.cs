using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace CIM.Core;

public sealed partial class ChatNode
{
    private readonly Dictionary<string, ChatGroup> _groups;

    public static bool IsGroup(string room) => room.StartsWith("group:", StringComparison.Ordinal);

    public IReadOnlyList<ChatGroup> Groups
    {
        get { lock (_contactLock) return _groups.Values.ToArray(); }
    }

    public async Task<ChatGroup> CreateGroupAsync(string name, IEnumerable<string> memberIds,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        name = name.Trim();
        if (!Wire.ValidName(name)) throw new ArgumentException("请填写 1 到 24 个字符的群名。");
        var ids = memberIds.Where(id => id != Id).Distinct().ToArray();
        if (ids.Length is 0 or > 127) throw new ArgumentException("请选择 1 到 127 位群成员。");
        ChatGroup group;
        lock (_contactLock)
        {
            var members = new List<Contact> { new(Id, Name, Relationship.None) };
            foreach (var id in ids)
            {
                var nickname = _online.GetValueOrDefault(id)?.Name ?? _contacts.GetValueOrDefault(id)?.Name;
                if (!ValidMemberId(id) || !Wire.ValidName(nickname))
                    throw new ArgumentException("请选择局域网成员或已保存的联系人。");
                // Friendship status is private to each participant.
                members.Add(new Contact(id, nickname!, Relationship.None));
            }
            group = new ChatGroup($"group:{Id}:{Guid.NewGuid():N}", name, Id, members.AsReadOnly());
            Store.SaveGroup(group);
            _groups.Add(group.Id, group);
        }
        Changed?.Invoke(group.Id);
        await Parallel.ForEachAsync(OnlineMembers(group),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
            async (peer, ct) => await AnnounceGroupAsync(group, peer, ct));
        return group;
    }

    private static bool ValidMemberId(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigitUpper);

    private bool AcceptGroup(string sender, ChatGroup? group)
    {
        // The authenticated creator's fingerprint forms part of every immutable group ID.
        var prefix = $"group:{sender}:";
        if (group is not { Id: not null, Members.Count: >= 2 and <= 128 } ||
            group.OwnerId != sender || !group.Id.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(group.Id.AsSpan(prefix.Length), "N", out _) || !Wire.ValidName(group.Name))
            return false;
        var ids = new HashSet<string>();
        foreach (var member in group.Members)
            if (member == null || !ValidMemberId(member.Id) || !Wire.ValidName(member.Name) ||
                member.Relation != Relationship.None || !ids.Add(member.Id)) return false;
        if (!ids.Contains(Id) || !ids.Contains(sender)) return false;

        lock (_contactLock)
        {
            if (_groups.TryGetValue(group.Id, out var known))
                return known.Name == group.Name && known.Members.SequenceEqual(group.Members);
            group = group with { Members = Array.AsReadOnly(group.Members.ToArray()) };
            Store.SaveGroup(group);
            _groups.Add(group.Id, group);
            return true;
        }
    }

    private bool IsMember(string room, string id)
    {
        lock (_contactLock)
            return _groups.TryGetValue(room, out var group) && group.Members.Any(m => m.Id == id);
    }

    private Peer[] OnlineMembers(ChatGroup group) => group.Members
        .Where(m => m.Id != Id).Select(m => _online.GetValueOrDefault(m.Id)).OfType<Peer>().ToArray();

    private Peer[] GroupTargets(string room)
    {
        lock (_contactLock)
        {
            if (!_groups.TryGetValue(room, out var group) || !IsMember(room, Id))
                throw new InvalidOperationException("你不是该群的成员。");
            var targets = OnlineMembers(group);
            if (targets.Length == 0) throw new InvalidOperationException("其他群成员暂时都不在线。");
            return targets;
        }
    }

    private async Task AnnounceOwnedGroupsAsync(Peer peer)
    {
        foreach (var group in Groups)
            if (group.OwnerId == Id && group.Members.Any(m => m.Id == peer.Id))
                await AnnounceGroupAsync(group, peer, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AnnounceGroupAsync(ChatGroup group, Peer peer, CancellationToken token)
    {
        // An offline member can receive the roster on the next discovery event, including after a restart.
        for (int attempt = 0; attempt < 2 && !_closing && _online.GetValueOrDefault(peer.Id) == peer; attempt++)
        {
            try
            {
                await ExchangeAsync(peer, NewPacket("group-create") with { Group = group }, token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
                or OperationCanceledException or InvalidDataException or JsonException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                if (attempt == 0) await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
    }
}

using System.Collections.Frozen;

namespace CIM.Core;

public sealed partial class ChatNode
{
    // Publish one immutable snapshot after the database accepts a pin change.
    private sealed class RoomPreferences
    {
        public readonly FrozenSet<string> Lookup;
        public readonly IReadOnlyList<string> Pinned;

        public RoomPreferences(IEnumerable<string> rooms)
        {
            Lookup = rooms.ToFrozenSet(StringComparer.Ordinal);
            Pinned = Array.AsReadOnly(Lookup.Order(StringComparer.Ordinal).ToArray());
        }
    }

    private volatile RoomPreferences _preferences;
    public IReadOnlyList<string> PinnedRooms => _preferences.Pinned;
    public bool IsPinned(string room) => _preferences.Lookup.Contains(room);

    public void SetPinned(string room, bool value)
    {
        lock (_contactLock)
        {
            if (room == Id || (room != Lobby && !ValidMemberId(room) && !_groups.ContainsKey(room)))
                throw new ArgumentException("请选择有效的会话。", nameof(room));
            if (IsPinned(room) == value) return;
            // A pinned LAN member may have no history yet. Keep the name for offline display.
            if (value && _online.TryGetValue(room, out var peer))
                SaveContact(new Contact(room, peer.Name, _contacts.GetValueOrDefault(room)?.Relation ?? Relationship.None));
            var next = new RoomPreferences(value ? PinnedRooms.Append(room) : PinnedRooms.Where(id => id != room));
            Store.SavePinned(room, value);
            _preferences = next;
        }
        Changed?.Invoke(null);
    }
}

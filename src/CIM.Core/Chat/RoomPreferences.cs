using System.Collections.Frozen;

namespace CIM.Core;

public readonly record struct RoomSettings(bool Pinned, bool Muted);

public sealed partial class ChatNode
{
    // Reads are on hot paths (each visible row and incoming message). Publish a new
    // snapshot only after the user changes a setting and the database accepts it.
    private sealed class RoomPreferences(IReadOnlyDictionary<string, RoomSettings> values)
    {
        public readonly FrozenDictionary<string, RoomSettings> Settings = values.ToFrozenDictionary(StringComparer.Ordinal);
        public readonly IReadOnlyList<string> Pinned = Array.AsReadOnly(values.Where(p => p.Value.Pinned)
            .Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
    }

    private volatile RoomPreferences _preferences;
    public IReadOnlyList<string> PinnedRooms => _preferences.Pinned;
    public bool IsPinned(string room) => _preferences.Settings.GetValueOrDefault(room).Pinned;
    public bool IsMuted(string room) => _preferences.Settings.GetValueOrDefault(room).Muted;
    public void SetPinned(string room, bool value) => ChangeRoomSettings(room, pinned: value);
    public void SetMuted(string room, bool value) => ChangeRoomSettings(room, muted: value);

    private void ChangeRoomSettings(string room, bool? pinned = null, bool? muted = null)
    {
        lock (_contactLock)
        {
            if (room == Id || (room != Lobby && !ValidMemberId(room) && !_groups.ContainsKey(room)))
                throw new ArgumentException("请选择有效的会话。", nameof(room));
            var previous = _preferences.Settings.GetValueOrDefault(room);
            var next = new RoomSettings(pinned ?? previous.Pinned, muted ?? previous.Muted);
            if (previous == next) return;
            // A pinned LAN member may have no history yet. Keep the name for offline display.
            if (pinned == true && _online.TryGetValue(room, out var peer))
                SaveContact(new Contact(room, peer.Name, _contacts.GetValueOrDefault(room)?.Relation ?? Relationship.None));
            var settings = new Dictionary<string, RoomSettings>(_preferences.Settings, StringComparer.Ordinal);
            if (next == default) settings.Remove(room);
            else settings[room] = next;
            Store.SaveRoomSettings(room, next);
            _preferences = new RoomPreferences(settings);
        }
        Changed?.Invoke(null);
    }
}

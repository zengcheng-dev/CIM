using CIM.Core;

namespace CIM.Infrastructure;

public sealed partial class ChatStore
{
    public IReadOnlyDictionary<string, RoomSettings> LoadRoomSettings()
    {
        lock (_gate)
        {
            using var query = Command("SELECT room, pinned, muted FROM room_settings");
            using var rows = query.ExecuteReader();
            var settings = new Dictionary<string, RoomSettings>(StringComparer.Ordinal);
            while (rows.Read())
                settings.Add(rows.GetString(0), new RoomSettings(rows.GetBoolean(1), rows.GetBoolean(2)));
            return settings;
        }
    }

    public void SaveRoomSettings(string room, RoomSettings settings)
    {
        lock (_gate)
        {
            using var save = settings == default
                ? Command("DELETE FROM room_settings WHERE room = $room", ("$room", room))
                : Command("""
                    INSERT INTO room_settings(room, pinned, muted) VALUES ($room, $pinned, $muted)
                    ON CONFLICT(room) DO UPDATE SET pinned = excluded.pinned, muted = excluded.muted
                    """, ("$room", room), ("$pinned", settings.Pinned), ("$muted", settings.Muted));
            save.ExecuteNonQuery();
        }
    }
}

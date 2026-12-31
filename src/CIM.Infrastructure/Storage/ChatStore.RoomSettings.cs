namespace CIM.Infrastructure;

public sealed partial class ChatStore
{
    public IReadOnlyList<string> LoadPinnedRooms()
    {
        lock (_gate)
        {
            using var query = Command("SELECT room FROM room_settings WHERE pinned = 1");
            using var rows = query.ExecuteReader();
            var rooms = new List<string>();
            while (rows.Read()) rooms.Add(rows.GetString(0));
            return rooms;
        }
    }

    public void SavePinned(string room, bool pinned)
    {
        lock (_gate)
        {
            // Version 1.2.0 requires the retired column and has no default for it.
            using var save = !pinned
                ? Command("DELETE FROM room_settings WHERE room = $room", ("$room", room))
                : Command("""
                    INSERT INTO room_settings(room, pinned, muted) VALUES ($room, 1, 0)
                    ON CONFLICT(room) DO UPDATE SET pinned = 1, muted = 0
                    """, ("$room", room));
            save.ExecuteNonQuery();
        }
    }
}

namespace CIM.Infrastructure;

public sealed partial class ChatStore
{
    public IReadOnlyDictionary<string, string> LoadRemarks()
    {
        lock (_gate)
        {
            using var query = Command("SELECT id, remark FROM remarks");
            using var rows = query.ExecuteReader();
            var remarks = new Dictionary<string, string>(StringComparer.Ordinal);
            while (rows.Read()) remarks.Add(rows.GetString(0), rows.GetString(1));
            return remarks;
        }
    }

    public void SaveRemark(string id, string remark)
    {
        lock (_gate)
        {
            using var save = remark.Length == 0
                ? Command("DELETE FROM remarks WHERE id = $id", ("$id", id))
                : Command("""
                    INSERT INTO remarks(id, remark) VALUES($id, $remark)
                    ON CONFLICT(id) DO UPDATE SET remark = excluded.remark
                    """, ("$id", id), ("$remark", remark));
            save.ExecuteNonQuery();
            // Changing a sender's alias can turn a previous search miss into a hit.
            Interlocked.Increment(ref _historyGeneration);
            Volatile.Write(ref _lastSearch, null);
        }
    }

    public byte[]? LoadAvatar(string id)
    {
        lock (_gate)
        {
            using var query = Command("SELECT jpeg FROM avatars WHERE id = $id", ("$id", id));
            return query.ExecuteScalar() as byte[];
        }
    }

    public void SaveAvatar(string id, byte[]? jpeg)
    {
        lock (_gate)
        {
            using var save = jpeg == null
                ? Command("DELETE FROM avatars WHERE id = $id", ("$id", id))
                : Command("""
                    INSERT INTO avatars(id, jpeg) VALUES($id, $jpeg)
                    ON CONFLICT(id) DO UPDATE SET jpeg = excluded.jpeg
                    """, ("$id", id), ("$jpeg", jpeg));
            save.ExecuteNonQuery();
        }
    }
}

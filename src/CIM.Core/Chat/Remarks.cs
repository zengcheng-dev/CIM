namespace CIM.Core;

public sealed partial class ChatNode
{
    // Local presentation only. Contact, GroupMember and ChatMessage keep the original name.
    private Dictionary<string, string>? _remarks;
    private Dictionary<string, string> Remarks => _remarks ??= new(Store.LoadRemarks(), StringComparer.Ordinal);

    public string Remark(string id)
    {
        lock (_contactLock) return Remarks.GetValueOrDefault(id, "");
    }

    public string DisplayName(string id, string? fallback = null)
    {
        var remark = Remark(id);
        if (remark.Length > 0) return remark;
        if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
        if (id == Id) return Name;
        return _online.TryGetValue(id, out var peer) ? peer.Name : GetContact(id).Name;
    }

    public void SetRemark(string id, string remark)
    {
        if (id == Id || !ValidMemberId(id)) throw new ArgumentException("请选择其他成员。");
        var value = remark.Trim();
        if (value.Length > 32 || value.Any(c => char.IsControl(c) ||
            c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw new ArgumentException("备注最多 32 个字符，不能包含换行或控制符。");
        lock (_contactLock)
        {
            if (Remarks.GetValueOrDefault(id, "") == value) return;
            Store.SaveRemark(id, value);
            if (value.Length == 0) Remarks.Remove(id);
            else Remarks[id] = value;
        }
        Changed?.Invoke(null);
    }
}

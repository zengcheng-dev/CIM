namespace CIM.Core;

public sealed partial class ChatNode
{
    private static readonly string[] EveryoneNames = ["全员", "所有人", "全体成员"];

    public bool ShouldNotify(ChatMessage message)
    {
        if (message.SenderId == Id || IsMuted(message.Room)) return false;
        if (message.Room != Lobby && !IsGroup(message.Room)) return message.Room == message.SenderId;
        if (message.FileName != null) return false;

        var name = Name;
        var text = message.Text;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('@' or '＠') || (i > 0 && char.IsAsciiLetterOrDigit(text[i - 1]))) continue;
            var target = text.AsSpan(i + 1);
            if (MatchesDevice(target)) return true;
            foreach (var alias in EveryoneNames)
                if (Matches(target, alias) && !HasLongerName(message.Room, text, i + 1, alias.Length)) return true;
            if (name.Length == 0 || !target.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;

            // A device qualifier takes precedence over a bare nickname, even for identical names.
            var suffix = target[name.Length..];
            if (suffix is ['#' or '＃', ..])
            {
                if (MatchesDevice(suffix[1..])) return true;
                continue;
            }
            if (IsBoundary(suffix) && !HasLongerName(message.Room, text, i + 1, name.Length)) return true;
        }
        return false;
    }

    private bool MatchesDevice(ReadOnlySpan<char> target) =>
        Matches(target, Id) || (Id.Length >= 8 && Matches(target, Id.AsSpan(0, 8)));

    private static bool Matches(ReadOnlySpan<char> target, ReadOnlySpan<char> value) =>
        target.StartsWith(value, StringComparison.OrdinalIgnoreCase) && IsBoundary(target[value.Length..]);

    private static bool IsBoundary(ReadOnlySpan<char> suffix) => suffix.IsEmpty ||
        char.IsWhiteSpace(suffix[0]) || (char.IsPunctuation(suffix[0]) && suffix[0] is not ('#' or '＃' or '_' or '-'));

    // Spaces can belong to a nickname. Prefer the longest matching participant name in this room.
    private bool HasLongerName(string room, string text, int start, int length)
    {
        bool Longer(string candidate)
        {
            var target = text.AsSpan(start);
            if (candidate.Length <= length || !target.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
                return false;
            var suffix = target[candidate.Length..];
            return IsBoundary(suffix) || suffix is ['#' or '＃', ..];
        }

        if (start + length == text.Length) return false;
        if (Longer(Name)) return true;
        if (room == Lobby) return _online.Values.Any(peer => Longer(peer.Name));
        lock (_contactLock)
            return _groups.TryGetValue(room, out var group) && group.Members.Any(member =>
                member.Id != Id && Longer(_online.GetValueOrDefault(member.Id)?.Name ?? member.Name));
    }
}

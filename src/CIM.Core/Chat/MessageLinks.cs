using System.Buffers;
using System.Globalization;

namespace CIM.Core;

// Offsets refer to the original message, not the normalized browser address.
public readonly record struct MessageLink(int Start, int Length, Uri Uri);

public static class MessageLinks
{
    private static readonly SearchValues<string> Prefixes =
        SearchValues.Create(["https://", "http://", "www."], StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<MessageLink> Find(string text)
    {
        List<MessageLink>? links = null;
        var span = text.AsSpan();
        int cursor = 0;
        while (cursor < span.Length)
        {
            int offset = span[cursor..].IndexOfAny(Prefixes);
            if (offset < 0) break;
            int start = cursor + offset;
            cursor = start + 1;
            if (!CanStart(span, start)) continue;

            bool bare = span[start] is 'w' or 'W';
            int authority = start + (bare ? 0 : span[start + 4] == ':' ? 7 : 8);
            int end = FindEnd(span, start);
            cursor = end;
            while (end > authority && span[end - 1] is '.' or ',' or ';' or '!' or '?' or ':') end--;
            if (end <= authority) continue;

            var address = span[authority..end];
            int split = address.IndexOfAny('/', '?', '#');
            var host = split < 0 ? address : address[..split];
            // Reject credentials (even an empty user), escaped hosts and backslash
            // normalization before Uri can reinterpret what the user sees.
            if (host.IsEmpty || host[^1] == ':' || host.ContainsAny('@', '%') || !SafeCharacters(address)) continue;
            var raw = text[start..end];
            if (!Uri.TryCreate(bare ? "https://" + raw : raw, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Port == 0 ||
                !ValidHost(uri, host, bare)) continue;
            (links ??= []).Add(new MessageLink(start, end - start, uri));
        }
        return links ?? [];
    }

    private static bool CanStart(ReadOnlySpan<char> text, int index)
    {
        if (index == 0) return true;
        // Chinese text can touch a URL. Exclude email addresses, host suffixes,
        // file paths and nested protocols such as ftp://www.example.org.
        char previous = text[index - 1];
        return !char.IsAsciiLetterOrDigit(previous) && previous is not ('@' or '.' or '_' or '-' or '/' or '\\') &&
            !(previous == ':' && index >= 2 && char.IsAsciiLetterOrDigit(text[index - 2]));
    }

    private static int FindEnd(ReadOnlySpan<char> text, int start)
    {
        int round = 0, square = 0;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || "<>\"'`{}，。！？、；：（）【】《》「」『』“”‘’…".Contains(c))
                return i;
            if (c == '(') round++;
            if (c == '[') square++;
            if (c == ')' && round-- == 0 || c == ']' && square-- == 0) return i;
            // Look ahead only as far as the longest supported prefix.
            if (c is ',' or ';' && text[(i + 1)..Math.Min(text.Length, i + 9)].IndexOfAny(Prefixes) == 0)
                return i;
        }
        return text.Length;
    }

    private static bool SafeCharacters(ReadOnlySpan<char> value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return false;
            if (c == '%' && (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) ||
                !Uri.IsHexDigit(value[i + 2]) || value[i + 1] == '0' && value[i + 2] is '0' or 'a' or 'A' or 'd' or 'D'))
                return false;
        }
        return true;
    }

    private static bool ValidHost(Uri uri, ReadOnlySpan<char> authority, bool bare)
    {
        if (uri.HostNameType == UriHostNameType.IPv6) return true;
        int port = authority.IndexOf(':');
        var host = port < 0 ? authority : authority[..port];
        // Browsers can interpret short IPv4, hexadecimal and octal spellings differently.
        if (uri.HostNameType == UriHostNameType.IPv4) return host.SequenceEqual(uri.Host);
        if (uri.HostNameType != UriHostNameType.Dns || !host.ContainsAnyExcept("0123456789.")) return false;
        if (bare && (host.Length <= 4 || !host[4..].Contains('.'))) return false;
        try
        {
            var dns = uri.IdnHost.AsSpan();
            if (dns.Length > 253) return false;
            foreach (var range in dns.Split('.'))
            {
                var part = dns[range];
                if (part.Length is 0 or > 63 || part[0] == '-' || part[^1] == '-') return false;
            }
            return true;
        }
        catch (UriFormatException) { return false; }
    }
}

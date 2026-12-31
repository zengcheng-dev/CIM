using System.Globalization;
using System.Text;

namespace CIM.Core;

public static class AttachmentFiles
{
    public const long MaxSize = Wire.MaxFile;

    // Android limits a path component in UTF-8 bytes. Preserve the extension and
    // whole text elements, including trailing emoji joined from several code points.
    public static string AndroidName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 4096) return "附件";
        var cleaned = new StringBuilder();
        foreach (char c in displayName)
            cleaned.Append(char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or
                >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' ? '_' : c);
        var name = cleaned.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0) return "附件";
        if (Wire.ValidFileName(name) && Encoding.UTF8.GetByteCount(name) <= 255) return name;

        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        if (Encoding.UTF8.GetByteCount(extension) > 64) extension = ".bin";
        var result = new StringBuilder();
        int remaining = 255 - Encoding.UTF8.GetByteCount(extension);
        var elements = StringInfo.GetTextElementEnumerator(stem);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            remaining -= Encoding.UTF8.GetByteCount(element);
            if (remaining < 0 || result.Length + element.Length + extension.Length > 240) break;
            result.Append(element);
        }
        if (result.Length == 0) result.Append("附件");
        name = result.Append(extension).ToString();
        if (Wire.ValidFileName(name)) return name;
        return Wire.ValidFileName("_" + name) && Encoding.UTF8.GetByteCount(name) < 255 ? "_" + name : "附件" + extension;
    }
}

using System.Buffers.Binary;
using System.Text;

namespace CIM.Desktop;

// Local streams only. Never give the video engine a pathname or a URL.
internal static class LocalVideo
{
    public static bool IsVideoName(string name) =>
        Path.GetExtension(name)?.ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".avi";

    public static FileStream Open(string path)
    {
        if (!IsVideoName(path)) throw new InvalidDataException("只支持本机的视频文件。");
        return OpenLocal(path, file => Validate(file, Path.GetExtension(path).ToLowerInvariant()));
    }

    internal static FileStream OpenLocal(string path, Action<Stream> validate)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path)
            || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new InvalidDataException("只支持本机的媒体文件。");
        var full = Path.GetFullPath(path);
        if (new DriveInfo(full[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException("请先将媒体文件保存到本地磁盘。");
        // Check ancestors in order so a junction or a cloud placeholder is never followed.
        for (int i = 3; i <= full.Length; i++)
            if ((i == full.Length || full[i] == '\\') && File.GetAttributes(full[..i]).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("不支持预览链接或云端占位文件。");

        var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            validate(file);
            file.Position = 0;
            return file; // Deny replacement and writes for the lifetime of the preview.
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private readonly record struct Box(string Type, long Start, long End);

    internal static void Validate(Stream file, string extension = ".mp4")
    {
        if (extension is ".mkv" or ".webm" or ".avi")
        {
            Span<byte> header = stackalloc byte[12];
            file.ReadExactly(header);
            if (extension == ".avi"
                ? header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("AVI "u8)
                : BinaryPrimitives.ReadUInt32BigEndian(header) == 0x1A45DFA3) return;
            throw new InvalidDataException("视频格式与文件扩展名不符。");
        }
        ValidateContainer(file, audioOnly: false);
    }

    internal static void ValidateContainer(Stream file, bool audioOnly)
    {
        var budget = 16384;
        InvalidDataException Invalid() => new(audioOnly
            ? "不支持此 M4A 文件，请检查音轨和本地数据。"
            : "视频格式不受支持、缺少本地视频轨或文件不完整。");

        // Read bounded metadata only. Never buffer or scan the mdat payload.
        IEnumerable<Box> Children(Box parent)
        {
            var header = new byte[16];
            for (long offset = parent.Start; offset < parent.End;)
            {
                if (--budget < 0 || parent.End - offset < 8) throw Invalid();
                file.Position = offset;
                file.ReadExactly(header, 0, 8);
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var prefix = 8;
                if (size == 1)
                {
                    if (parent.End - offset < 16) throw Invalid();
                    file.ReadExactly(header, 8, 8);
                    size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                    prefix = 16;
                }
                else if (size == 0) size = parent.End - offset;
                if (size < prefix || size > parent.End - offset) throw Invalid();
                string type = Encoding.ASCII.GetString(header, 4, 4);
                if (type is "rmra" or "rdrf" or "urn " || type == "url " && parent.Type != "dref") throw Invalid();
                yield return new Box(type, offset + prefix, offset + size);
                offset += size;
            }
        }

        Box Required(Box parent, string type)
        {
            var matches = Children(parent).Where(b => b.Type == type).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : throw Invalid();
        }

        var root = new Box("", 0, file.Length);
        var first = Children(root).FirstOrDefault();
        if ((first.Type == "ftyp" ? first.End - first.Start < 8 :
                audioOnly || first.Type is not ("free" or "wide" or "skip" or "moov" or "mdat")) ||
            !Children(root).Any(b => b.Type == "mdat" && b.End > b.Start)) throw Invalid();
        var movie = Required(root, "moov");
        var matched = false;
        Span<byte> data = stackalloc byte[20];
        foreach (var track in Children(movie).Where(b => b.Type == "trak"))
        {
            var media = Required(track, "mdia");
            var handler = Required(media, "hdlr");
            if (handler.End - handler.Start < 12) throw Invalid();
            file.Position = handler.Start + 8;
            file.ReadExactly(data[..4]);
            if (audioOnly && !data[..4].SequenceEqual("soun"u8)) throw Invalid();
            matched |= audioOnly || data[..4].SequenceEqual("vide"u8);

            // Some encoders omit dinf, use a wide header or have multiple self-contained
            // entries. Standalone audio still goes through the system's file resolver.
            var info = Required(media, "minf");
            if (!audioOnly && !Children(info).Any(b => b.Type == "dinf")) continue;
            var reference = Required(Required(info, "dinf"), "dref");
            if (reference.End - reference.Start < 8) throw Invalid();
            file.Position = reference.Start;
            file.ReadExactly(data[..8]);
            long count = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
            if (count < 1 || (audioOnly && count != 1)) throw Invalid();
            var entries = reference with { Type = "dref", Start = reference.Start + 8 };
            foreach (var entry in Children(entries))
            {
                if (--count < 0 || entry.Type is not ("url " or "alis") || entry.End - entry.Start != 4) throw Invalid();
                file.Position = entry.Start;
                file.ReadExactly(data[..4]);
                if (BinaryPrimitives.ReadUInt32BigEndian(data) != 1) throw Invalid();
            }
            if (count != 0) throw Invalid();
        }
        if (!matched) throw Invalid();
    }
}

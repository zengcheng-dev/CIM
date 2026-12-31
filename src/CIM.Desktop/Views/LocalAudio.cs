using System.Buffers.Binary;

namespace CIM.Desktop;

internal static class LocalAudio
{
    public static bool IsAudioName(string name) =>
        Path.GetExtension(name)?.ToLowerInvariant() is ".mp3" or ".wav" or ".m4a";

    public static FileStream Open(string path)
    {
        if (!IsAudioName(path)) throw Invalid();
        return LocalVideo.OpenLocal(path, stream => Validate(stream, path));
    }

    private static InvalidDataException Invalid() => new("音频格式不支持或文件不完整，请另存后检查。");

    internal static void Validate(Stream stream, string name)
    {
        if (stream.Length < 12) throw Invalid();
        stream.Position = 0;
        switch (Path.GetExtension(name).ToLowerInvariant())
        {
            case ".mp3": ValidateMp3(stream); break;
            case ".wav": ValidateWave(stream); break;
            case ".m4a": LocalVideo.ValidateContainer(stream, audioOnly: true); break;
            default: throw Invalid();
        }
    }

    private static void ValidateMp3(Stream stream)
    {
        Span<byte> header = stackalloc byte[10];
        stream.ReadExactly(header);
        long offset = 0;
        if (header[..3].SequenceEqual("ID3"u8))
        {
            if (header[3] is < 2 or > 4 || header[4] == 255) throw Invalid();
            foreach (var b in header[6..])
            {
                if (b >= 128) throw Invalid();
                offset = (offset << 7) | b;
            }
            offset += header[3] == 4 && (header[5] & 16) != 0 ? 20 : 10;
        }

        // Require two complete, adjacent MPEG Layer III frames. VBR may change bitrate between them.
        ReadOnlySpan<int> mpeg1 = [0,32,40,48,56,64,80,96,112,128,160,192,224,256,320];
        ReadOnlySpan<int> mpeg2 = [0,8,16,24,32,40,48,56,64,80,96,112,128,144,160];
        ReadOnlySpan<int> rates = [44100,48000,32000];
        int firstRate = 0;
        for (int frame = 0; frame < 2; frame++)
        {
            if (offset > stream.Length - 4) throw Invalid();
            stream.Position = offset;
            stream.ReadExactly(header[..4]);
            var version = (header[1] >> 3) & 3;
            var bitrate = header[2] >> 4;
            var sample = (header[2] >> 2) & 3;
            if (header[0] != 0xff || (header[1] & 0xe6) != 0xe2 || version == 1 ||
                bitrate is 0 or 15 || sample == 3 || (header[3] & 3) == 2) throw Invalid();
            var rate = rates[sample] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            if (frame == 1 && rate != firstRate) throw Invalid();
            firstRate = rate;
            var padding = (header[2] >> 1) & 1;
            offset += (version == 3 ? 144000 * mpeg1[bitrate] : 72000 * mpeg2[bitrate]) / rate + padding;
            if (offset > stream.Length) throw Invalid();
        }
    }

    private static void ValidateWave(Stream stream)
    {
        ReadOnlySpan<byte> waveSubtypeSuffix = [0,0,0,0,16,0,128,0,0,170,0,56,155,113];
        Span<byte> header = stackalloc byte[40];
        stream.ReadExactly(header[..12]);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..12].SequenceEqual("WAVE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L != stream.Length) throw Invalid();

        int alignment = 0;
        bool data = false;
        // Skip the payload and optional metadata without buffering them. Bound the number of seeks.
        for (int i = 0; stream.Position < stream.Length; i++)
        {
            if (i == 1024 || stream.Length - stream.Position < 8) throw Invalid();
            stream.ReadExactly(header[..8]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            var end = stream.Position + length;
            if (end > stream.Length) throw Invalid();
            if (header[..4].SequenceEqual("fmt "u8))
            {
                if (alignment != 0 || length < 16) throw Invalid();
                stream.ReadExactly(header[..16]);
                var format = BinaryPrimitives.ReadUInt16LittleEndian(header);
                if (format == 0xfffe)
                {
                    if (length < 40) throw Invalid();
                    stream.ReadExactly(header[16..]);
                    if (BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) != 22 ||
                        !header[26..].SequenceEqual(waveSubtypeSuffix)) throw Invalid();
                    format = BinaryPrimitives.ReadUInt16LittleEndian(header[24..]);
                }
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
                var rate = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
                alignment = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
                if (format is not (1 or 3) || (format == 3 && bits != 32) || channels is < 1 or > 8 ||
                    rate is < 8000 or > 384000 || bits is not (8 or 16 or 24 or 32) ||
                    alignment != channels * bits / 8 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != rate * alignment) throw Invalid();
            }
            else if (header[..4].SequenceEqual("data"u8))
            {
                if (data || alignment == 0 || length == 0 || length % alignment != 0) throw Invalid();
                data = true;
            }
            stream.Position = end < stream.Length ? end + (length & 1) : end;
        }
        if (!data) throw Invalid();
    }
}

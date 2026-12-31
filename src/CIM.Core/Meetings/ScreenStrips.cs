using System.Buffers.Binary;

namespace CIM.Core;

// The compressor resets its prediction every 32 rows. Send changed strips and
// copy the rest from ONE complete JPEG. A lost delta never breaks the next one.
// This is per TLS link: a relay can send normal JPEGs to unnegotiated viewers.
internal sealed class ScreenStrips
{
    private const int Header = 16, MaxStrips = 160;
    private static ReadOnlySpan<byte> Magic => "CIS1"u8;
    private byte[]? _reference;
    private string? _source;
    private long _sequence, _time;
    private readonly int[] _ends = new int[MaxStrips];
    private int _count, _localChanges;
    internal bool MostlyUnchanged { get; private set; }

    public void Clear()
    {
        _reference = null;
        _source = null;
        _count = _localChanges = 0;
        MostlyUnchanged = false;
    }

    private static int Split(ReadOnlySpan<byte> jpeg, Span<int> ends)
    {
        int offset = 0, count = 0;
        while (offset < jpeg.Length - 1)
        {
            int match = jpeg[offset..].IndexOf((byte)255);
            if (match < 0 || offset + match + 1 >= jpeg.Length) break;
            offset += match + 2;
            if (jpeg[offset - 1] is < 0xd0 or > 0xd7) continue;
            if (count == ends.Length - 1) return 0;
            ends[count++] = offset;
        }
        ends[count++] = jpeg.Length;
        return count;
    }

    public void Sent(string sender, long sequence, byte[] data, long now)
    {
        // Allow a single full refresh or quality change without oscillating.
        if (data.AsSpan().StartsWith(Magic))
        {
            int fullSize = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(12));
            _localChanges = Math.Clamp(_localChanges + (data.Length * 4 < fullSize ? 1 : -3), 0, 8);
            if (_localChanges == 8) MostlyUnchanged = true;
            if (_localChanges < 4) MostlyUnchanged = false;
            return;
        }
        _localChanges = _source == sender ? Math.Max(0, _localChanges - 3) : 0;
        if (_localChanges < 4) MostlyUnchanged = false;
        _reference = data;
        _source = sender;
        _sequence = sequence;
        _time = now;
        _count = Split(data, _ends);
    }

    public byte[] Pack(string sender, byte[] jpeg, long now)
    {
        if (_reference == null || sender != _source || now - _time >= 1000 ||
            jpeg.Length < 1024 || _count < 2) return jpeg;
        Span<int> ends = stackalloc int[MaxStrips];
        if (Split(jpeg, ends) != _count) return jpeg;
        // Positive lengths contain new bytes. Negative lengths copy a span
        // from the reference at the following absolute offset.
        int packed = Header, start = 0, previous = 0;
        Span<bool> matches = stackalloc bool[MaxStrips];
        for (int i = 0; i < _count; ++i)
        {
            int size = ends[i] - start;
            matches[i] = jpeg.AsSpan(start, size).SequenceEqual(_reference.AsSpan(previous, _ends[i] - previous));
            packed += matches[i] ? 8 : 4 + size;
            start = ends[i];
            previous = _ends[i];
        }
        if (packed >= jpeg.Length * 7 / 8) return jpeg;
        var result = GC.AllocateUninitializedArray<byte>(packed);
        Magic.CopyTo(result);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(4), _sequence);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), jpeg.Length);
        var dst = result.AsSpan(Header);
        start = previous = 0;
        for (int i = 0; i < _count; ++i)
        {
            int size = ends[i] - start;
            BinaryPrimitives.WriteInt32BigEndian(dst, matches[i] ? -size : size);
            if (matches[i]) BinaryPrimitives.WriteInt32BigEndian(dst[4..], previous);
            else jpeg.AsSpan(start, size).CopyTo(dst[4..]);
            dst = dst[(matches[i] ? 8 : 4 + size)..];
            start = ends[i];
            previous = _ends[i];
        }
        return result;
    }

    public byte[]? Expand(string sender, long sequence, byte[] data)
    {
        if (!data.AsSpan().StartsWith(Magic))
        {
            if (!MeetingFrame.ValidJpeg(data)) throw new InvalidDataException("无效的共享画面。");
            _reference = data;
            _source = sender;
            _sequence = sequence;
            return data;
        }
        if (data.Length <= Header) throw Invalid();
        long id = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(4));
        if (_reference == null || _source != sender || _sequence != id || id >= sequence) return null;
        int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(12));
        if (length is < 12 or > ScreenProfile.MaxFrameBytes || length <= data.Length) throw Invalid();
        var result = GC.AllocateUninitializedArray<byte>(length);
        var src = data.AsSpan(Header);
        var dst = result.AsSpan();
        int count = 0, last = 0;
        while (!src.IsEmpty)
        {
            if (++count > MaxStrips || src.Length < 4) throw Invalid();
            int size = BinaryPrimitives.ReadInt32BigEndian(src);
            if (size == 0 || size < -dst.Length || size > dst.Length) throw Invalid();
            src = src[4..];
            if (size < 0)
            {
                if (src.Length < 4) throw Invalid();
                size = -size;
                int offset = BinaryPrimitives.ReadInt32BigEndian(src);
                if (offset < last || offset > _reference.Length - size) throw Invalid();
                _reference.AsSpan(offset, size).CopyTo(dst);
                last = offset + size;
                src = src[4..];
            }
            else
            {
                if (size > src.Length) throw Invalid();
                src[..size].CopyTo(dst);
                src = src[size..];
            }
            dst = dst[size..];
        }
        if (!dst.IsEmpty || !MeetingFrame.ValidJpeg(result)) throw Invalid();
        return result;

        static InvalidDataException Invalid() => new("共享画面区域数据无效。");
    }
}

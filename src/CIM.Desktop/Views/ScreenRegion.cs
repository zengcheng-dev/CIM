using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CIM.Core;

namespace CIM.Desktop;

// Only cache single-scan 4:4:4 images with the expected restart interval.
// A decoder may skip any number of frames. Compare with its own previous JPEG,
// never infer unchanged pixels from transport-level sequence numbers.
internal sealed class ScreenRegion
{
    private const int Rows = 32;
    private readonly int[] _ends = new int[ScreenProfile.MaxDimension / Rows + 1];
    private byte[]? _last, _pixels;
    private bool _remember;
    private int _top, _length;

    internal bool Prepare(byte[] jpeg, int width, int height, int stride, out int y, out int rows)
    {
        y = rows = 0;
        _remember = false;
        Span<int> ends = stackalloc int[_ends.Length];
        int count = stride == width * 4 ? Index(jpeg, width, height, ends) : 0;
        bool matches = count > 1 && _last != null && _ends[0] == ends[0] &&
            jpeg.AsSpan(0, ends[0]).SequenceEqual(_last.AsSpan(0, ends[0]));
        if (matches)
        {
            int first = 0, after = count;
            while (first < count && Equal(jpeg, ends, first)) first++;
            while (after > first && Equal(jpeg, ends, after - 1)) after--;
            _remember = after > first && (after - first) * 3 <= count;
            if (_remember && _pixels?.Length == stride * height)
            {
                y = first * Rows;
                rows = Math.Min(height, after * Rows) - y;
                _top = y * stride;
                _length = rows * stride;
            }
        }
        _last = count > 1 ? jpeg : null;
        if (count > 1) ends[..(count + 1)].CopyTo(_ends);
        if (!_remember) _pixels = null;
        return rows > 0;
    }

    private bool Equal(byte[] jpeg, ReadOnlySpan<int> ends, int i) =>
        jpeg.AsSpan(ends[i], ends[i + 1] - ends[i]).SequenceEqual(
            _last!.AsSpan(_ends[i], _ends[i + 1] - _ends[i]));

    internal void Complete(nint output, int bytes, bool cropped)
    {
        if (!_remember) return;
        if (!cropped)
        {
            _pixels = GC.AllocateUninitializedArray<byte>(bytes);
            Marshal.Copy(output, _pixels, 0, bytes);
            return;
        }
        // Always give the native decoder the entire destination buffer, even
        // for a partial read. It writes the requested rows at the start.
        Marshal.Copy(output, _pixels!, _top, _length);
        Marshal.Copy(_pixels!, 0, output, bytes);
    }

    private static int Index(ReadOnlySpan<byte> jpeg, int width, int height, Span<int> ends)
    {
        int cursor = 2;
        ends[0] = 0;
        bool baseline = false, interval = false;
        while (cursor <= jpeg.Length - 6)
        {
            if (jpeg[cursor] != 0xff) return 0;
            int size = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(cursor + 2)..]);
            if (size < 2 || cursor + size + 2 > jpeg.Length - 2) return 0;
            int marker = jpeg[cursor + 1];
            var field = jpeg.Slice(cursor + 4, size - 2);
            cursor += 2 + size;
            if (marker == 0xc0)
                baseline = field.Length == 15 && field[0] == 8 && field[5] == 3 &&
                    field[7] == 0x11 && field[10] == 0x11 && field[13] == 0x11;
            else if (marker == 0xdd)
                interval = field.Length == 2 && BinaryPrimitives.ReadUInt16BigEndian(field) == ((width + 7) / 8) * 4;
            else if (marker == 0xda)
            {
                if (!baseline || !interval || field.Length != 10 || field[0] != 3) return 0;
                ends[0] = cursor;
                break;
            }
            else if (marker is not (0xdb or 0xc4 or 0xe0)) return 0;
        }
        if (ends[0] == 0) return 0;
        int count = 0;
        while (cursor < jpeg.Length - 1)
        {
            int match = jpeg[cursor..^1].IndexOf((byte)0xff);
            if (match < 0) return 0;
            cursor += match + 2;
            int code = jpeg[cursor - 1];
            if (code == 0) continue;
            if (count >= ends.Length - 1) return 0;
            if (cursor == jpeg.Length && code == 0xd9)
            {
                ends[++count] = cursor;
                return count == (height + Rows - 1) / Rows ? count : 0;
            }
            if (code != 0xd0 + (count & 7)) return 0;
            ends[++count] = cursor;
        }
        return 0;
    }
}

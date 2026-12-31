using System.Buffers.Binary;
using CIM.Core;
using SkiaSharp;

namespace CIM.Infrastructure;

// Boundaries are multiples of the encoder's restart interval, except at the bottom.
internal readonly record struct ScreenBand(int Top, int Bottom)
{
    internal const int Rows = 32;

    internal static ScreenBand Changed(SKPixmap source, SKPixmap? previous)
    {
        if (ReferenceEquals(source, previous)) return default;
        int height = source.Height, stride = source.RowBytes;
        if (previous == null || source.Width != previous.Width || height != previous.Height ||
            stride != source.Width * 4 || previous.RowBytes != stride ||
            source.ColorType != SKColorType.Bgra8888 || previous.ColorType != source.ColorType)
            return new(0, height);
        var current = source.GetPixelSpan<byte>();
        var last = previous.GetPixelSpan<byte>();
        int top = 0;
        for (; top < height; top += Rows)
        {
            int offset = top * stride, length = Math.Min(Rows, height - top) * stride;
            if (!current.Slice(offset, length).SequenceEqual(last.Slice(offset, length))) break;
        }
        if (top >= height) return default;
        int end = height;
        while (end > top + Rows)
        {
            int y = (end - 1) / Rows * Rows;
            int offset = y * stride, length = (end - y) * stride;
            if (!current.Slice(offset, length).SequenceEqual(last.Slice(offset, length))) break;
            end = y;
        }
        return new(top, end);
    }
}

internal sealed partial class ScreenEncoder
{
    // Only operates on our own two locally encoded JPEGs. Both use independent
    // predictors at 32-row boundaries and identical tables. A change to anything
    // but the SOF height requires a normal full-frame encode instead.
    internal byte[]? TryPatch(SKPixmap source, int quality, bool fullChroma, byte[] previous, ScreenBand change)
    {
        const int rows = ScreenBand.Rows;
        int top = change.Top, bottom = change.Bottom, height = bottom - top;
        if (top < 0 || top % rows != 0 || bottom > source.Height || height <= 0 ||
            (bottom != source.Height && bottom % rows != 0) || height > source.Height / 3) return null;
        using var band = new SKPixmap(source.Info.WithSize(source.Width, height),
            source.GetPixels() + checked(top * source.RowBytes), source.RowBytes);
        int size = Compress(band, quality, fullChroma);
        GC.KeepAlive(source);
        if (size > ScreenProfile.MaxFrameBytes) return null;
        var patch = Copy();
        var header = Header(previous, source.Height, out int field);
        if (header == 0 || Header(patch, height, out int other) != header || field != other ||
            !previous.AsSpan(0, field).SequenceEqual(patch.AsSpan(0, field)) ||
            !previous.AsSpan(field + 2, header - field - 2).SequenceEqual(patch.AsSpan(field + 2, header - field - 2)))
            return null;

        int start = header, end = previous.Length - 2, cursor = header;
        int first = top / rows, after = (bottom + rows - 1) / rows;
        // The surrounding restart markers remain part of the original scan.
        for (int i = 1; i <= after; i++)
        {
            if (i == after && bottom == source.Height) break;
            int next = Restart(previous, cursor);
            if (next < 0) return null;
            cursor = next + 2;
            if (i == first) start = cursor;
            if (i == after) end = next;
        }
        cursor = header;
        for (int i = first; i < after - 1; i++)
        {
            int next = Restart(patch, cursor);
            if (next < 0) return null;
            patch[next + 1] = (byte)(0xd0 + (i & 7));
            cursor = next + 2;
        }
        int length = patch.Length - header - 2;
        int total = previous.Length - (end - start) + length;
        if (total > ScreenProfile.MaxFrameBytes) return null;
        var result = GC.AllocateUninitializedArray<byte>(total);
        previous.AsSpan(0, start).CopyTo(result);
        patch.AsSpan(header, length).CopyTo(result.AsSpan(start));
        previous.AsSpan(end).CopyTo(result.AsSpan(start + length));
        return result;
    }

    private static int Header(ReadOnlySpan<byte> jpeg, int height, out int field)
    {
        field = -1;
        if (jpeg.Length < 12 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9) return 0;
        for (int i = 2; i <= jpeg.Length - 6 && jpeg[i] == 0xff;)
        {
            int size = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(i + 2)..]);
            if (size < 2 || i + 2 + size > jpeg.Length - 2) return 0;
            if (jpeg[i + 1] == 0xc0)
            {
                field = i + 5;
                if (size < 8 || BinaryPrimitives.ReadUInt16BigEndian(jpeg[field..]) != height) return 0;
            }
            if (jpeg[i + 1] == 0xda && field >= 0) return i + 2 + size;
            i += 2 + size;
        }
        return 0;
    }

    private static int Restart(ReadOnlySpan<byte> jpeg, int offset)
    {
        while (offset < jpeg.Length - 1)
        {
            int match = jpeg[offset..^1].IndexOf((byte)0xff);
            if (match < 0) break;
            offset += match;
            if (jpeg[offset + 1] is >= 0xd0 and <= 0xd7) return offset;
            offset += 2;
        }
        return -1;
    }
}

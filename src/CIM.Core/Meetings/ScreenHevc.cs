using System.Buffers.Binary;

namespace CIM.Core;

/// <summary>One self-delimiting, single-picture Annex B access unit inside a screen frame.</summary>
public static class ScreenHevc
{
    public const int HeaderSize = 16;
    private static ReadOnlySpan<byte> Magic => "CIH1"u8;

    internal static bool IsPacket(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    public static byte[] Pack(byte[] annexB, int width, int height, uint sequence, bool key)
    {
        ArgumentNullException.ThrowIfNull(annexB);
        if (!ValidSize(width, height) || annexB.Length > ScreenProfile.MaxFrameBytes - HeaderSize ||
            !ValidAccessUnit(annexB, key)) throw new InvalidDataException("无效或过大的 HEVC 共享画面。");
        byte[] result = GC.AllocateUninitializedArray<byte>(HeaderSize + annexB.Length);
        Magic.CopyTo(result);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6), (ushort)height);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), sequence);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), annexB.Length | (key ? int.MinValue : 0));
        annexB.CopyTo(result, HeaderSize);
        return result;
    }

    public static bool TryRead(byte[] frame, out int width, out int height, out uint sequence, out bool key)
    {
        width = height = 0;
        sequence = 0;
        key = false;
        if (frame is not { Length: > HeaderSize and <= ScreenProfile.MaxFrameBytes } || !IsPacket(frame)) return false;
        int size = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(12));
        int w = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4));
        int h = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6));
        if ((size & int.MaxValue) != frame.Length - HeaderSize || !ValidSize(w, h) ||
            !ValidAccessUnit(frame.AsSpan(HeaderSize), size < 0)) return false;
        width = w;
        height = h;
        sequence = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8));
        key = size < 0;
        return true;
    }

    internal static bool IsKey(byte[] frame) => IsPacket(frame) && frame.Length > HeaderSize && (frame[12] & 128) != 0;

    private static bool ValidSize(int w, int h) => w is > 0 and <= ScreenProfile.MaxDimension &&
        h is > 0 and <= ScreenProfile.MaxDimension && w * h <= ScreenProfile.MaxPixels;

    // Single layer HEVC only. Check framing before passing anything to the decoder.
    // The decoder must independently bound actual SPS dimensions and decoded pixels.
    private static bool ValidAccessUnit(ReadOnlySpan<byte> data, bool key)
    {
        ReadOnlySpan<byte> start = [0, 0, 1];
        if (data.Length >= 4 && data[0] == 0 && data[1..].StartsWith(start)) data = data[1..];
        int sets = 0, units = 0;
        bool picture = false;
        while (!data.IsEmpty)
        {
            if (++units > 512 || !data.StartsWith(start)) return false;
            data = data[3..];
            int next = data.IndexOf(start);
            var nal = next < 0 ? data : data[..next];
            if (nal.Length < 3 || (nal[0] & 0x81) != 0 || nal[1] is 0 or > 7) return false;
            int type = nal[0] >> 1;
            if (type is <= 9 or >= 16 and <= 21)
            {
                bool firstSlice = (nal[2] & 128) != 0;
                if (picture == firstSlice || key != (type >= 16) || (key && sets != 7)) return false;
                picture = true;
            }
            else if (type is >= 32 and <= 34)
            {
                if (picture) return false;
                sets |= 1 << (type - 32);
            }
            else if (type is < 35 or > 40) return false;
            if (next < 0) break;
            data = data[next..];
        }
        return picture;
    }
}

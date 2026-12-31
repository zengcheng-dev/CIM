using System.Buffers.Binary;

namespace CIM.Core;

public enum RemoteInputKind : byte
{
    Move, LeftDown, LeftUp, RightDown, RightUp, Wheel, KeyDown, KeyUp
}

// Coordinates are relative to the shared picture. No strings, modifiers,
// commands, clipboard data, scan codes or platform-specific flags go on the wire.
public readonly record struct RemoteInput(RemoteInputKind Kind, double X = 0, double Y = 0, int Value = 0)
{
    public static bool AllowedKey(int key) => key is
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5a or // digits and letters
        0x08 or 0x09 or 0x0d or 0x1b or 0x2e or    // backspace, tab, enter, escape, delete
        >= 0x20 and <= 0x28;                        // space, page up/down, end, home, arrows

    public bool IsValid => X is >= 0 and <= 1 && Y is >= 0 and <= 1 && Kind switch
    {
        RemoteInputKind.Move or RemoteInputKind.LeftDown or RemoteInputKind.LeftUp or
            RemoteInputKind.RightDown or RemoteInputKind.RightUp => Value == 0,
        RemoteInputKind.Wheel => Value is >= -1200 and <= 1200 and not 0,
        RemoteInputKind.KeyDown or RemoteInputKind.KeyUp => X == 0 && Y == 0 && AllowedKey(Value),
        _ => false
    };

    // Grant, presenter timestamp, sequence number, and one fixed-size input.
    internal const int FrameSize = 16 + 8 + 4 + 7;

    internal byte[] Encode(Guid grant, long stamp, uint sequence)
    {
        var data = new byte[FrameSize];
        grant.TryWriteBytes(data);
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(16), stamp);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(24), sequence);
        data[28] = (byte)Kind;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(29), (ushort)Math.Round(X * ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(31), (ushort)Math.Round(Y * ushort.MaxValue));
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(33), (short)Value);
        return data;
    }

    internal static RemoteInput Decode(ReadOnlySpan<byte> data) => new((RemoteInputKind)data[28],
        (double)BinaryPrimitives.ReadUInt16BigEndian(data[29..]) / ushort.MaxValue,
        (double)BinaryPrimitives.ReadUInt16BigEndian(data[31..]) / ushort.MaxValue,
        BinaryPrimitives.ReadInt16BigEndian(data[33..]));
}

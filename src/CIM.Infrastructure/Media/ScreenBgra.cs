using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using CIM.Core;

namespace CIM.Infrastructure;

// One pass from the two 8-bit D3D11 planes to the display surface. All inputs
// have already been checked for BT.709 limited range and progressive 4:2:0.
internal static unsafe class ScreenBgra
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool TryConvert(int width, int height, ReadOnlySpan<byte> luma, int yPitch,
        ReadOnlySpan<byte> chroma, int uvPitch, Span<byte> target, int pitch)
    {
        if (!Avx2.IsSupported || width is < 32 or > ScreenProfile.MaxDimension ||
            height is < 2 or > ScreenProfile.MaxDimension || ((width | height) & 1) != 0 ||
            width * height > ScreenProfile.MaxPixels || yPitch < width || uvPitch < width || pitch < width * 4 ||
            luma.Length < (height - 1L) * yPitch + width || chroma.Length < (height / 2 - 1L) * uvPitch + width ||
            target.Length < (height - 1L) * pitch + width * 4)
            return false;

        fixed (byte* y = luma, uv = chroma, bgra = target)
        {
            for (int row = 0; row < height; row += 2)
            {
                byte* source = y + row * yPitch;
                byte* colors = uv + row / 2 * uvPitch;
                byte* output = bgra + row * pitch;
                int last = width - 32;
                for (int x = 0; ; x = Math.Min(x + 32, last))
                {
                    // Each adjacent UV pair contributes to four pixels. Bias
                    // unsigned chroma by 128, then apply the BT.709 coefficients
                    // in units of 1/64: B +2.112U, G -0.213U -0.533V, R +1.793V.
                    var pairs = Avx2.Xor(Avx.LoadVector256(colors + x), Vector256.Create((byte)128)).AsSByte();
                    var blue = Avx2.MultiplyAddAdjacent(Vector256.Create((ushort)135).AsByte(), pairs);
                    var green = Avx2.MultiplyAddAdjacent(Vector256.Create((ushort)(14 | 34 << 8)).AsByte(), pairs);
                    var red = Avx2.MultiplyAddAdjacent(Vector256.Create((ushort)(115 << 8)).AsByte(), pairs);
                    Row(source + x, output + x * 4, blue, green, red);
                    Row(source + yPitch + x, output + pitch + x * 4, blue, green, red);
                    // For partial blocks overlap the previous block. Both the
                    // first and last pixels still belong to this even-width row.
                    if (x == last) break;
                }
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Row(byte* src, byte* dst, Vector256<short> blue, Vector256<short> green, Vector256<short> red)
    {
        var y = Avx.LoadVector256(src);
        var low = Luma(Avx2.UnpackLow(y, y));
        var high = Luma(Avx2.UnpackHigh(y, y));
        var b = Pack(Avx2.AddSaturate(low, Avx2.UnpackLow(blue, blue)), Avx2.AddSaturate(high, Avx2.UnpackHigh(blue, blue)));
        var g = Pack(Avx2.Subtract(low, Avx2.UnpackLow(green, green)), Avx2.Subtract(high, Avx2.UnpackHigh(green, green)));
        var r = Pack(Avx2.Add(low, Avx2.UnpackLow(red, red)), Avx2.Add(high, Avx2.UnpackHigh(red, red)));
        var a = Vector256.Create(byte.MaxValue);
        Store(dst, Avx2.UnpackLow(b, g), Avx2.UnpackLow(r, a));
        Store(dst + 32, Avx2.UnpackHigh(b, g), Avx2.UnpackHigh(r, a));
    }

    // Unpacking Y with itself yields Y * 257. The high half of the product
    // approximates Y * 255/219 * 64. Subtract black level 16 and add half a unit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Luma(Vector256<byte> y) => Avx2.Subtract(
        Avx2.MultiplyHigh(y.AsUInt16(), Vector256.Create((ushort)19003)).AsInt16(), Vector256.Create((short)1160));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Pack(Vector256<short> low, Vector256<short> high) =>
        Avx2.PackUnsignedSaturate(Avx2.ShiftRightArithmetic(low, 6), Avx2.ShiftRightArithmetic(high, 6));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte* dst, Vector256<byte> bg, Vector256<byte> ra)
    {
        var a = Avx2.UnpackLow(bg.AsUInt16(), ra.AsUInt16()).AsByte();
        var b = Avx2.UnpackHigh(bg.AsUInt16(), ra.AsUInt16()).AsByte();
        Avx.Store(dst, Avx2.Permute2x128(a, b, 0x20));
        Avx.Store(dst + 64, Avx2.Permute2x128(a, b, 0x31));
    }
}

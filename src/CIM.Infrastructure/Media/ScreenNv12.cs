using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace CIM.Infrastructure;

// Convert two scanlines at once, writing straight into the encoder's pitched
// NV12 planes. Four BGRA pixels contribute to each interleaved UV pair.
internal static unsafe class ScreenNv12
{
    internal static bool Supported => Avx2.IsSupported && Sse41.IsSupported;

    // BT.709 limited range in Q14. Pair B with R and G with a zero coefficient
    // for alpha; two multiply-adds produce eight independent 32-bit values.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Transform(Vector256<byte> pixels, short b, short g, short r, int offset)
    {
        var br = (pixels.AsUInt16() & Vector256.Create((ushort)255)).AsInt16();
        var ga = (pixels.AsUInt16() >>> 8).AsInt16();
        var sum = Avx2.MultiplyAddAdjacent(br, Vector256.Create((r << 16) | (ushort)b).AsInt16()) +
                  Avx2.MultiplyAddAdjacent(ga, Vector256.Create((int)(ushort)g).AsInt16());
        return (sum + Vector256.Create((offset << 14) + 8192)) >> 14;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Luma(Vector256<byte> left, Vector256<byte> right, byte* dst)
    {
        var a = Transform(left, 1016, 10064, 2991, 16);
        var b = Transform(right, 1016, 10064, 2991, 16);
        var pairs = Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xd8).AsInt16();
        Sse2.PackUnsignedSaturate(pairs.GetLower(), pairs.GetUpper()).Store(dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> AveragePairs(Vector256<byte> top, Vector256<byte> bottom)
    {
        var vertical = Avx2.Average(top, bottom);
        return Avx2.Average(vertical, (vertical.AsUInt64() >>> 32).AsByte());
    }

    internal static void Convert(ReadOnlySpan<byte> source, int stride, int width, int height,
        Span<byte> y, int yPitch, Span<byte> uv, int uvPitch)
    {
        if (!Supported || width < 2 || height < 2 || width > 4096 || height > 4096 ||
            ((width | height) & 1) != 0 || stride < width * 4 || yPitch < width || uvPitch < width ||
            source.Length < (long)stride * (height - 1) + 4 * width || y.Length < (long)yPitch * height ||
            uv.Length < (long)uvPitch * (height / 2))
            throw new ArgumentException("无效的 NV12 输入。");
        fixed (byte* p = source, py = y, puv = uv)
        {
            if (width * height < 1920 * 1080 || Environment.ProcessorCount < 6)
            {
                ConvertRows(p, stride, width, height, py, yPitch, puv, uvPitch);
                return;
            }
            // Each partition owns complete pairs of scanlines. The synchronous
            // join finishes before leaving the fixed block or submitting to AV.
            nint input = (nint)p, luma = (nint)py, chroma = (nint)puv;
            int bands = Environment.ProcessorCount >= 12 ? 3 : 2;
            Parallel.For(0, bands, band =>
            {
                int top = height / 2 * band / bands;
                int end = height / 2 * (band + 1) / bands;
                ConvertRows((byte*)input + 2 * top * stride, stride, width, 2 * (end - top),
                    (byte*)luma + 2 * top * yPitch, yPitch, (byte*)chroma + top * uvPitch, uvPitch);
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ConvertRows(byte* pixels, int stride, int width, int height, byte* luma, int yPitch,
        byte* chroma, int uvPitch)
    {
        for (int row = 0; row < height; row += 2)
        {
            int x = 0;
            for (; x <= width - 16; x += 16)
            {
                byte* src = pixels + 4 * x;
                var a = Vector256.Load(src);
                var b = Vector256.Load(src + 32);
                var c = Vector256.Load(src + stride);
                var d = Vector256.Load(src + stride + 32);
                Luma(a, b, luma + x);
                Luma(c, d, luma + yPitch + x);
                var even = Avx.Shuffle(AveragePairs(a, c).AsSingle(), AveragePairs(b, d).AsSingle(), 0x88);
                var avg = Avx2.Permute4x64(even.AsInt64(), 0xd8).AsByte();
                var u = Transform(avg, 7196, -5547, -1649, 128);
                var v = Transform(avg, -660, -6536, 7196, 128);
                var uv = u | (v << 8);
                Sse41.PackUnsignedSaturate(uv.GetLower(), uv.GetUpper()).AsByte().Store(chroma + x);
            }
            // Non-aligned screens such as 1366 × 768 must not read into padding.
            for (; x < width; x += 2)
            {
                byte* src = pixels + 4 * x;
                luma[x] = Gray(src);
                luma[x + 1] = Gray(src + 4);
                luma[yPitch + x] = Gray(src + stride);
                luma[yPitch + x + 1] = Gray(src + stride + 4);
                int blue = Avg(src, stride), green = Avg(src + 1, stride), red = Avg(src + 2, stride);
                chroma[x] = (byte)(128 + ((7196 * blue - 5547 * green - 1649 * red + 8192) >> 14));
                chroma[x + 1] = (byte)(128 + ((-660 * blue - 6536 * green + 7196 * red + 8192) >> 14));
            }
            pixels += 2 * stride;
            luma += 2 * yPitch;
            chroma += uvPitch;
        }
        static int Avg(byte* p, int stride) =>
            (((p[0] + p[stride] + 1) >> 1) + ((p[4] + p[stride + 4] + 1) >> 1) + 1) >> 1;
        static byte Gray(byte* p) => (byte)(16 + ((1016 * p[0] + 10064 * p[1] + 2991 * p[2] + 8192) >> 14));
    }
}

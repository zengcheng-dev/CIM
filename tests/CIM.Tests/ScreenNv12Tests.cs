using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Tests;

public static class ScreenNv12Tests
{
    // The optional hardware test supplies three consecutive synthetic pictures.
    // Check ordering against synchronous decode, also on CPUs without AVX2.
    internal static void CheckReadback(byte[] first, byte[] next, byte[] last)
    {
        if (!ScreenHevc.TryRead(first, out int width, out int height, out _, out bool key) || !key)
            throw new Exception("回读测试需要独立关键帧");
        int pitch = width * 4 + 12;
        var pixels = new byte[pitch * height + 64];
        Array.Fill(pixels, (byte)83);
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            nint target = handle.AddrOfPinnedObject() + 32;
            byte[][] frames = [first, next, last];
            ReadOnlySpan<byte> Packet(int i) => frames[i].AsSpan(ScreenHevc.HeaderSize);
            byte[] Digest()
            {
                if (pixels.AsSpan(0, 32).ContainsAnyExcept((byte)83) ||
                    pixels.AsSpan(pixels.Length - 32).ContainsAnyExcept((byte)83))
                    throw new Exception("视频回读写入保护区");
                for (int row = 0; row < height; row++)
                    if (pixels.AsSpan(32 + row * pitch + width * 4, 12).ContainsAnyExcept((byte)83))
                        throw new Exception("视频回读覆盖行尾");
                return SHA256.HashData(pixels);
            }
            foreach (bool hardware in new[] { true, false })
            {
                var expected = new byte[3][];
                using (var sync = new HevcDecoder(width, height, hardware))
                    for (int i = 0; i < frames.Length; i++)
                    {
                        if (!sync.Decode(Packet(i), target, pitch)) throw new Exception("同步回读失败");
                        expected[i] = Digest();
                    }
                using var decoder = new HevcDecoder(width, height, hardware);
                foreach (bool skip in new[] { false, true })
                {
                    int seen = 0;
                    for (int i = 0; i < frames.Length; i++)
                    {
                        if (skip && i == 1)
                        {
                            decoder.DiscardPending();
                            if (decoder.HasPending || decoder.Flush(target, pitch) || !decoder.Advance(Packet(i)))
                                throw new Exception("跳过参考帧后存在过期画面");
                            continue;
                        }
                        Array.Fill(pixels, (byte)83);
                        if (!decoder.DecodeBuffered(Packet(i), target, pitch, out bool ready) ||
                            (!ready && !decoder.HasPending) || (!hardware && decoder.HasPending))
                            throw new Exception("异步回读失败");
                        if (!ready) continue;
                        if (!Digest().SequenceEqual(expected[decoder.HasPending ? i - 1 : i]))
                            throw new Exception("视频回读帧顺序或内容不匹配");
                        seen++;
                    }
                    if (decoder.HasPending)
                    {
                        Array.Fill(pixels, (byte)83);
                        if (decoder.Flush(target, width * 4 - 1) || !decoder.HasPending ||
                            !decoder.Flush(target, pitch) || !Digest().SequenceEqual(expected[^1]))
                            throw new Exception("最后一帧未正确交付");
                        seen++;
                    }
                    if (decoder.HasPending || decoder.Flush(target, pitch) || (!skip && seen != 3))
                        throw new Exception("视频回读重复交付或漏帧");
                }
            }
        }
        finally { handle.Free(); }
    }

    public static void Run()
    {
        if (!Avx2.IsSupported) return;
        var random = new Random(411);
        foreach (int width in new[] { 32, 34, 62, 64, 854, 1920, 2560, 4096 })
        {
            const int height = 12;
            int sy = width + 17, suv = width + 9, pitch = 4 * width + 28;
            var y = new byte[sy * (height - 1) + width];
            var uv = new byte[suv * (height / 2 - 1) + width];
            var bgra = new byte[pitch * height + 2];
            random.NextBytes(y);
            random.NextBytes(uv);
            Array.Fill(bgra, (byte)83);
            if (ScreenBgra.TryConvert(width, height, y.AsSpan(1), sy, uv, suv, bgra, pitch) ||
                ScreenBgra.TryConvert(width, height, y, sy, uv.AsSpan(1), suv, bgra, pitch) ||
                ScreenBgra.TryConvert(width, height, y, sy, uv, suv, bgra.AsSpan(31), pitch) ||
                ScreenBgra.TryConvert(width, height, y, sy, uv, suv, bgra, 4 * width - 1) ||
                ScreenBgra.TryConvert(width, height - 1, y, sy, uv, suv, bgra, pitch) ||
                bgra.AsSpan().ContainsAnyExcept((byte)83))
                throw new Exception("NV12 未拒绝越界参数");
            if (!ScreenBgra.TryConvert(width, height, y, sy, uv, suv, bgra.AsSpan(1), pitch))
                throw new Exception("NV12 转换失败");
            if (bgra[0] != 83 || bgra[^1] != 83) throw new Exception("NV12 写入越界");
            for (int row = 0; row < height; row++)
            {
                for (int x = 0; x < width; x++)
                {
                    double luma = (y[row * sy + x] - 16) * 255.0 / 219;
                    int pair = row / 2 * suv + (x & ~1);
                    double u = uv[pair] - 128, v = uv[pair + 1] - 128;
                    int offset = 1 + row * pitch + 4 * x;
                    static bool Wrong(byte value, double raw) => Math.Abs(value - Math.Clamp(Math.Round(raw), 0, 255)) > 1;
                    if (Wrong(bgra[offset], luma + 2.112402 * u) ||
                        Wrong(bgra[offset + 1], luma - 0.213249 * u - 0.532909 * v) ||
                        Wrong(bgra[offset + 2], luma + 1.792741 * v) || bgra[offset + 3] != 255)
                        throw new Exception($"NV12 色彩错位 {width} 第 {row} 行第 {x} 列");
                }
                if (bgra.AsSpan(1 + row * pitch + 4 * width, pitch - 4 * width).ContainsAnyExcept((byte)83))
                    throw new Exception("NV12 写入行尾填充区");
            }
        }
        Console.WriteLine("通过  NV12 转 BGRA 色彩、非对齐边界与行尾保护");
    }
}

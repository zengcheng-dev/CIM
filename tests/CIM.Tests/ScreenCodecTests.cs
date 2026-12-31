using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using CIM.Core;
using CIM.Desktop;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestScreenRegion()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var encoder = ScreenEncoder.Create() ?? throw new Exception("缺少编码器");
        using var decoder = new ScreenDecoder();
        using var pixels = new SKBitmap(797, 493, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var image = pixels.PeekPixels();
        pixels.Erase(SKColors.White);
        static byte[] Bgra(WriteableBitmap bitmap)
        {
            using var frame = bitmap.Lock();
            byte[] raw = new byte[frame.RowBytes * frame.Size.Height];
            Marshal.Copy(frame.Address, raw, 0, raw.Length);
            return raw;
        }
        foreach (var top in new[] { 0, 64, 190, 233, 452, 480, 4, 89, 298, 99 })
        {
            pixels.Erase(SKColors.Navy, new(0, top, 35, Math.Min(top + 12, 493)));
            encoder.Compress(image, top == 89 ? 60 : 78, top != 298);
            var frame = encoder.Copy();
            using var baseline = new ScreenDecoder();
            using var expected = (WriteableBitmap)baseline.Decode(frame);
            using var result = (WriteableBitmap)decoder.Decode(frame);
            if (!Bgra(expected).AsSpan().SequenceEqual(Bgra(result)))
                throw new Exception($"局部解码在第 {top} 行与完整解码不一致");
        }
        if (decoder.CroppedFrames < 5) throw new Exception("未启用局部解码");
        Console.WriteLine("通过  局部解码、整帧解码逐像素相同，含跨条带、首尾行和画质切换");
    }

    private static void TestScreenCodec()
    {
        TestScreenRegion();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var accelerated = ScreenEncoder.Create() ?? throw new Exception("缺少共享画面编码器");
        using var encoder = new ScreenFrames();
        using var decoder = new ScreenDecoder();
        using var screen = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var pixels = screen.PeekPixels();
        using var canvas = new SKCanvas(screen);
        using var paint = new SKPaint { Color = SKColors.Navy, TextSize = 20, IsAntialias = true };
        canvas.Clear(SKColors.White);
        for (int y = 100; y < screen.Height; y += 48)
            for (int x = 20; x < screen.Width - 120; x += 270)
                canvas.DrawText($"CIM {x} / {y}", x, y, paint);
        var timer = Stopwatch.StartNew();
        double encode = 0, decode = 0;
        const int samples = ScreenProfile.TargetFps;
        for (int i = 0; i <= samples; i++)
        {
            screen.Erase(i % 2 == 0 ? SKColors.Blue : SKColors.Red, new SKRectI(i, 0, i + 96, 64));
            timer.Restart();
            var jpeg = encoder.Encode(pixels, ScreenProfile.Native, i * 1000 / samples) ?? throw new Exception("动态画面未发出");
            if (i > 0) encode += timer.Elapsed.TotalMilliseconds;
            if (!MeetingFrame.ValidJpeg(jpeg) || jpeg.Length > ScreenProfile.MaxFrameBytes)
                throw new Exception("动态画面超过传输限制");
            timer.Restart();
            using var bitmap = decoder.Decode(jpeg) as WriteableBitmap ?? throw new Exception("未使用直接解码");
            if (i > 0) decode += timer.Elapsed.TotalMilliseconds;
            using var frame = bitmap.Lock();
            if (frame.Size is not { Width: 1920, Height: 1080 } ||
                Marshal.ReadByte(frame.Address, 8 * frame.RowBytes + (i + 32) * 4 + (i % 2 == 0 ? 0 : 2)) < 224)
                throw new Exception("共享画面颜色错误或重复使用旧帧");
        }
        try { using var bad = decoder.Decode([255, 216, 255, 217]); throw new Exception("损坏帧未被拒绝"); }
        catch (InvalidDataException) { }
        // A bounded header with no image components reaches the native decoder.
        // The following real frame must still decode after the failed operation.
        byte[] corrupt = [255, 216, 255, 192, 0, 8, 8, 0, 32, 0, 64, 0, 255, 218, 0, 2, 255, 217];
        try { using var bad = decoder.Decode(corrupt); throw new Exception("无内容的共享画面未被拒绝"); }
        catch (InvalidDataException) { }
        foreach (var (width, height) in new[] { (2560, 1440), (2160, 3840), (4096, 2160) })
        {
            using var original = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            original.Erase(SKColors.SkyBlue);
            using var source = original.PeekPixels();
            var jpeg = encoder.Encode(source, ScreenProfile.Native, 2000) ?? throw new Exception("缺少原生尺寸画面");
            using var rendered = decoder.Decode(jpeg);
            if (rendered.PixelSize.Width != width || rendered.PixelSize.Height != height)
                throw new Exception("大屏或竖屏画面尺寸被更改");
            if (width == 4096)
            {
                new Random(8899).NextBytes(source.GetPixelSpan<byte>());
                var noise = encoder.Encode(source, ScreenProfile.Levels[^1], 2017);
                if (noise == null || !MeetingFrame.ValidJpeg(noise) || noise.Length > ScreenProfile.MaxFrameBytes)
                    throw new Exception("高复杂度 4K 画面未在单帧上限内发出");
                using var detailed = decoder.Decode(noise);
                if (detailed.PixelSize != rendered.PixelSize) throw new Exception("压缩改变了原生分辨率");
            }
        }
        Console.WriteLine($"通过  1080p 合成动态画面 {samples} 帧，平均编码 {encode / samples:F1} ms，解码 {decode / samples:F1} ms");
    }
}

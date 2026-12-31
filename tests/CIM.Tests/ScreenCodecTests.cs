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
    private static void TestScreenCodec()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var accelerated = ScreenEncoder.Create() ?? throw new Exception("缺少共享画面编码器");
        using var encoder = new ScreenFrames();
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
        const int samples = 30;
        for (int i = 0; i <= samples; i++)
        {
            screen.Erase(i % 2 == 0 ? SKColors.Blue : SKColors.Red, new SKRectI(i, 0, i + 96, 64));
            timer.Restart();
            var jpeg = encoder.Encode(pixels, ScreenProfile.FullHd, i * 33) ?? throw new Exception("动态画面未发出");
            if (i > 0) encode += timer.Elapsed.TotalMilliseconds;
            if (!MeetingFrame.ValidJpeg(jpeg) || jpeg.Length > ScreenProfile.FullHd.MaxBytes)
                throw new Exception("动态画面超过传输限制");
            timer.Restart();
            using var bitmap = ScreenDecoder.Decode(jpeg) as WriteableBitmap ?? throw new Exception("未使用直接解码");
            if (i > 0) decode += timer.Elapsed.TotalMilliseconds;
            using var frame = bitmap.Lock();
            if (frame.Size is not { Width: 1920, Height: 1080 } ||
                Marshal.ReadByte(frame.Address, 8 * frame.RowBytes + (i + 32) * 4 + (i % 2 == 0 ? 0 : 2)) < 224)
                throw new Exception("共享画面颜色错误或重复使用旧帧");
        }
        try { using var bad = ScreenDecoder.Decode([255, 216, 255, 217]); throw new Exception("损坏帧未被拒绝"); }
        catch (InvalidDataException) { }
        Console.WriteLine($"通过  1080p 合成动态画面 {samples} 帧，平均编码 {encode / samples:F1} ms，解码 {decode / samples:F1} ms");
    }
}

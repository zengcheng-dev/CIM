using System.Buffers.Binary;
using CIM.Core;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

internal static class ScreenStripTests
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
        using var encoder = ScreenEncoder.Create();
        if (encoder == null) return;
        CheckReencoding(encoder, fullChroma: true);
        CheckReencoding(encoder, fullChroma: false);
        Console.WriteLine("通过  4:4:4 与 4:2:0 局部编码逐字节等同于整帧，首尾指针、重启标记、表格文字和换档回退");
        using var image = new SKBitmap(800, 480, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var pixels = image.PeekPixels();
        using var text = new SKPaint { Color = SKColors.Navy, TextSize = 17, IsAntialias = true };
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColors.White);
        for (int y = 72; y < 470; y += 21)
            for (int x = 3; x < 760; x += 105)
                canvas.DrawText($"CIM-{x + y}", x, y, text);
        byte[] Frame(int x)
        {
            image.Erase(SKColors.White, new SKRectI(0, 0, 800, 32));
            image.Erase(SKColors.Blue, new SKRectI(x, 4, x + 16, 24));
            encoder.Compress(pixels, 91, true);
            return encoder.Copy();
        }
        var origin = Frame(0);
        var sender = new ScreenStrips();
        var receiver = new ScreenStrips();
        var lost = new ScreenStrips();
        sender.Sent("a", 1, origin, 0);
        receiver.Expand("a", 1, origin);
        byte[] update = [];
        for (int i = 2; i <= 12; i++)
        {
            var current = Frame(i * 4);
            update = sender.Pack("a", current, i * 17);
            if (update.Length > current.Length / 4) throw new Exception("局部变动仍发送了大部分原始帧。");
            sender.Sent("a", i, update, i * 17);
            if (i == 4) continue; // intentionally skip one update
            var restored = receiver.Expand("a", i, update);
            if (!current.AsSpan().SequenceEqual(restored)) throw new Exception("区域更新未逐字节还原 JPEG。");
            if (lost.Expand("a", i, update) != null || receiver.Expand("b", i, update) != null)
                throw new Exception("缺少底图或共享者不符时合成了画面。");
        }
        if (!sender.MostlyUnchanged || sender.Pack("b", origin, 500) != origin ||
            sender.Pack("a", origin, 1000) != origin)
            throw new Exception("未检测到局部运动，或切换人、定期刷新时遗漏整帧。");
        void Reject(byte[] invalid)
        {
            try { receiver.Expand("a", 14, invalid); }
            catch (InvalidDataException) { return; }
            throw new Exception("损坏的区域被接收。");
        }
        Reject(update[..^1]);
        foreach (int bad in new[] { 0, int.MinValue, int.MaxValue })
        {
            var invalid = update.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(16), bad);
            Reject(invalid);
        }
        BinaryPrimitives.WriteInt32BigEndian(update.AsSpan(12), ScreenProfile.MaxFrameBytes + 1);
        Reject(update);
        sender.Clear();
        if (sender.MostlyUnchanged || sender.Pack("a", origin, 500) != origin)
            throw new Exception("重置后没有先发送完整画面。");
        Console.WriteLine($"通过  区域传输 {origin.Length} → {update.Length} 字节，丢帧恢复、底图隔离与尺寸限制");
    }

    private static void CheckReencoding(ScreenEncoder encoder, bool fullChroma)
    {
        // Use an independent reference encoder so full-frame verification cannot
        // repair state that the next incremental update depends on.
        using var reference = ScreenEncoder.Create() ?? throw new Exception("无法创建整帧对照编码器。");
        const int width = 797, height = 493, quality = 91;
        using var image = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var pixels = image.PeekPixels();
        using var canvas = new SKCanvas(image);
        using var text = new SKPaint { Color = SKColors.Navy, TextSize = 16, IsAntialias = true };
        canvas.Clear(SKColors.White);
        for (int y = 48; y < 468; y += 23)
        {
            image.Erase(SKColors.LightGray, new(0, y, width, y + 1));
            for (int x = 6; x < width - 75; x += 97)
                canvas.DrawText($"CIM {x + y}", x, y + 18, text);
        }
        encoder.Compress(pixels, quality, fullChroma);
        byte[] previous = encoder.Copy();
        if (ScreenBand.Changed(pixels, null) != new ScreenBand(0, height) || ScreenBand.Changed(pixels, pixels) != default)
            throw new Exception("首帧或重复帧的变化范围不正确。");

        void Compare(string name, int top, int bottom, Action edit)
        {
            using var before = image.Copy();
            using var prior = before.PeekPixels();
            if (ScreenBand.Changed(pixels, prior) != default) throw new Exception("相同像素被识别为有变化。");
            edit();
            var band = ScreenBand.Changed(pixels, prior);
            var expectedBand = new ScreenBand(top / 32 * 32, Math.Min(height, (bottom + 31) / 32 * 32));
            if (band != expectedBand) throw new Exception($"{name} 的变化行应为 {expectedBand}，实际为 {band}。");
            byte[] saved = previous.ToArray();
            var patch = encoder.TryPatch(pixels, quality, fullChroma, previous, band);
            reference.Compress(pixels, quality, fullChroma);
            var expected = reference.Copy();
            if (expected.Length > ScreenProfile.MaxFrameBytes || expected.AsSpan().SequenceEqual(saved))
                throw new Exception($"{name} 的测试画面超出上限或没有实质变化。");
            if (patch == null || !patch.AsSpan().SequenceEqual(expected) || !previous.AsSpan().SequenceEqual(saved))
                throw new Exception($"{name} 局部编码与整帧不一致，或修改了底图（{(fullChroma ? "4:4:4" : "4:2:0")}）。");
            previous = patch;
        }

        Compare("左上角指针", 0, 17, () => image.Erase(SKColors.Blue, new(0, 0, 12, 17)));
        Compare("首条带内移动", 0, 32, () =>
        {
            image.Erase(SKColors.White, new(0, 0, 12, 17));
            image.Erase(SKColors.Blue, new(14, 15, 26, 32));
        });
        // Cross the eighth restart marker (RST7), including the wrap to RST0.
        Compare("跨重启标记", 249, 298, () => image.Erase(SKColors.DarkOrange, new(351, 249, 378, 298)));
        Compare("表格单元格", 325, 345, () =>
        {
            image.Erase(SKColors.LightYellow, new(100, 325, 196, 345));
            canvas.DrawText("8,643.20", 103, 341, text);
        });
        Compare("右下角指针", height - 19, height,
            () => image.Erase(SKColors.Green, new(width - 14, height - 19, width, height)));
        Compare("末条带内移动", height - 9, height,
            () => image.Erase(SKColors.Red, new(width - 24, height - 9, width, height)));

        using var baseImage = image.Copy();
        using var basePixels = baseImage.PeekPixels();
        image.Erase(SKColors.Purple, new(0, 0, 18, 18));
        var small = ScreenBand.Changed(pixels, basePixels);
        if (encoder.TryPatch(pixels, quality - 20, fullChroma, previous, small) != null ||
            encoder.TryPatch(pixels, quality, !fullChroma, previous, small) != null)
            throw new Exception("质量或色度采样变化时没有回退整帧编码。");
        image.Erase(SKColors.Teal, new(0, 0, width, height / 2));
        if (encoder.TryPatch(pixels, quality, fullChroma, previous, ScreenBand.Changed(pixels, basePixels)) != null)
            throw new Exception("超过三分之一屏幕的变化仍走局部编码。");
    }
}

using CIM.Desktop;
using SkiaSharp;

namespace CIM.Tests;

public static class GifPreviewTests
{
    public static void Run()
    {
        using var source = Animation(3);
        using var gif = GifPreview.Open(source, true) ?? throw new Exception("未识别 GIF 动画");
        var first = gif.DecodeNext();
        if (first.Width != 2 || first.Height != 1 || first.GetPixel(1, 0) != SKColors.Red ||
            gif.DelayMilliseconds != 120) throw new Exception("GIF 首帧或帧间隔不正确");
        var overlay = gif.DecodeNext();
        if (overlay.GetPixel(0, 0) != SKColors.Red || overlay.GetPixel(1, 0) != SKColors.Lime ||
            gif.DelayMilliseconds < 50) throw new Exception("GIF 局部帧合成或帧率限制失效");
        var restored = gif.DecodeNext();
        if (restored.GetPixel(0, 0) != SKColors.Lime || restored.GetPixel(1, 0) != SKColors.Red)
            throw new Exception("GIF 没有按帧处置方式还原画布");
        if (gif.DecodeNext().GetPixel(0, 0) != SKColors.Red) throw new Exception("GIF 循环播放失败");

        using var single = Animation(1);
        using var tooMany = Animation(301);
        using var large = Animation(3, 2048, 2048);
        if (GifPreview.Open(single, false) != null || GifPreview.Open(tooMany, true) != null ||
            GifPreview.Open(large, false) != null) throw new Exception("静态或超限 GIF 未回退为首帧");
        Console.WriteLine("通过  GIF 局部帧合成、循环播放、帧率及资源限制");
    }

    // Two-colour GIF. Draw a red base, temporarily cover the right pixel in
    // green, restore the base, then cover just the left pixel in green.
    private static MemoryStream Animation(int count, ushort width = 2, ushort height = 1)
    {
        var file = new MemoryStream();
        file.Write("GIF89a"u8);
        file.Write([(byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8),
            0x80, 0, 0, 255, 0, 0, 0, 255, 0]);
        for (int i = 0; i < count; i++)
        {
            file.Write([0x21, 0xf9, 4, (byte)(i == 1 ? 12 : 4), (byte)(i == 0 ? 12 : 1), 0, 0, 0]);
            file.Write([0x2c, (byte)(i == 1 ? 1 : 0), 0, 0, 0, (byte)(i == 0 ? 2 : 1), 0, 1, 0, 0]);
            if (i == 0) file.Write([2, 2, 4, 10, 0]);
            else file.Write([2, 2, 76, 1, 0]);
        }
        file.WriteByte(0x3b);
        file.Position = 0;
        return file;
    }
}

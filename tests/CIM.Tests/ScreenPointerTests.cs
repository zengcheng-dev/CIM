using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CIM.Tests;

public static class ScreenPointerTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        CheckSyntheticPointers();
        Console.WriteLine("通过  共享鼠标热点、大小和形状切换、边缘裁剪、副屏与隐藏状态、GDI 资源释放");
    }

    // Use the shared Windows arrow resource on a generated chart. This is the
    // same hotspot-aware composition path as capture, with no real desktop read.
    [SupportedOSPlatform("windows")]
    internal static void DrawExample(SkiaSharp.SKBitmap chart, int x, int y)
    {
        using var frame = new Bitmap(chart.Width, chart.Height, chart.RowBytes,
            PixelFormat.Format32bppRgb, chart.GetPixels());
        using var graphics = Graphics.FromImage(frame);
        var dc = graphics.GetHdc();
        try
        {
            if (!ScreenPointer.Draw(dc, chart.Width, chart.Height, 1, LoadCursorW(0, 32512), x, y))
                throw new Exception("未能合成演示指针");
        }
        finally { graphics.ReleaseHdc(dc); }
    }

    [DllImport("user32.dll")]
    private static extern nint LoadCursorW(nint instance, nint cursor);

    // The DC belongs to an in-memory bitmap. Never query, set or move the user's cursor.
    [SupportedOSPlatform("windows")]
    private static void CheckSyntheticPointers()
    {
        const int width = 120, height = 90;
        using var frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(frame);
        using var process = Process.GetCurrentProcess();
        nint small = 0, large = 0;
        try
        {
            small = Marker(32, 4, 7, false);
            large = Marker(64, 35, 47, true);
            void Draw(nint cursor, int x, int y)
            {
                graphics.Clear(Color.White);
                var dc = graphics.GetHdc();
                try
                {
                    if (!ScreenPointer.Draw(dc, width, height, 1, cursor, x, y))
                        throw new Exception("未绘制模拟鼠标");
                }
                finally { graphics.ReleaseHdc(dc); }
                if (frame.GetPixel(x, y).ToArgb() != Color.Black.ToArgb())
                    throw new Exception($"鼠标热点错位 ({x},{y})");
            }
            Draw(small, 18, 19);
            Draw(small, 40, 25);
            if (frame.GetPixel(18, 19).ToArgb() != Color.White.ToArgb())
                throw new Exception("鼠标移动后旧位置有残影");
            Draw(large, 40, 25);
            Draw(large, 0, 0);
            Draw(small, width - 1, height - 1);
            graphics.Clear(Color.White);
            var target = graphics.GetHdc();
            try
            {
                foreach (var (state, x, y) in new[] { (0, 3, 4), (2, 3, 4), (3, 3, 4), (1, -1, 0),
                    (1, 0, -1), (1, width, 12), (1, 12, height) })
                    if (ScreenPointer.Draw(target, width, height, (uint)state, small, x, y))
                        throw new Exception("不应在主屏幕绘制隐藏、触控或副屏鼠标");
                if (ScreenPointer.Draw(target, width, height, 1, 0, 20, 20))
                    throw new Exception("无光标句柄时沿用了上一帧鼠标");
                var before = GetGuiResources(process.Handle, 0);
                for (int i = 0; i < 512; i++)
                    if (!ScreenPointer.Draw(target, width, height, 1, i % 2 == 0 ? small : large, 45, 60))
                        throw new Exception("切换模拟鼠标失败");
                if (GetGuiResources(process.Handle, 0) > before + 4)
                    throw new Exception("频繁切换鼠标时未释放 GDI 位图");
            }
            finally { graphics.ReleaseHdc(target); }
        }
        finally
        {
            if (small != 0) DestroyCursor(small);
            if (large != 0) DestroyCursor(large);
        }
    }

    // A single black pixel at a non-central hotspot, transparent elsewhere.
    private static nint Marker(int side, int x, int y, bool color)
    {
        int plane = side * side / 8;
        var bits = new byte[color ? plane : 2 * plane];
        bits.AsSpan(0, plane).Fill(255);
        bits[(y * side + x) / 8] ^= (byte)(0x80 >> (x % 8));
        var info = new IconInfo { HotX = x, HotY = y };
        try
        {
            info.Mask = CreateBitmap(side, color ? side : 2 * side, 1, 1, bits);
            if (color) info.Color = CreateBitmap(side, side, 1, 32, new byte[side * side * 4]);
            if (info.Mask == 0 || color && info.Color == 0) throw new Exception("无法创建模拟鼠标位图");
            var handle = CreateIconIndirect(ref info);
            return handle != 0 ? handle : throw new Exception("无法创建模拟鼠标");
        }
        finally
        {
            if (info.Mask != 0) DeleteObject(info.Mask);
            if (info.Color != 0) DeleteObject(info.Color);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon, HotX, HotY;
        public nint Mask, Color;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint depth, byte[] bits);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint bitmap);
    [DllImport("user32.dll")]
    private static extern nint CreateIconIndirect(ref IconInfo icon);
    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(nint cursor);
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);
}

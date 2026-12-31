using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CIM.Infrastructure;

[SupportedOSPlatform("windows")]
internal static class ScreenPointer
{
    // Both alternating capture buffers run on one thread. Only cache the hotspot,
    // never own the shared cursor or hold either bitmap returned by GetIconInfo.
    [ThreadStatic] private static Shape _shape;
    private struct Shape
    {
        public nint Handle;
        public int HotX, HotY;
        public long Updated, AnimationStart;
    }

    internal static void DrawCurrent(nint dc, int width, int height)
    {
        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (GetCursorInfo(ref cursor))
            Draw(dc, width, height, cursor.Flags, cursor.Handle, cursor.X, cursor.Y);
    }

    internal static bool Draw(nint dc, int width, int height, uint flags, nint handle, int x, int y)
    {
        // Reject hidden and touch-suppressed cursors. The hotspot itself must
        // be on the primary display, even when the image straddles an edge.
        const uint showing = 1, normal = 3, noMirror = 0x10;
        if (flags != showing || handle == 0 || x < 0 || y < 0 || x >= width || y >= height)
            return false;

        long now = Environment.TickCount64;
        ref var shape = ref _shape;
        if (shape.Handle != handle || now - shape.Updated >= 1000)
        {
            if (!GetIconInfo(handle, out var icon)) return false;
            if (icon.Mask != 0) DeleteObject(icon.Mask);
            if (icon.Color != 0) DeleteObject(icon.Color);
            if (icon.HotX < 0 || icon.HotY < 0) return false;
            if (shape.Handle != handle) shape.AnimationStart = now;
            shape.Handle = handle;
            shape.HotX = icon.HotX;
            shape.HotY = icon.HotY;
            shape.Updated = now;
        }

        // Draw in the original capture pixels, before scaling. Without DI_DEFAULTSIZE
        // zero dimensions preserve the native cursor size and its DPI-specific hotspot.
        // Negative origins are intentional: the memory DC clips the image, not the tip.
        int left = x - shape.HotX, top = y - shape.HotY;
        uint step = (uint)((now - shape.AnimationStart) / 66);
        if (DrawIconEx(dc, left, top, handle, 0, 0, step, 0, normal | noMirror)) return true;
        // Animated cursors can have different frame counts. Restart at frame zero
        // on the first unavailable step. A disappearing handle just skips this frame.
        shape.AnimationStart = now;
        if (step != 0 && DrawIconEx(dc, left, top, handle, 0, 0, 0, 0, normal | noMirror)) return true;
        shape = default;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public nint Handle;
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon, HotX, HotY;
        public nint Mask, Color;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo cursor);
    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint cursor, out IconInfo icon);
    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(nint dc, int x, int y, nint cursor,
        int width, int height, uint step, nint brush, uint flags);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint bitmap);
}

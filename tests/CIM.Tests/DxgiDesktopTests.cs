using CIM.Infrastructure;
using SkiaSharp;
using Vortice.DXGI;

namespace CIM.Tests;

// Synthetic descriptors, frame metadata and buffers only. Never open a real output.
public static class DxgiDesktopTests
{
    public static void Run()
    {
        var primary = new OutputDescription
        {
            Monitor = 7, AttachedToDesktop = true, Rotation = ModeRotation.Identity,
            DesktopCoordinates = new(0, 0, 1920, 1080)
        };
        static bool Match(OutputDescription output) => DxgiDesktop.MatchesPrimary(output, 7, 1920, 1080);
        if (!Match(primary) || Match(primary with { Monitor = 8 }) ||
            Match(primary with { AttachedToDesktop = false }) ||
            Match(primary with { DesktopCoordinates = new(-1920, 0, 0, 1080) }) ||
            Match(primary with { DesktopCoordinates = new(0, 0, 2560, 1440) }) ||
            Match(primary with { Rotation = ModeRotation.Rotate180 }))
            throw new Exception("不应共享另一块屏幕或未处理的旋转画面。");

        var state = new DxgiDesktop.FrameState();
        void Observe(OutduplFrameInfo info, bool changed, bool refresh, bool separate)
        {
            if (state.Update(info, out bool copy) != changed || copy != refresh ||
                state.SeparatePointer != separate || !state.Initialized)
                throw new Exception("DXGI 桌面更新或独立鼠标指针状态不符。");
        }
        var pointer = new OutduplFrameInfo { LastMouseUpdateTime = 1, PointerPosition = new() { Visible = true } };
        Observe(pointer, true, true, true); // The first acquisition needs a clean texture.
        Observe(default, false, false, true);
        Observe(new() { LastPresentTime = 2 }, true, true, true);
        Observe(pointer with { LastMouseUpdateTime = 3 }, true, false, true);
        Observe(new() { PointerShapeBufferSize = 128 }, true, false, true);
        Observe(new() { LastMouseUpdateTime = 4 }, true, false, false);
        Observe(new() { LastPresentTime = 5 }, true, true, false);
        CheckRows(12, 12);
        CheckRows(32, 20);
        Console.WriteLine("通过  DXGI 主屏筛选、旋转回退、独立指针移动与隐藏、纹理行距和边界检查");
    }

    private static void CheckRows(int pitch, int stride)
    {
        const int width = 3, row = width * 4, height = 4;
        var source = new byte[(height - 1) * pitch + row];
        for (int i = 0; i < source.Length; i++) source[i] = (byte)(i + 1);
        using var storage = new SKBitmap(stride / 4, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var memory = storage.PeekPixels();
        var bytes = memory.GetPixelSpan<byte>();
        bytes.Fill(0xFF);
        using var destination = new SKPixmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
            storage.GetPixels(), stride);
        DxgiDesktop.CopyRows(source, pitch, destination);
        bytes[0] = 0; // Simulate drawing a cursor in the destination.
        DxgiDesktop.CopyRows(source, pitch, destination);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < stride; x++)
                if (bytes[y * stride + x] != (x < row ? source[y * pitch + x] : 0xFF))
                    throw new Exception("桌面像素行错位、覆盖填充区或未清除上次光标。");
        try { DxgiDesktop.CopyRows(source.AsSpan(0, source.Length - 1), pitch, destination); throw new Exception("接受了截断纹理。"); }
        catch (InvalidDataException) { }
        try { DxgiDesktop.CopyRows(source, row - 1, destination); throw new Exception("接受了错误行距。"); }
        catch (InvalidDataException) { }
    }
}

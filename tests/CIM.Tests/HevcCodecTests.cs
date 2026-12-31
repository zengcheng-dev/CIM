using Avalonia;
using Avalonia.Headless;
using CIM.Core;
using CIM.Desktop;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

internal static class HevcCodecTests
{
    internal static void RunPolicy()
    {
        ScreenNv12Tests.Run();
        if (ScreenNv12.Supported) CheckConversion();
        foreach (int cores in new[] { 2, 8 })
        foreach (int cpuMs in new[] { 9, 50 })
        {
            var policy = new ScreenDecodePolicy(cores);
            for (int i = 0; i < 48; i++) policy.Observe(true, i == 0 ? 200 : 10);
            if (policy.SwitchAtKey()) throw new Exception("单次硬解抖动不应切换设备。");
            for (int i = 0; i < 48; i++) policy.Observe(true, 32);
            if (!policy.UseHardware || policy.SwitchAtKey() != (cores >= 4)) throw new Exception("解码设备切换时机错误。");
            if (cores < 4) continue;
            for (int i = 0; i < 48; i++) policy.Observe(false, cpuMs);
            if (policy.SwitchAtKey() != (cpuMs > 32) || policy.UseHardware != (cpuMs > 32) || policy.SwitchAtKey())
                throw new Exception("解码设备选择错误或反复切换。");
        }
        if (!OperatingSystem.IsWindows()) return;
        var allowed = ScreenProfile.Native with { AllowHevc = true };
        if (ScreenMotion.Suitable(ScreenProfile.Native, 1920, 1080) ||
            ScreenMotion.Suitable(allowed, 1365, 768) ||
            ScreenMotion.Suitable(allowed, 5120, 2880) ||
            !ScreenMotion.Suitable(allowed, 2560, 1440) ||
            ScreenMotion.Bitrate(3840, 2160, allowed) != 48_000_000 ||
            ScreenMotion.Bitrate(1920, 1080, ScreenProfile.Levels[^1]) >= ScreenMotion.Bitrate(1920, 1080, allowed))
            throw new Exception("视频协商、尺寸或码率选择错误。");
        using var small = new SKBitmap(1280, 720, SKColorType.Bgra8888, SKAlphaType.Opaque);
        small.Erase(SKColors.White);
        using var pixels = small.PeekPixels();
        using var frames = new ScreenFrames();
        for (int i = 0; i < 8; i++)
        {
            var frame = frames.EncodeScreen(pixels, allowed, allowed, i * 17, new(0, i == 0 ? 720 : 32));
            if (frame == null || !MeetingFrame.ValidJpeg(frame) || frames.Codec != "JPEG")
                throw new Exception("小范围更新错误切入视频。");
        }
    }

    private static void CheckConversion()
    {
        var random = new Random(709);
        foreach (int w in new[] { 2, 14, 16, 18, 32, 854, 1366, 1920, 2560 })
        {
            // Above the parallel conversion threshold, with a row pair
            // left over when dividing the picture into three bands.
            int h = w == 2560 ? 818 : 8;
            int stride = w * 4 + 12, pitch = w + 13;
            byte[] src = new byte[h * stride], y = new byte[h * pitch], uv = new byte[h / 2 * pitch];
            random.NextBytes(src);
            Array.Fill(y, (byte)255);
            Array.Fill(uv, (byte)255);
            ScreenNv12.Convert(src, stride, w, h, y, pitch, uv, pitch);
            for (int row = 0; row < h; row++)
            {
                for (int x = 0; x < w; x++)
                {
                    int offset = row * stride + 4 * x;
                    double luma = 16 + 219.0 / 255 * (.0722 * src[offset] + .7152 * src[offset + 1] + .2126 * src[offset + 2]);
                    if (Math.Abs(y[row * pitch + x] - luma) > 0.6) throw new Exception("亮度或通道顺序不正确。");
                    if (((row | x) & 1) != 0) continue;
                    double Avg(int i) => (src[i] + src[i + 4] + src[i + stride] + src[i + 4 + stride]) / 4d;
                    double b = Avg(offset), g = Avg(offset + 1), r = Avg(offset + 2);
                    double light = .0722 * b + .7152 * g + .2126 * r;
                    int j = row / 2 * pitch + x;
                    if (Math.Abs(uv[j] - (128 + 112.0 / 255 * (b - light) / .9278)) > 1.1 ||
                        Math.Abs(uv[j + 1] - (128 + 112.0 / 255 * (r - light) / .7874)) > 1.1)
                        throw new Exception("色度采样错误。");
                }
                if (y.AsSpan(row * pitch + w, pitch - w).ContainsAnyExcept((byte)255) ||
                    uv.AsSpan(row / 2 * pitch + w, pitch - w).ContainsAnyExcept((byte)255))
                    throw new Exception("像素转换写入了行尾保护区。");
            }
        }
        Console.WriteLine("通过  AVX2 亮度、色度、行距和非对齐屏幕边界检查");
    }

    // Optional GPU test. Fail explicitly on unsupported machines instead of
    // silently counting fallback JPEG pictures as successful video decodes.
    internal static void RunHardware()
    {
        if (!OperatingSystem.IsWindows() || !ScreenCodecs.Available)
            throw new PlatformNotSupportedException("需要 Windows x64 和配套的 FFmpeg 共享库。");
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var profile = ScreenProfile.Native with { AllowHevc = true };
        using var bitmap = new SKBitmap(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var source = bitmap.PeekPixels();
        using var frames = new ScreenFrames();
        using var viewer = new ScreenDecoder();
        long now = 0;
        byte[] Next()
        {
            for (int i = 0; i < 300; i++)
            {
                now += 17;
                bitmap.Erase(now % 2 == 0 ? SKColors.DarkBlue : SKColors.DarkGreen);
                var data = frames.EncodeScreen(source, profile, profile, now, new(0, bitmap.Height));
                if (data != null && ScreenHevc.IsPacket(data)) return data;
                Thread.Sleep(10);
            }
            throw new InvalidOperationException("HEVC 硬编未输出画面。");
        }
        byte[] ExpectKey()
        {
            var packet = Next();
            if (!ScreenHevc.IsKey(packet)) throw new Exception("缺少独立关键帧。");
            using var image = viewer.DecodeVideo(packet, out var refresh);
            if (refresh || image?.PixelSize != new PixelSize(bitmap.Width, bitmap.Height))
                throw new Exception("关键帧未以原始分辨率显示。");
            return packet;
        }
        ExpectKey();
        _ = Next(); // deliberately lose one picture
        using var missing = viewer.DecodeVideo(Next(), out bool request);
        if (missing != null || !request) throw new Exception("错误使用了丢帧前的参考图。");
        profile = profile with { HevcRefresh = 1 };
        ExpectKey();
        // Even when the queue is never empty, the decoder must keep producing
        // visible pictures rather than waiting for the next periodic IDR.
        for (int i = 0; i < 4; i++)
        {
            Thread.Sleep(35);
            using var late = viewer.DecodeVideo(Next(), out var needsRefresh, behind: true);
            if (needsRefresh || late == null) throw new Exception("持续积压导致画面停更。");
        }
        string codec = frames.Codec, decoded = viewer.Codec;
        now += ScreenFrames.SettleMs;
        var still = frames.EncodeScreen(source, profile, profile, now, default);
        if (still == null || !MeetingFrame.ValidJpeg(still)) throw new Exception("静止后未更新清晰底图。");
        using var slide = viewer.Decode(still);
        ScreenNv12Tests.CheckReadback(ExpectKey(), Next(), Next());
        profile = ScreenProfile.Native;
        var fallback = frames.EncodeScreen(source, profile, profile, now + 17, new(0, bitmap.Height));
        if (fallback == null || !MeetingFrame.ValidJpeg(fallback)) throw new Exception("对端拒绝后未回落。");
        Console.WriteLine($"通过  {codec} → {decoded}，1080p、断帧恢复、静止更新、再次滚动和兼容回退");
    }
}

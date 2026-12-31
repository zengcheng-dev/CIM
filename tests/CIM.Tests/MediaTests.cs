using System.Buffers.Binary;
using System.Diagnostics;
using CIM.Core;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

public static class MediaTests
{
    public static void Run()
    {
        // Only synthetic buffers. Never start capture, open speakers or enumerate user devices here.
        using var media = new MeetingMedia();
        if (media.IsSharing || media.IsTalking || media.ActiveScreenProfile != null)
            throw new Exception("会议设备默认应为关闭状态。");
        media.StopMicrophone();
        media.StopScreen();
        media.DisablePlayback();
        media.Dispose();

        var mixer = new VoiceMixer();
        if (mixer.WaveFormat is not { Channels: 1, SampleRate: 16000, BitsPerSample: 16 })
            throw new Exception("语音格式不符。");
        mixer.Add("a", Pcm(100, short.MaxValue, short.MinValue, 300));
        mixer.Add("b", Pcm(200, 10, -5));
        mixer.Add("invalid", [1, 2, 3]);
        var samples = new byte[14];
        mixer.Read(samples, 2, 10);
        if (!samples.SequenceEqual(Pcm(0, 300, short.MaxValue, short.MinValue, 300, 0, 0)))
            throw new Exception("多人语音混音、限幅或静音填充失败。");
        mixer.Add("a", Pcm(7, 8));
        mixer.Add("a", Pcm(Enumerable.Repeat((short)21, VoiceMixer.QueueSamples).ToArray()));
        mixer.Read(samples, 0, 2);
        if (BinaryPrimitives.ReadInt16LittleEndian(samples) != 21)
            throw new Exception("语音缓存积压时未优先保留新数据。");

        VerifyMixedPackets();

        var full = ScreenProfile.Native;
        if (ScreenProfile.Levels.Any(p => p.Fps != 60 || p.SizeFor(3840, 2160) != (3840, 2160) ||
                p.SizeFor(2160, 3840) != (2160, 3840)))
            throw new Exception("压缩质量变化不应降低原生分辨率或 60 Hz 采集时钟。");
        var load = new CaptureLoad();
        load.Observe(full, TimeSpan.FromMilliseconds(60));
        if (load.Select(full) != full) throw new Exception("不应因单帧抖动而降档。");
        for (int i = 0; i < full.Fps; i++) load.Observe(load.Select(full), TimeSpan.FromMilliseconds(60));
        var limited = load.Select(full);
        if (limited.Level == 0 || load.Select(ScreenProfile.Levels[^1]) != ScreenProfile.Levels[^1])
            throw new Exception("本机负载和网络上限应同时生效。");
        var sparse = load.Select(ScreenProfile.AtLevel(0, true));
        if (sparse.Level != limited.Level || !sparse.PreferDetail)
            throw new Exception("编码繁忙时应保留局部更新的清晰度预算。");
        for (int i = 0; i < limited.Fps * 3; i++) load.Observe(limited, TimeSpan.FromMilliseconds(3));
        if (load.Select(full) != limited) throw new Exception("负载短暂下降时不应立刻升档。");
        for (int i = 0; i < full.Fps * 4 * ScreenProfile.Levels.Count; i++)
            load.Observe(load.Select(full), TimeSpan.FromMilliseconds(3));
        if (load.Select(full) != full) throw new Exception("负载恢复后未逐步升档。");

        for (int i = 0; i < 32; ++i) load.Observe(load.Select(full), TimeSpan.FromMilliseconds(62));
        if (load.Select(full).Level < 2) throw new Exception("持续编码超时未降低负载。");
        for (int i = 0; i < 900; ++i)
            load.Observe(load.Select(full), TimeSpan.FromMilliseconds(i % 21 == 0 ? 55 : 4));
        if (load.Select(full) != full) throw new Exception("偶发抖动导致共享长期停留在低质量档位。");

        ScreenStripTests.Run();
        ScreenPointerTests.Run();
        DxgiDesktopTests.Run();
        if (!OperatingSystem.IsWindows()) return;
        using var cancel = new CancellationTokenSource();
        using var pacer = new ScreenPacer(cancel.Token);
        cancel.Cancel();
        try { pacer.WaitUntil(Stopwatch.GetTimestamp() + Stopwatch.Frequency); throw new Exception("共享计时器未及时取消。"); }
        catch (OperationCanceledException) { }
        VerifyCapturePipeline();

        using var encoder = new ScreenFrames();
        foreach (var (w, h, expectedW, expectedH) in new[]
                 { (2560, 1440, 2560, 1440), (900, 1200, 900, 1200), (80, 60, 80, 60), (5120, 1440, 4096, 1152) })
        {
            using var image = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var pixels = image.PeekPixels();
            image.Erase(SKColors.Red);
            var frame = encoder.Encode(pixels, full, 0) ?? throw new Exception("画面变化时应立即编码。");
            using var decoded = SKBitmap.Decode(frame);
            if (frame.Length > full.MaxBytes || frame[0] != 0xff || frame[1] != 0xd8 ||
                decoded.Width != expectedW || decoded.Height != expectedH || decoded.GetPixel(10, 10).Red < 240)
                throw new Exception("共享画面 JPEG 编解码或缩放比例不正确。");
            using var copy = image.Copy();
            using var previous = copy.PeekPixels();
            if (!ScreenFrames.Identical(pixels, previous) ||
                encoder.Encode(pixels, full, 16, true) != null || encoder.Encode(pixels, full, 999, true) != null ||
                !ReferenceEquals(encoder.Encode(pixels, full, 1000, true), frame))
                throw new Exception("静止画面应每秒复用一帧。");
            image.Erase(SKColors.Blue, new SKRectI(w - 1, h - 1, w, h));
            if (ScreenFrames.Identical(pixels, previous) || encoder.Encode(pixels, full, 1017) == null)
                throw new Exception("未检测到画面末端单个像素的变化。");
        }

        // High entropy stresses the size cap. A profile change must not reuse an incompatible cached frame.
        using var noisy = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var noise = noisy.PeekPixels();
        new Random(777).NextBytes(noise.GetPixelSpan<byte>());
        foreach (var profile in ScreenProfile.Levels)
        {
            var bytes = encoder.Encode(noise, profile, 2000, same: profile.Level != 0);
            if (bytes == null || bytes.Length > profile.MaxBytes)
                throw new Exception($"复杂画面未按第 {profile.Level} 档控制体积。");
            using var image = SKBitmap.Decode(bytes);
            if (image.Width != 1920 || image.Height != 1080)
                throw new Exception("调整压缩率不应改变画面尺寸。");
        }

        // A moving 1080p region should converge towards the per-tick budget.
        // A pause grants one clear still image, followed only by cached refreshes.
        using var motion = new ScreenFrames();
        noisy.Erase(SKColors.White, new SKRectI(0, 320, 1920, 1080));
        int movingBytes = 0;
        for (int i = 0; i <= 12; i++)
        {
            noisy.Erase(SKColors.Navy, new SKRectI(i * 10, 400, i * 10 + 10, 440));
            var jpeg = motion.Encode(noise, full, i * 1000 / ScreenProfile.TargetFps)
                ?? throw new Exception("连续运动时遗漏画面。");
            if (i >= 5) movingBytes += jpeg.Length;
        }
        if (movingBytes / 8 > ScreenProfile.BytesPerSecond / ScreenProfile.TargetFps * 1.15 ||
            motion.Encode(noise, full, 349, same: true) != null)
            throw new Exception("连续运动未控制单帧体积，或静止不足 150 毫秒便重复发送。");
        var still = motion.Encode(noise, full, 350, same: true);
        if (still == null || still.Length <= movingBytes / 8 ||
            motion.Encode(noise, full, 1349, same: true) != null ||
            !ReferenceEquals(still, motion.Encode(noise, full, 1350, same: true)))
            throw new Exception("静止后未恢复清晰画面，或未按秒复用已编码画面。");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void VerifyCapturePipeline()
    {
        long step = ScreenFrames.NextDeadline(0, 0);
        long deadline = 0;
        for (int i = 0; i < 600; i++) deadline = ScreenFrames.NextDeadline(deadline, deadline + step / 3);
        if (Math.Abs(deadline - 10 * Stopwatch.Frequency) > 600 ||
            ScreenFrames.NextDeadline(deadline, deadline + 3 * step) != deadline + 4 * step)
            throw new Exception("60 Hz 采集计时随调度抖动漂移，或在停顿后补发过期帧。");

        using var frames = new ScreenFrames();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var overlapped = new ManualResetEventSlim();
        var info = new SKImageInfo(320, 180, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var a = new SKBitmap(info);
        using var b = new SKBitmap(info);
        using var first = a.PeekPixels();
        using var second = b.PeekPixels();
        a.Erase(SKColors.Red);
        b.Erase(SKColors.Blue);
        int sent = 0;
        try
        {
            frames.Run((slot, _) =>
            {
                if (slot == 1) overlapped.Set();
                return slot == 0 ? first : second;
            }, () => ScreenProfile.Levels[^1], (profile, jpeg) =>
            {
                if (sent == 0) overlapped.Wait(stop.Token);
                using var decoded = SKBitmap.Decode(jpeg);
                var color = decoded.GetPixel(10, 10);
                if (profile is not { Width: 320, Height: 180, Fps: 60 } ||
                    (sent % 2 == 0 ? color.Red : color.Blue) < 220)
                    throw new Exception("采集缓冲区被提前复用，或实际输出尺寸错误。");
                if (++sent == 6) stop.Cancel();
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (sent != 6) throw new Exception("下一帧采集与上一帧处理未并行，或取消后仍有输出。");
    }

    // Compare ring wraparound, old audio eviction, reused buffers, odd counts and silence to a simple FIFO.
    private static void VerifyMixedPackets()
    {
        var mixer = new VoiceMixer();
        var queues = new[] { new Queue<short>(), new Queue<short>(), new Queue<short>() };
        var random = new Random(721);
        for (int i = 0; i < 250; i++)
        {
            int id = random.Next(queues.Length);
            var pcm = new short[random.Next(1, 4097)];
            for (int n = 0; n < pcm.Length; n++)
            {
                pcm[n] = (short)random.Next(short.MinValue, short.MaxValue + 1);
                queues[id].Enqueue(pcm[n]);
            }
            mixer.Add(id.ToString(), Pcm(pcm));
            while (queues[id].Count > VoiceMixer.QueueSamples) queues[id].Dequeue();
            int count = i % 17 == 0 ? 8201 : random.Next(440, 3401);
            byte[] output = new byte[count + 4];
            Array.Fill(output, (byte)0x7D);
            int written = mixer.Read(output, 2, count);
            if (written != count / 2 * 2 || output[1] != 0x7D || output[written + 2] != 0x7D)
                throw new Exception("混音写入边界错误。");
            for (int j = 2; j < written + 2; j += 2)
            {
                int sum = 0;
                foreach (var queue in queues)
                    if (queue.TryDequeue(out var next)) sum += next;
                if (BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(j)) != Math.Clamp(sum, short.MinValue, short.MaxValue))
                    throw new Exception("多人语音跨包混音顺序错误。");
            }
        }
    }

    private static byte[] Pcm(params short[] samples)
    {
        var buffer = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 2), samples[i]);
        return buffer;
    }
}

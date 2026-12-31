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

        var full = ScreenProfile.FullHd;
        var load = new CaptureLoad();
        load.Observe(full, TimeSpan.FromMilliseconds(60));
        if (load.Select(full) != full) throw new Exception("不应因单帧抖动而降档。");
        for (int i = 0; i < full.Fps; i++) load.Observe(load.Select(full), TimeSpan.FromMilliseconds(60));
        var limited = load.Select(full);
        if (limited.Level == 0 || load.Select(ScreenProfile.Levels[^1]) != ScreenProfile.Levels[^1])
            throw new Exception("本机负载和网络上限应同时生效。");
        for (int i = 0; i < limited.Fps * 3; i++) load.Observe(limited, TimeSpan.FromMilliseconds(3));
        if (load.Select(full) != limited) throw new Exception("负载短暂下降时不应立刻升档。");
        for (int i = 0; i < full.Fps * 4 * ScreenProfile.Levels.Count; i++)
            load.Observe(load.Select(full), TimeSpan.FromMilliseconds(3));
        if (load.Select(full) != full) throw new Exception("负载恢复后未逐步升档。");

        for (int i = 0; i < 32; ++i) load.Observe(load.Select(full), TimeSpan.FromMilliseconds(62));
        if (load.Select(full).Level < 2) throw new Exception("持续编码超时未降低负载。");
        for (int i = 0; i < 900; ++i)
            load.Observe(load.Select(full), TimeSpan.FromMilliseconds(i % 21 == 0 ? 55 : 4));
        if (load.Select(full) != full) throw new Exception("偶发抖动导致共享长期停留在低帧率档位。");

        if (!OperatingSystem.IsWindows()) return;
        using var cancel = new CancellationTokenSource();
        using var pacer = new ScreenPacer(cancel.Token);
        cancel.Cancel();
        try { pacer.WaitUntil(Stopwatch.GetTimestamp() + Stopwatch.Frequency); throw new Exception("共享计时器未及时取消。"); }
        catch (OperationCanceledException) { }

        using var encoder = new ScreenFrames();
        foreach (var (w, h, expectedW, expectedH) in new[] { (2560, 1440, 1920, 1080), (900, 1200, 810, 1080), (80, 60, 80, 60) })
        {
            using var image = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var pixels = image.PeekPixels();
            image.Erase(SKColors.Red);
            var frame = encoder.Encode(pixels, full, 0) ?? throw new Exception("画面变化时应立即编码。");
            using var decoded = SKBitmap.Decode(frame);
            if (frame.Length > full.MaxBytes || frame[0] != 0xff || frame[1] != 0xd8 ||
                decoded.Width != expectedW || decoded.Height != expectedH || decoded.GetPixel(10, 10).Red < 240)
                throw new Exception("共享画面 JPEG 编解码或缩放比例不正确。");
            if (encoder.Encode(pixels, full, 33) != null || encoder.Encode(pixels, full, 999) != null ||
                !ReferenceEquals(encoder.Encode(pixels, full, 1000), frame))
                throw new Exception("静止画面应每秒复用一帧。");
            image.Erase(SKColors.Blue, new SKRectI(4, 4, 16, 16));
            if (encoder.Encode(pixels, full, 1034) == null) throw new Exception("未检测到局部画面变化。");
        }

        // High entropy stresses the size cap. A profile change must not reuse an incompatible cached frame.
        using var noisy = new SKBitmap(new SKImageInfo(full.Width, full.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var noise = noisy.PeekPixels();
        new Random(777).NextBytes(noise.GetPixelSpan<byte>());
        foreach (var profile in ScreenProfile.Levels)
        {
            var bytes = encoder.Encode(noise, profile, 2000);
            if (bytes == null || bytes.Length > profile.MaxBytes)
                throw new Exception($"复杂画面未按第 {profile.Level} 档控制体积。");
            using var image = SKBitmap.Decode(bytes);
            if (image.Width > profile.Width || image.Height > profile.Height)
                throw new Exception("降档后复用了更高分辨率的上一帧。");
        }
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

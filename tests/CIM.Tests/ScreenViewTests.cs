using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

public static partial class DesktopTests
{
    internal static void RunScreenView()
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            { UseHeadlessDrawing = false }).SetupWithoutStarting();
        TestScreenRegion();
        CheckScreenSurfaces();
        string self = new('A', 64), source = new('B', 64);
        var session = new MeetingSession(new("view", "group:screen", self, "林晓"),
            new(self, "林晓", Relationship.None), [self, source], _ => { }, () => false, false);
        if (!session.TryAdmit(new(source, "陈雨", Relationship.None), out _)) throw new Exception("未能加入测试会议");
        var host = new MeetingWindow(session, self, "项目周会");
        host.Show();
        try
        {
            session.Receive(new(MeetingOp.Share, source, []));
            var image = host.FindControl<Image>("DisplayFrame")!;
            void Send(byte[] jpeg) => session.Receive(new(MeetingOp.Screen, source, jpeg));
            WaitUntil(() => image.IsEffectivelyVisible);
            for (int i = 0; i < 3; i++)
            {
                Send(Convert.FromBase64String(MeetingTests.BlackPixel));
                WaitUntil(() => image.Source?.Size.Width == 1);
                Send([255, 216, 255, 192, 0, 8, 8, 0, 1, 0, 1, 0, 255, 218, 0, 2, 255, 217]);
                WaitUntil(() => image.Source == null);
            }
            TestSharedScreenView(host, Send, image, Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR"));
            session.Receive(new(MeetingOp.Stop, source, []));
            WaitUntil(() => image.Source == null && host.WindowState != WindowState.FullScreen);
        }
        finally { host.Close(); }
    }

    private static void CheckScreenSurfaces()
    {
        using var pool = new ScreenSurfaces();
        var retired = pool.Rent(2560, 1440);
        using var current = pool.Rent(2560, 1440);
        pool.Retire(retired);
        var next = pool.Rent(2560, 1440);
        if (!ReferenceEquals(next, retired) || ReferenceEquals(next, current))
            throw new Exception("复用了仍在显示的位图或没有回收旧位图");
        pool.Retire(next);
        using var resized = pool.Rent(1440, 2560);
        if (resized.PixelSize != new PixelSize(1440, 2560) ||
            MeetingWindow.ScreenInterpolation(1, true) != Avalonia.Media.Imaging.BitmapInterpolationMode.None ||
            MeetingWindow.ScreenInterpolation(.5, false) != Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality ||
            MeetingWindow.ScreenInterpolation(.5, true) != Avalonia.Media.Imaging.BitmapInterpolationMode.LowQuality ||
            MeetingWindow.ScreenInterpolation(1.5, true) != Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality)
            throw new Exception("原始像素、静止和动态缩放策略错误");
        Console.WriteLine("通过  位图交替复用、横竖屏切换与静止画质恢复");
    }

    // Real loopback, synthetic pixels. Count changes submitted to the Avalonia image
    // control, which are distinct from both network throughput and monitor refresh.
    internal static void MeasurePlayback(MeetingSession presenter, MeetingSession viewer, bool scroll) =>
        WithViewer(viewer, image => MeasurePlayback(presenter, viewer, image, scroll: scroll));

    private static void WithViewer(MeetingSession viewer, Action<Image> test)
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            { UseHeadlessDrawing = false }).SetupWithoutStarting();
        var host = new MeetingWindow(viewer, viewer.HostId, "屏幕共享测试");
        host.Show();
        try
        {
            var image = host.FindControl<Image>("DisplayFrame")!;
            WaitUntil(() => image.IsEffectivelyVisible);
            test(image);
        }
        finally { host.Close(); }
    }

    private static void MeasurePlayback(MeetingSession presenter, MeetingSession viewer, Image image,
        Action<CancellationToken>? input = null, bool scroll = false)
    {
        int seconds = ScreenThroughputTests.Seconds;
        long baseline = presenter.HostLink.ScreenSent;
        long payload = presenter.HostLink.ScreenPayload;
        int encoded = 0, generated = 0, received = 0, detail = 0;
        var updates = new List<long>(ScreenThroughputTests.Count + 8);
        var arrivals = new ConcurrentQueue<long>();
        var samples = new List<(string Codec, byte[] Pixels)>(seconds);
        var host = (MeetingWindow)TopLevel.GetTopLevel(image)!;
        var submitted = new ConcurrentDictionary<uint, double>();
        var capture = new List<double>();
        var encode = new List<double>();
        var timing = new List<(double Transport, double Queue, double Decode, double Work, double Present, double At, string Codec)>();
        int video = 0, keys = 0;
        string encoder = "", lastCodec = "";
        bool expectHevc = presenter.ScreenTarget.AllowHevc;
        byte[] original = [];
        const int top = 80, rows = 96;
        var (width, height) = ScreenThroughputTests.PlaybackSize;
        void Receive(string _, byte[] jpeg)
        {
            arrivals.Enqueue(Stopwatch.GetTimestamp());
            Interlocked.Increment(ref received);
            if (ScreenHevc.IsPacket(jpeg))
            {
                if (ScreenHevc.IsKey(jpeg)) Interlocked.Increment(ref keys);
                Interlocked.Increment(ref video);
            }
        }
        viewer.ScreenReceived += Receive;
        long bytes = 0;
        using var sample = new SKBitmap(width, rows, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var samplePixels = sample.PeekPixels();
        void Count(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property != Image.SourceProperty || image.Source is not Avalonia.Media.Imaging.Bitmap bitmap) return;
            updates.Add(Stopwatch.GetTimestamp());
            if (bitmap.PixelSize != new PixelSize(width, height)) throw new Exception("合成画面分辨率变化。");
        }
        static double Now() => Stopwatch.GetElapsedTime(0).TotalMilliseconds;
        static uint Sequence(byte[] data) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8));
        host.FramePresented = picture =>
        {
            var now = Now();
            if (picture.IsVideo && submitted.TryGetValue(Sequence(picture.Data), out double sent))
                timing.Add((picture.ReceivedMs - sent, picture.DecodeStartedMs - picture.ReceivedMs,
                    picture.DecodedMs - picture.DecodeStartedMs, picture.DecodeWorkMs, now - picture.DecodedMs, now, picture.Codec));
            // Sample the actual decoded surface, separating startup JPEG from video.
            if (updates.Count % ScreenThroughputTests.Fps == 20)
            {
                var bitmap = (Avalonia.Media.Imaging.Bitmap)image.Source!;
                bitmap.CopyPixels(new PixelRect(0, top, width, rows), sample.GetPixels(), sample.ByteCount, sample.RowBytes);
                samples.Add((picture.Codec, samplePixels.GetPixelSpan<byte>().ToArray()));
            }
        };
        using var duration = new CancellationTokenSource();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 10));
        Task? moves = null;
        var work = Task.Factory.StartNew(() =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var frames = new ScreenFrames
            {
                VideoEncoded = (before, during) => { capture.Add(before.TotalMilliseconds); encode.Add(during.TotalMilliseconds); }
            };
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var first = new SKBitmap(info);
            using var second = new SKBitmap(info);
            using var a = first.PeekPixels();
            using var b = second.PeekPixels();
            using var paint = new SKPaint { Color = SKColors.Navy, TextSize = 22 };
            foreach (var bitmap in new[] { first, second })
            {
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.White);
                for (int y = 110; y < height; y += 48)
                    for (int x = 20; x < width - 120; x += 260)
                        canvas.DrawText($"CIM {x} / {y}", x, y, paint);
            }
            // The first two text rows remain identical as the bar moves above them.
            original = a.GetPixelSpan<byte>().Slice(top * a.RowBytes, rows * a.RowBytes).ToArray();
            // The frozen header doubles as the quality reference. Rotate the
            // rest of the sheet in memory without charging text rasterization
            // or disk I/O to the capture loop.
            using var sheet = scroll ? first.Copy() : null;
            using var cells = sheet?.PeekPixels();
            duration.CancelAfter(TimeSpan.FromSeconds(seconds));
            if (input != null)
                moves = Task.Factory.StartNew(() => input(duration.Token), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                frames.Run((slot, _) =>
                {
                    var target = slot == 0 ? first : second;
                    int x = ++generated * 5 % (width - 240);
                    target.Erase(SKColors.White, new(0, 0, width, 72));
                    target.Erase(SKColors.CornflowerBlue, new(x, 0, x + 240, 60));
                    var pixels = slot == 0 ? a : b;
                    if (cells != null)
                    {
                        int start = (top + rows) * a.RowBytes;
                        var src = cells.GetPixelSpan<byte>()[start..];
                        var dst = pixels.GetPixelSpan<byte>()[start..];
                        int offset = generated * 5 % (height - top - rows) * a.RowBytes;
                        src[offset..].CopyTo(dst);
                        src[..offset].CopyTo(dst[(src.Length - offset)..]);
                    }
                    return pixels;
                }, () => presenter.ScreenTarget, (profile, jpeg) =>
                {
                    if (profile.PreferDetail) detail++;
                    if (OperatingSystem.IsWindows()) lastCodec = frames.Codec;
                    if (ScreenHevc.IsPacket(jpeg))
                    {
                        encoder = lastCodec;
                        submitted[Sequence(jpeg)] = Now();
                    }
                    encoded++;
                    bytes += jpeg.Length;
                    presenter.SendCapturedScreen(jpeg);
                }, duration.Token);
            }
            catch (OperationCanceledException) when (duration.IsCancellationRequested) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        image.PropertyChanged += Count;
        using var drain = new CancellationTokenSource();
        _ = work.ContinueWith(_ => drain.CancelAfter(250), TaskScheduler.Default);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(watchdog.Token, drain.Token);
        try { Dispatcher.UIThread.MainLoop(stop.Token); }
        finally
        {
            duration.Cancel();
            image.PropertyChanged -= Count;
            host.FramePresented = null;
            viewer.ScreenReceived -= Receive;
        }
        try { work.GetAwaiter().GetResult(); }
        finally { moves?.GetAwaiter().GetResult(); }
        int shown = updates.Count;
        if (shown < 2 || shown > received || received > encoded || viewer.IsClosed || watchdog.IsCancellationRequested)
            throw new Exception("动态帧播放中断或重复提交");
        Console.WriteLine($"局部优化 {detail}/{encoded} 帧，实际发送载荷 {(presenter.HostLink.ScreenPayload - payload) / 1024d / 1024 / seconds:F2} MiB/s，整帧编码 {bytes / 1024d / 1024 / seconds:F2} MiB/s");
        Console.WriteLine($"{height}p 合成{(scroll ? "滚动表格" : "办公画面")}本机 {viewer.ScreenRoute} 回环 {seconds} 秒，生成 {generated}、编码 {encoded}、" +
            $"发出 {presenter.HostLink.ScreenSent - baseline}、收到 {received}、界面更新 {shown} 帧 " +
            $"({(double)shown / seconds:F1} fps)，平均 {bytes / 1024d / encoded:F1} KiB，不含桌面读取或显示器刷新");
        Console.WriteLine($"接收{ScreenThroughputTests.FrameGaps(arrivals.ToArray())}，界面{ScreenThroughputTests.FrameGaps(updates)}");
        if (expectHevc || video > 0)
        {
            int shownVideo = timing.Count;
            double elapsed = shownVideo > 1 ? (timing[^1].At - timing[0].At) / 1000 : 0;
            Console.WriteLine($"HEVC {encoder} 收到 {video} 帧，关键帧 {keys}，结束编码 {lastCodec}，" +
                $"切入后界面更新 {(elapsed > 0 ? (shownVideo - 1) / elapsed : 0):F1} fps");
            if (elapsed >= 1)
            {
                var perSecond = Enumerable.Range(0, (int)elapsed)
                    .Select(i => timing.Count(t => (int)((t.At - timing[0].At) / 1000) == i));
                Console.WriteLine("从首张视频画面开始，每个完整秒内的界面更新次数 " + string.Join(" / ", perSecond));
            }
            if (video < 2 || keys < 1 || lastCodec == "JPEG") throw new Exception("硬件视频链路没有持续运行。");
            static string Times(IEnumerable<double> values)
            {
                var a = values.Order().ToArray();
                return $"{a[a.Length / 2]:F2}/{a[(int)(a.Length * .95)]:F2}";
            }
            if (timing.Count == 0) throw new Exception("界面没有显示 HEVC 画面。");
            Console.WriteLine($"视频阶段 p50/p95 毫秒，合成及等待编码 {Times(capture)}，编码提交 {Times(encode)}");
            foreach (var group in timing.GroupBy(t => t.Codec))
                Console.WriteLine($"{group.Key} 显示 {group.Count()} 帧，传输 {Times(group.Select(t => t.Transport))}，" +
                    $"排队 {Times(group.Select(t => t.Queue))}，单次处理 {Times(group.Select(t => t.Work))}，" +
                    $"含缓冲解码 {Times(group.Select(t => t.Decode))}，等待显示 {Times(group.Select(t => t.Present))}，" +
                    $"提交传输至界面 {Times(group.Select(t => t.Transport + t.Queue + t.Decode + t.Present))}");
        }
        if (samples.Count == 0) throw new Exception("缺少界面样本。");
        foreach (var group in samples.GroupBy(s => s.Codec))
        {
            Console.Write(group.Key + " ");
            MeasureTextEdges(original, new PixelRect(0, top, width, rows), group.Select(s => s.Pixels).ToArray());
        }
    }

    private static void MeasureTextEdges(byte[] original, PixelRect region, byte[][] samples)
    {
        // Score both sides of strong glyph edges, not the white page around
        // them. Navy on white has its strongest contrast in the red channel.
        int stride = region.Width * 4;
        var edges = new List<int>();
        for (int y = 1; y < region.Height - 1; y++)
            for (int x = 1; x < region.Width - 1; x++)
            {
                int offset = y * stride + x * 4, red = offset + 2;
                if (Math.Abs(original[red] - original[red - 4]) >= 64 ||
                    Math.Abs(original[red] - original[red + 4]) >= 64 ||
                    Math.Abs(original[red] - original[red - stride]) >= 64 ||
                    Math.Abs(original[red] - original[red + stride]) >= 64)
                    edges.Add(offset);
            }
        if (edges.Count == 0) throw new Exception("合成画面缺少文字边缘。");
        if (samples.Length == 0) throw new Exception("缺少界面样本。");
        int count = 0;
        long rgbError = 0;
        double lumaError = 0;
        foreach (var actual in samples)
        {
            foreach (int i in edges)
            {
                int b = original[i] - actual[i], g = original[i + 1] - actual[i + 1], r = original[i + 2] - actual[i + 2];
                rgbError += r * r + g * g + b * b;
                // Separate JPEG luma loss from chroma subsampling around colored text.
                double y = .299 * r + .587 * g + .114 * b;
                lumaError += y * y;
            }
            count++;
        }
        double Psnr(double error) => 10 * Math.Log10(255d * 255 * edges.Count * count / error);
        Console.WriteLine($"文字边缘 PSNR，亮度 {Psnr(lumaError):F2} dB、RGB {Psnr(rgbError / 3d):F2} dB（越高越接近原图，" +
            $"界面采样 {count} 帧，每帧 {edges.Count} 个边缘像素，未计入窗口缩放）");
    }

    private static void TestSharedScreenView(MeetingWindow host, Action<byte[]> send, Image image, string? previews)
    {
        Button Tool(string name) => host.FindControl<Button>(name)!;
        var viewport = host.FindControl<Canvas>("ScreenViewport")!;
        void Share(int width, int height)
        {
            using var bitmap = new SKBitmap(width, height);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor(20, 38, 74));
            using var panel = new SKPaint { Color = new(41, 111, 243), IsAntialias = true };
            canvas.DrawRoundRect(80, 80, width - 160, height - 160, 50, 50, panel);
            panel.Color = SKColors.White;
            panel.TextAlign = SKTextAlign.Center;
            panel.TextSize = width / 14;
            canvas.DrawText($"{width}  x  {height}", width / 2, height / 2, panel);
            using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
            send(jpeg.ToArray());
            WaitUntil(() => image.Source?.Size.Width == width && image.Source.Size.Height == height);
            host.UpdateLayout();
        }
        Share(2560, 1440);
        if (image.Bounds.Width > viewport.Bounds.Width + 1 || image.Bounds.Height > viewport.Bounds.Height + 1)
            throw new Exception("默认未完整显示对方屏幕");
        Click(Tool("ActualSize"));
        host.UpdateLayout();
        if (Math.Abs(image.Bounds.Width * host.RenderScaling - 2560) > 1)
            throw new Exception("原始大小没有按物理像素显示");
        var center = viewport.TranslatePoint(new Point(140, 160), host)!.Value;
        double before = Canvas.GetLeft(image);
        host.MouseDown(center, MouseButton.Left);
        host.MouseMove(center + new Vector(75, 45), RawInputModifiers.LeftMouseButton);
        host.MouseUp(center + new Vector(75, 45), MouseButton.Left);
        if (Canvas.GetLeft(image) <= before) throw new Exception("放大后不能拖动画面");
        Click(Tool("ZoomIn"));
        if (image.Width <= 2560 / host.RenderScaling) throw new Exception("放大无效");
        Click(Tool("ZoomOut"));
        Click(Tool("FitSize"));
        Click(Tool("FullScreenButton"));
        host.UpdateLayout();
        if (host.WindowState != WindowState.FullScreen || Tool("BoardTab").IsEffectivelyVisible ||
            Tool("LeaveButton").IsEffectivelyVisible || viewport.Bounds.Width < host.ClientSize.Width - 1 ||
            viewport.Bounds.Height < host.ClientSize.Height - 1) throw new Exception("共享画面没有占满窗口");
        if (!string.IsNullOrWhiteSpace(previews))
        {
            using var preview = host.CaptureRenderedFrame() ?? throw new Exception("全屏投屏无法显示");
            preview.Save(Path.Combine(previews, "screen-full.png"));
        }
        host.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        host.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        WaitUntil(() => Tool("BoardTab").IsEffectivelyVisible && host.WindowState != WindowState.FullScreen);
        Share(1440, 2560);
        if (Math.Abs(image.Width / image.Height - 1440d / 2560) > .001 ||
            image.Bounds.Height > viewport.Bounds.Height + 1) throw new Exception("切换到纵向屏幕后显示比例错误");
        host.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
        host.KeyReleaseQwerty(PhysicalKey.F11, RawInputModifiers.None);
        WaitUntil(() => host.WindowState == WindowState.FullScreen);
        Console.WriteLine("通过  2K 横竖屏、原始像素、缩放、平移、全屏与 Esc 还原");
    }
}

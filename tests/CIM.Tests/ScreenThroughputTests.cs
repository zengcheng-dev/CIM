using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using CIM.Core;
using SkiaSharp;

namespace CIM.Tests;

// Optional --screen-throughput. Time the path from the encoder's output to
// ScreenReceived, including sender queueing, TLS tickets and UDP reassembly.
public static class ScreenThroughputTests
{
    internal const int Fps = 60;
    internal static int Seconds { get; set; } = 5;
    internal static int Count => Seconds * Fps;
    internal static (int Width, int Height) PlaybackSize { get; set; } = (1920, 1080);

    public static Task RunAsync(string directory, bool playback = false, bool scroll = false, bool hevc = false) =>
        WithPeersAsync(directory, (source, destination) =>
        {
            source.EnableHevc = destination.EnableHevc = hevc;
            return RunAsync(source, destination, playback, scroll);
        });

    internal static async Task WithPeersAsync(string directory, Func<ChatNode, ChatNode, Task> test)
    {
        var a = new LocalPeers();
        var b = new LocalPeers();
        ChatNode Node(string name, LocalPeers peers)
        {
            var path = Path.Combine(directory, name);
            return new ChatNode(new ChatStore(path), new Transport(path), (_, _, _) => peers);
        }
        await using var source = Node("presenter", a);
        await using var destination = Node("viewer", b);
        source.Start("演示者");
        destination.Start("观看者");
        a.Add(destination);
        b.Add(source);
        await test(source, destination);
    }

    private static async Task RunAsync(ChatNode source, ChatNode destination, bool playback, bool scroll)
    {
        if (!playback) Console.WriteLine($"本机回环双节点，{Fps} fps × {Seconds} 秒。计时从提交 JPEG 到接收回调，不含采集、编解码和绘制。");
        foreach (var (width, height) in new[] { (1920, 1080), (2560, 1440) })
        {
            var frames = playback ? null : Slides(width, height);
            var viewer = await destination.StartMeetingAsync(source.Id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            try
            {
                while (source.Meetings.All(m => m.Id != viewer.Id)) await Task.Delay(10, token);
                var presenter = await source.JoinMeetingAsync(source.Meetings.Single(m => m.Id == viewer.Id)).WaitAsync(token);
                presenter.StartSharing();
                while (presenter.PresenterId != source.Id || viewer.PresenterId != source.Id) await Task.Delay(10, token);
                if (playback)
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("合成采集时钟测试仅支持 Windows。");
                    if (source.EnableHevc && !presenter.ScreenTarget.AllowHevc) throw new Exception("HEVC 未协商。");
                    await Task.Factory.StartNew(() => DesktopTests.MeasurePlayback(presenter, viewer, scroll), token,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    return;
                }
                await MeasureAsync(presenter, viewer, frames!, width, height, token);
            }
            finally { viewer.Leave(); }
        }
    }

    private static async Task MeasureAsync(MeetingSession presenter, MeetingSession viewer, byte[][] frames,
        int width, int height, CancellationToken token)
    {
        // One unmeasured frame primes the stream and gives the UDP probes time to complete.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Warmup(string _, byte[] data) => ready.TrySetResult();
        viewer.ScreenReceived += Warmup;
        presenter.SendCapturedScreen(frames[Count]);
        await ready.Task.WaitAsync(token);
        viewer.ScreenReceived -= Warmup;
        await Task.Delay(150, token);

        // Match by content, without a test-only field in the wire format. A static
        // fixture would fail ToDictionary rather than inflate the measured rate.
        static string Key(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        var ids = Enumerable.Range(0, Count).ToDictionary(i => Key(frames[i]));
        var submitted = new long[Count];
        var arrivals = new ConcurrentQueue<(int Index, long At, string Route)>();
        void Receive(string _, byte[] data)
        {
            long now = Stopwatch.GetTimestamp();
            arrivals.Enqueue((ids.GetValueOrDefault(Key(data), -1), now, viewer.ScreenRoute));
        }
        viewer.ScreenReceived += Receive;
        try
        {
            long baseline = presenter.HostLink.ScreenSent;
            long start = await Task.Factory.StartNew(() => Play((index, now) =>
            {
                submitted[index] = now;
                presenter.SendCapturedScreen(frames[index]);
            }, token),
                token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Allow a final in-flight frame to arrive; do not bill this idle wait as streaming time.
            await Task.Delay(200, token);
            long sent = presenter.HostLink.ScreenSent - baseline;
            var unique = arrivals.ToArray().DistinctBy(f => f.Index).ToArray();
            if (presenter.IsClosed || viewer.IsClosed || unique.Length == 0 ||
                unique.Any(f => f.Index < 0 || submitted[f.Index] == 0))
                throw new InvalidDataException("共享中断、未收到画面或 JPEG 内容不匹配。");
            var latency = unique.Select(f => Stopwatch.GetElapsedTime(submitted[f.Index], f.At).TotalMilliseconds)
                .Order().ToArray();
            double duration = Math.Max(Seconds, Stopwatch.GetElapsedTime(start, unique[^1].At).TotalSeconds);
            double kib = unique.Sum(f => frames[f.Index].Length) / 1024d;
            var udp = unique.Count(f => f.Route == "UDP");
            var tcp = unique.Count(f => f.Route == "TCP");
            double Percentile(double p) => latency[(int)Math.Ceiling(p * latency.Length) - 1];
            Console.WriteLine($"{width}×{height} 均帧 {kib / unique.Length:F1} KiB，提交 {submitted.Count(t => t != 0)}/{Count}，" +
                $"发出 {sent} 帧 ({sent / duration:F1} fps)，收到 {unique.Length} 帧 ({unique.Length / duration:F1} fps，" +
                $"{kib / 1024 / duration:F2} MiB/s)，UDP {udp}、TCP {tcp}，" +
                $"延时 p50 {Percentile(.50):F2} ms、p95 {Percentile(.95):F2} ms，" +
                $"接收{FrameGaps(unique.Select(f => f.At).ToArray())}");
        }
        finally { viewer.ScreenReceived -= Receive; }
    }

    // Measure adjacent updates only. Exclude connection setup and the idle drain
    // at the end so neither is misreported as a freeze during playback.
    internal static string FrameGaps(IReadOnlyList<long> at)
    {
        if (at.Count < 2) return "帧数不足，无法计算间隔";
        var gaps = new double[at.Count - 1];
        for (int i = 1; i < at.Count; i++)
            gaps[i - 1] = Stopwatch.GetElapsedTime(at[i - 1], at[i]).TotalMilliseconds;
        Array.Sort(gaps);
        double p95 = gaps[(int)Math.Ceiling(gaps.Length * .95) - 1];
        const double budget = 2000d / Fps;
        return $"帧间隔 p95 {p95:F2} ms、最长 {gaps[^1]:F2} ms、超过 {budget:F1} ms 共 {gaps.Count(t => t > budget)} 次";
    }

    internal static long Play(Action<int, long> submit, CancellationToken token)
    {
        using var timer = OperatingSystem.IsWindows() ? new ScreenPacer(token) : null;
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < Count; index++)
        {
            long due = start + index * Stopwatch.Frequency / Fps;
            if (timer != null) timer.WaitUntil(due);
            else
            {
                var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                if (remaining > TimeSpan.Zero) token.WaitHandle.WaitOne(remaining);
            }
            token.ThrowIfCancellationRequested();
            long now = Stopwatch.GetTimestamp();
            // Skip expired slots after a scheduling stall instead of sending a burst.
            index = Math.Max(index, (int)((now - start) * Fps / Stopwatch.Frequency));
            if (index >= Count) break;
            submit(index, now);
        }
        return start;
    }

    private static byte[][] Slides(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        var result = new byte[Count + 1][];
        // A scrolling spreadsheet of data bars. Draw only synthetic pixels, even on Windows.
        canvas.Scale(width / 1920f);
        for (int frame = 0; frame < result.Length; frame++)
        {
            canvas.Clear(new SKColor(241, 245, 249));
            int scroll = frame * 3;
            for (int row = 0; row < 28; row++)
            {
                int top = 58 + row * 40 - scroll % 40;
                paint.Color = SKColors.White;
                canvas.DrawRect(42, top, 1836, 39, paint);
                for (int column = 0; column < 9; column++)
                {
                    int value = ((row + scroll / 40) * 37 + column * 61) % 139;
                    paint.Color = column == 0 ? new SKColor(58, 89, 128) : new SKColor(109, 164, 206);
                    canvas.DrawRect(58 + column * 204, top + 16, 38 + value, 8, paint);
                }
            }
            paint.Color = new SKColor(30, 88, 143);
            canvas.DrawRect(0, 0, 1920, 58, paint);
            using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, 76);
            result[frame] = jpeg.ToArray();
            if (!MeetingFrame.ValidJpeg(result[frame])) throw new InvalidDataException("合成画面超出协议限制。");
        }
        return result;
    }

    // Use normal authenticated sockets without advertising synthetic users on the LAN.
    private sealed class LocalPeers : IPeerDiscovery
    {
        public event Action<Peer>? Seen;
        public event Action<string>? Left { add { } remove { } }
        public event Action<string>? Warning { add { } remove { } }
        public void Add(ChatNode node) => ObserveAuthenticated(new Peer(node.Id, node.Name, IPAddress.Loopback, node.Port));
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

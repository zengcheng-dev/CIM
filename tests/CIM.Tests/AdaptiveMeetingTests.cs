using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using CIM.Core;
using SkiaSharp;

namespace CIM.Tests;

public static class AdaptiveMeetingTests
{
    public static async Task RunAsync(string directory)
    {
        VerifyScreenPacing();
        var path = new ScreenPath();
        Check(path.TryUdp(0));
        path.Report(true, 5);
        Check(path.TryUdp(6));
        path.Report(true, 38);
        Check(!path.TryUdp(5_037) && path.TryUdp(5_038));
        await RunLinksAsync(Path.Combine(directory, "datagrams"), true);
        await RunLinksAsync(Path.Combine(directory, "fallback"), false);
    }

    private static async Task RunLinksAsync(string directory, bool udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var token = timeout.Token;
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        ChatNode Node(string profile, IPeerTransport link) => new(new ChatStore(profile), link,
            (id, name, tcp) => new Discovery(id, name, tcp, port));

        await using var guest = LanClient.Create(Path.Combine(directory, "viewer"), port);
        var hostPath = Path.Combine(directory, "host");
        var down = new Link(new Transport(hostPath), guest.Id, udp);
        await using var owner = Node(hostPath, down);
        var presenterPath = Path.Combine(directory, "presenter");
        var up = new Link(new Transport(presenterPath), owner.Id, udp);
        await using var source = Node(presenterPath, up);
        owner.Start("主持人");
        source.Start("演示者");
        guest.Start("观看者");
        await ChatTests.WaitForPeersAsync(owner, source, guest);
        var room = await owner.CreateGroupAsync("自适应投屏", [source.Id, guest.Id], token);
        var host = await owner.StartMeetingAsync(room.Id);
        await Until(() => source.Meetings.Any(m => m.Id == host.Id) && guest.Meetings.Any(m => m.Id == host.Id));
        var presenter = await source.JoinMeetingAsync(source.Meetings.Single()).WaitAsync(token);
        var viewer = await guest.JoinMeetingAsync(guest.Meetings.Single()).WaitAsync(token);
        presenter.StartSharing();
        await Until(() => presenter.PresenterId == source.Id && viewer.PresenterId == source.Id);
        Check(presenter.ScreenTarget == ScreenProfile.FullHd);
        Check(ScreenProfile.FullHd == new ScreenProfile(1920, 1080, 30, 80, 240 * 1024));

        // Pre-encode two changing synthetic slides at each profile. No screen or microphone capture.
        var slides = ScreenProfile.Levels.Select(p => new[] { Slide(p, .55f), Slide(p, .70f) }).ToArray();
        int received = 0, reduced = 0;
        viewer.ScreenReceived += (id, frame) =>
        {
            if (id != source.Id) return;
            int level = Array.FindIndex(slides, pair => pair.Any(s => s.AsSpan().SequenceEqual(frame)));
            if (level == 0) Interlocked.Increment(ref received);
            if (level > 0) Interlocked.Increment(ref reduced);
        };

        // A real TLS stream negotiates UDP. Wrapping both streams to simulate
        // congestion removes that capability and exercises TCP independently.
        if (udp)
        {
            int warmup = 0;
            while (viewer.ScreenRoute != "UDP" || presenter.ScreenRoute != "UDP" || host.ScreenRoute != "UDP")
            {
                if (++warmup > 60) throw new Exception($"三节点 UDP 未连通 {presenter.ScreenRoute}/{host.ScreenRoute}/{viewer.ScreenRoute}");
                presenter.SendScreen(slides[0][0]);
                await Task.Delay(50, token);
            }
            await Task.Delay(100, token);
            Interlocked.Exchange(ref received, 0);
        }

        // Schedule against a monotonic clock. Repeating a 33 ms delay accumulates timer jitter.
        const int count = 60;
        var stroke = Guid.NewGuid();
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            var delay = TimeSpan.FromSeconds(i / 30d) - clock.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            presenter.SendScreen(slides[0][i % 2]);
            viewer.Draw(new BoardStroke("#3377CC", 2, [new(i / (double)count, .5), new((i + 1d) / count, .5)], stroke));
        }
        await Until(() => new[] { viewer, host, presenter }.All(s =>
            s.Strokes is [var line] && line.Points.Count == count + 1 && line.Author == guest.Id));
        var route = udp ? "UDP" : "TCP";
        Check(presenter.ScreenRoute == route && viewer.ScreenRoute == route && host.ScreenRoute == route);
        var displayed = Volatile.Read(ref received);
        var fps = (displayed - 1) / clock.Elapsed.TotalSeconds;
        Console.WriteLine($"三节点 {route} 1080p 目标 30 fps，收到 {displayed}/{count} 帧，{fps:F1} fps，白板 {count + 1} 点");
        Check(displayed >= count * .8 && fps > 18);
        Check(presenter.ScreenTarget == ScreenProfile.FullHd && up.Delayed == 0 && down.Delayed == 0);

        if (udp)
        {
            presenter.StopSharing();
            await Until(() => viewer.PresenterId == null);
            Check(viewer.ScreenRoute == "");
            viewer.StartSharing();
            await Until(() => presenter.PresenterId == guest.Id);
            viewer.SendScreen(slides[0][1]);
            await Until(() => presenter.ScreenRoute == "UDP");
            host.Leave();
            return;
        }
        await Congest(up, "演示者上行", 1);
        await Congest(down, "观看者下行", 2);
        host.Leave();

        async Task Congest(Link link, string label, int depth)
        {
            Check(presenter.ScreenTarget == ScreenProfile.FullHd);
            int before = Volatile.Read(ref reduced);
            var elapsed = Stopwatch.StartNew();
            link.Slow = true;
            int sequence = 0;
            int peak = 0;
            bool intermediate = false;
            bool hostThrottled = false;
            while (true)
            {
                var target = presenter.ScreenTarget;
                hostThrottled |= host.ScreenTarget.Level > 0;
                peak = Math.Max(peak, target.Level);
                if (link.Slow && target.Level >= depth)
                {
                    Check(Volatile.Read(ref link.Delayed) > 0);
                    link.Slow = false;
                }
                if (!link.Slow && target.Level < peak && target.Level > 0) intermediate = true;
                if (!link.Slow && target == ScreenProfile.FullHd) break;
                if (elapsed.Elapsed.TotalSeconds > 13 || presenter.IsClosed || viewer.IsClosed)
                    throw new TimeoutException($"{label}未按预期调整，延迟 {link.Delayed} 帧，最深 {peak} 档，当前 {target}");
                presenter.SendScreen(slides[target.Level][sequence++ % 2]);
                await Task.Delay(TimeSpan.FromSeconds(1d / target.Fps), token);
            }
            Check(peak >= depth && (peak == 1 || intermediate));
            Check(link != down || hostThrottled);
            Check(Volatile.Read(ref reduced) > before);
            Console.WriteLine($"{label}限速 {link.Delayed} 帧，降至 {ScreenProfile.Levels[peak].Height}p，恢复至 1080p");
        }

        async Task Until(Func<bool> done)
        {
            while (!done()) await Task.Delay(15, token);
        }
    }

    private static void VerifyScreenPacing()
    {
        // Model a serialized TCP path with two outstanding receipts and one
        // latest capture. The virtual clock keeps the tail checks deterministic.
        var pipelined = Simulate(4, 51);
        Check(pipelined.WorstLevel == 0 && pipelined.Fps >= 29.8);
        var stalls = Simulate(4, 4, true);
        Check(stalls.WorstLevel == 0 && stalls.Fps > 27);
        var slow = Simulate(246, 4); // 240 KiB at 8 Mbit/s
        Check(slow.WorstLevel >= 3 && slow.Fps > 13 && slow.P99 < 250);
        Console.WriteLine($"模拟回执 55 ms 时 {pipelined.Fps:F1} fps，间歇停顿 {stalls.Fps:F1} fps，" +
            $"8 Mbit/s 下 {slow.Fps:F1} fps，画面延迟 P99 {slow.P99} ms");

        static (double Fps, int P99, int WorstLevel) Simulate(int fullFrameMs, int propagationMs, bool stalls = false)
        {
            const int seconds = 24;
            var flow = new ScreenFlow();
            var receipts = new Queue<(long Id, int Due, int Age)>();
            var ages = new List<int>();
            double nextCapture = 0;
            int latest = -1, wireEnd = 0, nextStall = 1400, worst = 0;
            for (int now = 0; now < seconds * 1000; now++)
            {
                var profile = ScreenProfile.Levels[flow.Level];
                worst = Math.Max(worst, flow.Level);
                if (now >= nextCapture)
                {
                    if (latest >= 0) flow.ReplacePending();
                    latest = now;
                    nextCapture += 1000d / profile.Fps;
                }
                while (receipts.TryPeek(out var packet) && packet.Due <= now)
                {
                    Check(flow.Complete(packet.Id, now, 0, true, latest < 0 ? 0 : now - latest));
                    ages.Add(receipts.Dequeue().Age);
                }
                if (latest < 0 || !flow.HasCredit) continue;
                int work = (int)Math.Ceiling(fullFrameMs * (double)profile.MaxBytes / ScreenProfile.FullHd.MaxBytes);
                if (stalls && now >= nextStall) { work += 180; nextStall += 1400; }
                wireEnd = Math.Max(wireEnd, now) + work;
                receipts.Enqueue((flow.Begin(now), wireEnd + propagationMs, wireEnd + propagationMs / 2 - latest));
                Check(receipts.Count <= 2);
                latest = -1;
            }
            ages.Sort();
            return ((double)ages.Count / seconds, ages[ages.Count * 99 / 100], worst);
        }
    }

    private static byte[] Slide(ScreenProfile profile, float width)
    {
        using var image = new SKBitmap(profile.Width, profile.Height);
        using var canvas = new SKCanvas(image);
        using var brush = new SKPaint { Color = new SKColor(77, 141, 205) };
        canvas.Clear(new SKColor(238, 245, 252));
        for (int y = 20; y < profile.Height; y += 40)
            canvas.DrawRect(24, y, profile.Width * width, 7, brush);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, profile.Quality);
        Check(jpeg.Size <= profile.MaxBytes && (profile.Level > 1 || jpeg.Size > 20 * 1024));
        return jpeg.ToArray();
    }

    // The presenter connects out to the host. The host replies on the viewer's incoming TLS stream.
    private sealed class Link(Transport inner, string target, bool udp) : IPeerTransport
    {
        public volatile bool Slow;
        public int Delayed;
        public string Id => inner.Id;
        public int Port => inner.Port;
        public event Action<string>? Warning { add => inner.Warning += value; remove => inner.Warning -= value; }
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler
        {
            get => inner.Handler;
            set => inner.Handler = value == null ? null :
                (id, ip, stream, ct) => value(id, ip, Wrap(id, stream), ct);
        }
        private Stream Wrap(string id, Stream stream) => !udp && id == target ? new DelayedStream(stream, this) : stream;
        public void Start() => inner.Start();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default) =>
            inner.ConnectAsync(peer, (stream, ct) => exchange(Wrap(peer.Id, stream), ct), cancellationToken);
    }

    private sealed class DelayedStream(Stream inner, Link link) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            if (link.Slow && data.Length > 20 * 1024)
            {
                Interlocked.Increment(ref link.Delayed);
                await Task.Delay(90, token);
            }
            await inner.WriteAsync(data, token);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            inner.ReadAsync(buffer, token);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Flush() => inner.Flush();
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }
}

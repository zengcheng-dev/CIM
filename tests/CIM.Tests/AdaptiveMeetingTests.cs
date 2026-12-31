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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var token = timeout.Token;
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        ChatNode Node(string profile, IPeerTransport link) => new(new ChatStore(profile), link,
            (id, name, tcp) => new Discovery(id, name, tcp, port));

        await using var guest = LanClient.Create(Path.Combine(directory, "viewer"), port);
        var hostPath = Path.Combine(directory, "host");
        var down = new Link(new Transport(hostPath), guest.Id);
        await using var owner = Node(hostPath, down);
        var presenterPath = Path.Combine(directory, "presenter");
        var up = new Link(new Transport(presenterPath), owner.Id);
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
        var displayed = Volatile.Read(ref received);
        var fps = (displayed - 1) / clock.Elapsed.TotalSeconds;
        Console.WriteLine($"三节点 1080p 目标 30 fps，收到 {displayed}/{count} 帧，{fps:F1} fps，白板 {count + 1} 点");
        Check(displayed >= count * .8 && fps > 18);
        Check(presenter.ScreenTarget == ScreenProfile.FullHd && up.Delayed == 0 && down.Delayed == 0);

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
    private sealed class Link(Transport inner, string target) : IPeerTransport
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
        private Stream Wrap(string id, Stream stream) => id == target ? new DelayedStream(stream, this) : stream;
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

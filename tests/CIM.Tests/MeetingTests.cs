using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CIM.Core;

namespace CIM.Tests;

public static class MeetingTests
{
    public static async Task RunAsync(string directory)
    {
        await AssistanceProtocolTests.RunAsync(Path.Combine(directory, "assistance"));
        TestSlowViewer();
        TestScreenFlow();
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        await using var alice = LanClient.Create(Path.Combine(directory, "alice"), port);
        await using var bob = LanClient.Create(Path.Combine(directory, "bob"), port);
        await using var carol = LanClient.Create(Path.Combine(directory, "carol"), port);
        alice.Start("阿林");
        bob.Start("阿杰");
        carol.Start("小青");
        await ChatTests.WaitForPeersAsync(alice, bob, carol);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => alice.StartMeetingAsync(ChatNode.Lobby));

        var call = await alice.StartMeetingAsync(bob.Id);
        await UntilAsync(() => bob.Meetings.Any(i => i.Id == call.Id));
        var invitation = bob.Meetings.Single();
        Check(invitation.Room == alice.Id && carol.Meetings.Count == 0);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => carol.JoinMeetingAsync(invitation));
        var privateGuest = await bob.JoinMeetingAsync(invitation);
        Check(privateGuest.Members.Count == 2 && call.Members.Count == 2);
        call.Leave();
        await UntilAsync(() => privateGuest.IsClosed && bob.Meetings.Count == 0);

        var room = await alice.CreateGroupAsync("周会", [bob.Id, carol.Id]);
        var host = await bob.StartMeetingAsync(room.Id);
        await UntilAsync(() => alice.Meetings.Any(m => m.Id == host.Id) && carol.Meetings.Any(m => m.Id == host.Id));
        await RejectOutsiderAsync(Path.Combine(directory, "outsider"), bob, host);
        Check(host.Members.Count == 1);
        var artist = await alice.JoinMeetingAsync(alice.Meetings.Single());
        var stroke = new BoardStroke("#12AB34", 3, [new BoardPoint(0, 0.5), new BoardPoint(1, 1)], Guid.NewGuid(), bob.Id);
        artist.Draw(stroke);
        await UntilAsync(() => host.Strokes.Count == 1 && artist.Strokes.Count == 1);
        var viewer = await carol.JoinMeetingAsync(carol.Meetings.Single());
        Check(viewer.Strokes.Single().Points.SequenceEqual(stroke.Points));
        Check(viewer.Strokes.Single().Author == alice.Id);
        await UntilAsync(() => host.Members.Count == 3 && artist.Members.Count == 3 && viewer.Members.Count == 3);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => Task.Run(viewer.ClearBoard));
        // Continue across a late join. Another participant using the same ID cannot change Alice's line.
        viewer.Draw(stroke);
        artist.Draw(stroke with { Points = [stroke.Points[^1], new(0.7, 0.3)] });
        await UntilAsync(() => new[] { host, artist, viewer }.All(s => s.Strokes.Count == 2 &&
            s.Strokes[0].Points.Count == 3 && s.Strokes[1].Author == carol.Id && s.Strokes[1].Points.Count == 2));
        host.ClearBoard();
        await UntilAsync(() => host.Strokes.Count == 0 && artist.Strokes.Count == 0 && viewer.Strokes.Count == 0);

        var screen = new TaskCompletionSource<(string Id, byte[] Data)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new TaskCompletionSource<(string Id, byte[] Data)>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ScreenReceived += (id, data) => screen.TrySetResult((id, data));
        viewer.AudioReceived += (id, data) => audio.TrySetResult((id, data));
        artist.StartSharing();
        await UntilAsync(() => artist.PresenterId == alice.Id && viewer.PresenterId == alice.Id);
        var denied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.Warning += _ => denied.TrySetResult();
        viewer.StartSharing();
        await denied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(host.PresenterId == alice.Id && viewer.PresenterId == alice.Id);
        var jpeg = Convert.FromBase64String(BlackPixel);
        var pcm = new byte[1280];
        new Random(42).NextBytes(pcm);
        host.SendScreen(jpeg);
        artist.SendScreen(jpeg);
        artist.SendAudio(pcm);
        var image = await screen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sound = await audio.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(image.Id == alice.Id && image.Data.SequenceEqual(jpeg));
        Check(sound.Id == alice.Id && sound.Data.SequenceEqual(pcm));
        int displayed = 0;
        var allFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.ScreenReceived += (_, _) =>
        {
            if (Interlocked.Increment(ref displayed) == 15) allFrames.TrySetResult();
        };
        for (int i = 0; i < 15; i++) { await Task.Delay(67); artist.SendScreen(jpeg); }
        await Task.WhenAny(allFrames.Task, Task.Delay(750));
        Check(Volatile.Read(ref displayed) >= 13);
        Console.WriteLine($"通过  三节点模拟投屏收到 {displayed}/15 帧");
        artist.StopSharing();
        await UntilAsync(() => viewer.PresenterId == null);
        viewer.StartSharing();
        await UntilAsync(() => artist.PresenterId == carol.Id && viewer.PresenterId == carol.Id);
        viewer.Leave();
        await UntilAsync(() => artist.PresenterId == null && host.Members.Count == 2);
        host.Leave();
        await UntilAsync(() => artist.IsClosed && alice.Meetings.Count == 0 && carol.Meetings.Count == 0);
    }

    private static void TestScreenFlow()
    {
        Check(ScreenProfile.Native is { Fps: 60, Level: 0, MaxBytes: 512 * 1024 });
        foreach (var level in ScreenProfile.Levels)
        {
            Check(level.Fps == 60 && level.MaxBytes <= ScreenProfile.MaxFrameBytes);
            foreach (var (w, h) in new[] { (1920, 1080), (2560, 1440), (3840, 2160), (2160, 3840) })
                Check(level.SizeFor(w, h) == (w, h) && (level with { Width = w, Height = h }).Level == level.Level);
            var scaled = level.SizeFor(7680, 4320);
            Check(scaled.Width * scaled.Height <= ScreenProfile.MaxPixels && scaled.Width <= ScreenProfile.MaxDimension &&
                Math.Abs(scaled.Width * 9 - scaled.Height * 16) <= 16);
        }
        var header = Convert.FromBase64String(BlackPixel);
        var sof = header.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xff, 0xc0]);
        Check(sof > 0);
        bool Valid(ushort w, ushort h)
        {
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(sof + 5), h);
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(sof + 7), w);
            return MeetingFrame.ValidJpeg(header);
        }
        Check(Valid(4096, 2160) && Valid(2160, 4096) && !Valid(4097, 1) && !Valid(1, 4097) && !Valid(3000, 3000));

        // Detailed native images may exceed the per-frame average. Even if
        // continuously supplied, they must make progress within the byte cap.
        var budget = new ScreenBudget();
        int sent = 0;
        for (int ms = 0; ms < 1000; ms++)
        {
            int delay = budget.DelayOrSpend(ScreenProfile.MaxFrameBytes, ms);
            Check(delay is >= 0 and <= 63);
            if (delay == 0) sent += ScreenProfile.MaxFrameBytes;
        }
        Check(sent >= 7 * 1024 * 1024 && sent < 9 * 1024 * 1024);

        var flow = new ScreenFlow();
        long first = flow.Begin(0), second = flow.Begin(33);
        Check(!flow.HasCredit);
        Check(!flow.Complete(second, 35, 0, true));
        Check(!flow.Complete(first, 36, 99, true));
        Check(!flow.HasCredit && flow.Level == 0);
        Check(flow.Complete(first, 44, 0, true) && flow.HasCredit);
        Check(!flow.Complete(first, 45, 0, true));
        flow.Reset();
        Check(!flow.Complete(second, 65, 2, true) && flow.Level == 0);
        // Congestion only beyond the relay must still constrain the actual presenter.
        Check(flow.Complete(flow.Begin(70), 75, 3, true) && flow.Level == 3);
        Check(flow.Complete(flow.Begin(90), 94, 0, true) && flow.Level == 0);

        long now = 100;
        void Observe(int latency, bool feedback = true)
        {
            Check(flow.Complete(flow.Begin(now), now + latency, 0, feedback));
            now += Math.Max(34, latency);
        }
        // An isolated spike must not drop quality. Repeated queue replacement must do so
        // even if individual writes complete quickly, including with pre-feedback peers.
        Observe(105);
        for (int i = 0; i < 20; ++i) Observe(4);
        Check(flow.Level == 0);
        flow.Reset();
        for (int i = 0; i < 15; ++i) { flow.ReplacePending(); Observe(4); }
        Check(flow.Level > 0);
        var reduced = flow.Level;
        for (int i = 0; i < 25; ++i) Observe(4);
        Check(flow.Level == reduced);
        for (int i = 0; i < 220; ++i) Observe(4);
        Check(flow.Level == 0);
        for (int i = 0; i < 15; ++i) Observe(100, false);
        Check(flow.Level > 0);
        flow.Reset();
        Check(flow.Level == 0 && flow.HasCredit);
    }

    private static void TestSlowViewer()
    {
        var link = new MeetingLink("owner", "viewer", false);
        for (byte i = 0; i < 90; i++) link.Enqueue(new MeetingFrame(MeetingOp.Screen, "owner", [i]));
        link.Enqueue(new MeetingFrame(MeetingOp.Stroke, "owner", [12]));
        Check(link.TryDequeue(out var frame) && frame.Op == MeetingOp.Screen && frame.Data[0] == 89);
        Check(link.TryDequeue(out frame) && frame.Op == MeetingOp.Stroke && !link.TryDequeue(out _));
        link.Enqueue(new MeetingFrame(MeetingOp.Screen, "owner", [99]));
        link.Enqueue(new MeetingFrame(MeetingOp.Roster, "owner", []));
        link.Enqueue(new MeetingFrame(MeetingOp.Screen, "next", [10]));
        Check(link.TryDequeue(out frame) && frame.Op == MeetingOp.Roster);
        Check(link.TryDequeue(out frame) && frame.Sender == "next" && !link.TryDequeue(out _));
    }

    // Skip the public invitation API and submit a known meeting ID over a fourth authenticated TLS connection.
    private static async Task RejectOutsiderAsync(string directory, ChatNode node, MeetingSession host)
    {
        await using var outsider = new Transport(directory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await outsider.ConnectAsync(new Peer(node.Id, node.Name, IPAddress.Loopback, node.Port), async (stream, token) =>
        {
            var request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Kind = "meet-join", host.Id, Name = "路人", Port = 31001, Text = JsonSerializer.Serialize(host.Room)
            });
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, request.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(request, token);
            await stream.ReadExactlyAsync(header, token);
            var reply = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
            await stream.ReadExactlyAsync(reply, token);
            using var json = JsonDocument.Parse(reply);
            Check(json.RootElement.GetProperty("Kind").GetString() == "invalid");
        }, deadline.Token);
    }

    private static async Task UntilAsync(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? expression = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!done())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException(expression);
            await Task.Delay(20);
        }
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }

    // JPEG, 1×1 black pixel, so the test does not access the screen, audio hardware or an image codec.
    internal const string BlackPixel =
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQ" +
        "ERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQU" +
        "FBQUFBQUFBQUFBQUFBT/wAARCAABAAEDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAA" +
        "AgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6" +
        "Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXG" +
        "x8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREA" +
        "AgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5" +
        "OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPE" +
        "xcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD8qqKKKAP/2Q==";
}

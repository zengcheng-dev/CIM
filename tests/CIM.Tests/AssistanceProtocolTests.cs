using System.Net;
using System.Runtime.CompilerServices;
using CIM.Core;

namespace CIM.Tests;

// Real mutually authenticated TLS on loopback, fake presence, pixels and input only.
internal static class AssistanceProtocolTests
{
    public static async Task RunAsync(string directory)
    {
        var a = new LocalPeers();
        var b = new LocalPeers();
        var left = Path.Combine(directory, "viewer");
        var right = Path.Combine(directory, "presenter");
        var sender = new Transport(right);
        await using var viewer = new ChatNode(new ChatStore(left), new Transport(left), (_, _, _) => a);
        await using var presenter = new ChatNode(new ChatStore(right), sender, (_, _, _) => b);
        viewer.Start("甲");
        presenter.Start("乙");
        a.Add(presenter);
        b.Add(viewer);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        async Task<string> SendAsync(string kind, string id, bool attended = true)
        {
            string answer = "";
            await sender.ConnectAsync(presenter.Online[viewer.Id], async (stream, token) =>
            {
                await Wire.WriteAsync(stream, new Packet(kind, id, presenter.Name, presenter.Port,
                    Text: "\"\"", AttendedControl: attended), token);
                answer = (await Wire.ReadAsync(stream, token)).Kind;
            }, timeout.Token);
            return answer;
        }

        async Task WaitAsync(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? condition = null)
        {
            while (!done())
            {
                if (timeout.IsCancellationRequested) throw new TimeoutException(condition);
                await Task.Delay(10);
            }
        }

        async Task<(MeetingSession Host, MeetingInvite Invite)> InviteAsync()
        {
            var session = await viewer.StartAssistanceAsync(presenter.Id);
            await WaitAsync(() => presenter.Meetings.Any(i => i.Id == session.Id));
            var invite = presenter.Meetings.Single(i => i.Id == session.Id);
            Check(session.IsAssistance && invite.IsAssistance && invite.HostId == viewer.Id && invite.Room == viewer.Id);
            return (session, invite);
        }

        foreach (var invalid in new[] { viewer.Id, ChatNode.Lobby, "group:demo", presenter.Id })
            await ChatTests.ExpectAsync<InvalidOperationException>(() => viewer.StartAssistanceAsync(invalid));
        Check(await SendAsync("meet-assist-invite", Guid.NewGuid().ToString("N")) == "invalid");
        Check(viewer.Meetings.Count == 0);
        await viewer.ChangeFriendshipAsync(presenter.Id, true);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => viewer.StartAssistanceAsync(presenter.Id));
        await presenter.ChangeFriendshipAsync(viewer.Id, true);

        var ordinary = await viewer.StartMeetingAsync(presenter.Id);
        await WaitAsync(() => presenter.Meetings.Any(i => i.Id == ordinary.Id));
        Check(await SendAsync("meet-assist-join", ordinary.Id) == "invalid");
        // Negotiate independently on each TLS stream. Capability flags are
        // optional for old clients and neither is valid without receipts.
        foreach (var (feedback, high, strips) in new[] { (true, false, false), (false, true, true),
                     (true, false, true), (true, true, false), (true, true, true) })
        {
            await sender.ConnectAsync(presenter.Online[viewer.Id], async (stream, token) =>
            {
                var request = new Packet("meet-join", ordinary.Id, presenter.Name, presenter.Port, Text: "\"\"",
                    ScreenFeedback: feedback, HighRateScreen: high, ScreenStrips: strips);
                await Wire.WriteAsync(stream, request, token);
                var response = await Wire.ReadAsync(stream, token);
                Check(response.Kind == "ok" && response.HighRateScreen == (feedback && high) &&
                    response.ScreenStrips == (feedback && strips) && !response.AttendedControl);
            }, timeout.Token);
            await WaitAsync(() => ordinary.Members.Count == 1);
        }
        var meeting = presenter.Meetings.Single();
        await ChatTests.ExpectAsync<InvalidOperationException>(() => presenter.JoinMeetingAsync(meeting with { IsAssistance = true }));
        var member = await presenter.JoinMeetingAsync(meeting);
        Check(!ordinary.SupportsControl && !member.SupportsControl && !member.IsAssistance);
        ordinary.Leave();
        await WaitAsync(() => member.IsClosed && presenter.Meetings.Count == 0);

        if (!OperatingSystem.IsWindows())
        {
            var unsupported = await viewer.StartAssistanceAsync(presenter.Id);
            await WaitAsync(() => unsupported.IsClosed);
            Check(unsupported.EndReason!.Contains("Windows") && presenter.Meetings.Count == 0);
            return;
        }

        string late = Guid.NewGuid().ToString("N");
        Check(await SendAsync("meet-assist-ended", late) == "ok");
        Check(await SendAsync("meet-assist-invite", late) == "invalid" && viewer.Meetings.Count == 0);
        string duplicate = Guid.NewGuid().ToString("N");
        Check(await SendAsync("meet-assist-invite", duplicate) == "meet-assist-ringing");
        await viewer.DeclineAssistanceAsync(viewer.Meetings.Single());
        Check(await SendAsync("meet-assist-invite", duplicate) == "invalid" && viewer.Meetings.Count == 0);

        var (refused, first) = await InviteAsync();
        await presenter.DeclineAssistanceAsync(first);
        await WaitAsync(() => refused.IsClosed && presenter.Meetings.Count == 0);
        Check(refused.EndReason!.Contains("拒绝"));
        await ChatTests.ExpectAsync<InvalidOperationException>(() => presenter.JoinMeetingAsync(first));

        var (cancelled, pending) = await InviteAsync();
        cancelled.Leave();
        await WaitAsync(() => presenter.Meetings.Count == 0);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => presenter.JoinMeetingAsync(pending));

        var (host, invite) = await InviteAsync();
        await ChatTests.ExpectAsync<InvalidOperationException>(() => presenter.JoinMeetingAsync(invite with { IsAssistance = false }));
        Check(await SendAsync("meet-join", host.Id) == "invalid");
        Check(await SendAsync("meet-assist-join", host.Id, false) == "invalid");
        Check(await SendAsync("meet-assist-decline", first.Id) == "ok" && !host.IsClosed);
        Check(host.Members.Count == 1 && !host.RequestControl());
        var guest = await presenter.JoinMeetingAsync(invite);
        Check(guest.IsAssistance && presenter.Meetings.Count == 0 && guest.PresenterId == null);
        Check(await SendAsync("meet-assist-decline", host.Id) == "ok" && !host.IsClosed);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => Task.Run(host.StartSharing));
        await ChatTests.ExpectAsync<InvalidOperationException>(() => Task.Run(host.ClearBoard));
        await ChatTests.ExpectAsync<InvalidOperationException>(() => Task.Run(() =>
            guest.Draw(new BoardStroke("#123456", 2, [new(.5, .5)]))));
        int audio = 0, inputs = 0;
        host.AudioReceived += (_, _) => Interlocked.Increment(ref audio);
        guest.AudioReceived += (_, _) => Interlocked.Increment(ref audio);
        guest.InputReceived += (_, _) => Interlocked.Increment(ref inputs);
        host.SendAudio([0, 0]);
        guest.SendCapturedAudio([0, 0]);
        guest.StartSharing();
        await WaitAsync(() => guest.PresenterId == presenter.Id);
        Check(!host.RequestControl());
        guest.SendScreen(Convert.FromBase64String(MeetingTests.BlackPixel));
        await WaitAsync(() => host.CanRequestControl);
        Check(!guest.RequestControl() && host.RequestControl());
        await WaitAsync(() => guest.ControlRequestFrom == viewer.Id);
        var move = new RemoteInput(RemoteInputKind.Move, .2, .6);
        Check(!host.SendInput(move) && guest.AcceptControl(guest.ControlRequestId!.Value));
        await WaitAsync(() => host.ControlId != null);
        Check(host.SendInput(move));
        await WaitAsync(() => Volatile.Read(ref inputs) == 1);
        Check(Volatile.Read(ref audio) == 0 && guest.ControllerId == viewer.Id);
        guest.StopSharing();
        Check(guest.IsClosed && guest.ControlId == null);
        await WaitAsync(() => host.IsClosed);
        Check(!host.SendInput(move) && presenter.Meetings.Count == 0);

        var (active, next) = await InviteAsync();
        var participant = await presenter.JoinMeetingAsync(next);
        b.Remove(viewer.Id);
        Check(participant.IsClosed);
        await WaitAsync(() => active.IsClosed);
        b.Add(viewer);
        var (last, final) = await InviteAsync();
        await presenter.ChangeFriendshipAsync(viewer.Id, false);
        await WaitAsync(() => last.IsClosed && presenter.Meetings.Count == 0);
        await ChatTests.ExpectAsync<InvalidOperationException>(() => presenter.JoinMeetingAsync(final));
        Console.WriteLine("通过  独立远程协助双向 TLS、跨模式拒绝、停止共享、取消、断线及删除好友");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? text = null)
    {
        if (!condition) throw new InvalidOperationException(text);
    }

    private sealed class LocalPeers : IPeerDiscovery
    {
        public event Action<Peer>? Seen;
        public event Action<string>? Left;
        public event Action<string>? Warning { add { } remove { } }
        public void Add(ChatNode node) => ObserveAuthenticated(new(node.Id, node.Name, IPAddress.Loopback, node.Port));
        public void Remove(string id) => Left?.Invoke(id);
        public void ObserveAuthenticated(Peer peer) => Seen?.Invoke(peer);
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

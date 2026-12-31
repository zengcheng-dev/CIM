using System.Runtime.CompilerServices;
using CIM.Core;

namespace CIM.Tests;

public static class MeetingControlTests
{
    private static readonly string Alice = new('A', 64), Bob = new('B', 64);
    private static readonly byte[] Picture =
        [255, 216, 255, 192, 0, 8, 8, 0, 1, 0, 1, 0, 255, 218, 0, 2, 255, 217];

    public static async Task RunAsync()
    {
        CheckEligibility();
        CheckConsent();
        CheckInputs();
        CheckTimeouts();
        await CheckTransportAsync();
        Console.WriteLine("通过  双方同意的单聊协助、输入白名单、撤销、断线、超时与旧会话隔离");
    }

    private static void CheckEligibility()
    {
        foreach (var pair in new[] { new Call(group: true), new Call(friends: false), new Call(negotiated: false),
                     new Call(windowsPresenter: false) })
        {
            using (pair)
            {
                pair.Share();
                Check(!pair.Guest.CanRequestControl && !pair.Guest.RequestControl());
            }
        }
        using var call = new Call();
        call.Host.StartSharing();
        call.Pump();
        Check(!call.Guest.RequestControl()); // Roster alone does not establish a live share.
        call.Frame();
        Check(call.Guest.CanRequestControl && !call.Host.CanRequestControl);
        call.Grant();
        call.Friends = false;
        Check(call.Host.ControlId == null && !call.Guest.SendInput(new(RemoteInputKind.LeftDown)));
        call.Advance();
        call.Friends = true;
        Check(call.Host.ControlId == null);
    }

    private static void CheckConsent()
    {
        using var call = new Call();
        call.Share();
        var viewer = call.Guest;
        var presenter = call.Host;
        Check(viewer.RequestControl() && !viewer.RequestControl());
        var request = Pop(viewer.HostLink);
        presenter.ReceiveFrom(call.Link, request);
        Check(presenter.ControlRequestFrom == Bob && viewer.ControlRequestFrom == null);
        var decision = presenter.ControlRequestId!.Value;
        Check(!viewer.AcceptControl(decision) && !presenter.AcceptControl(Guid.NewGuid()));
        Check(!viewer.SendInput(new(RemoteInputKind.Move)));
        presenter.RejectControl(decision);
        call.Pump();
        Check(!presenter.AcceptControl(decision) && viewer.ControlRequestId == null && viewer.ControlId == null);
        presenter.ReceiveFrom(call.Link, request);
        Check(presenter.ControlRequestId != decision && !presenter.AcceptControl(decision));
        presenter.RevokeControl();
        call.Pump();
        presenter.StopSharing();
        call.Pump();
        call.Share();
        presenter.ReceiveFrom(call.Link, request);
        Check(presenter.ControlRequestFrom == null);
        call.Pump();
        call.Grant();
        var oldGrant = presenter.ControlId;
        viewer.SendInput(new(RemoteInputKind.LeftDown));
        var queued = Pop(viewer.HostLink);
        presenter.RevokeControl();
        Check(presenter.ControlId == null);
        call.Pump();
        Check(viewer.ControlId == null);
        Check(viewer.RequestControl());
        call.Pump();
        Check(presenter.ControlRequestFrom == null && viewer.ControlRequestId == null); // Prompt limit.
        for (int i = 0; i < 30; i++) call.Advance();
        call.Grant();
        Check(presenter.ControlId != oldGrant);
        presenter.InputReceived += (_, _) => throw new Exception("旧授权仍能输入");
        presenter.ReceiveFrom(call.Link, queued);
        presenter.StopSharing();
        Check(presenter.ControlId == null);
        call.Pump();
        Check(viewer.ControlId == null);
        viewer.StartSharing();
        call.Pump();
        viewer.SendScreen(Picture);
        call.Pump();
        Check(presenter.RequestControl());
        call.Pump();
        Check(viewer.AcceptControl(viewer.ControlRequestId!.Value));
        call.Pump();
        Check(presenter.ControllerId == Alice && viewer.ControllerId == Alice);
        viewer.StopSharing();
        Check(viewer.ControlId == null); // Even before the host acknowledges the stop.
        call.Pump();
        Check(presenter.ControlId == null);
    }

    private static void CheckInputs()
    {
        using var call = new Call();
        call.Share();
        call.Grant();
        var received = new List<RemoteInput>();
        call.Host.InputReceived += (id, input) => { Check(call.Host.ControlId == id); received.Add(input); };
        Check(!call.Host.SendInput(new(RemoteInputKind.Move)));
        foreach (var input in new RemoteInput[]
        {
            new((RemoteInputKind)255), new(RemoteInputKind.Move, double.NaN), new(RemoteInputKind.Move, 1.1),
            new(RemoteInputKind.Wheel, Value: 2000), new(RemoteInputKind.KeyDown, Value: 0x5B),
            new(RemoteInputKind.KeyDown, Value: 0x11), new(RemoteInputKind.KeyUp, Value: 0x12)
        })
            Check(!call.Guest.SendInput(input));
        Check(call.Guest.SendInput(new(RemoteInputKind.Move, .25, 1)));
        var first = Pop(call.Guest.HostLink);
        call.Host.ReceiveFrom(new MeetingLink(Alice, Bob, false), first);
        call.Host.ReceiveFrom(call.Link, first with { Sender = Alice });
        Check(received.Count == 0);
        call.Host.ReceiveFrom(call.Link, first);
        call.Host.ReceiveFrom(call.Link, first);
        Check(received.Count == 1 && Math.Abs(received[0].X - .25) < .0001 && received[0].Y == 1);
        Check(call.Guest.SendInput(new(RemoteInputKind.Wheel, 0, 1, -120)));
        Check(call.Guest.SendInput(new(RemoteInputKind.KeyDown, Value: 'A')));
        Check(call.Guest.SendInput(new(RemoteInputKind.KeyUp, Value: 'A')));
        call.Pump();
        Check(received.Count == 4 && received[1].Value == -120 && received[3].Value == 'A');
        Check(call.Guest.SendInput(new(RemoteInputKind.KeyDown, Value: 'B')));
        var invalid = Pop(call.Guest.HostLink);
        invalid.Data[^1] = 0x5b; // A forged Windows key is rejected on receipt too.
        call.Host.ReceiveFrom(call.Link, invalid);
        Check(received.Count == 4 && call.Host.ControlId == null);
        call.Pump();
        call.Grant();
        Check(call.Guest.SendInput(new(RemoteInputKind.LeftDown)));
        var delayed = Pop(call.Guest.HostLink);
        call.Clock.Advance(2100);
        call.Host.ReceiveFrom(call.Link, delayed);
        Check(received.Count == 4 && call.Host.ControlId == null);
    }

    private static void CheckTimeouts()
    {
        using var call = new Call();
        call.Share();
        Check(call.Guest.RequestControl());
        call.Pump();
        var decision = call.Host.ControlRequestId!.Value;
        for (int i = 0; i < 30; i++) call.Advance();
        Check(!call.Host.AcceptControl(decision) && call.Guest.ControlRequestId == null);
        call.Grant();
        for (int i = 0; i < 60; i++) call.Advance();
        Check(call.Host.ControlId == null && call.Guest.ControlId == null);
        call.Grant();
        for (int i = 0; i < 600; i++)
        {
            Check(call.Guest.SendInput(new(RemoteInputKind.Move, .5, .5)));
            call.Advance();
        }
        Check(call.Host.ControlId == null && call.Guest.ControlId == null);
        call.Grant();
        call.Clock.Advance(4000); // Missing picture or heartbeat.
        Check(call.Host.ControlId == null && call.Guest.ControlId == null);
    }

    private static async Task CheckTransportAsync()
    {
        using var call = new Call();
        call.Share();
        call.Grant();
        Check(call.Guest.SendInput(new(RemoteInputKind.LeftDown)));
        var input = Pop(call.Guest.HostLink);
        using var bytes = new MemoryStream();
        await input.WriteAsync(bytes, new byte[37], default);
        bytes.Position = 0;
        var frame = await MeetingFrame.ReadAsync(bytes, new byte[37], Bob, false, default);
        Check(frame.Op == MeetingOp.ControlInput && frame.Data.SequenceEqual(input.Data));
        Check(ReferenceEquals(frame.Sender, Bob));
        bytes.Position = 0;
        try
        {
            await MeetingFrame.ReadAsync(bytes, new byte[37], Alice, true, default);
            throw new Exception("主持人可转发他人输入");
        }
        catch (InvalidDataException) { }
        bytes.Position = 0;
        await (input with { Data = input.Data[..^1] }).WriteAsync(bytes, new byte[37], default);
        bytes.Position = 0;
        try
        {
            await MeetingFrame.ReadAsync(bytes, new byte[37], Bob, false, default);
            throw new Exception("协助协议接受了截断的输入");
        }
        catch (InvalidDataException) { }
        using var closed = new MemoryStream();
        try { await call.Link.RunAsync(closed, _ => { }, default, default, false); }
        catch (EndOfStreamException) { }
        Check(call.Host.ControlId == null);
        call.Host.Depart(Bob);
        Check(call.Host.TryAdmit(new(Bob, "乙", Relationship.None), out var newLink));
        Check(call.Host.BindControl(newLink));
        call.Host.ReceiveFrom(call.Link, input);
        Check(call.Host.ControlId == null);
        call.Guest.Leave();
        Check(call.Guest.ControlId == null);
    }

    private sealed class Call : IDisposable
    {
        public readonly MeetingSession Host, Guest;
        public readonly MeetingLink Link;
        public readonly ManualClock Clock = new();
        public bool Friends;

        public Call(bool friends = true, bool group = false, bool negotiated = true, bool windowsPresenter = true)
        {
            Friends = friends;
            var invite = new MeetingInvite(Guid.NewGuid().ToString("N"), group ? "group:demo" : Bob, Alice, "甲");
            var alice = new Contact(Alice, "甲", Relationship.None);
            var bob = new Contact(Bob, "乙", Relationship.None);
            Host = new(invite, alice, [Alice, Bob], _ => { }, () => Friends, windowsPresenter, Clock);
            Guest = new(invite with { Room = group ? invite.Room : Alice }, bob,
                [Alice, Bob], _ => { }, () => Friends, true, Clock);
            Check(Host.TryAdmit(bob, out Link));
            if (negotiated && Host.BindControl(Link)) Check(Guest.BindControl(Guest.HostLink));
            Clock.Advance(500); // Negotiation may precede a slow initial snapshot.
            Pump();
        }

        public void Pump()
        {
            while (true)
            {
                if (Link.TryDequeue(out var sent)) Guest.ReceiveFrom(Guest.HostLink, sent);
                else if (Guest.HostLink.TryDequeue(out var reply)) Host.ReceiveFrom(Link, reply);
                else break;
            }
        }

        public void Share() { Host.StartSharing(); Pump(); Frame(); }
        public void Frame() { Host.SendScreen(Picture); Pump(); }
        public void Advance() { Frame(); Clock.Advance(1000); Pump(); }
        public void Grant()
        {
            Check(Guest.RequestControl());
            Pump();
            Check(Host.AcceptControl(Host.ControlRequestId!.Value));
            Pump();
            Check(Host.ControllerId == Bob && Host.ControlId == Guest.ControlId);
        }
        public void Dispose() { Guest.Leave(); Host.Leave(); }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now = 100_000;
        private event Action? Tick;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Advance(long ms) { _now += ms; Tick?.Invoke(); }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            void Run() => callback(state);
            Tick += Run;
            return new Subscription(() => Tick -= Run);
        }
        private sealed class Subscription(Action dispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => dispose();
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static MeetingFrame Pop(MeetingLink link) =>
        link.TryDequeue(out var frame) ? frame : throw new Exception("缺少协助消息");

    private static void Check(bool result, [CallerArgumentExpression(nameof(result))] string? expression = null)
    {
        if (!result) throw new InvalidOperationException(expression);
    }
}

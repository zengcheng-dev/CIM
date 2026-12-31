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
        CheckInputPacing();
        CheckConsent();
        CheckInputs();
        CheckTimeouts();
        await CheckTransportAsync();
        Console.WriteLine("通过  双方同意的单聊协助、输入白名单、撤销、断线、超时与旧会话隔离");
    }

    private static void CheckEligibility()
    {
        var clock = new ManualClock();
        var alice = new Contact(Alice, "甲", Relationship.Friend);
        var bob = new Contact(Bob, "乙", Relationship.Friend);
        var invite = new MeetingInvite(Guid.NewGuid().ToString("N"), Bob, Alice, "甲", true);
        MeetingSession New(MeetingInvite invitation, bool friends = true) =>
            new(invitation, alice, [Alice, Bob], _ => { }, () => friends, true, clock);
        var ordinary = New(invite with { IsAssistance = false });
        Check(ordinary.TryAdmit(bob, out var link) && !ordinary.SupportsControl && !ordinary.BindControl(link));
        ordinary.ReceiveFrom(link, new(MeetingOp.Share, Bob, []));
        ordinary.ReceiveFrom(link, new(MeetingOp.Screen, Bob, Picture));
        ordinary.ReceiveFrom(link, new(MeetingOp.ControlOffer, Bob, Guid.NewGuid().ToByteArray()));
        Check(!ordinary.CanRequestControl && !ordinary.RequestControl());
        ordinary.Leave();
        foreach (var denied in new[] { New(invite with { Room = "group:demo" }), New(invite, false) })
        {
            Check(!denied.SupportsControl && !denied.TryAdmit(bob, out _));
            denied.Leave();
        }
        var unsupported = new MeetingSession(invite with { Room = Alice }, bob, [Alice, Bob],
            _ => { }, () => true, false, clock);
        Check(!unsupported.BindControl(unsupported.HostLink));
        unsupported.Leave();

        var waiting = New(invite);
        clock.Advance(29_999);
        Check(!waiting.IsClosed);
        clock.Advance(1);
        Check(waiting.IsClosed && waiting.EndReason!.Contains("未接听") && !waiting.TryAdmit(bob, out _));

        using var call = new Call();
        foreach (var op in new[] { MeetingOp.Audio, MeetingOp.Stroke, MeetingOp.Clear, MeetingOp.Screen })
        {
            try
            {
                call.Guest.ReceiveFrom(call.Guest.HostLink, new(op, Alice, Picture));
                throw new Exception("协助会话接受了错误方向或类型的媒体。");
            }
            catch (InvalidDataException) { }
        }
        call.Guest.StartSharing();
        call.Pump();
        Check(!call.Host.RequestControl()); // A roster is not a live share.
        call.Frame();
        Check(call.Host.CanRequestControl && !call.Guest.CanRequestControl && !call.Guest.RequestControl());
        call.Grant();
        call.Friends = false;
        Check(call.Guest.ControlId == null && !call.Host.SendInput(new(RemoteInputKind.LeftDown)));
        call.Clock.Advance(500);
        call.Friends = true;
        Check(call.Guest.IsClosed && call.Host.IsClosed && call.Guest.ControlId == null);
    }

    private static void CheckInputPacing()
    {
        using var call = new Call();
        call.Share();
        call.Grant();
        int received = 0;
        call.Guest.InputReceived += (_, _) => received++;
        for (int i = 0; i < 120; i++)
        {
            // Two seconds of 60 Hz movement with scheduler jitter plus 60 key events per second.
            static int At(int tick) => tick * 1000 / 60 + (tick % 2 == 0 ? 0 : 5);
            call.Clock.Advance(At(i + 1) - At(i));
            call.Pump();
            Check(call.Host.SendInput(new(RemoteInputKind.Move, i / 120d, .5)));
            Check(call.Host.SendInput(new(i % 2 == 0 ? RemoteInputKind.KeyDown : RemoteInputKind.KeyUp, Value: 'A')));
            call.Pump();
        }
        Check(received == 240 && call.Guest.ControlId != null);
        int burst = 0;
        while (burst < 100 && call.Host.SendInput(new(RemoteInputKind.Move))) burst++;
        Check(burst <= 3 && call.Host.SendInput(new(RemoteInputKind.LeftUp)));
        call.Pump();
    }

    private static void CheckConsent()
    {
        using var call = new Call();
        call.Share();
        var viewer = call.Host;
        var presenter = call.Guest;
        Check(viewer.RequestControl() && !viewer.RequestControl());
        var request = Pop(call.Link);
        presenter.ReceiveFrom(presenter.HostLink, request);
        Check(presenter.ControlRequestFrom == Alice && viewer.ControlRequestFrom == null);
        var decision = presenter.ControlRequestId!.Value;
        Check(!viewer.AcceptControl(decision) && !presenter.AcceptControl(Guid.NewGuid()));
        Check(!viewer.SendInput(new(RemoteInputKind.Move)));
        presenter.RejectControl(decision);
        call.Pump();
        Check(!presenter.AcceptControl(decision) && viewer.ControlRequestId == null && viewer.ControlId == null);
        presenter.ReceiveFrom(presenter.HostLink, request);
        Check(presenter.ControlRequestId != decision && !presenter.AcceptControl(decision));
        presenter.RevokeControl();
        call.Pump();
        using (var another = new Call())
        {
            another.Share();
            another.Guest.ReceiveFrom(another.Guest.HostLink, request);
            Check(another.Guest.ControlRequestFrom == null);
        }
        call.Grant();
        var oldGrant = presenter.ControlId;
        viewer.SendInput(new(RemoteInputKind.LeftDown));
        var queued = Pop(call.Link);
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
        presenter.ReceiveFrom(presenter.HostLink, queued);
        presenter.StopSharing();
        Check(presenter.IsClosed && presenter.ControlId == null);
        viewer.Depart(Bob);
        Check(viewer.IsClosed && viewer.ControlId == null);
    }

    private static void CheckInputs()
    {
        using var call = new Call();
        call.Share();
        call.Grant();
        var received = new List<RemoteInput>();
        call.Guest.InputReceived += (id, input) => { Check(call.Guest.ControlId == id); received.Add(input); };
        Check(!call.Guest.SendInput(new(RemoteInputKind.Move)));
        foreach (var input in new RemoteInput[]
        {
            new((RemoteInputKind)255), new(RemoteInputKind.Move, double.NaN), new(RemoteInputKind.Move, 1.1),
            new(RemoteInputKind.Wheel, Value: 2000), new(RemoteInputKind.KeyDown, Value: 0x5B),
            new(RemoteInputKind.KeyDown, Value: 0x11), new(RemoteInputKind.KeyUp, Value: 0x12)
        })
            Check(!call.Host.SendInput(input));
        Check(call.Host.SendInput(new(RemoteInputKind.Move, .25, 1)));
        var first = Pop(call.Link);
        call.Guest.ReceiveFrom(new MeetingLink(Bob, Alice, true), first);
        call.Guest.ReceiveFrom(call.Guest.HostLink, first with { Sender = Bob });
        Check(received.Count == 0);
        call.Guest.ReceiveFrom(call.Guest.HostLink, first);
        call.Guest.ReceiveFrom(call.Guest.HostLink, first);
        Check(received.Count == 1 && Math.Abs(received[0].X - .25) < .0001 && received[0].Y == 1);
        Check(call.Host.SendInput(new(RemoteInputKind.Wheel, 0, 1, -120)));
        Check(call.Host.SendInput(new(RemoteInputKind.KeyDown, Value: 'A')));
        Check(call.Host.SendInput(new(RemoteInputKind.KeyUp, Value: 'A')));
        call.Pump();
        Check(received.Count == 4 && received[1].Value == -120 && received[3].Value == 'A');
        Check(call.Host.SendInput(new(RemoteInputKind.KeyDown, Value: 'B')));
        var invalid = Pop(call.Link);
        invalid.Data[^1] = 0x5b; // A forged Windows key is rejected on receipt too.
        call.Guest.ReceiveFrom(call.Guest.HostLink, invalid);
        Check(received.Count == 4 && call.Guest.ControlId == null);
        call.Pump();
        call.Grant();
        Check(call.Host.SendInput(new(RemoteInputKind.LeftDown)));
        var delayed = Pop(call.Link);
        call.Clock.Advance(2100);
        call.Guest.ReceiveFrom(call.Guest.HostLink, delayed);
        Check(received.Count == 4 && call.Guest.ControlId == null);
    }

    private static void CheckTimeouts()
    {
        using var call = new Call();
        call.Share();
        Check(call.Host.RequestControl());
        call.Pump();
        var decision = call.Guest.ControlRequestId!.Value;
        for (int i = 0; i < 30; i++) call.Advance();
        Check(!call.Guest.AcceptControl(decision) && call.Host.ControlRequestId == null);
        call.Grant();
        for (int i = 0; i < 60; i++) call.Advance();
        Check(call.Guest.ControlId == null && call.Host.ControlId == null);
        call.Grant();
        for (int i = 0; i < 600; i++)
        {
            Check(call.Host.SendInput(new(RemoteInputKind.Move, .5, .5)));
            call.Advance();
        }
        Check(call.Guest.ControlId == null && call.Host.ControlId == null);
        call.Grant();
        call.Clock.Advance(4000); // Missing picture or heartbeat.
        Check(call.Guest.ControlId == null && call.Host.ControlId == null);
    }

    private static async Task CheckTransportAsync()
    {
        using var call = new Call();
        call.Share();
        call.Grant();
        Check(call.Host.SendInput(new(RemoteInputKind.LeftDown)));
        var input = Pop(call.Link);
        using var bytes = new MemoryStream();
        await input.WriteAsync(bytes, new byte[37], default);
        bytes.Position = 0;
        var frame = await MeetingFrame.ReadAsync(bytes, new byte[37], Alice, true, default);
        Check(frame.Op == MeetingOp.ControlInput && frame.Data.SequenceEqual(input.Data));
        Check(ReferenceEquals(frame.Sender, Alice));
        using (var burst = new MemoryStream())
        {
            for (int i = 0; i <= 160; i++) burst.Write(bytes.GetBuffer(), 0, (int)bytes.Length);
            burst.Position = 0;
            var link = new MeetingLink(Bob, Alice, true);
            int count = 0;
            try
            {
                await link.RunAsync(burst, _ => count++, default, default, false);
                throw new Exception("未限制过量输入。");
            }
            catch (InvalidDataException) { Check(count == 160); }
        }
        bytes.Position = 0;
        try
        {
            await MeetingFrame.ReadAsync(bytes, new byte[37], Bob, true, default);
            throw new Exception("主持人可转发他人输入");
        }
        catch (InvalidDataException) { }
        bytes.Position = 0;
        await (input with { Data = input.Data[..^1] }).WriteAsync(bytes, new byte[37], default);
        bytes.Position = 0;
        try
        {
            await MeetingFrame.ReadAsync(bytes, new byte[37], Alice, true, default);
            throw new Exception("协助协议接受了截断的输入");
        }
        catch (InvalidDataException) { }
        using var closed = new MemoryStream();
        try { await call.Link.RunAsync(closed, _ => { }, default, default, false); }
        catch (EndOfStreamException) { }
        Check(call.Host.ControlId == null);
        call.Host.Depart(Bob);
        Check(call.Host.IsClosed && !call.Host.TryAdmit(new(Bob, "乙", Relationship.None), out _));
        call.Guest.Leave();
        Check(call.Guest.ControlId == null);
    }

    private sealed class Call : IDisposable
    {
        public readonly MeetingSession Host, Guest;
        public readonly MeetingLink Link;
        public readonly ManualClock Clock = new();
        public bool Friends;

        public Call()
        {
            Friends = true;
            var invite = new MeetingInvite(Guid.NewGuid().ToString("N"), Bob, Alice, "甲", true);
            var alice = new Contact(Alice, "甲", Relationship.None);
            var bob = new Contact(Bob, "乙", Relationship.None);
            Host = new(invite, alice, [Alice, Bob], _ => { }, () => Friends, false, Clock);
            Guest = new(invite with { Room = Alice }, bob, [Alice, Bob], _ => { }, () => Friends, true, Clock);
            Check(Host.TryAdmit(bob, out Link));
            Check(Host.BindControl(Link) && Guest.BindControl(Guest.HostLink));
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

        public void Share() { Guest.StartSharing(); Pump(); Frame(); }
        public void Frame() { Guest.SendScreen(Picture); Pump(); }
        public void Advance() { Frame(); Clock.Advance(1000); Pump(); }
        public void Grant()
        {
            Check(Host.RequestControl());
            Pump();
            Check(Guest.AcceptControl(Guest.ControlRequestId!.Value));
            Pump();
            Check(Host.ControllerId == Alice && Guest.ControllerId == Alice && Host.ControlId == Guest.ControlId);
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

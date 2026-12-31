using System.Buffers.Binary;

namespace CIM.Core;

public sealed partial class MeetingSession
{
    // All transitions run under the same lock as membership, sharing and link replacement.
    // A local decision ID is never supplied by the applicant, even on a repeated request.
    private sealed class Control(Guid request, long now)
    {
        public readonly Guid Request = request;
        public readonly Guid Decision = Guid.NewGuid();
        public Guid? Grant;
        public long Since = now, LastInput, LastPulse, Stamp, PreviousStamp = -1, NextMove, NextInput;
        public uint Sequence;

        public void Activate(Guid grant, long stamp, long time)
        {
            Grant = grant;
            Since = LastInput = LastPulse = time;
            Stamp = stamp;
        }

        public bool Expired(long time) => Grant == null ? time - Since >= 30_000 :
            time - Since >= 600_000 || time - LastInput >= 60_000 || time - LastPulse >= 4_000;
    }

    private readonly Func<bool> _isFriend;
    private readonly bool _canPresentControl;
    private readonly TimeProvider _clock;
    private MeetingLink? _controlLink;
    private ITimer? _watch;
    private Guid? _share;
    private long? _lastScreen;
    private Control? _control;
    private long _requestWindow;
    private int _requests;
    private long Now => (long)_clock.GetElapsedTime(0).TotalMilliseconds;

    internal bool SupportsControl => !IsClosed && _allowed.Count == 2 && Room != _self &&
        !ChatNode.IsGroup(Room) && Room != ChatNode.Lobby && _allowed.Contains(Room) && _isFriend();

    internal bool BindControl(MeetingLink link)
    {
        lock (_gate)
        {
            if (!SupportsControl || _controlLink != null || !link.IsConnected ||
                !_links.TryGetValue(Room, out var current) || current != link) return false;
            _controlLink = link;
            _watch = _clock.CreateTimer(_ => WatchControl(), null, TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(500));
            return true;
        }
    }

    private void ResetControlShare()
    {
        _lastScreen = null;
        _share = null;
        _control = null;
    }

    private void UnbindControl()
    {
        ResetControlShare();
        _controlLink = null;
        _watch?.Dispose();
        _watch = null;
    }

    private bool Connected => _controlLink is { IsConnected: true } && _members.Count == 2 && SupportsControl;
    private bool Live(long now) => _share.HasValue && _lastScreen is { } seen && now - seen < 4_000 &&
        (_presenter == Room || (_presenter == _self && _canPresentControl)) && Connected;
    private Control? Current(long now) => _control != null && !_control.Expired(now) && Live(now) ? _control : null;

    public bool CanRequestControl { get { lock (_gate) return _control == null && _presenter == Room && Live(Now); } }
    public Guid? ControlRequestId
    {
        get { lock (_gate) return Current(Now) is { Grant: null } c ? c.Decision : null; }
    }
    public string? ControlRequestFrom
    {
        get { lock (_gate) return _presenter == _self && ControlRequestId != null ? Room : null; }
    }
    public Guid? ControlId { get { lock (_gate) return Current(Now)?.Grant; } }
    public string? ControllerId
    {
        get { lock (_gate) return ControlId == null ? null : _presenter == _self ? Room : _self; }
    }
    public event Action<Guid, RemoteInput>? InputReceived;

    // No offer before the presenter actually produces a frame. A viewer must also
    // have received a recent picture, regardless of the order in which it arrives.
    private bool ObserveScreen()
    {
        if (_controlLink == null || !Connected) return false;
        long now = Now;
        bool renewed = _lastScreen == null || now - _lastScreen.Value >= 4_000;
        if (renewed) EndControl();
        _lastScreen = now;
        if (_presenter == _self && _canPresentControl && renewed)
        {
            _share = Guid.NewGuid();
            SendControl(MeetingOp.ControlOffer, _share.Value.ToByteArray());
        }
        return renewed && _presenter == Room && _share != null;
    }

    private void SendControl(MeetingOp op, byte[] data) =>
        _controlLink?.Enqueue(new MeetingFrame(op, _self, data));

    public bool RequestControl()
    {
        lock (_gate)
        {
            if (!CanRequestControl || !_share.HasValue) return false;
            _control = new Control(Guid.NewGuid(), Now);
            SendControl(MeetingOp.ControlRequest, [.. _share.Value.ToByteArray(), .. _control.Request.ToByteArray()]);
        }
        Changed?.Invoke();
        return true;
    }

    public bool AcceptControl(Guid requestId)
    {
        lock (_gate)
        {
            long now = Now;
            if (_presenter != _self || Current(now) is not { Grant: null } c || c.Decision != requestId)
                return false;
            var grant = Guid.NewGuid();
            c.Activate(grant, now, now);
            var data = new byte[40];
            c.Request.TryWriteBytes(data);
            grant.TryWriteBytes(data.AsSpan(16));
            BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(32), now);
            SendControl(MeetingOp.ControlGrant, data);
        }
        Changed?.Invoke();
        return true;
    }

    public void RejectControl(Guid requestId)
    {
        lock (_gate)
        {
            if (_presenter != _self || _control is not { Grant: null } c || c.Decision != requestId) return;
            EndControl();
        }
        Changed?.Invoke();
    }

    public void RevokeControl()
    {
        lock (_gate)
        {
            if (_control == null) return;
            EndControl();
        }
        Changed?.Invoke();
    }

    private void EndControl()
    {
        if (_control == null) return;
        var request = _control.Request;
        _control = null;
        SendControl(MeetingOp.ControlEnd, request.ToByteArray());
    }

    public bool SendInput(RemoteInput input)
    {
        lock (_gate)
        {
            long now = Now;
            if (!input.IsValid || _presenter != Room || Current(now) is not { Grant: { } id } c) return false;
            // Keep bursts from congesting the voice/board queue. The UI ends
            // control if a release event cannot be sent.
            if (c.NextInput > now + 192) return false;
            if (input.Kind == RemoteInputKind.Move)
            {
                if (now < c.NextMove) return false;
                c.NextMove = now + 25;
            }
            c.NextInput = Math.Max(c.NextInput, now) + 16;
            c.LastInput = now;
            SendControl(MeetingOp.ControlInput, input.Encode(id, c.Stamp, ++c.Sequence));
            return true;
        }
    }

    // Pulses carry the presenter's monotonic timestamp. Echoing it both ways
    // bounds input age without assuming that the two computers' clocks agree.
    private void WatchControl()
    {
        lock (_gate)
        {
            // A joining viewer may still be waiting for the initial roster.
            if (_controlLink == null || _members.Count == 0) return;
            long now = Now;
            if (!Connected)
            {
                EndControl();
                UnbindControl();
            }
            else if (_lastScreen.HasValue && now - _lastScreen.Value >= 4_000)
            {
                EndControl();
                _lastScreen = null;
            }
            else if (_control != null && _control.Expired(now)) EndControl();
            else
            {
                if (_presenter == _self && _control is { Grant: { } grant } c && now - c.Stamp >= 1000)
                {
                    c.PreviousStamp = c.Stamp;
                    c.Stamp = now;
                    var data = new byte[24];
                    grant.TryWriteBytes(data);
                    BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(16), now);
                    SendControl(MeetingOp.ControlPulse, data);
                }
                return;
            }
        }
        Changed?.Invoke();
    }

    // Control messages bypass the host's media relay entirely. Only the exact
    // negotiated, authenticated link for this private call may participate.
    internal void ReceiveFrom(MeetingLink link, MeetingFrame frame)
    {
        if (frame.Op < MeetingOp.ControlOffer) { Receive(frame); return; }
        RemoteInput? input = null;
        var data = frame.Data.AsSpan();
        var id = new Guid(data[..16]);
        lock (_gate)
        {
            if (link != _controlLink || frame.Sender != Room || id == Guid.Empty || !Connected) return;
            long now = Now;
            var c = Current(now);
            switch (frame.Op)
            {
                case MeetingOp.ControlOffer when _presenter == Room:
                    if (_share == id) return;
                    EndControl();
                    _share = id;
                    break;
                case MeetingOp.ControlRequest when _presenter == _self:
                    var request = new Guid(data[16..]);
                    if (_control != null && _control.Request == request) return;
                    if (now - _requestWindow >= 30_000) { _requestWindow = now; _requests = 0; }
                    if (_share != id || request == Guid.Empty || !Live(now) || _control != null || ++_requests > 3)
                    {
                        SendControl(MeetingOp.ControlEnd, request.ToByteArray());
                        return;
                    }
                    _control = new Control(request, now);
                    break;
                case MeetingOp.ControlGrant when _presenter == Room && c is { Grant: null } && c.Request == id:
                    var grant = new Guid(data[16..32]);
                    if (grant == Guid.Empty) return;
                    c.Activate(grant, BinaryPrimitives.ReadInt64BigEndian(data[32..]), now);
                    break;
                case MeetingOp.ControlEnd when _control?.Request == id:
                    _control = null;
                    break;
                case MeetingOp.ControlPulse when c?.Grant == id:
                    long stamp = BinaryPrimitives.ReadInt64BigEndian(data[16..]);
                    if (_presenter == _self)
                    {
                        if (stamp > c.LastPulse && (stamp == c.Stamp || stamp == c.PreviousStamp))
                            c.LastPulse = stamp;
                    }
                    else if (stamp > c.Stamp)
                    {
                        c.Stamp = stamp;
                        c.LastPulse = now;
                        SendControl(MeetingOp.ControlPulse, frame.Data);
                    }
                    return;
                case MeetingOp.ControlInput when _presenter == _self && c?.Grant == id:
                    long echoed = BinaryPrimitives.ReadInt64BigEndian(data[16..]);
                    uint sequence = BinaryPrimitives.ReadUInt32BigEndian(data[24..]);
                    if (sequence <= c.Sequence) return;
                    var command = RemoteInput.Decode(data);
                    if (!command.IsValid || sequence != c.Sequence + 1 ||
                        (echoed != c.Stamp && echoed != c.PreviousStamp) || echoed < c.Since ||
                        now - echoed is < 0 or >= 2000)
                    {
                        EndControl();
                        break;
                    }
                    c.Sequence = sequence;
                    c.LastInput = now;
                    input = command;
                    break;
                default:
                    return;
            }
        }
        if (input.HasValue) InputReceived?.Invoke(id, input.Value);
        else Changed?.Invoke();
    }
}

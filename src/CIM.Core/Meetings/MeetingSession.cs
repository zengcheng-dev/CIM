using System.Text.Json;

namespace CIM.Core;

public sealed record MeetingInvite(string Id, string Room, string HostId, string HostName, bool IsAssistance = false);
public sealed record BoardPoint(double X, double Y);
public sealed record BoardStroke(string Color, double Width, IReadOnlyList<BoardPoint> Points,
    Guid? StrokeId = null, string? Author = null);

public sealed partial class MeetingSession
{
    private sealed record State(Contact[] Members, string? PresenterId, BoardStroke[]? Strokes);
    private readonly Lock _gate = new();
    private readonly HashSet<string> _allowed;
    private readonly Dictionary<string, MeetingLink> _links = [];
    private readonly List<Contact> _members = [];
    private readonly List<BoardStroke> _strokes = [];
    private readonly Dictionary<(string, Guid), int> _strokeIndex = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Action<MeetingSession> _onLeave;
    private readonly string _self;
    private string? _presenter;
    private long _requestedAt;
    private long _nextScreen;
    private int _points;

    internal MeetingSession(MeetingInvite invite, Contact self, IEnumerable<string> allowed, Action<MeetingSession> onLeave,
        Func<bool> isFriend, bool canPresentControl, TimeProvider? clock = null)
    {
        Id = invite.Id;
        IsAssistance = invite.IsAssistance;
        Room = invite.Room;
        HostId = invite.HostId;
        _self = self.Id;
        _allowed = allowed.ToHashSet();
        _onLeave = onLeave;
        _isFriend = isFriend;
        _canPresentControl = canPresentControl;
        _clock = clock ?? TimeProvider.System;
        if (IsHost) _members.Add(self);
        else _links.Add(HostId, new MeetingLink(_self, HostId, true));
        if (IsAssistance && IsHost)
        {
            _invitedAt = Now;
            StartControlWatch();
        }
    }

    public string Id { get; }
    public string HostId { get; }
    public string Room { get; }
    public bool IsAssistance { get; }
    public string? EndReason { get; private set; }
    public bool IsClosed => _lifetime.IsCancellationRequested;
    public IReadOnlyList<Contact> Members { get { lock (_gate) return _members.ToArray(); } }
    public IReadOnlyList<BoardStroke> Strokes { get { lock (_gate) return _strokes.ToArray(); } }
    public string? PresenterId { get { lock (_gate) return _presenter; } }
    // Report the local hop only. In a group the host may use a different route per viewer.
    public string ScreenRoute
    {
        get
        {
            lock (_gate)
            {
                if (_presenter == null) return "";
                if (!IsHost) return _links[HostId].Route;
                if (_presenter != _self) return _links.GetValueOrDefault(_presenter)?.Route ?? "";
                string route = "";
                foreach (var link in _links.Values)
                {
                    var next = link.Route;
                    if (next.Length == 0) continue;
                    if (route.Length != 0 && route != next) return "UDP + TCP";
                    route = next;
                }
                return route;
            }
        }
    }

    public bool CanReceiveHevc
    {
        get
        {
            lock (_gate) return _presenter != _self && _presenter == Room && _links.Count == 1 &&
                _links.TryGetValue(Room, out var peer) && peer.AllowsHevc;
        }
    }

    public ScreenProfile ScreenTarget
    {
        get
        {
            lock (_gate)
            {
                // One encode feeds the group. The presenter sees both its uplink and
                // the slowest current downstream link reported by the meeting host.
                if (_presenter == _self && _links.Count == 1 && _links.TryGetValue(Room, out var direct))
                    return direct.ScreenTarget;
                int level = 0;
                bool detail = _presenter == _self && _links.Count > 0;
                foreach (var (id, link) in _links)
                {
                    if (id == _presenter) continue;
                    var profile = link.ScreenTarget;
                    level = Math.Max(level, profile.Level);
                    detail &= profile.PreferDetail;
                }
                return ScreenProfile.AtLevel(level, detail);
            }
        }
    }
    public event Action? Changed;
    public event Action<string>? Warning;
    public event Action<string, byte[]>? ScreenReceived;
    public event Action<string, byte[]>? AudioReceived;

    internal CancellationToken Token => _lifetime.Token;
    internal bool IsHost => _self == HostId;
    internal bool Allows(string id) => _allowed.Contains(id);
    internal TaskCompletionSource<MeetingSession> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void StartSharing()
    {
        if (IsAssistance && (IsHost || !_canPresentControl || !SupportsControl))
            throw new InvalidOperationException("远程协助只能由被协助的 Windows 好友共享屏幕。");
        Submit(MeetingOp.Share, []);
    }

    public void StopSharing()
    {
        if (!IsAssistance) Submit(MeetingOp.Stop, []);
        else if (!IsHost) End("已停止共享，远程协助已结束。");
    }
    public void ClearBoard()
    {
        if (IsAssistance || !IsHost) throw new InvalidOperationException("只有会议主持人可以清空白板。");
        Submit(MeetingOp.Clear, []);
    }

    public void Draw(BoardStroke stroke)
    {
        if (IsAssistance) throw new InvalidOperationException("远程协助不支持白板。");
        CheckStroke(stroke);
        Submit(MeetingOp.Stroke, JsonSerializer.SerializeToUtf8Bytes(stroke));
    }

    public void SendScreen(byte[] jpeg)
    {
        if (PresenterId == _self && jpeg is { Length: > 0 and <= MeetingFrame.MaxScreen })
            Submit(MeetingOp.Screen, jpeg.ToArray());
    }

    // The capture adapter relinquishes its fresh buffer. Every outgoing link shares that immutable array.
    internal void SendCapturedScreen(byte[] jpeg)
    {
        if (PresenterId == _self) Submit(MeetingOp.Screen, jpeg);
    }

    /// <summary>Disable HEVC on the current direct connection after a decoder failure.</summary>
    public void RejectHevc()
    {
        lock (_gate)
            if (!IsClosed && _links.TryGetValue(Room, out var direct)) direct.RejectHevc(true);
    }

    /// <summary>Resume decoding at a new independent picture after the viewer has skipped frames.</summary>
    public void RequestHevcRefresh()
    {
        lock (_gate)
            if (!IsClosed && _presenter == Room && _links.TryGetValue(Room, out var direct))
                direct.RequestHevcRefresh();
    }

    public void SendAudio(byte[] pcm)
    {
        if (!IsAssistance && pcm.Length is > 0 and <= MeetingFrame.MaxAudio && pcm.Length % 2 == 0)
            Submit(MeetingOp.Audio, pcm.ToArray());
    }

    internal void SendCapturedAudio(byte[] pcm)
    {
        if (!IsAssistance && pcm.Length is > 0 and <= MeetingFrame.MaxAudio && pcm.Length % 2 == 0)
            Submit(MeetingOp.Audio, pcm);
    }

    public void Leave() => End(null);

    internal void End(string? reason, bool onlyUnanswered = false)
    {
        lock (_gate)
        {
            if (IsClosed || (onlyUnanswered && (!IsAssistance || !IsHost || _members.Count != 1))) return;
            EndReason = reason;
            UnbindControl();
            _lifetime.Cancel();
            _presenter = null;
            _requestedAt = 0;
            _members.Clear();
        }
        _onLeave(this);
        Changed?.Invoke();
    }

    private void Submit(MeetingOp op, byte[] data)
    {
        var frame = new MeetingFrame(op, _self, data);
        if (IsHost) { Receive(frame); return; }
        bool changed = false;
        lock (_gate)
        {
            if (IsClosed) return;
            if (IsAssistance && !Connected) return;
            if (op == MeetingOp.Share) _requestedAt = Environment.TickCount64;
            if (op == MeetingOp.Stop)
            {
                _requestedAt = 0;
                if (_presenter == _self) { SetPresenter(null); changed = true; }
            }
            if (op == MeetingOp.Screen && (_requestedAt == 0 || !AllowScreen(_self, data))) return;
            if (op == MeetingOp.Screen)
            {
                if (_links[HostId].EnqueueScreen(frame)) ObserveScreen();
            }
            else _links[HostId].Enqueue(frame);
        }
        if (changed) Changed?.Invoke();
    }

    internal MeetingLink HostLink => _links[HostId];

    internal bool TryAdmit(Contact member, out MeetingLink link)
    {
        link = new MeetingLink(_self, member.Id, false);
        lock (_gate)
        {
            if (!IsHost || IsClosed || !_allowed.Contains(member.Id) || member.Id == _self ||
                _members.Count >= 16 || _links.ContainsKey(member.Id)) return false;
            if (IsAssistance && (!SupportsControl || Now - _invitedAt >= InvitationTimeout)) return false;
            _members.Add(member);
            Broadcast(Roster(false));
            // Enqueue the snapshot under the same lock as all subsequent board edits.
            link.Enqueue(Roster(true));
            _links.Add(member.Id, link);
        }
        Changed?.Invoke();
        return true;
    }

    internal void Depart(string id)
    {
        if (IsAssistance && id == Room)
        {
            End("对方已结束远程协助或连接已断开。");
            return;
        }
        lock (_gate)
        {
            if (!_links.Remove(id) || IsClosed) return;
            if (id == Room) UnbindControl();
            _members.RemoveAll(m => m.Id == id);
            if (_presenter == id) SetPresenter(null);
            Broadcast(Roster(false));
        }
        Changed?.Invoke();
    }

    private MeetingFrame Roster(bool snapshot)
    {
        var state = new State(_members.ToArray(), _presenter, snapshot ? _strokes.ToArray() : null);
        return new MeetingFrame(snapshot ? MeetingOp.Snapshot : MeetingOp.Roster, HostId,
            JsonSerializer.SerializeToUtf8Bytes(state));
    }

    private void ApplyRoster(MeetingFrame frame)
    {
        var state = JsonSerializer.Deserialize<State>(frame.Data) ?? throw new InvalidDataException();
        var snapshot = frame.Op == MeetingOp.Snapshot;
        if (snapshot != (_members.Count == 0) || snapshot != (state.Strokes != null) ||
            state.Members is not { Length: >= 2 and <= 16 } ||
            state.Members.Any(m => m == null || !_allowed.Contains(m.Id) || !Wire.ValidName(m.Name)))
            throw new InvalidDataException();
        var ids = state.Members.Select(m => m.Id).ToHashSet();
        if (ids.Count != state.Members.Length || !ids.Contains(_self) || !ids.Contains(HostId) ||
            (state.PresenterId != null && !ids.Contains(state.PresenterId))) throw new InvalidDataException();
        if (IsAssistance && (state.Members.Length != 2 || state.Strokes is { Length: > 0 } ||
            state.PresenterId == HostId || (_presenter == _self && state.PresenterId != _self)))
            throw new InvalidDataException("远程协助状态无效。");
        _members.Clear();
        _members.AddRange(state.Members.Select(m => m with { Relation = Relationship.None }));
        // The host cannot remotely opt this device into screen capture.
        if (_presenter == _self && state.PresenterId != _self) _requestedAt = 0;
        if (state.PresenterId == _self && (_requestedAt == 0 ||
            (_presenter != _self && Environment.TickCount64 - _requestedAt > 15_000)))
        {
            SetPresenter(null);
            _links[HostId].Enqueue(new MeetingFrame(MeetingOp.Stop, _self, []));
        }
        else SetPresenter(state.PresenterId);
        if (state.Strokes != null)
            foreach (var stroke in state.Strokes)
                if (!AddStroke(stroke)) throw new InvalidDataException();
    }

    private void Broadcast(MeetingFrame frame, string? except = null)
    {
        foreach (var (id, link) in _links)
            if (id != except) link.Enqueue(frame);
    }

    private static void CheckStroke(BoardStroke? stroke)
    {
        if (stroke is not { Color.Length: 7, Width: >= 1 and <= 32, Points.Count: >= 1 and <= 512 } ||
            stroke.Color[0] != '#' || !stroke.Color.Skip(1).All(char.IsAsciiHexDigit) ||
            stroke.Points.Any(p => p is not { X: >= 0 and <= 1, Y: >= 0 and <= 1 }))
            throw new InvalidDataException("白板笔迹的坐标、颜色或线宽无效。");
    }

    private bool AddStroke(BoardStroke stroke)
    {
        CheckStroke(stroke);
        // A continuation carries just the previous endpoint and the new points. Scope each ID
        // to its authenticated author so two people can draw concurrently, even across a join.
        if (stroke.StrokeId is { } id && stroke.Author is { } author)
        {
            if (!_allowed.Contains(author)) throw new InvalidDataException();
            if (_strokeIndex.TryGetValue((author, id), out int index))
            {
                var previous = _strokes[index];
                int added = stroke.Points.Count - 1;
                if (previous.Color != stroke.Color || previous.Width != stroke.Width ||
                    previous.Points[^1] != stroke.Points[0] || added == 0 ||
                    previous.Points.Count + added > 512 || _points + added > 12_000) return false;
                BoardPoint[] merged = [.. previous.Points, .. stroke.Points.Skip(1)];
                _strokes[index] = previous with { Points = Array.AsReadOnly(merged) };
                _points += added;
                return true;
            }
        }
        if (_strokes.Count >= 512 || _points + stroke.Points.Count > 12_000) return false;
        if (stroke.StrokeId is { } key && stroke.Author != null)
            _strokeIndex.Add((stroke.Author, key), _strokes.Count);
        _points += stroke.Points.Count;
        _strokes.Add(stroke with { Points = Array.AsReadOnly(stroke.Points.ToArray()) });
        return true;
    }

    private void SetPresenter(string? presenter)
    {
        if (_presenter == presenter) return;
        ResetControlShare();
        _presenter = presenter;
        _nextScreen = 0;
        foreach (var link in _links.Values) link.ResetScreen();
    }

    private bool AllowScreen(string sender, byte[] data)
    {
        bool hevc = ScreenHevc.IsPacket(data);
        if (hevc)
        {
            if (_links.Count != 1 || !_links.TryGetValue(Room, out var direct) || !direct.AllowsHevc ||
                !ScreenHevc.TryRead(data, out _, out _, out _, out _)) return false;
            // The reader rate-limits the encoded stream before checking its
            // dependency chain. Do not silently drop a decoded reference here.
            if (sender != _self) return true;
        }
        else if (!MeetingFrame.ValidJpeg(data)) return false;
        // Scale elapsed milliseconds rather than rounding 60 Hz to 16 or 17 ms.
        // A small burst lets the receiver tolerate coalesced tickets.
        var now = Now * ScreenProfile.TargetFps;
        const int interval = 1000;
        if (_nextScreen > now + (hevc ? 8 : 3) * interval)
        {
            if (hevc) _links[Room].RefreshHevc(ScreenHevc.IsKey(data));
            return false;
        }
        _nextScreen = Math.Max(now, _nextScreen) + interval;
        return true;
    }

    // The starter orders all roster and whiteboard changes. Guests apply only its echoes.
    internal void Receive(MeetingFrame frame)
    {
        var (op, sender, data) = frame;
        string? warning = null;
        bool controlChanged = false;
        if (IsAssistance)
        {
            if (sender != Room || (IsHost
                    ? op is not (MeetingOp.Share or MeetingOp.Stop or MeetingOp.Screen)
                    : op is not (MeetingOp.Snapshot or MeetingOp.Roster)))
                throw new InvalidDataException("远程协助不支持此操作。");
            if (op == MeetingOp.Stop) { End("对方已停止共享，远程协助已结束。"); return; }
        }
        lock (_gate)
        {
            if (IsClosed) return;
            if (op != MeetingOp.Snapshot && !_members.Any(m => m.Id == sender)) throw new InvalidDataException();
            switch (op)
            {
                case MeetingOp.Roster or MeetingOp.Snapshot:
                    ApplyRoster(frame);
                    if (op == MeetingOp.Snapshot) Ready.TrySetResult(this);
                    break;
                case MeetingOp.Share:
                    if (_presenter == sender) return;
                    if (_presenter != null)
                    {
                        if (sender == _self) warning = "已有成员正在共享屏幕。";
                        else _links[sender].Enqueue(new MeetingFrame(MeetingOp.Busy, _self, []));
                        break;
                    }
                    SetPresenter(sender);
                    Broadcast(Roster(false));
                    break;
                case MeetingOp.Stop:
                    if (_presenter != sender) return;
                    SetPresenter(null);
                    Broadcast(Roster(false));
                    break;
                case MeetingOp.Busy:
                    _requestedAt = 0;
                    warning = "已有成员正在共享屏幕。";
                    break;
                case MeetingOp.Stroke:
                    var stroke = JsonSerializer.Deserialize<BoardStroke>(data) ?? throw new InvalidDataException();
                    if (IsHost) stroke = stroke with { Author = stroke.StrokeId.HasValue ? sender : null };
                    if (!AddStroke(stroke))
                    {
                        if (!IsHost) throw new InvalidDataException();
                        if (sender == _self) warning = "白板已满，请清空后再画。";
                        else _links[sender].Enqueue(new MeetingFrame(MeetingOp.BoardFull, _self, []));
                    }
                    else if (IsHost) Broadcast(new MeetingFrame(MeetingOp.Stroke, _self,
                        JsonSerializer.SerializeToUtf8Bytes(stroke)));
                    break;
                case MeetingOp.BoardFull:
                    warning = "白板已满，请清空后再画。";
                    break;
                case MeetingOp.Clear:
                    if (sender != HostId) throw new InvalidDataException("只有主持人可以清空白板。");
                    _strokes.Clear();
                    _strokeIndex.Clear();
                    _points = 0;
                    if (IsHost) Broadcast(frame with { Sender = _self });
                    break;
                case MeetingOp.Screen or MeetingOp.Audio:
                    if (op == MeetingOp.Screen && (_presenter != sender || !AllowScreen(sender, data)))
                        return;
                    if (IsHost) Broadcast(frame, sender);
                    if (op == MeetingOp.Screen) controlChanged = ObserveScreen();
                    if (sender == _self) return;
                    break;
                default:
                    throw new InvalidDataException();
            }
        }
        if (warning != null) Warning?.Invoke(warning);
        else if (op == MeetingOp.Screen)
        {
            ScreenReceived?.Invoke(sender, data);
            if (controlChanged) Changed?.Invoke();
        }
        else if (op == MeetingOp.Audio) AudioReceived?.Invoke(sender, data);
        else Changed?.Invoke();
    }
}

using System.Net;
using System.Text.Json;

namespace CIM.Core;

public sealed partial class ChatNode
{
    private readonly Lock _meetingLock = new();
    private readonly Dictionary<string, (MeetingInvite Invite, long Seen)> _invites = [];
    private readonly CancellationTokenSource _meetingStop = new();
    private Task? _expireInvites;
    private MeetingSession? _active;

    // Set by a platform with a working encoder and decoder before negotiation.
    public bool EnableHevc { get; set; }

    public event Action? MeetingsChanged;
    public IReadOnlyList<MeetingInvite> Meetings
    {
        get { lock (_meetingLock) return _invites.Values.Select(x => x.Invite).ToArray(); }
    }

    public Task<MeetingSession> StartMeetingAsync(string room)
    {
        if (room == Lobby || room == Id) throw new InvalidOperationException("请在群聊或私聊中发起会议。");
        if (!IsGroup(room)) RequirePeer(room);
        var invite = new MeetingInvite(Guid.NewGuid().ToString("N"), room, Id, Name);
        var session = OpenMeeting(invite);
        _ = Task.Run(() => AnnounceMeetingAsync(session));
        return Task.FromResult(session);
    }

    public async Task<MeetingSession> JoinMeetingAsync(MeetingInvite invite, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var host = RequirePeer(invite.HostId);
        var session = OpenMeeting(invite);
        if (invite.IsAssistance) MeetingsChanged?.Invoke();
        _ = Task.Run(() => ConnectMeetingAsync(host, session));
        try { return await session.Ready.Task.WaitAsync(TimeSpan.FromSeconds(18), token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            session.Leave();
            throw;
        }
        catch (TimeoutException)
        {
            session.Leave();
            throw new TimeoutException(invite.IsAssistance ? "远程协助连接超时，请重新邀请。" : "加入会议超时，请稍后重试。");
        }
    }

    private MeetingSession OpenMeeting(MeetingInvite invite)
    {
        if (invite.IsAssistance && (IsGroup(invite.Room) || !OnlineFriend(invite.Room) ||
            (invite.HostId != Id && (!OperatingSystem.IsWindows() || invite.Room != invite.HostId))))
            throw new InvalidOperationException("仅支持在线好友之间的一对一 Windows 远程协助。");
        // Group rosters are immutable and were received from the authenticated group creator.
        var allowed = IsGroup(invite.Room)
            ? Groups.SingleOrDefault(g => g.Id == invite.Room)?.Members.Select(m => m.Id).ToArray()
            : [Id, invite.Room];
        if (allowed == null || !allowed.Contains(Id) || !allowed.Contains(invite.HostId))
            throw new InvalidOperationException("没有此会议的参与权限。");
        lock (_meetingLock)
        {
            if (_closing || _active != null) throw new InvalidOperationException("请先离开当前会议。");
            if (invite.HostId != Id)
            {
                if (!_invites.TryGetValue(invite.HostId, out var entry) || entry.Invite != invite ||
                    (invite.IsAssistance && Environment.TickCount64 - entry.Seen >= MeetingSession.InvitationTimeout))
                    throw new InvalidOperationException("邀请无效或已过期。");
                if (invite.IsAssistance) _invites.Remove(invite.HostId);
            }
            return _active = new MeetingSession(invite, new Contact(Id, Name, Relationship.None), allowed, OnLeave,
                () => OnlineFriend(invite.Room), OperatingSystem.IsWindows());
        }
    }

    private void OnLeave(MeetingSession session)
    {
        lock (_meetingLock)
            if (_active == session) _active = null;
        if (session.IsHost && !_closing) _ = Task.Run(() => SendInvitesAsync(session, true));
    }

    // Empty scope denotes a private call. The host binds its sole guest by TLS ID.
    private Packet MeetingPacket(string kind, MeetingSession session) =>
        NewPacket(kind, session.Id) with { Text = JsonSerializer.Serialize(IsGroup(session.Room) ? session.Room : "") };

    private async Task AnnounceMeetingAsync(MeetingSession session)
    {
        try
        {
            while (!session.IsClosed)
            {
                await SendInvitesAsync(session, false).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(8), session.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (session.IsClosed) { }
    }

    private async Task SendInvitesAsync(MeetingSession session, bool ended)
    {
        var packet = MeetingPacket(session.IsAssistance ? "meet-assist-ended" : ended ? "meet-ended" : "meet-invite", session);
        var joined = session.Members.Select(m => m.Id).ToHashSet();
        var targets = _online.Values.Where(p => session.Allows(p.Id) && !joined.Contains(p.Id));
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (peer, _) =>
        {
            if (_closing || (!ended && session.IsClosed)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ended ? _meetingStop.Token : session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try { await ExchangeAsync(peer, packet, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }).ConfigureAwait(false);
    }

    // Exchange ephemeral UDP parameters only inside the authenticated meeting stream.
    // The peer cannot direct traffic to a different IP address.
    private static ScreenChannel? OfferScreenChannel(Stream stream, IPAddress address) =>
        Authenticated(stream) ? ScreenChannel.Open(address) : null;

    private async Task ConnectMeetingAsync(Peer host, MeetingSession session)
    {
        try
        {
            await _transport.ConnectAsync(host, async (stream, token) =>
            {
                bool assist = session.IsAssistance;
                if (assist && (!Authenticated(stream) || !session.SupportsControl)) throw new InvalidOperationException();
                using var channel = OfferScreenChannel(stream, host.Address);
                var join = MeetingPacket(assist ? "meet-assist-join" : "meet-join", session) with
                {
                    ScreenFeedback = true, AttendedControl = session.SupportsControl,
                    HighRateScreen = !IsGroup(session.Room) && Authenticated(stream),
                    ScreenStrips = Authenticated(stream),
                    ScreenHevc = EnableHevc && !IsGroup(session.Room) && Authenticated(stream),
                    ScreenPort = channel?.Port ?? 0, ScreenSeed = channel?.ReceiveKey
                };
                await Wire.WriteAsync(stream, join, token);
                var response = await Wire.ReadAsync(stream, token);
                if (response.Id != session.Id || response.Kind != (assist ? "meet-assist-ready" : "ok"))
                    throw new InvalidOperationException("会议已结束、人数已满或没有参与权限。");
                var link = session.HostLink;
                if (assist && (!response.AttendedControl || !session.BindControl(link))) throw new InvalidOperationException();
                if (join.ScreenStrips && response.ScreenStrips && response.ScreenFeedback) link.EnableScreenStrips();
                if (join.ScreenHevc && response.ScreenHevc && response.ScreenFeedback) link.EnableHevc();
                bool highRate = join.HighRateScreen && response.HighRateScreen && response.ScreenFeedback;
                bool udp = response.ScreenFeedback && channel?.Connect(response.ScreenPort, response.ScreenSeed, highRate) == true;
                await link.RunAsync(stream, frame => session.ReceiveFrom(link, frame),
                    session.Token, token, response.ScreenFeedback, channel: udp ? channel : null, highRate: highRate);
            }, session.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            if (!session.IsClosed) ForgetInvite(host.Id, session.Id, session.IsAssistance);
            session.Ready.TrySetException(new InvalidOperationException(session.IsAssistance
                ? "无法加入远程协助，请确认双方仍是在线好友并重新邀请。" : "无法加入会议，请确认会议仍在进行且人数未满。", ex));
        }
        finally { session.End(session.IsAssistance ? "对方已结束远程协助或连接已断开。" : null); }
    }

    private async Task ReceiveMeetingAsync(string sender, IPAddress address, Packet request, Stream stream, CancellationToken token)
    {
        if (_closing || request.Lobby) return;
        var scope = JsonSerializer.Deserialize<string>(request.Text);
        bool assist = request.Kind.StartsWith("meet-assist-", StringComparison.Ordinal);
        if (scope == null || (scope != "" && (!IsGroup(scope) || !IsMember(scope, sender) || !IsMember(scope, Id))) ||
            (assist && (scope != "" || request.GroupId != null || request.Group != null ||
                !Authenticated(stream) || !OnlineFriend(sender))))
        {
            await Wire.WriteAsync(stream, NewPacket("invalid", request.Id), token);
            return;
        }
        var room = scope.Length == 0 ? sender : scope;
        if (request.Kind is "meet-join" or "meet-assist-join")
        {
            MeetingSession? session;
            lock (_meetingLock) session = _active;
            if (session == null || session.Id != request.Id || session.Room != room || session.IsAssistance != assist ||
                (assist && !request.AttendedControl) ||
                !session.TryAdmit(new Contact(sender, request.Name, Relationship.None), out var link))
            {
                await Wire.WriteAsync(stream, NewPacket("invalid", request.Id), token);
                return;
            }
            try
            {
                using var channel = request.ScreenFeedback && request.ScreenSeed is { Length: 32 }
                    ? OfferScreenChannel(stream, address) : null;
                // Only a direct, mutually authenticated pair can opt in. A
                // two-person group can gain viewers later, so it stays at 8 MiB/s.
                bool highRate = scope.Length == 0 && request.HighRateScreen && request.ScreenFeedback && Authenticated(stream);
                bool strips = request.ScreenStrips && request.ScreenFeedback && Authenticated(stream);
                bool hevc = EnableHevc && scope.Length == 0 && request.ScreenHevc && request.ScreenFeedback &&
                    Authenticated(stream);
                bool udp = channel?.Connect(request.ScreenPort, request.ScreenSeed, highRate) == true;
                if (assist && !session.BindControl(link))
                {
                    await Wire.WriteAsync(stream, NewPacket("invalid", request.Id), token);
                    return;
                }
                var answer = NewPacket(assist ? "meet-assist-ready" : "ok", request.Id) with
                {
                    ScreenFeedback = request.ScreenFeedback,
                    HighRateScreen = highRate,
                    ScreenStrips = strips,
                    ScreenHevc = hevc,
                    ScreenPort = udp ? channel!.Port : 0, ScreenSeed = udp ? channel!.ReceiveKey : null,
                    AttendedControl = assist
                };
                await Wire.WriteAsync(stream, answer, token);
                if (strips) link.EnableScreenStrips();
                if (hevc) link.EnableHevc();
                await link.RunAsync(stream, frame => session.ReceiveFrom(link, frame), session.Token, token, request.ScreenFeedback,
                    () => session.ScreenTarget.Level, udp ? channel : null, highRate);
            }
            finally { session.Depart(sender); }
            return;
        }
        string reply = "ok";
        if (request.Kind == "meet-assist-decline")
        {
            MeetingSession? session;
            lock (_meetingLock) session = _active;
            if (session is { IsAssistance: true, IsHost: true } && session.Id == request.Id && session.Room == sender)
                session.End("对方已拒绝远程协助。", onlyUnanswered: true);
        }
        else if (request.Kind == "meet-assist-invite" && !OperatingSystem.IsWindows())
            reply = "meet-assist-unsupported";
        else if (request.Kind is "meet-invite" or "meet-assist-invite")
        {
            var invite = new MeetingInvite(request.Id, room, sender, request.Name, assist);
            bool changed = false;
            lock (_meetingLock)
            {
                if (_invites.Count >= 128 && !_invites.ContainsKey(sender)) return;
                var previous = _invites.GetValueOrDefault(sender).Invite;
                if (assist && _recentAssistance.Contains((sender, request.Id)))
                    reply = previous == invite ? "meet-assist-ringing" : "invalid";
                else if (assist && _active != null) reply = "meet-assist-busy";
                else if (!assist && previous is { IsAssistance: true }) reply = "invalid";
                else
                {
                    changed = previous != invite;
                    _invites[sender] = (invite, Environment.TickCount64);
                    _expireInvites ??= ExpireInvitesAsync();
                    if (assist)
                    {
                        RememberAssistance(sender, request.Id);
                        reply = "meet-assist-ringing";
                    }
                }
            }
            if (changed) MeetingsChanged?.Invoke();
        }
        else if (request.Kind is "meet-ended" or "meet-assist-ended") ForgetInvite(sender, request.Id, assist);
        else return;
        await Wire.WriteAsync(stream, NewPacket(reply, request.Id), token);
    }

    private void ForgetInvite(string host, string id, bool assist)
    {
        lock (_meetingLock)
        {
            if (assist) RememberAssistance(host, id);
            if (!_invites.TryGetValue(host, out var entry) || entry.Invite.Id != id || entry.Invite.IsAssistance != assist) return;
            _invites.Remove(host);
        }
        MeetingsChanged?.Invoke();
    }

    private async Task ExpireInvitesAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(_meetingStop.Token).ConfigureAwait(false))
            {
                bool changed = false;
                lock (_meetingLock)
                {
                    foreach (var (host, entry) in _invites.ToArray())
                        if (Environment.TickCount64 - entry.Seen >= MeetingSession.InvitationTimeout &&
                            (entry.Invite.IsAssistance || _active?.HostId != host))
                            changed |= _invites.Remove(host);
                }
                if (changed) MeetingsChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) when (_closing) { }
    }

    private void StopMeetings()
    {
        _meetingStop.Cancel();
        MeetingSession? session;
        lock (_meetingLock) session = _active;
        session?.Leave();
    }
}

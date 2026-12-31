using System.Net;
using System.Net.Security;
using System.Text.Json;

namespace CIM.Core;

public sealed partial class ChatNode
{
    private readonly Lock _meetingLock = new();
    private readonly Dictionary<string, (MeetingInvite Invite, long Seen)> _invites = [];
    private readonly CancellationTokenSource _meetingStop = new();
    private Task? _expireInvites;
    private MeetingSession? _active;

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

    public async Task<MeetingSession> JoinMeetingAsync(MeetingInvite invite)
    {
        var host = RequirePeer(invite.HostId);
        var session = OpenMeeting(invite);
        _ = Task.Run(() => ConnectMeetingAsync(host, session));
        try { return await session.Ready.Task.WaitAsync(TimeSpan.FromSeconds(18)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            session.Leave();
            throw new TimeoutException("加入会议超时，请稍后重试。");
        }
    }

    private MeetingSession OpenMeeting(MeetingInvite invite)
    {
        // Group rosters are immutable and were received from the authenticated group creator.
        var allowed = IsGroup(invite.Room)
            ? Groups.SingleOrDefault(g => g.Id == invite.Room)?.Members.Select(m => m.Id).ToArray()
            : [Id, invite.Room];
        if (allowed == null || !allowed.Contains(Id) || !allowed.Contains(invite.HostId))
            throw new InvalidOperationException("没有此会议的参与权限。");
        lock (_meetingLock)
        {
            if (_closing || _active != null) throw new InvalidOperationException("请先离开当前会议。");
            if (invite.HostId != Id && _invites.GetValueOrDefault(invite.HostId).Invite != invite)
                throw new InvalidOperationException("会议邀请无效或已过期。");
            return _active = new MeetingSession(invite, new Contact(Id, Name, Relationship.None), allowed, OnLeave,
                () => GetContact(invite.Room).Relation == Relationship.Friend, OperatingSystem.IsWindows());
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
        var packet = MeetingPacket(ended ? "meet-ended" : "meet-invite", session);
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
        stream is SslStream { IsAuthenticated: true, IsEncrypted: true, IsMutuallyAuthenticated: true }
            ? ScreenChannel.Open(address) : null;

    private async Task ConnectMeetingAsync(Peer host, MeetingSession session)
    {
        try
        {
            await _transport.ConnectAsync(host, async (stream, token) =>
            {
                using var channel = OfferScreenChannel(stream, host.Address);
                var join = MeetingPacket("meet-join", session) with
                {
                    ScreenFeedback = true, AttendedControl = session.SupportsControl,
                    ScreenPort = channel?.Port ?? 0, ScreenSeed = channel?.ReceiveKey
                };
                await Wire.WriteAsync(stream, join, token);
                var response = await Wire.ReadAsync(stream, token);
                if (response.Id != session.Id || response.Kind != "ok")
                    throw new InvalidOperationException("会议已结束、人数已满或没有参与权限。");
                var link = session.HostLink;
                if (join.AttendedControl && response.AttendedControl) session.BindControl(link);
                bool udp = response.ScreenFeedback && channel?.Connect(response.ScreenPort, response.ScreenSeed) == true;
                await link.RunAsync(stream, frame => session.ReceiveFrom(link, frame),
                    session.Token, token, response.ScreenFeedback, channel: udp ? channel : null);
            }, session.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            if (!session.IsClosed) ForgetInvite(host.Id, session.Id);
            session.Ready.TrySetException(new InvalidOperationException("无法加入会议，请确认会议仍在进行且人数未满。", ex));
        }
        finally { session.Leave(); }
    }

    private async Task ReceiveMeetingAsync(string sender, IPAddress address, Packet request, Stream stream, CancellationToken token)
    {
        if (_closing || request.Lobby) return;
        var scope = JsonSerializer.Deserialize<string>(request.Text);
        if (scope == null || (scope != "" && (!IsGroup(scope) || !IsMember(scope, sender) || !IsMember(scope, Id))))
        {
            await Wire.WriteAsync(stream, NewPacket("invalid", request.Id), token);
            return;
        }
        var room = scope.Length == 0 ? sender : scope;
        if (request.Kind == "meet-join")
        {
            MeetingSession? session;
            lock (_meetingLock) session = _active;
            if (session == null || session.Id != request.Id || session.Room != room ||
                !session.TryAdmit(new Contact(sender, request.Name, Relationship.None), out var link))
            {
                await Wire.WriteAsync(stream, NewPacket("invalid", request.Id), token);
                return;
            }
            try
            {
                using var channel = request.ScreenFeedback && request.ScreenSeed is { Length: 32 }
                    ? OfferScreenChannel(stream, address) : null;
                bool udp = channel?.Connect(request.ScreenPort, request.ScreenSeed) == true;
                var answer = NewPacket("ok", request.Id) with
                {
                    ScreenFeedback = request.ScreenFeedback,
                    ScreenPort = udp ? channel!.Port : 0, ScreenSeed = udp ? channel!.ReceiveKey : null,
                    AttendedControl = request.AttendedControl && session.BindControl(link)
                };
                await Wire.WriteAsync(stream, answer, token);
                await link.RunAsync(stream, frame => session.ReceiveFrom(link, frame), session.Token, token, request.ScreenFeedback,
                    () => session.ScreenTarget.Level, udp ? channel : null);
            }
            finally { session.Depart(sender); }
            return;
        }
        if (request.Kind == "meet-invite")
        {
            var invite = new MeetingInvite(request.Id, room, sender, request.Name);
            bool changed;
            lock (_meetingLock)
            {
                if (_invites.Count >= 128 && !_invites.ContainsKey(sender)) return;
                changed = _invites.GetValueOrDefault(sender).Invite != invite;
                _invites[sender] = (invite, Environment.TickCount64);
                _expireInvites ??= ExpireInvitesAsync();
            }
            if (changed) MeetingsChanged?.Invoke();
        }
        else if (request.Kind == "meet-ended") ForgetInvite(sender, request.Id);
        else return;
        await Wire.WriteAsync(stream, NewPacket("ok", request.Id), token);
    }

    private void ForgetInvite(string host, string id)
    {
        lock (_meetingLock)
        {
            if (!_invites.TryGetValue(host, out var entry) || entry.Invite.Id != id) return;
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
                        if (Environment.TickCount64 - entry.Seen >= 30_000 && _active?.HostId != host)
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

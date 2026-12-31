using System.Net.Security;

namespace CIM.Core;

public sealed partial class ChatNode
{
    // Invite and cancellation use separate connections. A late invite must
    // not reopen an already cancelled, answered or expired request.
    private readonly Queue<(string Host, string Id)> _recentAssistance = [];

    private void RememberAssistance(string host, string id)
    {
        if (_recentAssistance.Contains((host, id))) return;
        if (_recentAssistance.Count == 256) _recentAssistance.Dequeue();
        _recentAssistance.Enqueue((host, id));
    }

    private bool OnlineFriend(string id) =>
        _online.ContainsKey(id) && GetContact(id).Relation == Relationship.Friend;

    private static bool Authenticated(Stream stream) =>
        stream is SslStream { IsAuthenticated: true, IsEncrypted: true, IsMutuallyAuthenticated: true };

    public Task<MeetingSession> StartAssistanceAsync(string room)
    {
        if (room == Id || room == Lobby || IsGroup(room) || !OnlineFriend(room))
            throw new InvalidOperationException("只能向一位在线好友发起远程协助。");
        var peer = RequirePeer(room);
        var session = OpenMeeting(new MeetingInvite(Guid.NewGuid().ToString("N"), room, Id, Name, true));
        _ = Task.Run(() => InviteAssistanceAsync(peer, session));
        return Task.FromResult(session);
    }

    // Send once. A declined or timed-out request must never reappear as a meeting.
    private async Task InviteAssistanceAsync(Peer peer, MeetingSession session)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            await _transport.ConnectAsync(peer, async (stream, token) =>
            {
                if (!Authenticated(stream) || !session.SupportsControl) throw new InvalidOperationException();
                await Wire.WriteAsync(stream, MeetingPacket("meet-assist-invite", session), token);
                var response = await Wire.ReadAsync(stream, token);
                if (response.Id != session.Id) throw new InvalidDataException();
                if (response.Kind == "meet-assist-ringing") return;
                session.End(response.Kind switch
                {
                    "meet-assist-unsupported" => "对方需要在 Windows 版 CIM 上接收远程协助。",
                    "meet-assist-busy" => "对方正忙，请稍后再试。",
                    _ => "无法邀请对方，请确认双方仍是好友并使用支持远程协助的版本。"
                }, onlyUnanswered: true);
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            session.End("远程协助邀请未送达，请确认对方在线并已更新 CIM。", onlyUnanswered: true);
        }
    }

    public async Task DeclineAssistanceAsync(MeetingInvite invite)
    {
        lock (_meetingLock)
        {
            if (!invite.IsAssistance || _invites.GetValueOrDefault(invite.HostId).Invite != invite) return;
            _invites.Remove(invite.HostId);
        }
        MeetingsChanged?.Invoke();
        if (!_online.TryGetValue(invite.HostId, out var peer) || _closing) return;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_meetingStop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            await ExchangeAsync(peer, NewPacket("meet-assist-decline", invite.Id) with { Text = "\"\"" },
                deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    private void CancelAssistance(string peer)
    {
        MeetingSession? current;
        bool changed;
        lock (_meetingLock)
        {
            current = _active;
            changed = _invites.TryGetValue(peer, out var entry) && entry.Invite.IsAssistance && _invites.Remove(peer);
        }
        if (current is { IsAssistance: true } && current.Room == peer)
            current.End("对方已离线或不再是好友，远程协助已结束。");
        if (changed) MeetingsChanged?.Invoke();
    }
}

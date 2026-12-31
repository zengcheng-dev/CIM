using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private bool TrustedPeer(string room) => room != ChatNode.Lobby && !ChatNode.IsGroup(room)
        && _node.Online.ContainsKey(room) && _node.GetContact(room).Relation == Relationship.Friend;

    private void OpenAssistance(object? sender, RoutedEventArgs e)
    {
        if (_closed || _connecting || DialogOpen) return;
        var peer = _room;
        if (ReturnToSession(assistance: true)) return;
        if (!TrustedPeer(peer)) { ShowNotice("远程控制需要双方互为好友且在线。"); return; }
        if (_node.Meetings.FirstOrDefault(m => m.IsAssistance && m.HostId == peer) is { } invite)
        {
            // Return to the explicit invitation. This toolbar button cannot accept it.
            ReviewInvitations(invite);
            if (PendingInvitation?.Invite == invite) PendingInvitation.Activate();
            return;
        }
        Dialog("远程控制", $"向「{RoomName.Text}」请求远程控制？请求在 30 秒后失效。\n\n对方需在 Windows 版 CIM 接受邀请，主动共享主屏幕，再从顶部选择窗口并单独授权。你只能操作对方指定的窗口，对方可随时停止。",
            "请求控制", () =>
            {
                if (peer != _room || !TrustedPeer(peer)) { ShowNotice("好友已离线或会话已变化。"); return; }
                if (_node.Meetings.Any(m => m.IsAssistance && m.HostId == peer))
                {
                    ReviewInvitations();
                    return;
                }
                ConnectMeeting(null, assistance: true);
            });
    }

    private async void DeclineAssistance(MeetingInvite invite)
    {
        try { await _node.DeclineAssistanceAsync(invite); }
        catch (Exception ex) { ShowNotice("未能通知对方拒绝结果。" + ex.Message); }
    }
}

using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private bool TrustedPeer(string room) => room != ChatNode.Lobby && !ChatNode.IsGroup(room)
        && _node.Online.ContainsKey(room) && _node.GetContact(room).Relation == Relationship.Friend;

    private void OpenAssistance(object? sender, RoutedEventArgs e)
    {
        var peer = _room;
        if (!TrustedPeer(peer)) { ShowNotice("远程协助需要双方互为好友且在线。"); return; }
        var action = _meetingWindow is { Session.IsClosed: false } current && current.Session.Room == peer
            ? "回到会议" : _node.Meetings.Any(m => m.Room == peer) ? "加入会议" : "发起会议";
        Dialog("远程协助", $"与「{RoomName.Text}」进入一对一会议。需要帮助的一方用 Windows 版共享主屏幕，另一方在共享画面中点「申请控制」。\n\n共享者在顶部选择允许操作的窗口后，好友才能使用鼠标和常用按键。每次都需本人确认，可随时停止。请先关闭敏感内容。",
            action, () =>
            {
                if (peer != _room || !TrustedPeer(peer)) { ShowNotice("好友已离线或会话已变化。"); return; }
                OpenMeeting(this, new RoutedEventArgs());
            });
    }
}

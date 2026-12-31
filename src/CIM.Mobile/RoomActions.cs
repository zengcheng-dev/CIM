using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private void RoomActions(string room, string title, Action? removeFriend = null)
    {
        if (_disposed || _sheet.IsVisible) return;
        var pinned = _node.IsPinned(room);
        var muted = _node.IsMuted(room);
        var direct = room != ChatNode.Lobby && !ChatNode.IsGroup(room);
        var panel = new StackPanel { Spacing = 4 };
        void Option(string name, string label, string icon, Action action, string? hint = null, bool warning = false)
        {
            var tone = warning ? "#C43549" : Blue;
            var lines = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(Label(label, 16, warning ? tone : Ink));
            if (hint != null) lines.Children.Add(Label(hint, 12, Muted));
            var row = new Grid { ColumnDefinitions = new("36,*"),
                Children = { MobileIcon.Make(icon, 21, tone), Place(lines, 1) } };
            var button = Tap(name, label, row, action);
            button.HorizontalAlignment = button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new(5, 9);
            panel.Children.Add(button);
        }
        void Save(Action change)
        {
            try
            {
                change();
                CloseSheet();
            }
            catch (Exception) { Notify("会话设置未能保存，请重试。"); }
        }
        Option("PinChat", pinned ? "取消置顶" : "置顶会话", "pin", () => Save(() => _node.SetPinned(room, !pinned)));
        Option("MuteChat", muted ? "关闭免打扰" : "消息免打扰", muted ? "speaker" : "belloff",
            () => Save(() => _node.SetMuted(room, !muted)),
            muted ? "恢复消息提醒" : direct ? "不响铃、不弹窗，保留未读数" : "提到我也静音，保留未读数");
        if (direct)
            Option("RemarkAction", "设置备注", "pen", () => { CloseSheet(); EditRemark(room); });
        if (removeFriend != null)
            Option("RemoveFriend", "解除好友关系", "close", () => { CloseSheet(); removeFriend(); }, warning: true);
        ShowSheet(title, panel);
    }
}

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace CIM.Desktop;

public partial class MainWindow
{
    private void RefreshRoomOptions()
    {
        PinRoom.IsChecked = _node.IsPinned(_room);
        MuteRoom.IsChecked = _node.IsMuted(_room);
    }

    private void TogglePin(object? sender, RoutedEventArgs e) => SetRoomOption(_room, pin: true, PinRoom.IsChecked == true);
    private void ToggleMute(object? sender, RoutedEventArgs e) => SetRoomOption(_room, pin: false, MuteRoom.IsChecked == true);

    private void SetRoomOption(string room, bool pin, bool enabled)
    {
        try
        {
            if (pin) _node.SetPinned(room, enabled);
            else _node.SetMuted(room, enabled);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        if (Overlay.IsVisible && RoomSettings.IsVisible) RefreshRoomOptions();
    }

    private void RoomOptions(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Button { DataContext: PersonRow { Heading: false } row } target) return;
        e.Handled = true;
        RoomMenu(row.Id).Open(target);
    }

    internal ContextMenu RoomMenu(string room)
    {
        var menu = new ContextMenu();
        bool pinned = _node.IsPinned(room), muted = _node.IsMuted(room);
        var pin = new MenuItem { Header = pinned ? "取消置顶" : "置顶会话", Icon = new LineIcon { Kind = Glyph.Pin, Size = 16 } };
        var mute = new MenuItem { Header = muted ? "恢复消息提醒" : "消息免打扰", Icon = new LineIcon { Kind = Glyph.BellOff, Size = 16 } };
        // Capture the room ID, not the recycled row or the currently selected conversation.
        pin.Click += (_, _) => SetRoomOption(room, true, !pinned);
        mute.Click += (_, _) => SetRoomOption(room, false, !muted);
        menu.Items.Add(pin);
        menu.Items.Add(mute);
        return menu;
    }
}

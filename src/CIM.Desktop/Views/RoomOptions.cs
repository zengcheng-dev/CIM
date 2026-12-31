using Avalonia.Controls;
using Avalonia.Interactivity;

namespace CIM.Desktop;

public partial class MainWindow
{
    private void RefreshRoomOptions() => PinRoom.IsChecked = _node.IsPinned(_room);

    private void TogglePin(object? sender, RoutedEventArgs e) => SetRoomPin(_room, PinRoom.IsChecked == true);

    private void SetRoomPin(string room, bool enabled)
    {
        try { _node.SetPinned(room, enabled); }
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
        bool pinned = _node.IsPinned(room);
        var pin = new MenuItem { Header = pinned ? "取消置顶" : "置顶会话", Icon = new LineIcon { Kind = Glyph.Pin, Size = 16 } };
        // The virtualized row may already be recycled when the user clicks.
        pin.Click += (_, _) => SetRoomPin(room, !pinned);
        return new ContextMenu { Items = { pin } };
    }
}

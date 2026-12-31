using Avalonia.Controls;
using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private ChatGroup? CurrentGroup => _node.Groups.FirstOrDefault(g => g.Id == _room);

    private async void CreateGroup(object? sender, RoutedEventArgs e)
    {
        var created = await new GroupDialog(_node).ShowDialog<ChatGroup?>(this);
        if (created == null || _closed) return;
        SwitchTab(Groups, e);
        SelectRoom(created.Id);
    }

    private async void ShowMembers(object? sender, RoutedEventArgs e)
    {
        if (CurrentGroup is { } group) await new GroupDialog(_node, group).ShowDialog(this);
        else FindMembers(sender, e);
    }
}

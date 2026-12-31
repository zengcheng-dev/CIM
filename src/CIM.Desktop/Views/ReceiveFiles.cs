using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<(string, string), FileReceiveUpdate> _receiving = [];
    private readonly Dictionary<(string, string), FileReceiveUpdate> _pendingUpdates = [];

    private Bubble MakeBubble(ChatMessage message)
    {
        bool mine = message.SenderId == _node.Id;
        if (mine || message.FileName == null || message.LocalPath != null) return new(message, mine);
        var state = _receiving.GetValueOrDefault((message.SenderId, message.Id));
        if (state == null && _node.IsReceiving(message))
            state = new(message, FileReceiveState.Queued, 0);
        if (state == null && _node.IsAwaitingReceive(message))
            state = new(message, FileReceiveState.Waiting, 0);
        return new(message, false, state);
    }

    private void ReceiveChanged(FileReceiveUpdate update)
    {
        lock (_pendingUpdates)
        {
            var schedule = _pendingUpdates.Count == 0;
            _pendingUpdates[(update.Message.SenderId, update.Message.Id)] = update;
            if (schedule) Dispatcher.UIThread.Post(ApplyTransfers, DispatcherPriority.Background);
        }
    }

    private void ApplyTransfers()
    {
        if (_closed) return;
        FileReceiveUpdate[] batch;
        lock (_pendingUpdates)
        {
            batch = _pendingUpdates.Values.ToArray();
            _pendingUpdates.Clear();
        }
        foreach (var update in batch)
        {
            var message = update.Message;
            var key = (message.SenderId, message.Id);
            if (update.State == FileReceiveState.Saved) _receiving.Remove(key);
            else
            {
                _receiving[key] = update;
                if (_receiving.Count > 256 && _receiving.Values.FirstOrDefault(x =>
                    x.State is FileReceiveState.Cancelled or FileReceiveState.Failed) is { Message: var old })
                    _receiving.Remove((old.SenderId, old.Id));
            }

            if (message.Room != _room) continue;
            for (var i = _bubbles.Count - 1; i >= 0; --i)
            {
                var bubble = _bubbles[i];
                if ((bubble.Message.SenderId, bubble.Message.Id) != key) continue;
                if (bubble.Archived) break;
                if (update.State == FileReceiveState.Saved) _bubbles[i] = MakeBubble(message);
                else bubble.UpdateTransfer(update);
                break;
            }
        }
    }

    private void RetryFile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessage message }) return;
        try { _node.RetryReceive(message); }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void CancelFile(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChatMessage message }) _node.CancelReceive(message);
    }
}

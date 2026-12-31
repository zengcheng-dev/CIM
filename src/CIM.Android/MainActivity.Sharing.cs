using Android.Content;
using Android.OS;
using Android.Widget;

namespace CIM.Droid;

public sealed partial class MainActivity
{
    private readonly Queue<IncomingShare> _shares = new();
    private IReadOnlyList<string>? _prepared;
    private bool _importing;
    private string? _shareError;

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (_files.NotificationRoom(intent) is { } room)
        {
            _notificationRoom = room;
            ResumeNotifications();
            return;
        }
        AcceptShare(intent);
        _ = DeliverSharesAsync();
    }

    private void AcceptShare(Intent? intent)
    {
        if (_closed || intent == null || intent.Action is not (Android.Content.Intent.ActionSend or Android.Content.Intent.ActionSendMultiple)
            || intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory)) return;
        try
        {
            var share = _files.ReadShare(intent);
            if (_shares.Count >= 4 || _shares.Sum(s => s.Items.Length) + share.Items.Length > AndroidFiles.MaxItems)
                throw new InvalidOperationException("还有分享内容正在处理，请稍后重试。");
            _shares.Enqueue(share);
        }
        catch (Exception ex) { ShareError(ex); }
        // A launcher tap or task switch must not replay a previous external share.
        Intent = new Intent(this, typeof(MainActivity)).SetAction(Android.Content.Intent.ActionMain);
    }

    private void RestoreShares(Bundle? saved)
    {
        if (saved == null || !saved.ContainsKey("cim.shares")) { AcceptShare(Intent); return; }
        for (var i = 0; i < saved.GetInt("cim.shares"); i++)
            _shares.Enqueue(new(saved.GetString($"cim.text{i}"), saved.GetString($"cim.type{i}"),
                saved.GetStringArray($"cim.items{i}") ?? []));
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        base.OnSaveInstanceState(state);
        state.PutString("cim.pending-room", _notificationRoom);
        // Save only pending descriptions. Never restore a caller-supplied local path
        // and never redeliver a batch already handed to the mobile confirmation UI.
        state.PutInt("cim.shares", _shares.Count);
        var i = 0;
        foreach (var share in _shares)
        {
            state.PutString($"cim.text{i}", share.Text);
            state.PutString($"cim.type{i}", share.Type);
            state.PutStringArray($"cim.items{i++}", share.Items);
        }
    }

    private async Task DeliverSharesAsync()
    {
        if (!_resumed || _closed || _importing) return;
        if (_shareError != null) { Toast.MakeText(this, _shareError, ToastLength.Long)?.Show(); _shareError = null; }
        if (_shell == null) return;
        _importing = true;
        try
        {
            while (_resumed && !_closed && _shares.TryPeek(out var item))
            {
                try
                {
                    _prepared ??= await _files.ImportAsync(item);
                    if (_closed) { AndroidFiles.Discard(_prepared); _prepared = null; return; }
                    if (!_resumed) return; // Resume will deliver this same copy once.
                    _shell.ReceiveShare(item.Text, _prepared);
                    _prepared = null; // The confirmation UI now owns these files.
                }
                catch (Exception ex)
                {
                    if (_prepared != null) AndroidFiles.Discard(_prepared);
                    _prepared = null;
                    if (!_closed) ShareError(ex);
                }
                _shares.Dequeue();
            }
        }
        finally { _importing = false; }
    }

    private void ShareError(Exception error)
    {
        var text = error is InvalidOperationException ? error.Message : "无法导入分享内容，请确认文件可读后重试。";
        if (_resumed) Toast.MakeText(this, text, ToastLength.Long)?.Show();
        else _shareError = text;
    }
}

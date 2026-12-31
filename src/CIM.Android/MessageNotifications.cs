using Android.App;
using Android.Content;
using Android.Content.PM;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    private const string AlertKey = "message-open-key", AlertRoom = "message-room";
    private const string Direct = "chat.direct", QuietDirect = "chat.direct.quiet", Groups = "chat.groups";
    private const int ImportantMessage = 101, OtherMessage = 102;
    private long _lastAlert;
    private bool _channelsReady;

    private void EnsureMessageChannels(NotificationManager manager)
    {
        if (_channelsReady) return;
        // Android persists channel preferences. A separate silent channel keeps
        // the in-app sound switch from rewriting a user's system settings.
        using var direct = new NotificationChannel(Direct, "私聊和提及", NotificationImportance.High);
        using var quiet = new NotificationChannel(QuietDirect, "私聊和提及（提示音关闭）", NotificationImportance.High);
        using var groups = new NotificationChannel(Groups, "普通群聊和大厅", NotificationImportance.Low);
        quiet.SetSound(null, null);
        groups.SetSound(null, null);
        manager.CreateNotificationChannels([direct, quiet, groups]);
        _channelsReady = true;
    }

    internal void RequestMessageNotifications()
    {
        // Expose channels in system settings even before the first message.
        try
        {
            if (!_channelsReady && _activity.GetSystemService(Context.NotificationService) is NotificationManager manager)
                EnsureMessageChannels(manager);
        }
        catch (Java.Lang.RuntimeException) { }
        // Share the Android 13+ notification prompt with downloads. Older versions
        // must never be asked for storage permission just to display an alert.
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) _ = RequestDownloadPermission();
    }

    public bool OpenNotificationSettings()
    {
        if (_disposed) return false;
        try
        {
            using var settings = new Intent(Android.Provider.Settings.ActionAppNotificationSettings);
            settings.PutExtra(Android.Provider.Settings.ExtraAppPackage, _activity.PackageName);
            _activity.StartActivity(settings);
            return true;
        }
        catch (Java.Lang.RuntimeException)
        {
            // Some vendor ROMs expose notifications only through the app details page.
            try
            {
                using var details = new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
                    Android.Net.Uri.Parse("package:" + _activity.PackageName));
                _activity.StartActivity(details);
                return true;
            }
            catch (Java.Lang.RuntimeException) { return false; }
        }
    }

    public void ShowMessageNotification(string room, string title, string text, bool priority)
    {
        if (_disposed) return;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
                _activity.CheckSelfPermission(PostNotifications) != Permission.Granted) return;
            if (_activity.GetSystemService(Context.NotificationService) is not NotificationManager manager ||
                !manager.AreNotificationsEnabled()) return;

            EnsureMessageChannels(manager);
            var channelId = !priority ? Groups : NotificationSound ? Direct : QuietDirect;

            // MainActivity also accepts external shares. Only a tap issued by
            // this installation may navigate to a conversation and mark it read.
            var key = _settings.GetString(AlertKey, null);
            if (string.IsNullOrEmpty(key))
            {
                key = Guid.NewGuid().ToString("N");
                using var editor = _settings.Edit();
                editor?.PutString(AlertKey, key);
                editor?.Apply();
            }
            using var open = new Intent(_activity, typeof(MainActivity));
            open.SetAction(_activity.PackageName + ".OPEN_CHAT." + room);
            open.PutExtra(AlertRoom, room);
            open.PutExtra(AlertKey, key);
            open.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            using var tap = PendingIntent.GetActivity(_activity, 0, open,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            if (tap == null) return;
            using var builder = new Notification.Builder(_activity, channelId);
            builder.SetSmallIcon(Android.Resource.Drawable.StatNotifyChat);
            builder.SetContentTitle(title);
            builder.SetContentText(text);
            builder.SetContentIntent(tap);
            builder.SetCategory(Notification.CategoryMessage);
            builder.SetVisibility(NotificationVisibility.Private);
            builder.SetAutoCancel(true);
            builder.SetOnlyAlertOnce(!priority || Environment.TickCount64 - _lastAlert < 1000);
            using var notification = builder.Build();
            // A later ordinary group message must not replace an unread mention.
            manager.Notify(room, priority ? ImportantMessage : OtherMessage, notification);
            if (priority) _lastAlert = Environment.TickCount64;
        }
        catch (Java.Lang.RuntimeException) { } // Device policy can change as we post.
    }

    internal string? NotificationRoom(Intent? intent)
    {
        if (intent == null || intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory) ||
            intent.Action?.StartsWith(_activity.PackageName + ".OPEN_CHAT.", StringComparison.Ordinal) != true)
            return null;
        try
        {
            var key = _settings.GetString(AlertKey, null);
            if (string.IsNullOrEmpty(key) || intent.GetStringExtra(AlertKey) != key) return null;
            return intent.GetStringExtra(AlertRoom);
        }
        catch (Java.Lang.RuntimeException) { return null; }
    }

    public void ClearMessageNotifications(string room)
    {
        try
        {
            if (_activity.GetSystemService(Context.NotificationService) is not NotificationManager manager) return;
            manager.Cancel(room, ImportantMessage);
            manager.Cancel(room, OtherMessage);
        }
        catch (Java.Lang.RuntimeException) { }
    }
}

public sealed partial class MainActivity
{
    private string? _notificationRoom;

    private void ResumeNotifications()
    {
        if (_closed || !_resumed || _shell == null) return;
        if (_notificationRoom is { } room)
        {
            _notificationRoom = null;
            _shell.OpenNotification(room);
        }
        _files.RequestMessageNotifications();
    }
}

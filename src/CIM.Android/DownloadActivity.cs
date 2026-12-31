using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Widget;
using CIM.Mobile;
using Uri = Android.Net.Uri;

namespace CIM.Droid;

// A direct activity PendingIntent works after process recreation and lets us
// handle missing files or readers without exporting a URI-opening endpoint.
[Activity(Exported = false, ExcludeFromRecents = true, NoHistory = true, TaskAffinity = "",
    Theme = "@android:style/Theme.Translucent.NoTitleBar")]
public sealed class DownloadActivity : Activity
{
    protected override async void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        try
        {
            if (savedInstanceState != null) return;
            var name = Intent?.GetStringExtra("name") ?? "";
            var uri = Intent?.DataString ?? "";
            await AndroidFiles.ViewDownloadAsync(this, new MobileDownload(name, uri, true));
        }
        catch (Exception ex)
        {
            var message = ex is InvalidOperationException or FileNotFoundException
                ? ex.Message : "请在系统 Download 目录中查看文件。";
            Toast.MakeText(ApplicationContext, message, ToastLength.Long)?.Show();
        }
        finally { if (!IsDestroyed) Finish(); }
    }
}

public sealed partial class AndroidFiles
{
    private const string DownloadsChannel = "shared-downloads";

    private static bool NotifyDownload(Context app, MobileDownload file)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && app.CheckSelfPermission(PostNotifications) != Permission.Granted)
                return false;
            if (app.GetSystemService(Context.NotificationService) is not NotificationManager manager ||
                !manager.AreNotificationsEnabled()) return false;
            using var channel = new NotificationChannel(DownloadsChannel, "文件下载", NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
            using var actual = manager.GetNotificationChannel(DownloadsChannel);
            if (actual == null || actual.Importance == NotificationImportance.None) return false;

            // Intent extras alone do not distinguish PendingIntents. Use a unique
            // action and notification tag, including for two downloads named alike.
            var tag = Guid.NewGuid().ToString("N");
            using var open = new Intent(app, typeof(DownloadActivity));
            open.SetAction(app.PackageName + ".OPEN_DOWNLOAD." + tag);
            open.SetData(Uri.Parse(file.Uri));
            open.PutExtra("name", file.Name);
            open.AddFlags(ActivityFlags.NewTask);
            using var tap = PendingIntent.GetActivity(app, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.OneShot);
            if (tap == null) return false;
            using var builder = new Notification.Builder(app, DownloadsChannel);
            builder.SetSmallIcon(Android.Resource.Drawable.StatSysDownloadDone);
            builder.SetContentTitle("下载完成");
            builder.SetContentText(file.Name);
            builder.SetContentIntent(tap);
            builder.SetVisibility(NotificationVisibility.Private);
            builder.SetAutoCancel(true);
            using var notification = builder.Build();
            manager.Notify(tag, 1, notification);
            return true;
        }
        catch (Exception) { return false; }
    }

    public Task OpenDownloadAsync(MobileDownload download)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ViewDownloadAsync(_activity, download);
    }

    internal static async Task ViewDownloadAsync(Activity activity, MobileDownload download)
    {
        using var uri = Uri.Parse(download.Uri) ?? throw new InvalidOperationException("下载地址无效。");
        var app = activity.ApplicationContext!;
        var parts = uri.PathSegments;
        bool ours = OperatingSystem.IsAndroidVersionAtLeast(29)
            ? uri.Authority == "media" && parts is ["external_primary" or "external", "downloads", var id] &&
              long.TryParse(id, out var row) && row > 0
            : uri.Authority == app.PackageName + ".files" && parts is ["downloads", var name] && name == download.Name;
        if (!ours || uri.Scheme != "content" || uri.Query != null || uri.Fragment != null ||
            string.IsNullOrEmpty(download.Name) || download.Name.Contains('/') || download.Name.Contains('\\'))
            throw new InvalidOperationException("下载地址无效。");

        try
        {
            await Task.Run(() =>
            {
                var resolver = app.ContentResolver!;
                if (DisplayName(resolver, uri) != download.Name) throw new FileNotFoundException();
                using var saved = resolver.OpenFileDescriptor(uri, "r") ?? throw new FileNotFoundException();
                saved.Close();
            });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or Java.IO.FileNotFoundException)
        {
            throw new FileNotFoundException("下载的文件已移动或删除，请重新下载。", ex);
        }
        catch (Exception)
        {
            throw new InvalidOperationException("无法读取文件，请检查 Download 目录中的文件是否已移动或删除。");
        }
        if (activity.IsFinishing || activity.IsDestroyed) return;
        var ext = Path.GetExtension(download.Name).ToLowerInvariant();
        var type = DocumentType(ext) ?? ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp", ".heic" => "image/heic", ".heif" => "image/heif",
            ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".avi" => "video/x-msvideo",
            ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".3gp" => "video/3gpp",
            ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".flac" => "audio/flac", ".wav" => "audio/wav",
            ".aac" => "audio/aac", ".ogg" or ".opus" => "audio/ogg",
            ".tif" or ".tiff" => "image/tiff", ".avif" => "image/avif",
            ".tsv" => "text/tab-separated-values", ".json" => "application/json",
            ".zip" => "application/zip", ".7z" => "application/x-7z-compressed",
            ".rar" => "application/vnd.rar", ".tar" => "application/x-tar",
            ".gz" => "application/gzip", ".bz2" => "application/x-bzip2", ".xz" => "application/x-xz",
            ".wps" => "application/vnd.ms-works", ".et" => "application/vnd.ms-excel",
            ".dps" => "application/vnd.ms-powerpoint", ".ofd" => "application/ofd",
            _ => throw new InvalidOperationException("已保存到 Download。为保护设备安全，不直接打开此类文件。")
        };
        using var view = new Intent(Intent.ActionView);
        view.SetDataAndType(uri, type);
        view.AddFlags(ActivityFlags.GrantReadUriPermission);
        try { activity.StartActivity(view); }
        catch (ActivityNotFoundException)
        {
            throw new InvalidOperationException("没有可打开该文件的应用，文件已保存到 Download。");
        }
    }
}

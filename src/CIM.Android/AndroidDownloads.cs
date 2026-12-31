using Android.Content;
using Android.Content.PM;
using Android.Provider;
using Android.Webkit;
using AndroidX.Core.Content;
using Avalonia.Threading;
using CIM.Core;
using CIM.Mobile;
using System.Runtime.Versioning;
using Environment = Android.OS.Environment;
using Uri = Android.Net.Uri;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    private const int DownloadPermission = 4721;
    private const string AskedNotifications = "download-notification-prompt";
    private const string PostNotifications = "android.permission.POST_NOTIFICATIONS";
    private const string LegacyWrite = "android.permission.WRITE_EXTERNAL_STORAGE";
    private TaskCompletionSource<bool>? _permission;

    // Concurrent downloads share one Android permission dialog. Cancelling an
    // individual waiter does not cancel the dialog for the remaining downloads.
    private Task<bool> RequestDownloadPermission()
    {
        if (_disposed) return Task.FromCanceled<bool>(new CancellationToken(true));
        bool legacy = !OperatingSystem.IsAndroidVersionAtLeast(29);
        var permission = legacy ? LegacyWrite : PostNotifications;
        if (_activity.CheckSelfPermission(permission) == Permission.Granted) return Task.FromResult(true);
        if (_permission != null) return _permission.Task;
        if (!legacy && _settings.GetBoolean(AskedNotifications, false)) return Task.FromResult(false);
        var request = _permission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _activity.RequestPermissions([permission], DownloadPermission);
            if (!legacy)
            {
                using var editor = _settings.Edit();
                editor?.PutBoolean(AskedNotifications, true);
                editor?.Apply();
            }
        }
        catch (Java.Lang.RuntimeException)
        {
            _permission = null;
            request.TrySetResult(false);
        }
        return request.Task;
    }

    internal void OnDownloadPermission(int code)
    {
        if (code != DownloadPermission || _permission is not { } request) return;
        _permission = null;
        var permission = OperatingSystem.IsAndroidVersionAtLeast(29) ? PostNotifications : LegacyWrite;
        request.TrySetResult(_activity.CheckSelfPermission(permission) == Permission.Granted);
    }

    public async Task<MobileDownload> SaveDownloadAsync(string fileName, long size,
        Func<Stream, CancellationToken, Task> write, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        token.ThrowIfCancellationRequested();
        var app = _activity.ApplicationContext ?? throw new InvalidOperationException("无法访问下载目录。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        var ct = linked.Token;
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            bool granted = await Dispatcher.UIThread.InvokeAsync(RequestDownloadPermission).WaitAsync(ct);
            if (!granted && !OperatingSystem.IsAndroidVersionAtLeast(29))
                throw new InvalidOperationException("请在系统应用权限中允许 CIM 写入存储，以保存到 Download 目录。");
        }
        var name = AttachmentFiles.AndroidName(fileName);
        return await Task.Run(async () =>
        {
            var download = OperatingSystem.IsAndroidVersionAtLeast(29)
                ? await PublishAsync(app, name, size, write, ct)
                : await SaveLegacyAsync(app, name, size, write, ct);
            // Once published, a notification failure must never undo the save.
            // Use the application context even if the originating screen has closed.
            return download with { Notified = NotifyDownload(app, download) };
        }, ct).ConfigureAwait(false);
    }

    [SupportedOSPlatform("android29.0")]
    private static async Task<MobileDownload> PublishAsync(Context app, string name, long size,
        Func<Stream, CancellationToken, Task> write, CancellationToken token)
    {
        var resolver = app.ContentResolver!;
        using var values = new ContentValues();
        values.Put("_display_name", name);
        values.Put("relative_path", Environment.DirectoryDownloads + "/");
        values.Put("is_pending", 1);
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        values.Put("mime_type", ext == "apk" ? ApkType : MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext) ?? BinaryType);
        using var collection = MediaStore.Downloads.GetContentUri(MediaStore.VolumeExternalPrimary!);
        // Only open the new row returned by insert. MediaStore owns collision
        // resolution, including any final rename when clearing IS_PENDING.
        using var uri = resolver.Insert(collection!, values) ?? throw new IOException("无法创建下载项。");
        try
        {
            await using (var output = resolver.OpenOutputStream(uri, "w") ?? throw new IOException())
            {
                await write(output, token);
                await output.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            using (var saved = resolver.OpenFileDescriptor(uri, "r") ?? throw new IOException())
            {
                try { if (saved.StatSize != size) throw new InvalidDataException("文件大小不符，下载未完成。"); }
                finally { saved.Close(); }
            }
            values.Clear();
            values.Put("is_pending", 0);
            token.ThrowIfCancellationRequested();
            if (resolver.Update(uri, values, null, null) != 1) throw new IOException("无法发布下载项。");
        }
        catch
        {
            try { resolver.Delete(uri, "is_pending = ?", ["1"]); }
            catch (Java.Lang.RuntimeException) { }
            throw;
        }
        // Publication is the commit point. Neither a late cancellation nor a
        // metadata query failure may remove a completed, user-visible download.
        try { name = DisplayName(resolver, uri); }
        catch (Exception) { /* Retain the requested name if the provider is temporarily unavailable. */ }
        return new MobileDownload(name, uri.ToString()!, false);
    }

    private static string DisplayName(ContentResolver resolver, Uri uri)
    {
        using var cursor = resolver.Query(uri, ["_display_name"], null, null, null);
        if (cursor?.MoveToFirst() == true && !cursor.IsNull(0) && cursor.GetString(0) is { Length: > 0 } name)
            return name;
        throw new FileNotFoundException("找不到下载的文件。");
    }

    [UnsupportedOSPlatform("android29.0")]
    private static async Task<MobileDownload> SaveLegacyAsync(Context app, string name, long size,
        Func<Stream, CancellationToken, Task> write, CancellationToken token)
    {
        using var directory = Environment.GetExternalStoragePublicDirectory(Environment.DirectoryDownloads)
            ?? throw new IOException("无法访问 Download 目录。");
        var root = Directory.CreateDirectory(directory.CanonicalPath);
        var ext = Path.GetExtension(name);
        for (int i = 0; i < 1000; ++i)
        {
            token.ThrowIfCancellationRequested();
            var candidate = i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){ext}";
            if (i > 0 && AttachmentFiles.AndroidName(candidate) != candidate)
                candidate = AttachmentFiles.AndroidName($"({i}) {name}");
            var path = Path.Combine(root.FullName, candidate);
            FileStream output;
            try { output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true); }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { continue; }
            try
            {
                await using (output)
                {
                    await write(output, token);
                    await output.FlushAsync(token);
                    if (output.Length != size) throw new InvalidDataException("文件大小不符，下载未完成。");
                }
                token.ThrowIfCancellationRequested();
                using var file = new Java.IO.File(path);
                using var uri = FileProvider.GetUriForFile(app, app.PackageName + ".files", file)
                    ?? throw new IOException("无法创建下载链接。");
                return new MobileDownload(candidate, uri.ToString()!, false);
            }
            catch { DeleteFile(path); throw; }
        }
        throw new IOException("Download 目录中同名文件过多。");
    }
}

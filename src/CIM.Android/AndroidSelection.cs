using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Provider;
using Android.Webkit;
using AndroidX.Core.Content;
using Uri = Android.Net.Uri;
using File = System.IO.File;
using Path = System.IO.Path;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    private const int AlbumRequest = 4719, CameraRequest = 4720, AvatarRequest = 4722;
    internal const int MaxItems = 20;
    private const string ApkType = "application/vnd.android.package-archive";
    private const ActivityFlags CameraAccess = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
    private readonly string _cache;
    private TaskCompletionSource<IReadOnlyList<string>>? _pending;
    private int _request;
    private string? _photo;
    private Uri? _output;

    public async Task<string?> PickAttachmentAsync() => (await PickAsync(PickRequest)).FirstOrDefault();

    public async Task<string?> PickAvatarAsync() => (await PickAsync(AvatarRequest)).FirstOrDefault();

    public Task<IReadOnlyList<string>> PickMediaAsync(bool camera) => PickAsync(camera ? CameraRequest : AlbumRequest);

    private Task<IReadOnlyList<string>> PickAsync(int request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pending != null) throw new InvalidOperationException("请先完成上一次文件选择。");
        _request = request;
        _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (request == CameraRequest)
            {
                var folder = Directory.CreateDirectory(Path.Combine(_cache, "cim-camera"));
                _photo = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".jpg");
                using var file = new Java.IO.File(_photo);
                if (!file.CreateNewFile()) throw new IOException();
                _output = FileProvider.GetUriForFile(_activity, _activity.PackageName + ".files", file);
                using var camera = new Intent(MediaStore.ActionImageCapture);
                camera.PutExtra(MediaStore.ExtraOutput, _output);
                camera.ClipData = ClipData.NewRawUri("CIM", _output);
                camera.AddFlags(CameraAccess);
                _activity.StartActivityForResult(camera, request);
            }
            else if (request is AlbumRequest or AvatarRequest && OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                using var picker = new Intent(MediaStore.ActionPickImages);
                if (request == AvatarRequest) picker.SetType("image/*");
                else picker.PutExtra(MediaStore.ExtraPickImagesMax, Math.Min(MaxItems, MediaStore.PickImagesMaxLimit));
                try { _activity.StartActivityForResult(picker, request); }
                catch (ActivityNotFoundException) { OpenDocuments(request); }
            }
            else OpenDocuments(request);
            return _pending.Task;
        }
        catch
        {
            _pending = null;
            ReleaseCamera();
            throw new InvalidOperationException(request == CameraRequest
                ? "无法打开相机，请确认系统相机可用且存储空间充足。" : "当前设备没有可用的文件选择器。");
        }
    }

    private void OpenDocuments(int request)
    {
        using var picker = new Intent(Intent.ActionOpenDocument);
        picker.AddCategory(Intent.CategoryOpenable!);
        picker.SetType(request == AvatarRequest ? "image/*" : "*/*");
        picker.AddFlags(ActivityFlags.GrantReadUriPermission);
        if (request == AlbumRequest)
        {
            picker.PutExtra(Intent.ExtraAllowMultiple, true);
            picker.PutExtra(Intent.ExtraMimeTypes, new[] { "image/*", "video/*" });
        }
        _activity.StartActivityForResult(picker, request);
    }

    public bool OnResult(int requestCode, Result result, Intent? data)
    {
        if (requestCode is not (PickRequest or AlbumRequest or CameraRequest or AvatarRequest)) return false;
        if (_pending != null && requestCode == _request)
        {
            _request = 0;
            _ = FinishSelectionAsync(requestCode, result, data, _pending);
        }
        else if (_pending == null && result == Result.Ok)
            Android.Widget.Toast.MakeText(_activity, "应用已重新打开，请重新选择附件。", Android.Widget.ToastLength.Long)?.Show();
        return true;
    }

    private async Task FinishSelectionAsync(int code, Result result, Intent? data,
        TaskCompletionSource<IReadOnlyList<string>> completion)
    {
        IReadOnlyList<string> files = [];
        try
        {
            if (result == Result.Ok)
            {
                if (code == CameraRequest)
                {
                    RevokeCameraAccess();
                    var source = _photo ?? throw new IOException();
                    files = [await Task.Run(() => SavePhoto(source), _shutdown.Token)];
                }
                else
                {
                    var selected = ReadShare(data ?? throw new IOException(), picking: true);
                    if (selected.Items.Length == 0 || code != AlbumRequest && selected.Items.Length != 1)
                        throw new InvalidOperationException("请选择一个可读取的文件。");
                    files = await ImportAsync(selected, avatar: code == AvatarRequest);
                }
            }
            if (!completion.TrySetResult(files)) Discard(files);
        }
        catch (OperationCanceledException) { completion.TrySetResult([]); }
        catch (Exception ex)
        {
            completion.TrySetException(ex is InvalidOperationException ? ex :
                new InvalidOperationException(code == CameraRequest ? "相机未返回有效照片。" : "无法读取所选文件，请重新选择。"));
        }
        finally
        {
            ReleaseCamera();
            _pending = null;
        }
    }

    private void RevokeCameraAccess()
    {
        if (_output == null) return;
        try { _activity.RevokeUriPermission(_output, CameraAccess); }
        catch (Java.Lang.RuntimeException) { }
        _output.Dispose();
        _output = null;
    }

    private void ReleaseCamera()
    {
        RevokeCameraAccess();
        if (_photo != null) DeleteFile(_photo);
        _photo = null;
    }

    private string SavePhoto(string source)
    {
        var file = new FileInfo(source);
        if (file.Length is <= 0 or > 64 * 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException();
        var path = Path.Combine(StagingDirectory().FullName, $"照片_{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
        try
        {
            // The camera may still hold an open descriptor. Do not move its
            // writable file into the send queue; validate a private snapshot.
            using (var input = File.OpenRead(source))
            using (var output = File.Open(path, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[64 * 1024];
                for (var left = file.Length; left > 0;)
                {
                    var bytes = (int)Math.Min(buffer.Length, left);
                    input.ReadExactly(buffer, 0, bytes);
                    output.Write(buffer, 0, bytes);
                    left -= bytes;
                }
            }
            using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeFile(path, options);
            if (options.OutMimeType != "image/jpeg" || options.OutWidth <= 0 || options.OutHeight <= 0)
                throw new IOException();
            return path;
        }
        catch { Discard([path]); throw; }
    }

    public Task ShareAsync(string? text, string? localPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var send = new Intent(Intent.ActionSend);
        if (localPath != null)
        {
            var path = SavedPath(localPath);
            using var file = new Java.IO.File(path);
            var uri = FileProvider.GetUriForFile(_activity, _activity.PackageName + ".files", file);
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            send.SetType(ext == "apk" ? ApkType : MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext) ?? "application/octet-stream");
            send.PutExtra(Intent.ExtraStream, uri);
            send.ClipData = ClipData.NewRawUri("CIM", uri);
            send.AddFlags(ActivityFlags.GrantReadUriPermission);
        }
        else if (!string.IsNullOrWhiteSpace(text)) send.SetType("text/plain");
        else throw new InvalidOperationException("没有可分享的内容。");
        if (!string.IsNullOrWhiteSpace(text)) send.PutExtra(Intent.ExtraText, text);
        using var chooser = Intent.CreateChooser(send, "分享至");
        try { _activity.StartActivity(chooser); }
        catch (Java.Lang.RuntimeException) { throw new InvalidOperationException("设备上没有可接收此内容的应用。"); }
        return Task.CompletedTask;
    }
}

using System.Buffers;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using CIM.Core;
using CIM.Mobile;
using System.Runtime.Versioning;
using Uri = Android.Net.Uri;
using Activity = Android.App.Activity;
using Path = System.IO.Path;
using File = System.IO.File;

namespace CIM.Droid;

[SupportedOSPlatform("android26.0")]
public sealed class AndroidFiles : IMobilePlatform, IDisposable
{
    private const int PickRequest = 4718;
    private const string SoundKey = "notification-sound";
    private readonly Activity _activity;
    private readonly ISharedPreferences _settings;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource<string?>? _pending;
    private Ringtone? _tone;
    private Dialog? _preview;
    private VideoView? _player;
    private bool _disposed;

    public AndroidFiles(Activity activity)
    {
        _activity = activity;
        _settings = activity.GetSharedPreferences("CIM", FileCreationMode.Private)!;
    }

    public bool NotificationSound
    {
        get => _settings.GetBoolean(SoundKey, true);
        set
        {
            using var editor = _settings.Edit();
            editor?.PutBoolean(SoundKey, value);
            editor?.Apply();
        }
    }

    public void PlayNotification()
    {
        if (_disposed || !NotificationSound) return;
        try
        {
            _tone ??= RingtoneManager.GetRingtone(_activity.ApplicationContext,
                RingtoneManager.GetDefaultUri(RingtoneType.Notification));
            if (_tone is { IsPlaying: false }) _tone.Play();
        }
        catch (Java.Lang.RuntimeException) { } // Sound can be unavailable on a silent device.
    }

    public Task<string?> PickAttachmentAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pending != null) throw new InvalidOperationException("请先完成上一次文件选择。");
        using var picker = new Intent(Intent.ActionOpenDocument);
        picker.AddCategory(Intent.CategoryOpenable!);
        picker.SetType("*/*");
        picker.AddFlags(ActivityFlags.GrantReadUriPermission);
        _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _activity.StartActivityForResult(picker, PickRequest);
            return _pending.Task;
        }
        catch
        {
            _pending = null;
            throw new InvalidOperationException("当前设备没有可用的文件选择器。");
        }
    }

    public bool OnResult(int requestCode, Result result, Intent? data)
    {
        if (requestCode != PickRequest) return false;
        if (_pending is not { } completion) return true;
        if (result != Result.Ok || data?.Data is not { } uri) completion.TrySetResult(null);
        else if (uri.Scheme != "content" || uri.Authority == _activity.PackageName + ".files")
            completion.TrySetException(new InvalidOperationException("请从系统文件选择器选择一个可读取的文件。"));
        else
        {
            _ = CopySelectionAsync(uri, completion);
            return true;
        }
        _pending = null;
        return true;
    }

    private async Task CopySelectionAsync(Uri uri, TaskCompletionSource<string?> completion)
    {
        var token = _shutdown.Token;
        try
        {
            var path = await Task.Run(() => CopyToCacheAsync(uri, token), token);
            if (!completion.TrySetResult(path)) File.Delete(path);
        }
        catch (OperationCanceledException) { completion.TrySetResult(null); }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally { _pending = null; }
    }

    private async Task<string> CopyToCacheAsync(Uri uri, CancellationToken token)
    {
        var resolver = _activity.ContentResolver!;
        string? name = null;
        long? size = null;
        using (var cursor = resolver.Query(uri, ["_display_name", "_size"], null, null, null))
        {
            if (cursor?.MoveToFirst() == true)
            {
                int title = cursor.GetColumnIndex("_display_name"), length = cursor.GetColumnIndex("_size");
                if (title >= 0 && !cursor.IsNull(title)) name = cursor.GetString(title);
                if (length >= 0 && !cursor.IsNull(length)) size = cursor.GetLong(length);
            }
        }
        token.ThrowIfCancellationRequested();
        using var cache = _activity.CacheDir ?? throw new IOException();
        // The selected copy and the outgoing chat archive briefly coexist.
        long available = (cache.UsableSpace - 128L * 1024 * 1024) / 2;
        void CheckSize(long bytes)
        {
            if (bytes > AttachmentFiles.MaxSize) throw new InvalidOperationException("文件不能超过 16 GB。");
            if (bytes > available) throw new InvalidOperationException("可用空间不足，请先清理手机存储。");
        }
        CheckSize(Math.Max(0, size ?? 0));
        using var input = resolver.OpenInputStream(uri) ?? throw new IOException();
        var root = Directory.CreateDirectory(Path.Combine(cache.CanonicalPath, "cim-send"));
        foreach (var old in root.EnumerateDirectories())
        {
            // Only remove empty staging folders. ChatView owns finished copies.
            try { old.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var folder = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder.FullName, AttachmentFiles.AndroidName(name));
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            long total = 0;
            try
            {
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    CheckSize(total += count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            if (size >= 0 && total != size) throw new InvalidOperationException("所选文件已更改，请重新选择。");
            token.ThrowIfCancellationRequested();
            return path;
        }
        catch
        {
            try { File.Delete(path); folder.Delete(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public async Task OpenAttachmentAsync(string localPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var root = new Java.IO.File(_activity.FilesDir, "CIM/Files");
        using var file = new Java.IO.File(localPath);
        var path = file.CanonicalPath;
        if (!Path.IsPathFullyQualified(localPath) || !path.StartsWith(root.CanonicalPath + "/", StringComparison.Ordinal)
            || !File.Exists(path) || File.GetAttributes(localPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("只能打开已保存的 CIM 附件。");

        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".heif")
        {
            var bitmap = await Task.Run(() => DecodeImage(path), _shutdown.Token);
            if (_disposed) { bitmap.Dispose(); return; }
            ShowPreview(bitmap, null);
            return;
        }
        var uri = FileProvider.GetUriForFile(_activity, _activity.PackageName + ".files", file);
        if (extension is ".mp4" or ".m4v" or ".mov" or ".3gp" or ".mkv" or ".webm" or ".avi"
            or ".m4a" or ".mp3" or ".flac" or ".ogg" or ".opus" or ".wav" or ".aac")
        {
            CheckMediaHeader(path);
            ShowPreview(null, uri);
            return;
        }
        // No generic chooser for executable packages, web content, scripts or unknown types.
        var type = extension switch
        {
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" => "text/plain",
            ".csv" => "text/csv",
            ".rtf" => "application/rtf",
            ".doc" => "application/msword",
            ".xls" => "application/vnd.ms-excel",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".odt" => "application/vnd.oasis.opendocument.text",
            ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
            ".odp" => "application/vnd.oasis.opendocument.presentation",
            _ => throw new InvalidOperationException("为保护设备安全，不直接打开此类附件。")
        };
        using var view = new Intent(Intent.ActionView);
        view.SetDataAndType(uri, type);
        view.AddFlags(ActivityFlags.GrantReadUriPermission);
        try { _activity.StartActivity(view); }
        catch (ActivityNotFoundException) { throw new InvalidOperationException("设备上没有可查看该文档的应用。"); }
    }

    private static void CheckMediaHeader(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (file.ReadAtLeast(header, header.Length, false) == header.Length &&
            (header[4..8].SequenceEqual("ftyp"u8) || header[..4] is [0x1a, 0x45, 0xdf, 0xa3] ||
            header.StartsWith("RIFF"u8) && (header[8..].SequenceEqual("AVI "u8) || header[8..].SequenceEqual("WAVE"u8)) ||
            header.StartsWith("OggS"u8) || header.StartsWith("fLaC"u8) || header.StartsWith("ID3"u8) ||
            header[0] == 0xff && (header[1] & 0xe0) == 0xe0)) return;
        throw new InvalidOperationException("文件格式无效或当前设备不支持此媒体。");
    }

    private static Bitmap DecodeImage(string path)
    {
        if (new FileInfo(path).Length is <= 0 or > 64 * 1024 * 1024)
            throw new InvalidOperationException("图片过大或无内容，无法预览。");
        using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeFile(path, options);
        int w = options.OutWidth, h = options.OutHeight;
        if (w is <= 0 or > 32768 || h is <= 0 or > 32768 || (long)w * h > 64_000_000)
            throw new InvalidOperationException("图片尺寸过大或文件损坏。");
        int sample = 1;
        while ((long)w * h / (sample * sample) > 4_000_000 || Math.Max(w, h) / sample > 4096) sample *= 2;
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            // ImageDecoder also applies the orientation stored by a phone camera.
            using var file = new Java.IO.File(path);
            using var source = ImageDecoder.CreateSource(file);
            using var scale = new ImageScale(sample);
            return ImageDecoder.DecodeBitmap(source, scale);
        }
        options.InJustDecodeBounds = false;
        options.InSampleSize = sample;
        return BitmapFactory.DecodeFile(path, options) ?? throw new InvalidOperationException("当前设备无法解码这张图片。");
    }

    [SupportedOSPlatform("android28.0")]
    private sealed class ImageScale(int sample) : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
    {
        public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
            => decoder.SetTargetSampleSize(sample);
    }

    private void ShowPreview(Bitmap? bitmap, Uri? media)
    {
        _preview?.Dismiss();
        var dialog = new Dialog(_activity, Android.Resource.Style.ThemeMaterialNoActionBar);
        var panel = new FrameLayout(_activity);
        panel.SetBackgroundColor(Color.Black);
        VideoView? player = null;
        MediaController? controls = null;
        ImageView? picture = null;
        if (bitmap != null)
        {
            picture = new ImageView(_activity);
            picture.SetScaleType(ImageView.ScaleType.FitCenter);
            picture.SetImageBitmap(bitmap);
            panel.AddView(picture, new FrameLayout.LayoutParams(-1, -1));
        }
        else
        {
            player = new VideoView(_activity);
            panel.AddView(player, new FrameLayout.LayoutParams(-1, -1, GravityFlags.Center));
            controls = new MediaController(_activity);
            player.SetMediaController(controls);
            player.Error += (_, args) =>
            {
                args.Handled = true;
                dialog.Dismiss();
                Toast.MakeText(_activity, "文件损坏或设备不支持此媒体格式。", ToastLength.Short)?.Show();
            };
        }
        var close = new Button(_activity) { Text = "关闭" };
        close.Click += (_, _) => dialog.Dismiss();
        panel.AddView(close, new FrameLayout.LayoutParams(-2, -2, GravityFlags.Top | GravityFlags.End));
        dialog.SetContentView(panel);
        dialog.DismissEvent += (_, _) =>
        {
            if (_preview == dialog) { _preview = null; _player = null; }
            controls?.Hide();
            player?.StopPlayback();
            picture?.SetImageDrawable(null);
            bitmap?.Dispose();
            dialog.Dispose();
        };
        dialog.Show();
        _preview = dialog;
        _player = player;
        if (player != null)
        {
            player.SetVideoURI(media);
            player.Start();
        }
    }

    public void PausePreview()
    {
        if (_player is { IsPlaying: true }) _player.Pause();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _shutdown.Dispose();
        _pending?.TrySetResult(null);
        _pending = null;
        _preview?.Dismiss();
        try { _tone?.Stop(); }
        catch (Java.Lang.RuntimeException) { }
        _tone?.Dispose();
    }
}

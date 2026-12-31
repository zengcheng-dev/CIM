using Android.Content;
using Uri = Android.Net.Uri;

namespace CIM.Droid;

internal sealed record IncomingShare(string? Text, string? Type, string[] Items);

public sealed partial class AndroidFiles
{
    internal IncomingShare ReadShare(Intent intent, bool picking = false)
    {
        List<string> items = [], parts = [];
        void AddText(string? value)
        {
            if (picking || string.IsNullOrWhiteSpace(value) || parts.Contains(value)) return;
            if (value.Length + parts.Sum(p => p.Length + 1) > 8000)
                throw new InvalidOperationException("分享的文字不能超过 8000 个字符。");
            parts.Add(value);
        }
        void Add(Uri? uri)
        {
            if (uri == null) return;
            if (!picking && uri.Scheme is "http" or "https") { AddText(uri.ToString()); return; }
            CheckExternalUri(uri);
            var value = uri.ToString()!;
            if (value.Length > 8192) throw new InvalidOperationException("分享的文件地址过长。");
            if (items.Contains(value)) return; // Android may mirror EXTRA_STREAM into ClipData.
            if (items.Count == MaxItems) throw new InvalidOperationException("一次最多分享 20 个附件。");
            items.Add(value);
        }

        if (!picking)
        {
            if (intent.HasExtra(Intent.ExtraText))
            {
                var text = intent.GetCharSequenceExtra(Intent.ExtraText);
                AddText(text);
                if (text == null && intent.GetCharSequenceArrayListExtra(Intent.ExtraText) is { } texts)
                    foreach (var part in texts) AddText(part?.ToString());
            }
            if (intent.HasExtra(Intent.ExtraStream))
            {
                using var uriClass = Java.Lang.Class.FromType(typeof(Uri));
                if (intent.Action == Intent.ActionSendMultiple)
                {
                    var streams = OperatingSystem.IsAndroidVersionAtLeast(33)
                        ? intent.GetParcelableArrayListExtra(Intent.ExtraStream, uriClass)
                        : intent.GetParcelableArrayListExtra(Intent.ExtraStream);
                    if (streams != null)
                        foreach (var stream in streams) Add(stream as Uri ?? throw new InvalidDataException());
                }
                else
                {
                    var stream = OperatingSystem.IsAndroidVersionAtLeast(33)
                        ? intent.GetParcelableExtra(Intent.ExtraStream, uriClass)
                        : intent.GetParcelableExtra(Intent.ExtraStream);
                    Add(stream as Uri);
                }
            }
        }
        if (intent.ClipData is { } clips)
        {
            for (int i = 0; i < clips.ItemCount; i++)
            {
                using var clip = clips.GetItemAt(i);
                Add(clip?.Uri);
                AddText(clip?.Text);
            }
        }
        Add(intent.Data);
        if (items.Count == 0 && parts.Count == 0) throw new InvalidOperationException("没有可导入的文字或文件。");
        return new(parts.Count == 0 ? null : string.Join("\n", parts),
            intent.Type is { Length: <= 256 } type ? type : null, items.ToArray());
    }

    private void CheckExternalUri(Uri uri)
    {
        var authority = uri.Authority;
        // A content URI may include Android's cross-profile user-id prefix.
        var provider = authority?[(authority.LastIndexOf('@') + 1)..];
        if (uri.Scheme != "content" || string.IsNullOrWhiteSpace(authority) ||
            string.IsNullOrWhiteSpace(provider) || provider.Equals(_activity.PackageName, StringComparison.OrdinalIgnoreCase) ||
            provider.StartsWith(_activity.PackageName + ".", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("仅支持其他应用授权读取的内容，请从原应用重新选择。");
    }

    internal Task<IReadOnlyList<string>> ImportAsync(IncomingShare share, bool avatar = false)
    {
        var token = _shutdown.Token;
        return Task.Run<IReadOnlyList<string>>(async () =>
        {
            var copies = new List<string>();
            long reserved = 0;
            try
            {
                foreach (var item in share.Items)
                {
                    token.ThrowIfCancellationRequested();
                    using var uri = Uri.Parse(item) ?? throw new InvalidDataException();
                    CheckExternalUri(uri);
                    var file = await CopyToCacheAsync(uri, share.Type, reserved, avatar, token).ConfigureAwait(false);
                    copies.Add(file);
                    reserved += new FileInfo(file).Length;
                }
                token.ThrowIfCancellationRequested();
                return copies;
            }
            catch
            {
                Discard(copies);
                throw;
            }
        }, token);
    }

    private DirectoryInfo StagingDirectory() =>
        Directory.CreateDirectory(Path.Combine(_cache, "cim-send", Guid.NewGuid().ToString("N")));

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void Discard(IReadOnlyList<string> copies)
    {
        foreach (var file in copies)
        {
            DeleteFile(file);
            try { Directory.Delete(Path.GetDirectoryName(file)!); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // A process killed during a picker or import cannot run the normal finally
    // blocks. Only reap our own stale staging files, never follow child links.
    private static void SweepCache(string cache)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            var camera = new DirectoryInfo(Path.Combine(cache, "cim-camera"));
            if (camera.Exists && !camera.Attributes.HasFlag(FileAttributes.ReparsePoint))
                foreach (var file in camera.EnumerateFiles("*.jpg"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _) && file.LastWriteTimeUtc < cutoff)
                        DeleteFile(file.FullName);
            var staging = new DirectoryInfo(Path.Combine(cache, "cim-send"));
            if (!staging.Exists || staging.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var folder in staging.EnumerateDirectories())
            {
                if (!Guid.TryParseExact(folder.Name, "N", out _) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || folder.LastWriteTimeUtc >= cutoff) continue;
                foreach (var file in folder.EnumerateFiles())
                    if (file.LastWriteTimeUtc < cutoff) DeleteFile(file.FullName);
                try { folder.Delete(); }
                catch (IOException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

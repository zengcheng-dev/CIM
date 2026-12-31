using AndroidX.Core.Content;
using CIM.Infrastructure;
using CIM.Mobile;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    private UpdateClient? _updates;
    private Task? _cleanup;

    public async Task<MobileUpdate?> CheckUpdateAsync(Version installed, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_activity.PackageName != "io.github.zengchengdev.cim")
            throw new InvalidOperationException("测试版与正式版签名不同，请使用同一渠道更新。");
        var root = _activity.FilesDir?.AbsolutePath ?? throw new IOException("无法访问更新目录。");
        var client = _updates ??= new UpdateClient(UpdatePackage.Android, Path.Combine(root, "CIM", "Updates"));
        // Only reclaim earlier launches once per process. A manual recheck must
        // never remove an APK that the system installer is still reading.
        _cleanup ??= Task.Run(() => client.CleanupLaunchedAsync(_shutdown.Token));
        await _cleanup.WaitAsync(token);
        var update = await client.CheckAsync(installed, token);
        return update == null ? null : new MobileUpdate(update.Version, update.Size,
            (progress, cancellation) => InstallUpdateAsync(client, update, progress, cancellation));
    }

    private async Task InstallUpdateAsync(UpdateClient client, UpdateInfo update,
        IProgress<int> progress, CancellationToken token)
    {
        var path = await client.DownloadAsync(update, progress, token);
        try
        {
            await using var verified = await client.OpenVerifiedAsync(path, token);
            token.ThrowIfCancellationRequested();
            if (_disposed || _activity.IsFinishing || _activity.IsDestroyed || !_activity.HasWindowFocus)
                throw new InvalidOperationException("请回到 CIM 后重新发起更新。");
            using var file = new Java.IO.File(path);
            using var uri = FileProvider.GetUriForFile(_activity, _activity.PackageName + ".files", file)
                ?? throw new InvalidOperationException("无法读取已校验的安装包。");
            OpenWithSystem(_activity, uri, update.FileName);
            client.MarkLaunched(path);
        }
        catch
        {
            client.Discard(path);
            throw;
        }
    }
}

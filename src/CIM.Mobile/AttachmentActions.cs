using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private readonly HashSet<string> _attachmentActions = [];

    internal static bool IsApk(string? path) =>
        string.Equals(Path.GetExtension(path), ".apk", StringComparison.OrdinalIgnoreCase);

    // Never export an arbitrary path or a partial download from an old message.
    // Chat archives live under Files/<locally generated id>/<file name>.
    private bool ValidAttachment(ChatMessage message)
    {
        if (message.LocalPath is not { } path || message.FileName is not { } name ||
            !Path.IsPathFullyQualified(path) || message.Size is < 0 or > AttachmentFiles.MaxSize ||
            IsApk(path) != IsApk(name) || IsApk(path) != IsApk(AttachmentFiles.AndroidName(name))) return false;
        try
        {
            var file = new FileInfo(path);
            return file.FullName == path && file.Directory is { Parent: { } root } folder &&
                   root.FullName == _node.FilesDirectory && Guid.TryParseExact(folder.Name, "N", out _) &&
                   !root.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                   !folder.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                   file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length == message.Size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private async void UseAttachment(ChatMessage message, bool install)
    {
        CloseSheet();
        if (!ValidAttachment(message) || (install && !IsApk(message.LocalPath)))
        { Notify("本机附件已被移动、删除或更改，无法使用"); return; }
        var path = message.LocalPath!;
        if (!_attachmentActions.Add(path)) { Notify("正在处理该附件"); return; }
        try
        {
            if (install)
            {
                await _platform.OpenAttachmentAsync(path);
                return;
            }
            var saved = await _platform.SaveDownloadAsync(AttachmentFiles.AndroidName(message.FileName), message.Size,
                async (output, token) =>
                {
                    // The system permission prompt can outlive the original file.
                    token.ThrowIfCancellationRequested();
                    if (!ValidAttachment(message)) throw new IOException();
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (input.Length != message.Size) throw new IOException();
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                    if (input.Position != message.Size || input.Length != message.Size) throw new IOException();
                }, _lifetime.Token);
            if (!_disposed) ShowDownload(saved);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException ex) { Notify(ex.Message); }
        catch (Exception)
        {
            Notify(install ? "无法打开系统安装器，请检查系统设置" : "保存失败，请检查本机附件和可用空间");
        }
        finally { _attachmentActions.Remove(path); }
    }
}

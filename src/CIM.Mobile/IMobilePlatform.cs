using Avalonia.Controls;
using Avalonia.Media;

namespace CIM.Mobile;

/// <summary>A published system download, separate from private chat attachments.</summary>
public sealed record MobileDownload(string Name, string Uri, bool Notified);

/// <summary>Install only the package selected by an authenticated release check.</summary>
public sealed record MobileUpdate(Version Version, long Size, Func<IProgress<int>, CancellationToken, Task> InstallAsync);

public interface IMobilePlatform
{
    /// <summary>Returns a temporary local copy owned by the caller, or null on cancellation.</summary>
    Task<string?> PickAttachmentAsync();
    Task CopyTextAsync(string text);
    Task OpenWebLinkAsync(Uri uri);
    /// <summary>One temporary image from the system picker, owned by the settings sheet.</summary>
    Task<string?> PickAvatarAsync();
    /// <summary>Returns private temporary copies. An empty selection means cancellation.</summary>
    Task<IReadOnlyList<string>> PickMediaAsync(bool camera);
    Task ShareAsync(string? text, string? localPath);
    Task OpenAttachmentAsync(string localPath);
    /// <summary>Stream into a pending download and publish it only after the write succeeds.</summary>
    Task<MobileDownload> SaveDownloadAsync(string fileName, long size,
        Func<Stream, CancellationToken, Task> write, CancellationToken token);
    Task OpenDownloadAsync(MobileDownload download);
    Task<MobileUpdate?> CheckUpdateAsync(Version installed, CancellationToken token);
    bool NotificationSound { get; set; }
    void PlayNotification();
    void ShowMessageNotification(string room, string title, string text, bool priority);
    void ClearMessageNotifications(string room);
    bool OpenNotificationSettings();
}

// Some AOSP images only include a regular CJK face. Asking for an
// intermediate weight can return Roboto's missing glyph instead of a fallback.
internal static class MobileFont
{
    internal static FontWeight Emphasis =>
        OperatingSystem.IsAndroid() ? FontWeight.Normal : FontWeight.SemiBold;
}

public static class MobileIcon
{
    public static Control Make(string name, double size = 22, string color = "#536781")
    {
        var glyph = name switch
        {
            "people" => Desktop.Glyph.Contacts,
            "share" => Desktop.Glyph.SharedFolder,
            "image" => Desktop.Glyph.Picture,
            "bell" => Desktop.Glyph.Speaker,
            _ => Enum.TryParse<Desktop.Glyph>(name, true, out var kind) ? kind : Desktop.Glyph.File
        };
        return new Desktop.LineIcon { Kind = glyph, Size = size, Foreground = Brush.Parse(color) };
    }
}

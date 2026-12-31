using Avalonia.Controls;
using Avalonia.Media;

namespace CIM.Mobile;

public interface IMobilePlatform
{
    /// <summary>Returns a temporary local copy owned by the caller, or null on cancellation.</summary>
    Task<string?> PickAttachmentAsync();
    /// <summary>Returns private temporary copies. An empty selection means cancellation.</summary>
    Task<IReadOnlyList<string>> PickMediaAsync(bool camera);
    Task ShareAsync(string? text, string? localPath);
    Task OpenAttachmentAsync(string localPath);
    bool NotificationSound { get; set; }
    void PlayNotification();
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

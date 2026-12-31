using System.Text.Json;
using Avalonia.Input;

namespace CIM.Desktop;

public partial class MainWindow
{
    private const int DefaultComposerHeight = 152;
    private const int MinComposerHeight = 112;
    private const int MinTranscriptHeight = 160;

    private void ConfigureComposerResize()
    {
        var path = Path.Combine(_node.ProfileDirectory, "composer-height.json");
        Composer.Height = ReadComposerHeight(path);
        // MaxHeight constrains only the displayed size. A smaller window or a
        // meeting banner must not overwrite the user's preferred height.
        ChatBody.SizeChanged += (_, e) =>
            Composer.MaxHeight = Math.Max(MinComposerHeight,
                Math.Floor(e.NewSize.Height - Composer.Margin.Top - Composer.Margin.Bottom - MinTranscriptHeight));

        IPointer? dragging = null;
        double startY = 0, startHeight = 0;
        ComposerGrip.PointerPressed += (_, e) =>
        {
            if (dragging != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                Composer.Height = DefaultComposerHeight;
                SaveComposerHeight(path);
                return;
            }
            // Use window coordinates: the divider itself moves with every layout.
            startY = e.GetPosition(this).Y;
            startHeight = Composer.Bounds.Height;
            dragging = e.Pointer;
            dragging.Capture(ComposerGrip);
        };
        ComposerGrip.PointerMoved += (_, e) =>
        {
            if (e.Pointer != dragging) return;
            var height = Math.Round(startHeight + startY - e.GetPosition(this).Y);
            Composer.Height = Math.Clamp(height, MinComposerHeight, Composer.MaxHeight);
            e.Handled = true;
        };
        ComposerGrip.PointerReleased += (_, e) =>
        {
            if (e.Pointer != dragging) return;
            dragging = null;
            e.Pointer.Capture(null);
            if (Composer.Height != startHeight) SaveComposerHeight(path);
            e.Handled = true;
        };
        ComposerGrip.PointerCaptureLost += (_, _) => dragging = null;
    }

    private static int ReadComposerHeight(string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: > 0 and <= 16 })
            {
                var height = JsonSerializer.Deserialize<int>(File.ReadAllBytes(path));
                if (height is >= MinComposerHeight and <= 16384) return height;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
        return DefaultComposerHeight;
    }

    private void SaveComposerHeight(string path)
    {
        // Persist only on release or reset, never on each pointer movement.
        try { File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes((int)Composer.Height)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }
}

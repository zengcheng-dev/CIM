using Avalonia;
using Avalonia.Input;
using CIM.Core;

namespace CIM.Desktop;

internal static class AssistanceInput
{
    // The viewer reports logical units. Only the rectangle painted by Stretch.Uniform
    // represents the presenter's screen. Letterboxing must never map to an edge click.
    internal static bool TryMap(Size bounds, PixelSize image, Point position, out Point normalized)
    {
        normalized = default;
        if (image.Width <= 0 || image.Height <= 0) return false;
        var scale = Math.Min(bounds.Width / image.Width, bounds.Height / image.Height);
        if (!double.IsFinite(scale) || scale <= 0) return false;
        var width = scale * image.Width;
        var height = scale * image.Height;
        var x = (position.X - (bounds.Width - width) / 2) / width;
        var y = (position.Y - (bounds.Height - height) / 2) / height;
        if (!(x is >= 0 and < 1 && y is >= 0 and < 1)) return false;
        normalized = new Point(x, y);
        return true;
    }

    internal static PixelPoint ToPixels(PixelSize primary, RemoteInput input) =>
        new((int)Math.Round((primary.Width - 1) * input.X), (int)Math.Round((primary.Height - 1) * input.Y));

    internal static int VirtualKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => 'A' + (key - Key.A),
        >= Key.D0 and <= Key.D9 => '0' + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => '0' + (key - Key.NumPad0),
        Key.Back => 8, Key.Tab => 9, Key.Enter => 13, Key.Space => 32,
        Key.PageUp => 33, Key.PageDown => 34, Key.End => 35, Key.Home => 36,
        Key.Left => 37, Key.Up => 38, Key.Right => 39, Key.Down => 40, Key.Delete => 46,
        _ => 0
    };
}

// Only the local toolbar can create a grant. A network packet never selects a window.
internal interface IAssistanceTarget
{
    bool IsCurrent { get; }
    bool Apply(RemoteInput input);
    void Cancel();
}

internal sealed class WindowGrant(Guid id, IAssistanceTarget target) : IDisposable
{
    public Guid Id => id;
    private bool _revoked;

    public bool Check(Guid? activeId, bool visible) =>
        !_revoked && id != Guid.Empty && activeId == id && visible && target.IsCurrent;

    public bool Deliver(Guid? activeId, bool visible, RemoteInput input)
    {
        if (input.IsValid && Check(activeId, visible) && target.Apply(input)) return true;
        Dispose();
        return false;
    }

    public void Dispose()
    {
        if (_revoked) return;
        _revoked = true;
        target.Cancel();
    }
}

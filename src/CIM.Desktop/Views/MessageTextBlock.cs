using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using CIM.Core;

namespace CIM.Desktop;

// Keep plain messages as a single selectable string. Links stay in the same
// text layout so wrapping, selection and hit-testing share UTF-16 offsets.
public sealed class MessageTextBlock : SelectableTextBlock
{
    private static readonly IBrush LinkColor = Brush.Parse("#105BCB");
    private static readonly Cursor LinkCursor = new(StandardCursorType.Hand);
    private IReadOnlyList<MessageLink> _links = [];
    private MessageLink? _pressed;
    private Point _origin;
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public MessageTextBlock()
    {
        ContextFlyout = null;
        DataContextChanged += (_, _) =>
        {
            _pressed = null;
            _links = [];
            if (DataContext is not Bubble row) return;
            var text = row.Message.Text;
            _links = MessageLinks.Find(text);
            if (_links.Count == 0) { Text = text; return; }
            var inlines = new InlineCollection();
            int start = 0;
            foreach (var link in _links)
            {
                if (start < link.Start) inlines.Add(new Run(text[start..link.Start]));
                inlines.Add(new Run(text.Substring(link.Start, link.Length))
                    { Foreground = LinkColor, TextDecorations = Avalonia.Media.TextDecorations.Underline });
                start = link.Start + link.Length;
            }
            if (start < text.Length) inlines.Add(new Run(text[start..]));
            Inlines = inlines;
        };
    }

    internal MessageLink? LinkAt(Point position)
    {
        if (_links.Count == 0 || !new Rect(Bounds.Size).Contains(position)) return null;
        var hit = TextLayout.HitTestPoint(position);
        int index = hit.CharacterHit.FirstCharacterIndex;
        foreach (var link in _links)
            if (index >= link.Start && index < link.Start + link.Length &&
                TextLayout.HitTestTextPosition(index).Contains(position)) return link;
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _origin = e.GetPosition(this);
        _pressed = e.ClickCount == 1 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? LinkAt(_origin) : null;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_links.Count == 0) return;
        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _origin.X) > 4 || Math.Abs(position.Y - _origin.Y) > 4) _pressed = null;
        Cursor = LinkAt(position) != null ? LinkCursor : Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var pressed = _pressed;
        _pressed = null;
        base.OnPointerReleased(e);
        if (pressed is { } link && e.InitialPressMouseButton == MouseButton.Left &&
            SelectionStart == SelectionEnd && LinkAt(e.GetPosition(this)) == link &&
            this.GetVisualRoot() is MainWindow window)
            window.OpenWebLink(link.Uri);
    }
}

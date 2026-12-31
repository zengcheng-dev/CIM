using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public sealed class BoardSurface : Control
{
    private sealed class Draft(string color, double width)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly string Color = color;
        public readonly Pen Pen = MakePen(color, width);
        public readonly List<BoardPoint> Points = [];
        public int Sent, Confirmed;
        public long Expires = long.MaxValue;
    }

    private sealed record CachedPath(BoardStroke Stroke, Pen Pen, Geometry Shape);
    private readonly List<CachedPath> _paths = [];
    private readonly Dictionary<Guid, Draft> _pending = [];
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromSeconds(1) };
    private Size _pathSize;
    private Draft? _draft;
    private IPointer? _pen;
    private IReadOnlyList<BoardStroke> _strokes = [];
    public string Ink { get; set; } = "#2169F5";
    public double Thickness { get; set; } = 4;
    public event Action<BoardStroke>? Committed;
    public event Action? Drawing;

    public BoardSurface()
    {
        _flush.Tick += (_, _) => Flush();
        _expiry.Tick += (_, _) =>
        {
            // A full board can reject a stroke. Never leave an unacknowledged preview permanently.
            var now = Environment.TickCount64;
            foreach (var (id, draft) in _pending)
                if (draft.Expires <= now) { _pending.Remove(id); InvalidateVisual(); }
            if (_pending.Count == 0) _expiry.Stop();
        };
        DetachedFromVisualTree += (_, _) => ResetDrafts();
    }

    public void Present(IReadOnlyList<BoardStroke> strokes)
    {
        if (strokes.Count == 0 && _strokes.Count != 0) ResetDrafts();
        var changed = strokes.Count != _strokes.Count;
        for (var i = 0; i < strokes.Count; i++)
        {
            var stroke = strokes[i];
            if (i < _strokes.Count && ReferenceEquals(_strokes[i], stroke)) continue;
            changed = true;
            if (stroke.StrokeId is not { } id || !_pending.TryGetValue(id, out var draft) ||
                stroke.Points.Count > draft.Sent || stroke.Points[0] != draft.Points[0]) continue;
            draft.Confirmed = stroke.Points.Count;
            if (draft.Confirmed == draft.Points.Count) _pending.Remove(id);
        }
        if (!changed) return;
        if (_pending.Count == 0) _expiry.Stop();
        _strokes = strokes;
        InvalidateVisual();
    }

    private void ResetDrafts()
    {
        _flush.Stop();
        _expiry.Stop();
        _pending.Clear();
        _draft = null;
        _pen?.Capture(null);
        _pen = null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_pen != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _pen = e.Pointer;
        _pen.Capture(this);
        _draft = new Draft(Ink, Thickness);
        Drawing?.Invoke();
        Append(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_pen == e.Pointer) Append(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_pen != e.Pointer) return;
        Append(e.GetPosition(this));
        _pen.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer != _pen) return;
        _pen = null;
        FinishStroke();
    }

    private void Flush()
    {
        _flush.Stop();
        if (_draft is not { } draft || draft.Sent == draft.Points.Count) return;
        // Each continuation overlaps by exactly one point so remote lines have no gaps.
        var start = Math.Max(0, draft.Sent - 1);
        var segment = draft.Points.GetRange(start, draft.Points.Count - start);
        draft.Sent = draft.Points.Count;
        Committed?.Invoke(new BoardStroke(draft.Color, draft.Pen.Thickness, segment, draft.Id));
    }

    private void FinishStroke()
    {
        if (_draft is not { } draft) return;
        Flush();
        _draft = null;
        if (!_pending.ContainsKey(draft.Id)) return;
        draft.Expires = Environment.TickCount64 + 5_000;
        _expiry.Start();
    }

    private void Append(Point p)
    {
        var size = Bounds.Size;
        if (_draft == null || size.Width <= 0 || size.Height <= 0) return;
        var end = new BoardPoint(Math.Clamp(p.X / size.Width, 0, 1), Math.Clamp(p.Y / size.Height, 0, 1));
        if (_draft.Points.Count > 0)
        {
            var previous = _draft.Points[^1];
            if (Math.Abs(previous.X - end.X) * size.Width + Math.Abs(previous.Y - end.Y) * size.Height < 2) return;
            if (_draft.Points.Count == 512)
            {
                var next = new Draft(_draft.Color, _draft.Pen.Thickness);
                FinishStroke();
                _draft = next;
                _draft.Points.Add(previous);
            }
        }
        _draft.Points.Add(end);
        _pending[_draft.Id] = _draft;
        if (!_flush.IsEnabled) _flush.Start();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.FillRectangle(Brushes.White, new Rect(size));
        if (_pathSize != size || _paths.Count > _strokes.Count) _paths.Clear();
        _pathSize = size;
        // Session snapshots retain immutable stroke instances except where a participant drew more.
        for (var i = 0; i < _strokes.Count; i++)
        {
            var stroke = _strokes[i];
            if (i == _paths.Count) _paths.Add(BuildPath(stroke));
            else if (!ReferenceEquals(_paths[i].Stroke, stroke)) _paths[i] = BuildPath(stroke);
            var path = _paths[i];
            if (stroke.Points.Count == 1) context.DrawGeometry(path.Pen.Brush, null, path.Shape);
            else context.DrawGeometry(null, path.Pen, path.Shape);
        }
        // Keep the local tail visible through the round trip, including just after pointer release.
        foreach (var draft in _pending.Values)
        {
            var points = draft.Points;
            if (points.Count == 1)
                context.DrawEllipse(draft.Pen.Brush, null, Scale(points[0]), draft.Pen.Thickness / 2, draft.Pen.Thickness / 2);
            for (var i = Math.Max(1, draft.Confirmed); i < points.Count; i++)
                context.DrawLine(draft.Pen, Scale(points[i - 1]), Scale(points[i]));
        }
    }

    private Point Scale(BoardPoint p) => new(p.X * _pathSize.Width, p.Y * _pathSize.Height);

    private static Pen MakePen(string ink, double thickness) =>
        new(Brush.Parse(ink), thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private CachedPath BuildPath(BoardStroke stroke)
    {
        var points = stroke.Points;
        var pen = MakePen(stroke.Color, stroke.Width);
        var first = Scale(points[0]);
        if (points.Count == 1)
        {
            var radius = stroke.Width / 2;
            return new(stroke, pen, new EllipseGeometry(new Rect(first.X - radius, first.Y - radius, stroke.Width, stroke.Width)));
        }
        var path = new StreamGeometry();
        using (var commands = path.Open())
        {
            commands.BeginFigure(first, false);
            for (var i = 1; i < points.Count; i++) commands.LineTo(Scale(points[i]));
            commands.EndFigure(false);
        }
        return new(stroke, pen, path);
    }
}

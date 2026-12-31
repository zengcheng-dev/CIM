using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private bool _expanded;
    private WindowState _restoreWindow;
    private long _toolsUntil;
    private double? _zoom;
    private Vector _pan;
    private IPointer? _panPointer;
    private Point _panOrigin;

    private void SetupScreenView()
    {
        ScreenViewport.SizeChanged += (_, _) => LayoutScreen();
        ScalingChanged += (_, _) => LayoutScreen();
        ScreenView.PointerMoved += (_, _) =>
        {
            if (_expanded && _image != null) ShowScreenTools();
        };
        ScreenViewport.DoubleTapped += (_, e) =>
        {
            if (_viewControl.HasValue || _image == null) return;
            ExpandScreen(!_expanded);
            e.Handled = true;
        };
        ScreenViewport.PointerWheelChanged += (_, e) =>
        {
            if (_viewControl.HasValue || _image == null || e.Delta.Y == 0) return;
            ChangeZoom(e.Delta.Y > 0 ? 1.25 : .8, e.GetPosition(ScreenViewport));
            e.Handled = true;
        };
        ScreenViewport.PointerPressed += (_, e) =>
        {
            if (_heldPointer != null || _zoom == null || _image == null) return;
            var buttons = e.GetCurrentPoint(ScreenViewport).Properties;
            // While controlling, left drag belongs to the remote app. Middle drag always pans locally.
            if (!buttons.IsMiddleButtonPressed && (_viewControl.HasValue || !buttons.IsLeftButtonPressed)) return;
            _pendingMove = null;
            _panPointer = e.Pointer;
            _panOrigin = e.GetPosition(ScreenViewport);
            _panPointer.Capture(ScreenViewport);
        };
        ScreenViewport.PointerMoved += (_, e) =>
        {
            if (e.Pointer != _panPointer) return;
            var point = e.GetPosition(ScreenViewport);
            _pan += point - _panOrigin;
            _panOrigin = point;
            LayoutScreen();
        };
        ScreenViewport.PointerReleased += (_, e) =>
        {
            if (e.Pointer == _panPointer) e.Pointer.Capture(null);
        };
        ScreenViewport.PointerCaptureLost += (_, _) => _panPointer = null;
        KeyDown += (_, e) =>
        {
            if (e.Handled || Prompt.IsVisible || _image == null) return;
            if (e.Key == Key.F11 || (_expanded && e.Key == Key.Escape && !_viewControl.HasValue))
            {
                ExpandScreen(!_expanded);
                e.Handled = true;
            }
        };
        PropertyChanged += (_, e) =>
        {
            if (_expanded && e.Property == WindowStateProperty &&
                WindowState is WindowState.Normal or WindowState.Maximized) ExpandScreen(false);
        };
    }

    private void ResetScreenView()
    {
        _panPointer?.Capture(null);
        if (_expanded) ExpandScreen(false);
        _pan = default;
        _zoom = null;
        ScreenTools.IsVisible = false;
    }

    private void ShowScreenTools()
    {
        ScreenTools.IsVisible = true;
        _toolsUntil = Environment.TickCount64 + 2200;
    }

    private void RefreshScreenSize()
    {
        _pan = default;
        ShowScreenTools();
        LayoutScreen();
    }

    private void ToggleFullScreen(object? sender, RoutedEventArgs e) => ExpandScreen(!_expanded);

    private void ExpandScreen(bool expand)
    {
        if (_expanded == expand || (expand && (!_watching || _image == null || Prompt.IsVisible))) return;
        if (expand) _restoreWindow = WindowState;
        _expanded = expand;
        MeetingHeader.IsVisible = MeetingFooter.IsVisible = !expand;
        RosterPanel.IsVisible = !expand && !Session.IsAssistance;
        StopFullControl.IsVisible = expand && _viewControl.HasValue;
        Stage.Margin = expand ? default : new(18, 12, 18, 18);
        ScreenView.CornerRadius = new(expand ? 0 : 13);
        ScreenView.Background = expand ? Brushes.Black : Brushes.White;
        Grid.SetRowSpan(ScreenViewport, expand ? 2 : 1);
        ScreenTools.Margin = new(0, 4, 0, expand ? 22 : 4);
        ExpandIcon.Kind = expand ? Glyph.Collapse : Glyph.Expand;
        ExpandLabel.Text = expand ? "退出全屏" : "全屏";
        ShowScreenTools();
        if (!_closed && WindowState != WindowState.Minimized)
            WindowState = expand ? WindowState.FullScreen : _restoreWindow;
    }

    private void ShrinkScreen(object? sender, RoutedEventArgs e) => ChangeZoom(.8);
    private void EnlargeScreen(object? sender, RoutedEventArgs e) => ChangeZoom(1.25);
    private void OriginalScreen(object? sender, RoutedEventArgs e) => SetZoom(1);
    private void FitScreen(object? sender, RoutedEventArgs e) => SetZoom(null);

    private void ChangeZoom(double factor, Point? anchor = null)
    {
        if (_image == null) return;
        double previous = DisplayFrame.Width * RenderScaling / _image.PixelSize.Width;
        if (!double.IsFinite(previous) || previous <= 0) return;
        SetZoom(Math.Clamp(previous * factor, .05, 4), anchor);
    }

    private void SetZoom(double? zoom, Point? anchor = null)
    {
        if (_image == null) return;
        var center = new Rect(ScreenViewport.Bounds.Size).Center;
        var offset = (anchor ?? center) - center;
        // Keep the pixel under the mouse fixed when zooming with the wheel.
        _pan = zoom is { } scale && DisplayFrame.Width > 0
            ? offset - (offset - _pan) * (scale * _image.PixelSize.Width / (RenderScaling * DisplayFrame.Width))
            : default;
        _zoom = zoom;
        ShowScreenTools();
        LayoutScreen();
    }

    private void LayoutScreen()
    {
        if (_image == null) return;
        var viewport = ScreenViewport.Bounds.Size;
        if (viewport.Width <= 0 || viewport.Height <= 0) return;
        var pixels = _image.PixelSize;
        // At 100% one source pixel maps to one physical monitor pixel, even at 150% DPI.
        double scale = _zoom.HasValue ? _zoom.Value / RenderScaling :
            Math.Min(viewport.Width / pixels.Width, viewport.Height / pixels.Height);
        double width = pixels.Width * scale, height = pixels.Height * scale;
        double x = (viewport.Width - width) / 2, y = (viewport.Height - height) / 2;
        _pan = new(Math.Clamp(_pan.X, Math.Min(0, x), Math.Max(0, -x)),
                   Math.Clamp(_pan.Y, Math.Min(0, y), Math.Max(0, -y)));
        Canvas.SetLeft(DisplayFrame, Math.Round((x + _pan.X) * RenderScaling) / RenderScaling);
        Canvas.SetTop(DisplayFrame, Math.Round((y + _pan.Y) * RenderScaling) / RenderScaling);
        DisplayFrame.Width = width;
        DisplayFrame.Height = height;
        double ratio = scale * RenderScaling;
        RenderOptions.SetBitmapInterpolationMode(DisplayFrame,
            ScreenInterpolation(ratio, _displayFeed?.Showing?.IsVideo == true));
        ZoomValue.Text = $"{Math.Round(ratio * 100)}%";
        ZoomOut.IsEnabled = ratio > .05001;
        ZoomIn.IsEnabled = ratio < 3.99999;
        FitSize.Classes.Set("active", _zoom == null);
        ActualSize.Classes.Set("active", _zoom == 1);
    }

    // Use bilinear sampling only for a moving, reduced preview. Never resize
    // the source pixels. The still image restores the detailed filter.
    internal static BitmapInterpolationMode ScreenInterpolation(double ratio, bool video) =>
        Math.Abs(ratio - 1) < .0001 ? BitmapInterpolationMode.None :
        video && ratio < 1 ? BitmapInterpolationMode.LowQuality : BitmapInterpolationMode.HighQuality;
}

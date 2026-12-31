using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace CIM.Desktop;

public enum Glyph
{
    Chat, Contacts, SharedFolder, Search, Settings, Hall, Refresh, Add, More, Smile, Folder, Send,
    Download, Picture, Video,
    File, Upgrade, Info, Close, Minimize, Maximize, Back, Arrow, Copy, Check,
    Group, Plus, Meeting, Monitor, Board, Microphone, Muted, Archive, Pen, Eraser, Speaker, Assist, Calendar, Camera, Forward, ShareTo,
    Pin, Computer, Phone, Tablet, GitHub, Expand, Collapse
}

public sealed class LineIcon : TemplatedControl
{
    private static readonly Dictionary<Glyph, string> Paths = new()
    {
        // GitHub Octicons mark-github-24 (MIT, see packaging/Octicons-LICENSE.txt).
        [Glyph.GitHub] = "M10.226 17.284c-2.965-.36-5.054-2.493-5.054-5.256 0-1.123.404-2.336 1.078-3.144-.292-.741-.247-2.314.09-2.965.898-.112 2.111.36 2.83 1.01.853-.269 1.752-.404 2.853-.404 1.1 0 1.999.135 2.807.382.696-.629 1.932-1.1 2.83-.988.315.606.36 2.179.067 2.942.72.854 1.101 2 1.101 3.167 0 2.763-2.089 4.852-5.098 5.234.763.494 1.28 1.572 1.28 2.807v2.336c0 .674.561 1.056 1.235.786 4.066-1.55 7.255-5.615 7.255-10.646C23.5 6.188 18.334 1 11.978 1 5.62 1 .5 6.188.5 12.545c0 4.986 3.167 9.12 7.435 10.669.606.225 1.19-.18 1.19-.786V20.63a2.9 2.9 0 0 1-1.078.224c-1.483 0-2.359-.808-2.987-2.313-.247-.607-.517-.966-1.034-1.033-.27-.023-.359-.135-.359-.27 0-.27.45-.471.898-.471.652 0 1.213.404 1.797 1.235.45.651.921.943 1.483.943.561 0 .92-.202 1.437-.719.382-.381.674-.718.944-.943",
        [Glyph.Computer] = "M4 3H20Q22 3 22 5V15Q22 17 20 17H4Q2 17 2 15V5Q2 3 4 3ZM12 17V21M7 21H17",
        [Glyph.Phone] = "M8 2H16Q18 2 18 4V20Q18 22 16 22H8Q6 22 6 20V4Q6 2 8 2ZM11 19H13",
        [Glyph.Tablet] = "M4 4H20Q22 4 22 6V18Q22 20 20 20H4Q2 20 2 18V6Q2 4 4 4ZM10 17H14",
        [Glyph.Pin] = "M7 3H17M8 3V9L5 13V15H19V13L16 9V3M12 15V21",
        [Glyph.Group] = "M9 14H5L2 17V5Q2 3 4 3H16Q18 3 18 5V8M11 8H20Q22 8 22 10V21L19 18H11Q9 18 9 16V10Q9 8 11 8ZM13 13H18",
        [Glyph.Plus] = "M12 4V20M4 12H20",
        [Glyph.Meeting] = "M4 5H14Q16 5 16 7V17Q16 19 14 19H4Q2 19 2 17V7Q2 5 4 5ZM16 10L22 6V18L16 14",
        [Glyph.Monitor] = "M4 3H20Q22 3 22 5V15Q22 17 20 17H4Q2 17 2 15V5Q2 3 4 3ZM12 17V21M7 21H17M12 13V7M9 10L12 7 15 10",
        [Glyph.Board] = "M2 4H22M4 4V17H20V4M12 17V21M8 21H16M7 13L11 9 14 12 17 9",
        [Glyph.Microphone] = "M9 5A3 3 0 1 1 15 5V11A3 3 0 1 1 9 11ZM5 10V11A7 7 0 0 0 19 11V10M12 18V22M9 22H15",
        [Glyph.Muted] = "M2 2L22 22M9 5A3 3 0 0 1 15 5V11M9 9V11A3 3 0 0 0 14 13M5 10V11A7 7 0 0 0 17 16M19 12V10M12 18V22M9 22H15",
        [Glyph.Archive] = "M2 4H22V9H2ZM4 9V20H20V9M9 13H15",
        [Glyph.Pen] = "M3 21L4 16 17 3Q18 2 19 3L21 5Q22 6 21 7L8 20 3 21ZM14 6L18 10",
        [Glyph.Eraser] = "M4 16L14 4Q15 3 16 4L21 9 11 20H8ZM9 10L16 16M11 20H22",
        [Glyph.Speaker] = "M2 9H6L12 4V20L6 15H2ZM16 9Q19 12 16 15M19 6Q25 12 19 18",
        [Glyph.Assist] = "M11 17H4Q2 17 2 15V5Q2 3 4 3H20Q22 3 22 5V13M9 17V21M6 21H12M13 10L22 15 18 16 16 21Z",
        [Glyph.Chat] = "M21 11.5A9 8.5 0 0 1 8 19L3 21 4.5 16A9 8.5 0 1 1 21 11.5Z M8 10H16M8 14H13",
        [Glyph.Contacts] = "M3 20V18A5 4 0 0 1 8 14H10A5 4 0 0 1 15 18V20 M13 7A4 4 0 1 1 5 7A4 4 0 1 1 13 7M16 4A3.5 3.5 0 0 1 16 11 M17.5 14Q21 15 21 19V20",
        [Glyph.SharedFolder] = "M10 19H4Q2 19 2 17V6Q2 4 4 4H9L11.5 7H20Q22 7 22 9V11 M11 16L16 13M11 16L16 19M11 16A2 2 0 1 1 7 16A2 2 0 1 1 11 16 M20 12A2 2 0 1 1 16 12A2 2 0 1 1 20 12 M20 20A2 2 0 1 1 16 20A2 2 0 1 1 20 20",
        [Glyph.Download] = "M12 3V15M7 10L12 15L17 10M3 15V19Q3 21 5 21H19Q21 21 21 19V15",
        [Glyph.Picture] = "M5 3H19Q21 3 21 5V19Q21 21 19 21H5Q3 21 3 19V5Q3 3 5 3ZM3 17L9 11L14 16L17 13L21 17M16 8A1 1 0 1 1 14 8A1 1 0 1 1 16 8",
        [Glyph.Video] = "M5 3H19Q21 3 21 5V19Q21 21 19 21H5Q3 21 3 19V5Q3 3 5 3ZM10 8L16 12L10 16Z",
        [Glyph.Camera] = "M3 7H7L9 4H15L17 7H21Q22 7 22 9V18Q22 20 20 20H4Q2 20 2 18V9Q2 7 3 7ZM16 13A4 4 0 1 1 8 13A4 4 0 1 1 16 13",
        [Glyph.Forward] = "M13 4L22 12L13 20V15Q6 15 2 20Q2 10 13 9Z",
        [Glyph.ShareTo] = "M8 11L16 6M8 13L16 18M8 12A3 3 0 1 1 2 12A3 3 0 1 1 8 12M22 5A3 3 0 1 1 16 5A3 3 0 1 1 22 5M22 19A3 3 0 1 1 16 19A3 3 0 1 1 22 19",
        [Glyph.Calendar] = "M5 5H19Q21 5 21 7V19Q21 21 19 21H5Q3 21 3 19V7Q3 5 5 5M8 3V7M16 3V7M3 10H21M8 15H10M14 15H16",
        [Glyph.Search] = "M17 10A7 7 0 1 1 3 10A7 7 0 1 1 17 10M15 15L21 21",
        [Glyph.Settings] = "M9 4L10 2H14L15 4 17 5 19.5 5 21.5 8.5 20 11V13L21.5 15.5 19.5 19 17 19 15 20 14 22H10L9 20 7 19 4.5 19 2.5 15.5 4 13V11L2.5 8.5 4.5 5 7 5Z M15.5 12A3.5 3.5 0 1 1 8.5 12A3.5 3.5 0 1 1 15.5 12",
        [Glyph.Hall] = "M3 10L12 3 21 10V19Q21 21 19 21H5Q3 21 3 19Z M8 13Q12 9 16 13M10.5 15.5Q12 14 13.5 15.5M12 18H12.1",
        [Glyph.Refresh] = "M21 4V10H15M3 20V14H9M20 9A8.5 8.5 0 0 0 4 8M4 15A8.5 8.5 0 0 0 20 16",
        [Glyph.Add] = "M15 20V18Q15 14 9 14Q3 14 3 18V20 M13 7A4 4 0 1 1 5 7A4 4 0 1 1 13 7M19 8V14M16 11H22",
        [Glyph.More] = "M5 12H5.5M12 12H12.5M19 12H19.5",
        [Glyph.Smile] = "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12 M8 14Q12 19 16 14 M9 9V9.6M15 9V9.6",
        [Glyph.Folder] = "M3 19V5Q3 4 4 4H9L11 7H19Q21 7 21 9V10M3 19L5 11H22L20 19Q20 20 18 20H4Q3 20 3 19Z",
        [Glyph.Send] = "M2 10L22 2 14 22 10 14 2 10Z M10 14L22 2",
        [Glyph.File] = "M14 2H6Q4 2 4 4V20Q4 22 6 22H18Q20 22 20 20V8Z M14 2V8H20M8 13H16M8 17H13",
        [Glyph.Upgrade] = "M12 17V7M7.5 11.5L12 7 16.5 11.5M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12",
        [Glyph.Info] = "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12M12 11V17M12 7V7.4",
        [Glyph.Close] = "M4 4L20 20M4 20L20 4",
        [Glyph.Minimize] = "M3 12H21",
        [Glyph.Expand] = "M3 9V3H9M15 3H21V9M21 15V21H15M9 21H3V15",
        [Glyph.Collapse] = "M3 9H9V3M15 3V9H21M21 15H15V21M9 21V15H3",
        [Glyph.Maximize] = "M4 4H20V20H4Z",
        [Glyph.Back] = "M15 5L8 12 15 19",
        [Glyph.Arrow] = "M3 12H21M14 5L21 12 14 19",
        [Glyph.Copy] = "M9 9H21V21H9Z M5 15H3V3H15V5",
        [Glyph.Check] = "M4 12L10 18 20 6"
    };
    private static readonly Dictionary<Glyph, Geometry> Cache = [];
    public static readonly StyledProperty<Glyph> KindProperty = AvaloniaProperty.Register<LineIcon, Glyph>(nameof(Kind));
    static LineIcon() => AffectsRender<LineIcon>(KindProperty);
    public Glyph Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Size { get => Width; set => Width = Height = value; }

    public LineIcon() => Size = 20;

    public override void Render(DrawingContext context)
    {
        if (!Cache.TryGetValue(Kind, out var geometry))
            Cache[Kind] = geometry = Geometry.Parse(Paths[Kind]);
        using (context.PushTransform(Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24)))
        {
            if (Kind == Glyph.GitHub) context.DrawGeometry(Foreground, null, geometry);
            else context.DrawGeometry(null, new Pen(Foreground, Kind == Glyph.More ? 3.2 : 1.8,
                lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        }
    }
}

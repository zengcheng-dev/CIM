namespace CIM.Core;

/// <summary>Upper bounds for a single adaptive desktop stream. Resolution always preserves aspect ratio.</summary>
public sealed record ScreenProfile(int Width, int Height, int Fps, int Quality, int MaxBytes)
{
    // Leave space for speech, strokes and bursts within the existing 10 MiB/s meeting limit.
    public static IReadOnlyList<ScreenProfile> Levels { get; } = Array.AsReadOnly<ScreenProfile>(
    [
        new(1920, 1080, 30, 80, 240 * 1024),
        new(1600,  900, 30, 74, 180 * 1024),
        new(1280,  720, 25, 70, 145 * 1024),
        new( 960,  540, 20, 65,  96 * 1024),
        new( 854,  480, 15, 56,  64 * 1024),
        new( 640,  360, 10, 48,  40 * 1024),
        new( 480,  270,  6, 40,  24 * 1024)
    ]);

    public static ScreenProfile FullHd => Levels[0];

    public int Level
    {
        get
        {
            for (var i = 0; i < Levels.Count; i++)
                if (this == Levels[i]) return i;
            throw new InvalidOperationException("未知的屏幕共享档位。");
        }
    }
}

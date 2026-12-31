namespace CIM.Core;

/// <summary>Native desktop geometry, capture clock and negotiated screen encoding options.</summary>
public sealed record ScreenProfile(int Width, int Height, int Fps, int Quality, int MaxBytes)
{
    public const int MaxDimension = 4096, MaxPixels = MaxDimension * 2160;
    public const int TargetFps = 60;
    public const int MaxFrameBytes = 512 * 1024;
    public const int BytesPerSecond = 8 * 1024 * 1024;
    public const int HighBytesPerSecond = 2 * BytesPerSecond;
    public bool PreferDetail { get; init; }
    public bool AllowHevc { get; init; }
    public int HevcRefresh { get; init; }
    public int MotionBytesPerSecond { get; init; } = BytesPerSecond;

    // Per-image limits allow occasional large, detailed slides. ScreenBudget
    // separately bounds sustained traffic, including streams relayed by a host.
    public static IReadOnlyList<ScreenProfile> Levels { get; } = Array.AsReadOnly<ScreenProfile>(
    [
        new(MaxDimension, MaxDimension, TargetFps, 80, MaxFrameBytes),
        new(MaxDimension, MaxDimension, TargetFps, 72, 448 * 1024),
        new(MaxDimension, MaxDimension, TargetFps, 62, 384 * 1024),
        new(MaxDimension, MaxDimension, TargetFps, 50, 320 * 1024),
        new(MaxDimension, MaxDimension, TargetFps, 38, 256 * 1024),
        new(MaxDimension, MaxDimension, TargetFps, 26, 192 * 1024),
        new(MaxDimension, MaxDimension, TargetFps, 16, 160 * 1024)
    ]);

    public static ScreenProfile Native => Levels[0];
    internal static ScreenProfile HighRate { get; } = Native with { MotionBytesPerSecond = HighBytesPerSecond };

    // Sparse updates cost only a fraction of the JPEG, even on slower links.
    // Keep a distinct image-quality limit at each congestion level.
    private static readonly ScreenProfile[] DetailLevels =
        Levels.Select(p => p with { PreferDetail = true }).ToArray();
    public static ScreenProfile AtLevel(int level, bool detail) => detail ? DetailLevels[level] : Levels[level];
    internal static ScreenProfile FastLocalChange { get; } = HighRate with { PreferDetail = true };

    public (int Width, int Height) SizeFor(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var scale = Math.Min((double)Math.Min(MaxDimension, Width) / width,
            (double)Math.Min(MaxDimension, Height) / height);
        scale = Math.Min(scale, Math.Sqrt(MaxPixels / ((double)width * height)));
        if (scale >= 1) return (width, height);
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    public int Level
    {
        get
        {
            for (var i = 0; i < Levels.Count; i++)
                if (Fps == Levels[i].Fps && Quality == Levels[i].Quality && MaxBytes == Levels[i].MaxBytes) return i;
            throw new InvalidOperationException("未知的屏幕共享档位。");
        }
    }
}

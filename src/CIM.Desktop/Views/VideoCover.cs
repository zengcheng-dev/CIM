using Avalonia.Media.Imaging;
using LibVLCSharp.Shared;

namespace CIM.Desktop;

internal static class VideoCover
{
    public static Bitmap? Create(string path, CancellationToken token)
    {
        using var ready = new ManualResetEventSlim();
        using var player = new VideoPlayer(path, cover: true);
        player.FrameReady += ready.Set;
        player.Play();
        var start = Environment.TickCount64;
        WriteableBitmap? frame = null;
        while (Environment.TickCount64 - start < 4000 && player.State != VLCState.Error)
        {
            ready.Wait(80, token);
            ready.Reset();
            if (player.CopyLatest(ref frame)) return frame;
            if (player.State == VLCState.Ended) break;
        }
        return null;
    }
}

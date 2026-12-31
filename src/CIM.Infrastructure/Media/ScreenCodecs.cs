using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace CIM.Infrastructure;

internal static class ScreenCodecs
{
    private static readonly Lazy<bool> Ready = new(Initialize);
    internal static bool Available => Ready.Value;

    // Use only the packaged ABI. No external ffmpeg process, PATH lookup or
    // download on a call. An incomplete installation is still a JPEG viewer.
    private static unsafe bool Initialize()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return false;
        try
        {
            var directory = AppContext.BaseDirectory;
            foreach (string module in new[] { "avutil-60", "swresample-6", "swscale-9", "avcodec-62" })
                if (!File.Exists(Path.Combine(directory, module + ".dll"))) return false;
            ffmpeg.RootPath = directory;
            // Probing a GPU from another vendor is an expected negative result.
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_FATAL);
            return ffmpeg.avutil_version() >> 16 == 60 && ffmpeg.swscale_version() >> 16 == 9 &&
                ffmpeg.avcodec_version() >> 16 == 62 &&
                ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_HEVC) != null;
        }
        catch (Exception) { return false; }
    }
}

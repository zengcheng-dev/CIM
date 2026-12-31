using System.Buffers.Binary;
using System.Text;
using CIM.Desktop;

namespace CIM.Tests;

public static class VideoPreviewTests
{
    public static void Run()
    {
        if (!VideoPreviewWindow.IsVideoName("回放.MP4") || VideoPreviewWindow.IsVideoName("播放列表.m3u8") ||
            VideoPreviewWindow.IsVideoName("示例.mp4.exe") || VideoPreviewWindow.CanPreview(@"\\server\test.mp4") ||
            VideoPreviewWindow.CanPreview("https://example.invalid/record.mp4"))
            throw new Exception("预览仅允许本机视频。");

        // Exercise metadata validation without initializing a player or opening an audio device.
        using var file = new MemoryStream(Movie(true));
        LocalVideo.Validate(file);
        using var quicktime = new MemoryStream(Movie(true)[16..]);
        LocalVideo.Validate(quicktime);
        foreach (var extension in new[] { ".mkv", ".webm", ".avi", ".m4v", ".mov" })
            if (!VideoPreviewWindow.IsVideoName("视频" + extension)) throw new Exception(extension);
        foreach (var extension in new[] { ".mkv", ".webm", ".avi" })
        {
            using var playlist = new MemoryStream("#EXTM3U\nhttps://example.invalid/track"u8.ToArray());
            try { LocalVideo.Validate(playlist, extension); }
            catch (InvalidDataException) { continue; }
            throw new Exception("禁止通过改名播放外部地址");
        }
        Reject(Movie(false));
        Reject(Movie(true)[..^1]);
        Reject("#EXTM3U\nhttps://example.invalid/track"u8.ToArray());
    }

    private static void Reject(byte[] bytes)
    {
        using var file = new MemoryStream(bytes);
        try { LocalVideo.Validate(file); }
        catch (InvalidDataException) { return; }
        throw new Exception("无效或含有外部引用的视频不应被预览。");
    }

    private static byte[] Movie(bool local)
    {
        static byte[] Box(string type, byte[] bytes)
        {
            byte[] result = [.. new byte[4], .. Encoding.ASCII.GetBytes(type), .. bytes];
            BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
            return result;
        }
        byte[] reference = Box("url ", [0, 0, 0, local ? (byte)1 : (byte)0]);
        var data = Box("dinf", Box("dref", [.. new byte[7], 1, .. reference]));
        var handler = Box("hdlr", [.. new byte[8], .. "vide"u8]);
        var track = Box("trak", Box("mdia", [.. handler, .. Box("minf", data)]));
        return [.. Box("ftyp", "isom0000"u8.ToArray()), .. Box("moov", track), .. Box("mdat", [0])];
    }
}

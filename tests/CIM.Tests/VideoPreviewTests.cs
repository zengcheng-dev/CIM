using System.Buffers.Binary;
using System.Text;
using CIM.Desktop;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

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

    internal static void CheckCoverCache(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(directory, "封面测试.mp4");
        File.WriteAllBytes(path, Movie(true));
        var cache = new CoverCache();
        int calls = 0;
        WriteableBitmap Decode(FileStream file, CancellationToken cancellation)
        {
            calls++;
            return new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using (cache.Get(path, default, Decode)) { }
        using (cache.Get(path, default, Decode)) { }
        if (calls != 1) throw new Exception("重复显示同一个封面不应重新解码");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(-10));
        using (cache.Get(path, default, Decode)) { }
        if (calls != 2) throw new Exception("文件变化后未刷新视频封面");
        File.Delete(path);
        try { using var removed = cache.Get(path, default, Decode); }
        catch (FileNotFoundException) { return; }
        throw new Exception("已删除的本机文件不应继续显示缓存");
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

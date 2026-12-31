using System.Buffers.Binary;
using System.Text;
using CIM.Desktop;

namespace CIM.Tests;

public static class AudioPreviewTests
{
    public static void Run()
    {
        if (!AudioBubble.IsAudioName("录音.WAV") || !AudioBubble.IsAudioName("语音.Mp3") ||
            !AudioBubble.IsAudioName("片段.m4a") || AudioBubble.IsAudioName("播放列表.m3u8") ||
            AudioBubble.IsAudioName("语音.mp3.exe"))
            throw new Exception("音频预览格式判断错误。");
        foreach (var path in new[] { @"\\server\音频.mp3", "https://example.invalid/a.wav",
            @"C:\audio.txt:stream.m4a", "relative.wav" })
        {
            try { using var file = LocalAudio.Open(path); }
            catch (InvalidDataException) { continue; }
            throw new Exception("音频播放器不应访问远程地址、相对路径或备用数据流。");
        }

        // Exercise only the container checks, without opening a player or contacting a device.
        byte[] wave = [.. "RIFF"u8, 40,0,0,0, .. "WAVEfmt "u8, 16,0,0,0, 1,0,1,0,
            128,62,0,0, 0,125,0,0, 2,0,16,0, .. "data"u8, 4,0,0,0, 0,0,0,0];
        Check("录音.wav", wave);
        Check("截断.wav", wave[..^1], false);
        Check("改名.mp3", wave, false);
        wave[32] = 3;
        Check("对齐错误.wav", wave, false);

        var mp3 = new byte[834];
        byte[] header = [0xff, 0xfb, 0x90, 0];
        header.CopyTo(mp3, 0);
        header.CopyTo(mp3, 417);
        Check("语音.MP3", mp3);
        Check("标签.mp3", [.. "ID3"u8, 4,0,0,0,0,0,0, .. mp3]);
        Check("坏标签.mp3", [.. "ID3"u8, 4,0,0,128,0,0,0, .. mp3], false);
        Check("不完整.mp3", mp3[..^1], false);
        mp3[417] = 0;
        Check("坏帧.mp3", mp3, false);
        Check("播放列表.mp3", "#EXTM3U\nhttps://example.invalid/track"u8.ToArray(), false);

        Check("片段.m4a", Track("soun", true));
        Check("远程.m4a", Track("soun", false), false);
        Check("视频.m4a", Track("vide", true), false);
        Check("截断.m4a", Track("soun", true)[..^1], false);
    }

    private static void Check(string name, byte[] bytes, bool valid = true)
    {
        using var file = new MemoryStream(bytes);
        try { LocalAudio.Validate(file, name); }
        catch (InvalidDataException) when (!valid) { return; }
        if (!valid) throw new Exception($"播放器接受了不受支持的文件 {name}");
    }

    private static byte[] Track(string kind, bool local)
    {
        static byte[] Box(string type, byte[] bytes)
        {
            byte[] result = [.. new byte[4], .. Encoding.ASCII.GetBytes(type), .. bytes];
            BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
            return result;
        }
        var reference = Box("url ", [0,0,0, local ? (byte)1 : (byte)0]);
        var info = Box("dinf", Box("dref", [.. new byte[7], 1, .. reference]));
        var handler = Box("hdlr", [.. new byte[8], .. Encoding.ASCII.GetBytes(kind)]);
        var track = Box("trak", Box("mdia", [.. handler, .. Box("minf", info)]));
        return [.. Box("ftyp", "M4A 0000"u8.ToArray()), .. Box("moov", track), .. Box("mdat", [0])];
    }
}

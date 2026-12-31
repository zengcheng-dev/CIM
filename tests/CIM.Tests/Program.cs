using System.Diagnostics;
using CIM.Tests;

var root = Directory.CreateTempSubdirectory("CIM-tests-");
var elapsed = Stopwatch.StartNew();
try
{
    if (args is ["--screen-hevc" or "--assistance-hevc", "--1440p", "--long"])
    {
        ScreenThroughputTests.Seconds = 15;
        args = args[..2];
    }
    if (args is ["--screen-hevc" or "--assistance-hevc" or "--screen-scroll", "--1440p"])
    {
        ScreenThroughputTests.PlaybackSize = (2560, 1440);
        args = args[..1];
    }
    if (args is ["--native-video", var path])
    {
        NativeVideoTests.Run(path);
        return;
    }
    if (args is ["--screen-view"])
    {
        DesktopTests.RunScreenView();
        return;
    }
    if (args is ["--assistance-hevc"])
    {
        await AssistanceLoopbackTests.RunAsync(Path.Combine(root.FullName, "assistance-hevc"), hevc: true);
        return;
    }
    if (args is ["--assistance-loopback"])
    {
        await AssistanceLoopbackTests.RunAsync(Path.Combine(root.FullName, "assistance-loopback"));
        return;
    }
    if (args is ["--screen-loopback"] or ["--screen-scroll"])
    {
        await ScreenThroughputTests.RunAsync(Path.Combine(root.FullName, "playback"), playback: true, scroll: args[0] == "--screen-scroll");
        return;
    }
    if (args is ["--hevc-codec"])
    {
        HevcCodecTests.RunHardware();
        return;
    }
    if (args is ["--screen-hevc"])
    {
        await ScreenThroughputTests.RunAsync(Path.Combine(root.FullName, "hevc"), playback: true, scroll: true, hevc: true);
        return;
    }
    if (args is ["--screen-throughput"])
    {
        await ScreenThroughputTests.RunAsync(Path.Combine(root.FullName, "screen-throughput"));
        return;
    }
    if (args is ["--screen"])
    {
        HevcCodecTests.RunPolicy();
        ScreenPlayoutTests.Run();
        await ScreenDatagramTests.RunAsync();
        await ScreenChannelTests.RunAsync();
        await ScreenFailoverTests.RunAsync();
        await HevcTransportTests.RunAsync(Path.Combine(root.FullName, "hevc-transport"));
        await AdaptiveMeetingTests.RunAsync(Path.Combine(root.FullName, "adaptive"));
        MediaTests.Run();
        return;
    }
    if (args is ["--history-scale"])
    {
        await SearchScaleTests.RunAsync(Path.Combine(root.FullName, "search-scale"));
        DesktopTests.RunHistoryScale(Path.Combine(root.FullName, "history-scale"));
        return;
    }
    if (args is ["--desktop"])
    {
        DesktopTests.Run(Path.Combine(root.FullName, "desktop"));
        VideoPreviewTests.CheckCoverCache(root.FullName);
        SoundTests.Run(Path.Combine(root.FullName, "sounds"));
        Console.WriteLine("桌面联测通过");
        return;
    }
    StorageTests.Run(Path.Combine(root.FullName, "store"));
    ProfileMigrationTests.Run(Path.Combine(root.FullName, "profiles"));
    if (OperatingSystem.IsWindows()) Console.WriteLine("通过  安装目录资料迁移、身份和历史消息、附件校验与重复升级");
    Console.WriteLine("通过  SQLite 存储与并发写入");
    await ProfileTests.RunAsync(Path.Combine(root.FullName, "personalization"));
    Console.WriteLine("通过  旧库添加本机备注、按发送者检索、头像裁剪与重启恢复");
    if (args is ["--storage"]) return;
    await TransportTests.RunAsync(Path.Combine(root.FullName, "transport"));
    Console.WriteLine("通过  双向 TLS、设备身份与取消连接");
    await AvatarSyncTests.RunAsync(Path.Combine(root.FullName, "avatar-sync"));
    Console.WriteLine("通过  头像同步、缓存命中、断线恢复及旧版发现兼容");
    await DiscoveryTests.RunAsync();
    Console.WriteLine("通过  局域网发现、改名与离线");
    await ChatTests.RunAsync(Path.Combine(root.FullName, "chat"));
    Console.WriteLine("通过  同机三个节点的聊天、好友、文件与重启");
    await AutoReceiveTests.RunAsync(Path.Combine(root.FullName, "auto-receive"));
    Console.WriteLine("通过  文件自动接收、取消、重试与存档");
    await TransferPerformanceTests.RunAsync(Path.Combine(root.FullName, "transfer-perf"));
    await ShareTests.RunAsync(Path.Combine(root.FullName, "shares"));
    await GroupTests.RunAsync(Path.Combine(root.FullName, "groups"));
    Console.WriteLine("通过  建群、成员校验、文件归档与重启恢复");
    await NotificationTests.RunAsync(Path.Combine(root.FullName, "notifications"));
    Console.WriteLine("通过  私聊、群聊提及和普通消息提醒规则");
    MentionTests.Run();
    Console.WriteLine("通过  群聊和大厅成员选择与提及");
    MessageLinkTests.Run();
    Console.WriteLine("通过  聊天网页链接、中文标点、多链接和地址限制");
    HevcCodecTests.RunPolicy();
    ScreenPlayoutTests.Run();
    await ScreenDatagramTests.RunAsync();
    await ScreenChannelTests.RunAsync();
    await ScreenFailoverTests.RunAsync();
    await HevcTransportTests.RunAsync(Path.Combine(root.FullName, "hevc-transport"));
    await MeetingTests.RunAsync(Path.Combine(root.FullName, "meetings"));
    await MeetingControlTests.RunAsync();
    Console.WriteLine("通过  私聊与群会议、白板、音频和屏幕传输");
    await AdaptiveMeetingTests.RunAsync(Path.Combine(root.FullName, "adaptive"));
    Console.WriteLine("通过  原始分辨率投屏、60 帧时钟和拥塞时压缩质量调整");
    MediaTests.Run();
    VideoPreviewTests.Run();
    GifPreviewTests.Run();
    AudioPreviewTests.Run();
    Console.WriteLine("通过  动图解码、音视频容器识别和本地预览限制");
    StartupTests.Run();
    AssistanceTests.Run();
    Console.WriteLine("通过  本地视频结构校验和开机自启");
    Console.WriteLine("通过  模拟图像编码、多人语音混音和设备初始状态");
    SidebarTests.Run();
    Console.WriteLine("通过  会话分组、搜索、联系人和未读提示");
    await UpdateTests.RunAsync(Path.Combine(root.FullName, "updates"));
    Console.WriteLine("通过  GitHub Releases、下载重定向、签名、版本和安装包校验");
    DesktopTests.Run(Path.Combine(root.FullName, "desktop"));
    VideoPreviewTests.CheckCoverCache(root.FullName);
    SoundTests.Run(Path.Combine(root.FullName, "sounds"));
    Console.WriteLine("通过  新消息提示音开关、重启保留、连续消息合并和托盘提醒");
    Console.WriteLine("通过  桌面聊天、建群、参会、白板绘制、模拟投屏显示及共享确认");
    Console.WriteLine($"全部测试通过，用时 {elapsed.Elapsed.TotalSeconds:F1} 秒");
}
finally
{
    root.Delete(recursive: true);
}

using System.Net;

namespace CIM.Core;

public sealed record Peer(string Id, string Name, IPAddress Address, int Port, DeviceKind Device = DeviceKind.Unknown);

// Stable discovery codes. The label is local display text, never a trusted identity.
public enum DeviceKind
{
    Unknown = 0, Windows = 1, Linux = 2, Kylin = 3, Mac = 4, AndroidPhone = 5, AndroidTablet = 6
}

public static class DeviceKindExtensions
{
    public static bool IsMobile(this DeviceKind device) => device is DeviceKind.AndroidPhone or DeviceKind.AndroidTablet;
    public static string Label(this DeviceKind device) => device switch
    {
        DeviceKind.Windows => "Windows 电脑",
        DeviceKind.Linux => "Linux 电脑",
        DeviceKind.Kylin => "银河麒麟电脑",
        DeviceKind.Mac => "Mac 电脑",
        DeviceKind.AndroidPhone => "Android 手机",
        DeviceKind.AndroidTablet => "Android 平板",
        _ => "未知设备"
    };
}

public enum Relationship { None, Outgoing, Incoming, Friend }
public sealed record Contact(string Id, string Name, Relationship Relation);
public sealed record ChatGroup(string Id, string Name, string OwnerId, IReadOnlyList<Contact> Members);
public sealed record FileOffer(string Path, long Size, string Digest, long LastWriteTicks);
public enum DeliveryState { Received, Sending, Delivered, Failed, Saved, Unconfirmed }
public readonly record struct Delivery(DeliveryState State, int Reached = 0, int Total = 0);
public sealed record ChatMessage(string Id, string Room, string SenderId, string SenderName,
    DateTimeOffset Time, string Text, string? FileName = null, long Size = 0,
    string? LocalPath = null, Delivery Delivery = default);
public sealed record Conversation(ChatMessage Last, int Unread);

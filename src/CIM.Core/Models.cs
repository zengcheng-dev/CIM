using System.Net;

namespace CIM.Core;

public sealed record Peer(string Id, string Name, IPAddress Address, int Port);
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

using System.Net;

namespace CIM.Core;

// The UI can query the chat history. Only the application layer mutates stored state.
public interface IChatHistory
{
    IReadOnlyList<Contact> Contacts();
    IReadOnlyList<Conversation> Conversations();
    IReadOnlyList<ChatMessage> Messages(string room, int limit = 100, string? beforeId = null, string? beforeSenderId = null);
}

public interface IChatStore : IChatHistory, IDisposable
{
    string? Name { get; set; }
    string FilesDirectory { get; }
    IReadOnlyList<ChatGroup> Groups();
    void SaveGroup(ChatGroup group);
    void SaveContact(Contact contact);
    bool Append(ChatMessage message, bool unread, IReadOnlyCollection<string>? recipients = null,
        string? digest = null, string? pendingReceiver = null);
    IReadOnlyList<(ChatMessage Message, int Attempts)> PendingReceives(string receiver, int limit);
    void TrackReceive(string receiver, ChatMessage message, int? attempts);
    ChatMessage? FindMessage(string senderId, string id);
    FileOffer? FindOffer(string owner, string messageId, string recipient);
    void MarkRead(string room);
    void Update(string senderId, string id, Delivery delivery, string? localPath = null);
    void ClearHistory(string room);
}

public interface IPeerDiscovery : IAsyncDisposable
{
    event Action<Peer>? Seen;
    event Action<string>? Left;
    event Action<string>? Warning;
    void Start();
    void Rename(string name);
    void Refresh();
    void ObserveAuthenticated(Peer peer);
}

public interface IPeerTransport : IAsyncDisposable
{
    string Id { get; }
    int Port { get; }
    event Action<string>? Warning;
    Func<string, IPAddress, Stream, CancellationToken, Task>? Handler { get; set; }
    void Start();
    Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
        CancellationToken cancellationToken = default);
}

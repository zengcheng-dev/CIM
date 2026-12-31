namespace CIM.Core;

public sealed partial class ChatNode
{
    public async Task ChangeFriendshipAsync(string id, bool add, CancellationToken token = default)
    {
        var peer = RequirePeer(id);
        var current = GetContact(id);
        if (add && current.Relation == Relationship.Friend) return;
        var kind = !add ? "remove" : current.Relation == Relationship.Incoming ? "accept" : "request";
        if (kind == "request") SaveContact(current with { Relation = Relationship.Outgoing });
        try
        {
            var answer = await ExchangeAsync(peer, NewPacket(kind), token);
            lock (_contactLock)
            {
                var updated = GetContact(id);
                var relation = !add ? Relationship.None :
                    answer.Kind == "friend" ? Relationship.Friend : updated.Relation;
                SaveContact(new Contact(id, answer.Name, relation));
            }
            if (!add) CancelAssistance(id);
        }
        catch
        {
            lock (_contactLock)
            {
                if (kind == "request" && GetContact(id).Relation == Relationship.Outgoing)
                    SaveContact(current);
            }
            throw;
        }
        finally { Changed?.Invoke(null); }
    }

    private string ReceiveFriendship(string sender, Packet packet)
    {
        lock (_contactLock)
        {
            var state = GetContact(sender).Relation;
            // Crossing requests imply mutual consent. A lone unsolicited acceptance never does.
            Relationship? next = packet.Kind switch
            {
                "remove" => Relationship.None,
                "request" => state is Relationship.Outgoing or Relationship.Friend
                    ? Relationship.Friend : Relationship.Incoming,
                "accept" when state is Relationship.Outgoing or Relationship.Friend => Relationship.Friend,
                _ => null
            };
            if (next is null) return "invalid";
            SaveContact(new Contact(sender, packet.Name, next.Value));
            return next == Relationship.Friend ? "friend" : "ok";
        }
    }
}

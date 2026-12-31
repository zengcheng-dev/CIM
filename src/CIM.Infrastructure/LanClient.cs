using CIM.Core;

namespace CIM.Infrastructure;

public static class LanClient
{
    public static ChatNode Create(string directory, int discoveryPort = 45873, int tcpPort = 0)
    {
        var store = new ChatStore(directory);
        try
        {
            var transport = new Transport(directory, tcpPort);
            return new ChatNode(store, transport,
                (id, name, port) => new Discovery(id, name, port, discoveryPort));
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }
}

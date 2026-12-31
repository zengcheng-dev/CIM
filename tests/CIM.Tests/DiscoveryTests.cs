using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Tests;

public static class DiscoveryTests
{
    internal static void AndroidSubnets()
    {
        var wifi = (IPAddress.Parse("192.168.11.8"), 23);
        var ethernet = (IPAddress.Parse("10.2.0.6"), 30);
        var links = Discovery.AndroidLinks([wifi, wifi, ethernet, (IPAddress.IPv6Any, 64),
            (IPAddress.Any, 0), (IPAddress.Parse("10.0.0.8"), 33), (IPAddress.Broadcast, 24),
            (IPAddress.Parse("172.16.8.255"), 24), (IPAddress.Parse("239.255.67.73"), 4)]);
        if (links.Length != 3 || !links[1].Broadcast.Equals(IPAddress.Parse("192.168.11.255")))
            throw new Exception("Android 网卡前缀或广播地址解析错误");
        foreach (var ip in new[] { "127.0.0.1", "192.168.10.1", "::ffff:192.168.11.22", "10.2.0.5" })
            if (!Discovery.IsLocal(IPAddress.Parse(ip), links)) throw new Exception("未识别直连的局域网设备");
        foreach (var ip in new[] { "192.168.10.0", "192.168.11.255", "192.168.12.1", "10.2.0.7",
                     "10.2.0.8", "172.16.8.1", "2001:db8::1", "239.255.67.73", "8.8.8.8" })
            if (Discovery.IsLocal(IPAddress.Parse(ip), links)) throw new Exception("误将非直连地址识别为局域网设备");

        var unplugged = Discovery.AndroidLinks([wifi]);
        if (Discovery.IsLocal(IPAddress.Parse("10.2.0.5"), unplugged) ||
            Discovery.IsLocal(IPAddress.Parse("192.168.11.22"), Discovery.AndroidLinks([])))
            throw new Exception("已断开网络的子网未失效");
    }

    public static async Task RunAsync()
    {
        AndroidSubnets();
        int port;
        using (var probe = new UdpClient(0))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        var alice = new Peer(new string('A', 64), "小艾|电脑", IPAddress.Loopback, 31001);
        var bob = new Peer(new string('B', 64), "小柏", IPAddress.Loopback, 31002);
        await using var a = new Discovery(alice.Id, alice.Name, alice.Port, port);
        await using var b = new Discovery(bob.Id, bob.Name, bob.Port, port);
        var seenByA = Channel.CreateUnbounded<Peer>();
        var seenByB = Channel.CreateUnbounded<Peer>();
        var left = Channel.CreateUnbounded<string>();
        a.Seen += peer => seenByA.Writer.TryWrite(peer);
        b.Seen += peer => seenByB.Writer.TryWrite(peer);
        a.Left += id => left.Writer.TryWrite(id);
        a.Start();

        // Deliver malformed datagrams to A before B shares its UDP port.
        using var sender = new UdpClient(AddressFamily.InterNetwork);
        var destination = new IPEndPoint(IPAddress.Loopback, port);
        foreach (var payload in new[] { new string('x', 512), "CIM/1|here|invalid|1234|A",
                     $"CIM/1|here|{bob.Id}|0|B", $"CIM/1|here|{bob.Id}|31002|B\nC" })
            await sender.SendAsync(Encoding.UTF8.GetBytes(payload), destination);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Unicast before the second bind so the same socket handles every repeated heartbeat.
        var guest = new Peer(new string('C', 64), "来宾|三", IPAddress.Loopback, 31003);
        async Task Presence(string kind, string name) =>
            await sender.SendAsync(Encoding.UTF8.GetBytes($"CIM/1|{kind}|{guest.Id}|{guest.Port}|{name}"), destination);
        await Presence("here", guest.Name);
        if (await seenByA.Reader.ReadAsync(timeout.Token) != guest) throw new Exception("首次心跳信息解析错误");
        for (var i = 0; i < 8; i++) await Presence("here", guest.Name);
        await Presence("here", "来宾改名");
        if (await seenByA.Reader.ReadAsync(timeout.Token) != (guest with { Name = "来宾改名" }))
            throw new Exception("重复心跳引起了多余的上线事件，或昵称变更未生效");
        await Presence("bye", "来宾改名");
        if (await left.Reader.ReadAsync(timeout.Token) != guest.Id) throw new Exception("模拟设备离线通知错误");

        b.Start();
        if (await seenByA.Reader.ReadAsync(timeout.Token) != bob ||
            await seenByB.Reader.ReadAsync(timeout.Token) != alice)
            throw new Exception("局域网发现结果有误，或接受了无效数据包");

        b.Rename("柏同学");
        if (await seenByA.Reader.ReadAsync(timeout.Token) != (bob with { Name = "柏同学" }))
            throw new Exception("昵称变更未同步");
        await b.DisposeAsync();
        if (await left.Reader.ReadAsync(timeout.Token) != bob.Id)
            throw new Exception("设备离线通知错误");
    }
}

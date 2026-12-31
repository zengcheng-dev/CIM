using System.Net;
using CIM.Core;

namespace CIM.Tests;

public static class ScreenChannelTests
{
    public static async Task RunAsync()
    {
        foreach (var address in new[] { IPAddress.Any, IPAddress.Broadcast, IPAddress.IPv6Loopback, IPAddress.Parse("224.0.0.1") })
            Check(ScreenChannel.Open(address) == null, "non-unicast IPv4 address accepted");

        var budget = new ScreenChannel.ReceiveBudget();
        for (int i = 0; i < 14 * 1024; i++) Check(budget.Allow(1024, 975), "normal traffic limited");
        Check(!budget.Allow(1, 1000) && !budget.Allow(1, 1974), "rolling traffic limit bypassed");
        Check(budget.Allow(1350, 2000), "expired traffic still counted");

        var probes = new ScreenChannel.ProbeWindow();
        Check(!probes.Ready(0) && probes.Interval(0, 40) == 35, "initial probe schedule");
        probes.Probe(10);
        Check(!probes.Ready(10), "probe without reply");
        probes.Reply(15);
        Check(probes.Ready(4009) && !probes.Ready(4010) && probes.Interval(0, 4010) == 2000, "probe timeout");
        probes.Reply(6000);
        Check(!probes.Ready(6000), "stale probe restored channel");
        probes.Probe(6010);
        Check(probes.Ready(6010) && !probes.Ready(10000), "recovery and reply timeout");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = stop.Token;
        await MismatchedKeysAsync(token);
        using var a = Local();
        using var b = Local();
        Check(a.Port >= 1024 && b.Port >= 1024 && a.Port != b.Port, "temporary ports");
        Check(!a.Connect(80, b.ReceiveKey) && !a.Connect(65536, b.ReceiveKey) &&
              !a.Connect(b.Port, null) && !a.Connect(b.Port, new byte[31]) &&
              !a.Connect(b.Port, a.ReceiveKey), "invalid endpoint or key accepted");
        var aKey = a.ReceiveKey;
        Check(aKey.Length == 32 && !aKey.SequenceEqual(b.ReceiveKey), "fresh key per peer");
        Check(a.Connect(b.Port, b.ReceiveKey) && b.Connect(a.Port, a.ReceiveKey) &&
              aKey.SequenceEqual(a.ReceiveKey) && !a.Connect(b.Port, b.ReceiveKey), "one-time connection");
        Check(!a.Ready && !await a.SendAsync(1, [1], token), "media before probes");
        var runA = a.RunAsync(token);
        await Task.Delay(60, token);
        Check(!a.Ready, "one-sided probe marked ready");
        var runB = b.RunAsync(token);
        while (!a.Ready || !b.Ready) await Task.Delay(10, token);

        var wait = TimeSpan.FromSeconds(2);
        var image = new byte[ScreenProfile.FullHd.MaxBytes];
        new Random(51).NextBytes(image);
        var first = b.TakeAsync(1, wait, token);
        Check(await a.SendAsync(1, image, token) &&
              (await first)?.SequenceEqual(image) == true, "full-size frame");
        Check(!await a.SendAsync(1, image, token) && await b.TakeAsync(1, wait, token) == null, "duplicate frame");
        Check(await b.SendAsync(1, [42], token) && await a.TakeAsync(1, wait, token) is [42], "reverse direction");

        var missing = b.TakeAsync(2, wait, token);
        Check(await a.SendAsync(3, [3], token) && await missing.WaitAsync(TimeSpan.FromSeconds(1), token) == null &&
              await b.TakeAsync(3, TimeSpan.Zero, token) is [3], "newer complete frame did not skip missing one");
        Check(await b.TakeAsync(4, TimeSpan.FromMilliseconds(25), token) == null, "missing frame timeout");
        Check(await a.SendAsync(4, [4], token) && await b.TakeAsync(4, wait, token) == null, "late frame");

        for (byte i = 5; i <= 8; i++) Check(await a.SendAsync(i, [i], token), "early frame send");
        await Task.Delay(100, token);
        Check(await b.TakeAsync(5, TimeSpan.Zero, token) == null, "cache exceeded three complete frames");
        for (byte i = 6; i <= 8; i++)
            Check(await b.TakeAsync(i, wait, token) is [var value] && value == i, "cached frame order");

        using var cancel = new CancellationTokenSource();
        var pending = b.TakeAsync(9, wait, cancel.Token);
        cancel.Cancel();
        try { await pending; throw new InvalidOperationException("Frame wait ignored cancellation."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        var closing = b.TakeAsync(10, wait, token);
        b.Dispose();
        Check(await closing.WaitAsync(TimeSpan.FromSeconds(1), token) == null && !b.Ready, "dispose did not release reader");
        stop.Cancel();
        await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(2));
        Check(!a.Ready, "cancelled socket still ready");
    }

    private static async Task MismatchedKeysAsync(CancellationToken token)
    {
        using var a = Local();
        using var b = Local();
        var wrong = b.ReceiveKey;
        wrong[0] ^= 1;
        Check(a.Connect(b.Port, wrong) && b.Connect(a.Port, a.ReceiveKey), "probe setup");
        var runs = Task.WhenAll(a.RunAsync(token), b.RunAsync(token));
        await Task.Delay(180, token);
        Check(!a.Ready && !b.Ready, "unmatched handshake accepted");
        a.Dispose();
        b.Dispose();
        await runs.WaitAsync(TimeSpan.FromSeconds(2), token);
    }

    private static ScreenChannel Local() =>
        ScreenChannel.Open(IPAddress.Loopback) ?? throw new InvalidOperationException("UDP loopback unavailable.");

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("ScreenChannel: " + message);
    }
}

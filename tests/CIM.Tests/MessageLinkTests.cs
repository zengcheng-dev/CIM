using CIM.Core;

namespace CIM.Tests;

public static class MessageLinkTests
{
    public static void Run()
    {
        Match("📎请看（https://例子.测试/说明?页=1&图=2），备用：www.example.org/docs。谢谢",
            "https://例子.测试/说明?页=1&图=2", "www.example.org/docs");
        Match("地址:http://192.168.0.2:45874/、http://nas、http://[::1]:8080/share。",
            "http://192.168.0.2:45874/", "http://nas", "http://[::1]:8080/share");
        Match("See (https://example.org/wiki/Page_(a_(b))). [www.example.org/a?q=a%20b#part]!",
            "https://example.org/wiki/Page_(a_(b))", "www.example.org/a?q=a%20b#part");
        Match("“HTTP://EXAMPLE.COM”\nHTTPS://example.com/x,www.example.net;www.example.net",
            "HTTP://EXAMPLE.COM", "HTTPS://example.com/x", "www.example.net", "www.example.net");
        Match("链接 https://example.org/go?url=https://else.example/u&a=1,2；后面",
            "https://example.org/go?url=https://else.example/u&a=1,2");
        Match("请打开https://example.org/a@b，或「WWW.Example.COM:8443」",
            "https://example.org/a@b", "WWW.Example.COM:8443");
        Match("拒绝 https://me@www.example.org 后允许 https://safe.test", "https://safe.test");
        Match("http://a.local/" + new string(',', 7900) + "，www.example.org", "http://a.local/", "www.example.org");
        foreach (string rejected in new[]
        {
            "", "普通消息", "example.org", "www.", "www..example.org", "www.foo", "https://", "http:///etc",
            "http://user:password@example.org", "https://@example.org", "https://a%40b.example",
            "https://example.org:0", "http://example.org:65536", "http://abc..org", "https://-bad.test",
            "http://127.1", "http://999.9.9.9", "http://0x7f000001", "http://[::1",
            "javascript:alert(1)", "javascript:https://example.org", "data:text/html", "mailto:a@www.example.org",
            "file:///www.example.org", "ftp://www.example.org", @"C:\www.example.org", "xwww.example.org",
            "user@www.example.org", "evil.www.example.org", "seehttps://example.org", "https://example.org/%ZZ",
            @"https://example.org\@evil.test", "http://example.org/\u202Etxt", "https://example.org/%0D%0a"
        }) Match(rejected);
    }

    private static void Match(string text, params string[] expected)
    {
        var links = MessageLinks.Find(text);
        if (links.Count != expected.Length) throw new Exception($"链接数量不符 {text[..Math.Min(80, text.Length)]}");
        int cursor = 0;
        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            string raw = expected[i];
            var url = raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + raw : raw;
            if (link.Start != text.IndexOf(raw, cursor, StringComparison.Ordinal) ||
                link.Length != raw.Length || link.Uri.OriginalString != url)
                throw new Exception($"链接位置或目标错误 {raw}");
            cursor = link.Start + link.Length;
        }
    }
}

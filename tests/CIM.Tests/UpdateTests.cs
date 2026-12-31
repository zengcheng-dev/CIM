using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CIM.Infrastructure;

namespace CIM.Tests;

public static class UpdateTests
{
    private const string Latest = "https://github.com/ProCheng/CIM/releases/latest/download/latest-exe.json";
    private const string Release = "https://github.com/ProCheng/CIM/releases/download/v1.2.3/";
    private const string FileName = "CIM-1.2.3-win-x64-Setup.exe";
    private const string ManifestCdn = "https://release-assets.githubusercontent.com/asset/123?token=temporary";
    private const string ExeCdn = "https://objects.githubusercontent.com/asset/456?sig=test%2Btoken";

    public static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        using var key = RSA.Create(2048);
        var bytes = RandomNumberGenerator.GetBytes(150_000);
        var manifest = new UpdateManifest("1.2.3", FileName, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), "").Sign(key);
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateManifest.Json);
        var feed = new Feed();
        using var http = new HttpClient(feed);
        var client = new UpdateClient(http, key.ExportSubjectPublicKeyInfoPem(), directory);
        var installed = new Version(1, 0, 0);

        // Follow the real URL structure with an in-memory handler. No requests may leave the test.
        feed.Reply = url => url switch
        {
            Latest => Redirect("/ProCheng/CIM/releases/download/v1.2.3/latest-exe.json"),
            Release + "latest-exe.json" => Redirect(ManifestCdn, HttpStatusCode.TemporaryRedirect),
            ManifestCdn => Ok(json),
            Release + FileName => Redirect(ExeCdn, HttpStatusCode.SeeOther),
            ExeCdn => Ok(bytes),
            _ => throw new Exception($"非预期的更新请求 {url}")
        };
        if (UpdateClient.ReleasesPage + "/download/latest-exe.json" != Latest ||
            await client.CheckAsync(new Version(1, 2, 3)) != null || await client.CheckAsync(new Version(2, 0, 0)) != null)
            throw new Exception("不应安装相同版本或降级。");
        feed.Requests.Clear();
        var update = await client.CheckAsync(installed) ?? throw new Exception("未检测到新版。");
        if (update.Version != new Version(1, 2, 3) || update.Size != bytes.Length)
            throw new Exception("更新信息不符。");
        var path = await client.DownloadAsync(update);
        if (!feed.Requests.SequenceEqual([Latest, Release + "latest-exe.json", ManifestCdn, Release + FileName, ExeCdn]))
            throw new Exception("应从最新正式版检查更新，并下载签名清单指定的固定版本。");
        var staged = Path.GetDirectoryName(path)!;
        if (Path.GetFileName(path) != FileName || Path.GetDirectoryName(staged) != Path.GetFullPath(directory) ||
            !(await File.ReadAllBytesAsync(path)).SequenceEqual(bytes))
            throw new Exception("下载内容错误。");
        await using (var verified = await client.OpenVerifiedAsync(path))
            if (verified.Name != path || verified.Length != bytes.Length) throw new Exception("安装程序路径错误。");
        var sibling = Path.Combine(staged, "unexpected.dll");
        await File.WriteAllBytesAsync(sibling, [1]);
        await RejectAsync<InvalidDataException>(() => client.OpenVerifiedAsync(path));
        File.Delete(sibling);
        var replaced = bytes.ToArray();
        replaced[0] ^= 1;
        await File.WriteAllBytesAsync(path, replaced);
        await RejectAsync<InvalidDataException>(() => client.OpenVerifiedAsync(path));
        client.Discard(path);
        await RejectAsync<InvalidDataException>(() => client.OpenVerifiedAsync(path));

        var broken = Convert.FromBase64String(manifest.Signature);
        broken[0] ^= 1;
        foreach (var invalid in new[]
        {
            manifest with { Signature = Convert.ToBase64String(broken) },
            manifest with { Size = bytes.Length + 1 },
            manifest with { Version = "1.2.4", FileName = "CIM-1.2.4-win-x64-Setup.exe" },
            (manifest with { Size = 0 }).Sign(key),
            (manifest with { Size = UpdateManifest.MaxPackageSize + 1 }).Sign(key),
            (manifest with { Sha256 = new string('Z', 64) }).Sign(key),
            (manifest with { FileName = "CIM-1.2.4-win-x64-Setup.exe" }).Sign(key),
            (manifest with { FileName = "CIM-1.2.3-win-x64.exe" }).Sign(key),
            (manifest with { FileName = "CIM-1.2.3-win-x64.msi" }).Sign(key),
            (manifest with { Version = "1.2.3.4", FileName = "CIM-1.2.3.4-win-x64-Setup.exe" }).Sign(key),
            (manifest with { Version = "1.2.3-rc", FileName = "CIM-1.2.3-rc-win-x64-Setup.exe" }).Sign(key),
            (manifest with { FileName = "../" + FileName }).Sign(key),
            (manifest with { FileName = "https://example.test/" + FileName }).Sign(key)
        })
        {
            feed.Reply = _ => Ok(JsonSerializer.SerializeToUtf8Bytes(invalid, UpdateManifest.Json));
            await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
        }

        foreach (var location in new[]
        {
            "http://release-assets.githubusercontent.com/asset",
            "https://objects.githubusercontent.com:8443/asset",
            "https://user@github.com/ProCheng/CIM/releases/download/v1.2.3/latest-exe.json",
            "https://objects.githubusercontent.com.evil.test/asset",
            "https://github.com/other/CIM/releases/download/v1.2.3/latest-exe.json",
            "https://github.com/ProCheng/CIM/releases/download/v1.2.3-rc/latest-exe.json",
            "https://github.com/ProCheng/CIM/releases/download/v1.2.3/other.json",
            "https://github.com/ProCheng/CIM/issues/1",
            "https://release-assets.githubusercontent.com/asset#fragment",
            "//example.test/fake", "file:///C:/setup.exe"
        })
        {
            feed.Requests.Clear();
            feed.Reply = _ => Redirect(location);
            await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
            await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update));
            if (feed.Requests.Count != 2) throw new Exception("不允许请求未受信任的跳转地址。");
        }
        feed.Reply = url => url == Latest ? Redirect(ManifestCdn, HttpStatusCode.MovedPermanently)
            : Redirect("https://example.test/another-hop");
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
        feed.Reply = _ => Redirect(ExeCdn, HttpStatusCode.PermanentRedirect);
        await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update), "次数过多");
        feed.Reply = _ => new HttpResponseMessage(HttpStatusCode.Found);
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
        feed.Reply = url => url == Latest ? Redirect("/ProCheng/CIM/releases/download/v1.2.4/latest-exe.json") : Ok(json);
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "标签");
        feed.Reply = _ => Redirect("/ProCheng/CIM/releases/download/v1.2.4/" + FileName);
        await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update));

        feed.Reply = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        await RejectAsync<IOException>(() => client.CheckAsync(installed), "正式版");
        await RejectAsync<IOException>(() => client.DownloadAsync(update), "安装包");
        feed.Reply = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        await RejectAsync<IOException>(() => client.CheckAsync(installed), "限制");
        feed.Reply = _ => throw new TaskCanceledException();
        await RejectAsync<TimeoutException>(() => client.CheckAsync(installed));
        await RejectAsync<OperationCanceledException>(() => client.CheckAsync(installed, new CancellationToken(true)));

        foreach (var chunked in new[] { false, true })
        {
            feed.Reply = _ => Ok(new byte[UpdateManifest.MaxManifestSize + 1], chunked);
            await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "过大");
            feed.Reply = _ => Ok([.. bytes, 1], chunked);
            await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update));
            feed.Reply = _ => Ok(bytes[..^1], chunked);
            await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update));
        }
        feed.Reply = _ => Ok(replaced);
        await RejectAsync<InvalidDataException>(() => client.DownloadAsync(update), "完整性");
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new Exception("更新失败后有文件残留。");
    }

    private static async Task RejectAsync<T>(Func<Task> operation, string? message = null) where T : Exception
    {
        try { await operation(); }
        catch (T ex) when (message == null || ex.Message.Contains(message)) { return; }
        throw new Exception($"更新检查未抛出预期异常 {typeof(T).Name}。");
    }

    private static HttpResponseMessage Redirect(string target, HttpStatusCode status = HttpStatusCode.Found) =>
        new(status) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };

    private static HttpResponseMessage Ok(byte[] bytes, bool chunked = false) =>
        new(HttpStatusCode.OK) { Content = chunked ? new StreamContent(new ChunkedBody(bytes)) : new ByteArrayContent(bytes) };

    private sealed class ChunkedBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class Feed : HttpMessageHandler
    {
        internal Func<string, HttpResponseMessage> Reply { get; set; } = _ => throw new Exception("未提供模拟响应。");
        internal List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Get || request.Headers.UserAgent.Count == 0)
                throw new Exception("每个 GitHub 请求都应使用 GET 和 User-Agent。");
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            return Task.FromResult(Reply(url));
        }
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CIM.Infrastructure;

namespace CIM.Tests;

public static class UpdateTests
{
    private const string Latest = "https://github.com/zengcheng-dev/CIM/releases/latest/download/latest-exe.json";
    private const string Release = "https://github.com/zengcheng-dev/CIM/releases/download/v1.2.3/";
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
            Latest => Redirect("/zengcheng-dev/CIM/releases/download/v1.2.3/latest-exe.json"),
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
        if (update.AndroidDownload.AbsoluteUri != Release + "CIM-1.2.3-android.apk" ||
            update.LinuxDownload.AbsoluteUri != Release + "CIM-1.2.3-linux-x64.deb")
            throw new Exception("浏览器下载必须使用已签名版本的对应平台安装包。");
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

        const string oldRoot = "https://github.com/ProCheng/CIM/releases/";
        feed.Reply = url => url switch
        {
            Latest => Redirect(oldRoot + "latest/download/latest-exe.json", HttpStatusCode.MovedPermanently),
            oldRoot + "latest/download/latest-exe.json" => Redirect(oldRoot + "download/v1.2.3/latest-exe.json"),
            oldRoot + "download/v1.2.3/latest-exe.json" => Redirect(Release + "latest-exe.json"),
            Release + "latest-exe.json" => Ok(json),
            Release + FileName => Redirect(oldRoot + "download/v1.2.3/" + FileName),
            oldRoot + "download/v1.2.3/" + FileName => Ok(bytes),
            _ => throw new Exception("错误的更名跳转")
        };
        var renamed = await client.CheckAsync(installed) ?? throw new Exception("仓库更名后未找到更新");
        client.Discard(await client.DownloadAsync(renamed));
        feed.Reply = url => url == Latest ? Redirect(Release + "latest-exe.json") : Redirect(oldRoot + "latest/download/latest-exe.json");
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "未经允许");

        foreach (var location in new[]
        {
            "http://release-assets.githubusercontent.com/asset",
            "https://objects.githubusercontent.com:8443/asset",
            "https://user@github.com/zengcheng-dev/CIM/releases/download/v1.2.3/latest-exe.json",
            "https://objects.githubusercontent.com.evil.test/asset",
            "https://github.com/other/CIM/releases/download/v1.2.3/latest-exe.json",
            "https://github.com/ProCheng/CIM-other/releases/download/v1.2.3/latest-exe.json",
            "https://github.com/ProCheng/CIM/releases/latest/download/" + FileName,
            "https://github.com/zengcheng-dev/CIM/releases/download/v1.2.3-rc/latest-exe.json",
            "https://github.com/zengcheng-dev/CIM/releases/download/v1.2.3/other.json",
            "https://github.com/zengcheng-dev/CIM/issues/1",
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
        feed.Reply = url => url == Latest ? Redirect("/zengcheng-dev/CIM/releases/download/v1.2.4/latest-exe.json") : Ok(json);
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "标签");
        feed.Reply = _ => Redirect("/zengcheng-dev/CIM/releases/download/v1.2.4/" + FileName);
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

        feed.Reply = _ => Ok(bytes);
        await VerifyCleanupAsync(Path.Combine(directory, "cache"), http, key, update, bytes, replaced);
        await VerifyPlatformAsync(directory, key, UpdatePackage.Linux, "latest-deb.json", "CIM-2.0.1-linux-x64.deb");
        await VerifyPlatformAsync(directory, key, UpdatePackage.Android, "latest-apk.json", "CIM-2.0.1-android.apk");
    }

    private static async Task VerifyPlatformAsync(string root, RSA key, UpdatePackage package, string asset, string name)
    {
        var feed = new Feed();
        using var http = new HttpClient(feed);
        var cache = Path.Combine(root, package.ToString());
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        var client = new UpdateClient(http, publicKey, cache, package);
        var installed = new Version(2, 0, 0);
        var bytes = RandomNumberGenerator.GetBytes(71000);
        var replaced = bytes.ToArray();
        replaced[0] ^= 1;
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var signed = new UpdateManifest("2.0.1", name, bytes.Length, hash, "").Sign(key);
        var legacy = new UpdateManifest("2.0.0", "CIM-2.0.0-win-x64-Setup.exe", bytes.Length, hash, "").Sign(key);
        static HttpResponseMessage Manifest(UpdateManifest manifest) =>
            Ok(JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateManifest.Json));

        const string release = "https://github.com/zengcheng-dev/CIM/releases/download/v2.0.1/";
        var latest = UpdateClient.ReleasesPage + "/download/" + asset;
        feed.Reply = url => url == latest ? Redirect(release + asset)
            : url == release + asset ? Redirect(ManifestCdn)
            : url == ManifestCdn ? Manifest(signed)
            : url == release + name ? Redirect(ExeCdn)
            : url == ExeCdn ? Ok(bytes, chunked: true)
            : throw new Exception("非预期的跨平台更新请求 " + url);
        var info = await client.CheckAsync(installed) ?? throw new Exception("未找到新版 " + package);
        var path = await client.DownloadAsync(info);
        if (!feed.Requests.SequenceEqual([latest, release + asset, ManifestCdn, release + name, ExeCdn]) ||
            info.FileName != name || info.Size != bytes.Length || Path.GetFileName(path) != name ||
            await client.CheckAsync(info.Version) != null)
            throw new Exception("平台清单、签名文件名或版本有误 " + package);
        await using (var verified = await client.OpenVerifiedAsync(path))
            if (verified.Position != 0 || verified.Length != info.Size) throw new Exception("复核后文件不可用");
        await File.WriteAllBytesAsync(path, replaced);
        await RejectAsync<InvalidDataException>(() => client.OpenVerifiedAsync(path));
        client.Discard(path);

        foreach (var other in Enum.GetValues<UpdatePackage>().Where(p => p != package))
        {
            var otherName = UpdateManifest.PackageName("2.0.1", other);
            // Even a correctly signed file with the same length and digest cannot cross platforms.
            var wrong = (signed with { FileName = otherName }).Sign(key);
            feed.Reply = _ => Manifest(wrong);
            await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
            feed.Requests.Clear();
            await RejectAsync<InvalidDataException>(() => client.DownloadAsync(new UpdateInfo(info.Version, wrong)));
            if (feed.Requests.Count != 0) throw new Exception("跨平台错包开始了下载");
            feed.Reply = _ => Redirect(release + UpdateManifest.FeedName(other));
            await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed));
            feed.Reply = _ => Redirect(release + otherName);
            await RejectAsync<InvalidDataException>(() => client.DownloadAsync(info));
        }
        feed.Reply = _ => Ok(replaced, chunked: true);
        await RejectAsync<InvalidDataException>(() => client.DownloadAsync(info), "完整性");
        if (Directory.EnumerateFileSystemEntries(cache).Any()) throw new Exception("损坏的更新下载未清理");

        // A 404 is the only reason to consult the old Windows manifest. It must
        // be signed, and is useful only to establish that there is no upgrade.
        feed.Requests.Clear();
        feed.Reply = url => url == latest ? new(HttpStatusCode.NotFound) :
            url == Latest ? Manifest(legacy) : throw new Exception("兼容检查请求了安装包");
        if (await client.CheckAsync(installed) != null || !feed.Requests.SequenceEqual([latest, Latest]))
            throw new Exception("旧版仅有 Windows 清单时无法判断当前已是最新版");
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(new Version(1, 9, 9)), "缺少");
        feed.Reply = url => url == latest ? Redirect(release + asset) :
            url == Latest ? Manifest(legacy) : new(HttpStatusCode.NotFound);
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "标签");
        feed.Reply = url => url == latest ? new(HttpStatusCode.NotFound) : Manifest(legacy with { Signature = "" });
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "签名");
        feed.Reply = url => url == latest ? Manifest(signed with { Size = bytes.Length + 1 }) : Manifest(legacy);
        await RejectAsync<InvalidDataException>(() => client.CheckAsync(installed), "签名");
        feed.Reply = url => url == latest ? new(HttpStatusCode.Forbidden) : Manifest(legacy);
        await RejectAsync<IOException>(() => client.CheckAsync(installed), "限制");
        feed.Reply = _ => Ok(bytes);
        await VerifyCleanupAsync(cache, http, key, info, bytes, replaced, package);
    }

    private static async Task VerifyCleanupAsync(string cache, HttpClient http, RSA key,
        UpdateInfo update, byte[] bytes, byte[] replaced, UpdatePackage package = UpdatePackage.Windows)
    {
        UpdateClient Restart() => new(http, key.ExportSubjectPublicKeyInfoPem(), cache, package);
        var client = Restart();
        var launched = await client.DownloadAsync(update);
        var folder = Path.GetDirectoryName(launched)!;
        var untouched = await client.DownloadAsync(update); // Same package, never launched.
        client.MarkLaunched(launched); // Simulate success without executing the package.
        var receipt = Directory.EnumerateFiles(cache).Single();
        if (!Directory.EnumerateFileSystemEntries(folder).SequenceEqual([launched]))
            throw new Exception("更新记录不可与安装程序放在一起。");

        void Preserved()
        {
            if (!File.Exists(launched) || !File.Exists(receipt) || !File.Exists(untouched))
                throw new Exception("无法确认所有权或文件正被占用时不应清理。");
        }
        using (var otherKey = RSA.Create(2048))
        {
            await new UpdateClient(http, otherKey.ExportSubjectPublicKeyInfoPem(), cache, package).CleanupLaunchedAsync();
            Preserved();
        }
        var foreign = package == UpdatePackage.Android ? UpdatePackage.Linux : UpdatePackage.Android;
        await new UpdateClient(http, key.ExportSubjectPublicKeyInfoPem(), cache, foreign).CleanupLaunchedAsync();
        Preserved();
        using (File.Open(launched, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Restart().CleanupLaunchedAsync();
            Preserved();
        }
        await File.WriteAllBytesAsync(launched, replaced);
        await Restart().CleanupLaunchedAsync();
        Preserved();
        await File.WriteAllBytesAsync(launched, bytes);
        var extra = Path.Combine(folder, "个人文件.txt");
        await File.WriteAllTextAsync(extra, "保留");
        await Restart().CleanupLaunchedAsync();
        Preserved();
        if (await File.ReadAllTextAsync(extra) != "保留") throw new Exception("不应修改其他文件。");
        File.Delete(extra);

        var originalId = Path.GetFileName(folder);
        var unrelatedId = Path.GetFileName(Path.GetDirectoryName(untouched))!;
        var mismatched = receipt.Replace(originalId, unrelatedId, StringComparison.Ordinal);
        File.Copy(receipt, mismatched);
        var broken = receipt.Replace(originalId, Guid.NewGuid().ToString("N"), StringComparison.Ordinal);
        await File.WriteAllTextAsync(broken, "{");
        await Restart().CleanupLaunchedAsync();
        await Restart().CleanupLaunchedAsync();
        if (Directory.Exists(folder) || File.Exists(receipt) || !File.Exists(mismatched) || !File.Exists(broken) ||
            !(await File.ReadAllBytesAsync(untouched)).SequenceEqual(bytes))
            throw new Exception("重启时只能清理带有效启动记录且内容未变的安装程序。");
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

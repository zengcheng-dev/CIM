using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CIM.Infrastructure;

public enum UpdatePackage { Windows, Linux, Android }

public sealed record UpdateInfo
{
    public Version Version { get; }
    public long Size => Manifest.Size;
    public string FileName => Manifest.FileName;
    public Uri AndroidDownload => Asset(UpdatePackage.Android);
    public Uri LinuxDownload => Asset(UpdatePackage.Linux);
    private Uri Asset(UpdatePackage package) =>
        new($"{UpdateClient.Releases}/download/v{Version}/{UpdateManifest.PackageName(Version.ToString(), package)}");
    internal UpdateManifest Manifest { get; }

    internal UpdateInfo(Version version, UpdateManifest manifest)
    {
        Version = version;
        Manifest = manifest;
    }
}

internal sealed record UpdateManifest(string Version, string FileName, long Size, string Sha256, string Signature)
{
    internal const string Feed = "latest-exe.json";
    internal static string FeedName(UpdatePackage package) => package switch
    {
        UpdatePackage.Windows => Feed,
        UpdatePackage.Linux => "latest-deb.json",
        UpdatePackage.Android => "latest-apk.json",
        _ => throw new ArgumentOutOfRangeException(nameof(package))
    };

    internal static string PackageName(string version, UpdatePackage package = UpdatePackage.Windows) => package switch
    {
        UpdatePackage.Windows => $"CIM-{version}-win-x64-Setup.exe",
        UpdatePackage.Linux => $"CIM-{version}-linux-x64.deb",
        UpdatePackage.Android => $"CIM-{version}-android.apk",
        _ => throw new ArgumentOutOfRangeException(nameof(package))
    };

    internal const int MaxManifestSize = 16 * 1024;
    internal const long MaxPackageSize = 1024L * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };

    internal static UpdateManifest Parse(byte[] data)
    {
        if (data.Length > MaxManifestSize) throw new InvalidDataException("更新清单过大。");
        try
        {
            return JsonSerializer.Deserialize<UpdateManifest>(data, Json)
                ?? throw new InvalidDataException("更新清单为空。");
        }
        catch (JsonException ex) { throw new InvalidDataException("更新清单格式错误。", ex); }
    }

    // Fixed field order and invariant encoding keep signatures independent of JSON formatting.
    private byte[] Payload() => Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"CIM-Update-v1\n{Version}\n{FileName}\n{Size}\n{Sha256}\n"));

    internal UpdateManifest Sign(RSA key) => this with
    {
        Signature = Convert.ToBase64String(key.SignData(Payload(), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
    };

    internal static Version ParseVersion(string value)
    {
        if (!System.Version.TryParse(value, out var version) || version.Build < 0 ||
            version.Revision >= 0 || version.ToString() != value ||
            version.Major > 65535 || version.Minor > 65535 || version.Build > 65535)
            throw new InvalidDataException("更新版本号不符合正式发布格式。");
        return version;
    }

    internal Version Verify(string publicKey, UpdatePackage package = UpdatePackage.Windows)
    {
        var version = ParseVersion(Version);
        if (FileName != PackageName(Version, package))
            throw new InvalidDataException("更新安装包文件名不正确。");
        if (Size is <= 0 or > MaxPackageSize || Sha256.Length != 64 || !Sha256.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("安装包大小或 SHA-256 格式不正确。");

        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        var signature = new byte[rsa.KeySize / 8];
        if (!Convert.TryFromBase64String(Signature, signature, out var count) || count != signature.Length ||
            !rsa.VerifyData(Payload(), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("更新清单签名无效，请检查更新来源。");
        return version;
    }
}

public sealed class UpdateClient
{
    private const string ReleasePath = "/zengcheng-dev/CIM/releases";
    private const string FormerReleasePath = "/ProCheng/CIM/releases";
    internal const string Releases = "https://github.com" + ReleasePath;
    public const string ReleasesPage = Releases + "/latest";
    private static readonly string UserAgent = "CIM-Desktop/" + typeof(UpdateClient).Assembly.GetName().Version;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = true,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 16
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;
    private readonly string _publicKey;
    private readonly string _staging;
    private readonly UpdatePackage _package;
    private readonly ConcurrentDictionary<string, UpdateManifest> _downloads = new(StringComparer.Ordinal);
    private const string LaunchPrefix = ".cim-launched-";
    private sealed record LaunchReceipt(string Id, UpdateManifest Manifest);

    public UpdateClient() : this(UpdatePackage.Windows) { }

    public UpdateClient(UpdatePackage package) : this(package, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CIM", "Updates")) { }

    public UpdateClient(UpdatePackage package, string stagingDirectory)
        : this(Client, ReadPublicKey(), stagingDirectory, package) { }

    internal UpdateClient(HttpClient http, string publicKey, string temp, UpdatePackage package = UpdatePackage.Windows)
    {
        if (!Enum.IsDefined(package)) throw new ArgumentOutOfRangeException(nameof(package));
        _package = package;
        _http = http;
        _publicKey = publicKey;
        if (!Path.IsPathFullyQualified(temp)) throw new ArgumentException("无法确定本地更新目录。");
        _staging = Path.GetFullPath(temp);
    }

    internal static string ReadPublicKey()
    {
        using var stream = typeof(UpdateClient).Assembly.GetManifestResourceStream("CIM.UpdatePublicKey")
            ?? throw new InvalidOperationException("缺少更新签名公钥，请重新构建客户端。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class MissingManifestException(Version? tag) : IOException("GitHub 暂未发布可用的正式版更新清单。")
    {
        internal Version? Tag { get; } = tag;
    }

    public async Task<UpdateInfo?> CheckAsync(Version installed, CancellationToken token = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            try
            {
                var update = await ReadManifestAsync(_package, limit.Token).ConfigureAwait(false);
                return update.Version > installed ? update : null;
            }
            catch (MissingManifestException missing) when (_package != UpdatePackage.Windows)
            {
                // Older releases only signed the Windows installer. That signature can
                // confirm an already-current client, never authorize a different file.
                var legacy = await ReadManifestAsync(UpdatePackage.Windows, limit.Token).ConfigureAwait(false);
                if (missing.Tag != null && legacy.Version != missing.Tag)
                    throw new InvalidDataException("更新清单版本与 GitHub 发布标签不一致。");
                if (legacy.Version > installed)
                    throw new InvalidDataException($"新版 {legacy.Version} 缺少当前平台的签名清单，无法安装。");
                return null;
            }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        { throw new TimeoutException("连接 GitHub 超时，请检查网络或系统代理。", ex); }
        catch (HttpRequestException ex) { throw new IOException("无法从 GitHub 读取更新清单，请检查网络或系统代理。", ex); }
    }

    private async Task<UpdateInfo> ReadManifestAsync(UpdatePackage package, CancellationToken token)
    {
        var result = await GetAsync(package, null, token).ConfigureAwait(false);
        using var response = result.Response;
        if (response.Content.Headers.ContentLength > UpdateManifest.MaxManifestSize)
            throw new InvalidDataException("更新清单过大。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[UpdateManifest.MaxManifestSize + 1];
        int size = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false,
            cancellationToken: token).ConfigureAwait(false);
        var manifest = UpdateManifest.Parse(buffer[..size]);
        var version = manifest.Verify(_publicKey, package);
        if (result.Tag != null && version != result.Tag)
            throw new InvalidDataException("更新清单版本与 GitHub 发布标签不一致。");
        return new UpdateInfo(version, manifest);
    }

    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        if (update.Manifest.Verify(_publicKey, _package) != update.Version)
            throw new InvalidDataException("安装包版本与更新清单不一致。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        // The installer must not share its DLL search directory with unrelated temporary files.
        var folder = Path.Combine(_staging, Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, update.Manifest.FileName);
        var partial = path + ".part";
        bool created = false, complete = false;
        try
        {
            using var response = (await GetAsync(_package, update.Version, limit.Token).ConfigureAwait(false)).Response;
            if (response.Content.Headers.ContentLength is long length && length != update.Size)
                throw new InvalidDataException("安装包大小与清单不符。");
            await using var input = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Directory.CreateDirectory(_staging);
            RequireRegularPath(_staging);
            Directory.CreateDirectory(folder);
            created = true;
            RequireRegularPath(folder);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                long size = 0;
                var last = -1;
                int count;
                while ((count = await input.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0)
                {
                    size += count;
                    if (size > update.Size) throw new InvalidDataException("安装包超过清单指定的大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), limit.Token).ConfigureAwait(false);
                    var percent = (int)(size * 99 / update.Size);
                    if (percent != last) progress?.Report(last = percent);
                }
                if (size != update.Size || Convert.ToHexString(hash.GetHashAndReset()) != update.Manifest.Sha256)
                    throw new InvalidDataException("安装包完整性校验失败，已取消更新。");
            }
            limit.Token.ThrowIfCancellationRequested();
            File.Move(partial, path);
            _downloads[path] = update.Manifest;
            complete = true;
            progress?.Report(100);
            return path;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        { throw new TimeoutException("下载安装包超时，请检查网络后重试。", ex); }
        catch (HttpRequestException ex) { throw new IOException("无法下载安装包，请检查网络后重试。", ex); }
        finally { if (created && !complete) RemoveFile(partial); }
    }

    // Keep this handle open through ShellExecute. On Windows it denies writes and replacement
    // while a user is responding to the installer elevation prompt.
    public async Task<FileStream> OpenVerifiedAsync(string path, CancellationToken token = default)
    {
        if (!_downloads.TryGetValue(path, out var manifest)) throw new InvalidDataException("安装包路径无效。");
        return await OpenPackageAsync(path, manifest, FileShare.Read, token).ConfigureAwait(false);
    }

    private async Task<FileStream> OpenPackageAsync(string path, UpdateManifest manifest, FileShare share,
        CancellationToken token)
    {
        var folder = Path.GetDirectoryName(path)!;
        RequireRegularPath(_staging);
        RequireRegularPath(folder);
        RequireRegularPath(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != manifest.Size ||
                Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != manifest.Sha256 ||
                Directory.EnumerateFileSystemEntries(folder).Any(entry => entry != path))
                throw new InvalidDataException("安装包或下载目录已发生变化，请重新下载。");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Discard(string path)
    {
        if (_downloads.TryRemove(path, out _)) RemoveFile(path);
    }

    // Keep the receipt outside the one-file installer directory. Only a successful
    // ShellExecute hands a download over to a future instance for cleanup.
    public void MarkLaunched(string path)
    {
        if (!_downloads.TryRemove(path, out var manifest)) return;
        try
        {
            RequireRegularPath(_staging);
            var id = Path.GetFileName(Path.GetDirectoryName(path))!;
            var marker = Path.Combine(_staging, LaunchPrefix + id + ".json");
            using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new LaunchReceipt(id, manifest), UpdateManifest.Json);
        }
        catch (Exception ex) when (CacheError(ex)) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    public async Task CleanupLaunchedAsync(CancellationToken token = default)
    {
        if (!Directory.Exists(_staging)) return;
        try
        {
            RequireRegularPath(_staging);
            foreach (var marker in Directory.EnumerateFiles(_staging))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(marker);
                if (name.Length != LaunchPrefix.Length + 32 + 5 ||
                    !name.StartsWith(LaunchPrefix, StringComparison.Ordinal) ||
                    !name.EndsWith(".json", StringComparison.Ordinal)) continue;
                var id = name[LaunchPrefix.Length..^5];
                if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id) continue;
                try { await CleanupReceiptAsync(marker, id, token).ConfigureAwait(false); }
                catch (Exception ex) when (CacheError(ex)) { System.Diagnostics.Debug.WriteLine(ex.Message); }
            }
        }
        catch (Exception ex) when (CacheError(ex)) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    private async Task CleanupReceiptAsync(string marker, string id, CancellationToken token)
    {
        RequireRegularPath(marker);
        // Hold the receipt during the potentially lengthy package hash check. Never
        // trust a path from a local file: derive it from the GUID and signed version.
        using (var input = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (input.Length > UpdateManifest.MaxManifestSize) return;
            var receipt = JsonSerializer.Deserialize<LaunchReceipt>(input, UpdateManifest.Json);
            if (receipt == null || receipt.Id != id) return;
            var manifest = receipt.Manifest;
            manifest.Verify(_publicKey, _package);
            var folder = Path.Combine(_staging, id);
            var path = Path.Combine(folder, manifest.FileName);
            using (await OpenPackageAsync(path, manifest, FileShare.None, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                RequireRegularPath(_staging);
                RequireRegularPath(folder);
                RequireRegularPath(path);
            }
            File.Delete(path);
            Directory.Delete(folder, recursive: false);
        }
        File.Delete(marker);
    }

    private static bool CacheError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or CryptographicException;

    private static void RequireRegularPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("更新路径包含不受支持的链接。");
    }

    private void RemoveFile(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path)!;
            RequireRegularPath(_staging);
            RequireRegularPath(folder);
            File.Delete(path);
            Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    private async Task<(HttpResponseMessage Response, Version? Tag)> GetAsync(UpdatePackage package,
        Version? version, CancellationToken token)
    {
        // Always resolve the manifest through latest. Pin the installer to the signed version
        // even if another release appears between checking and downloading.
        var asset = version == null ? UpdateManifest.FeedName(package) : UpdateManifest.PackageName(version.ToString(), package);
        var location = new Uri(version == null ? $"{ReleasesPage}/download/{asset}" : $"{Releases}/download/v{version}/{asset}");
        var tag = version;
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, location);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.CacheControl = new() { NoCache = true };
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return (response, tag);
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (hop >= 5) throw new InvalidDataException("GitHub 更新下载重定向次数过多。");
                    if (response.Headers.Location is not { } next ||
                        !Uri.TryCreate(location, next, out var target))
                        throw new InvalidDataException("GitHub 更新下载重定向地址无效。");
                    tag = ValidateRedirect(target, asset, tag);
                    location = target;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotFound && version == null)
                    throw new MissingManifestException(tag);
                throw new IOException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => $"GitHub 未找到 v{version} 的安装包，请稍后重新检查更新。",
                    HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden => "GitHub 暂时限制了访问，请稍后再试。",
                    HttpStatusCode.ProxyAuthenticationRequired => "系统代理要求身份验证，请检查代理设置。",
                    _ => $"GitHub 返回 HTTP {(int)response.StatusCode}，请稍后重试。"
                });
            }
        }
    }

    private static Version? ValidateRedirect(Uri uri, string asset, Version? tag)
    {
        const string error = "更新下载重定向到未经允许的地址，已中止。";
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.OriginalString.Contains('\\')) throw new InvalidDataException(error);
        // GitHub's asset CDN signs its own opaque paths and query strings. The publisher's
        // manifest signature and the installer's exact SHA-256 are independently mandatory.
        if (uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com") return tag;
        if (uri.Host != "github.com") throw new InvalidDataException(error);
        // An owner rename adds a redirect while the URL still points at /latest.
        // Only the manifest can follow that alias, and never after a tag was pinned.
        var path = uri.AbsolutePath;
        string root = path.StartsWith(ReleasePath + "/", StringComparison.OrdinalIgnoreCase) ? ReleasePath :
            path.StartsWith(FormerReleasePath + "/", StringComparison.OrdinalIgnoreCase) ? FormerReleasePath :
            throw new InvalidDataException(error);
        var route = path[root.Length..];
        if (tag == null && route == "/latest/download/" + asset) return null;
        const string prefix = "/download/v";
        if (!route.StartsWith(prefix, StringComparison.Ordinal) ||
            !route.EndsWith("/" + asset, StringComparison.Ordinal) || route.Length <= prefix.Length + asset.Length + 1)
            throw new InvalidDataException(error);
        var redirected = UpdateManifest.ParseVersion(route[prefix.Length..^(asset.Length + 1)]);
        if (tag != null && tag != redirected) throw new InvalidDataException("更新下载重定向到了不同的发布版本。");
        return redirected;
    }
}

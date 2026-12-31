using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using CIM.Infrastructure;

var keyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "CIM", "ReleaseKeys", "release-v1.dpapi");
try
{
    switch (args)
    {
        case ["init"] when OperatingSystem.IsWindows():
            Initialize(keyPath);
            break;
        case ["sign", var package] when OperatingSystem.IsWindows():
            Sign(keyPath, Path.GetFullPath(package));
            break;
        case ["init"] or ["sign", _]:
            throw new PlatformNotSupportedException("初始化和签名需要 Windows 当前用户的 DPAPI。");
        case ["verify", var package, var installed]:
            Verify(Path.GetFullPath(package), Version.Parse(installed));
            break;
        case ["check", var installed, .. var options] when options.Length <= 1:
            var client = new UpdateClient(options.FirstOrDefault()?.ToLowerInvariant() switch
            {
                null or "windows" => UpdatePackage.Windows,
                "linux" => UpdatePackage.Linux,
                "android" => UpdatePackage.Android,
                _ => throw new ArgumentException("平台应为 windows、linux 或 android。")
            });
            var update = await client.CheckAsync(Version.Parse(installed));
            if (update == null) Console.WriteLine("没有更新的版本。");
            else
            {
                var downloaded = await client.DownloadAsync(update);
                try
                {
                    await using var verified = await client.OpenVerifiedAsync(downloaded);
                    Console.WriteLine($"更新源签名与安装包校验通过，{update.FileName}，共 {verified.Length} 字节。");
                }
                finally { client.Discard(downloaded); }
            }
            break;
        default:
            Console.Error.WriteLine("""
                dotnet run --project tools/CIM.Release -c Release -- sign <安装包>
                dotnet run --project tools/CIM.Release -c Release -- verify <安装包> <已安装版本>
                dotnet run --project tools/CIM.Release -c Release -- check <已安装版本> [windows|linux|android]
                支持正式命名的 Windows EXE、Linux DEB 和 Android APK 安装包。
                check 从 GitHub 最新正式版下载并验证更新，不执行安装。
                """);
            return 2;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"发布操作失败。{ex.Message}");
    return 1;
}

[SupportedOSPlatform("windows")]
static void Initialize(string keyPath)
{
    const string publicPath = "src/CIM.Infrastructure/Updates/release-public.pem";
    if (!File.Exists("src/CIM.Infrastructure/Updates/UpdateClient.cs"))
        throw new InvalidOperationException("请从仓库根目录初始化。");
    if (File.Exists(keyPath) || File.Exists(publicPath) ||
        typeof(UpdateClient).Assembly.GetManifestResourceInfo("CIM.UpdatePublicKey") != null)
        throw new InvalidOperationException("已有发布密钥或公钥，拒绝重新生成。");
    Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
    using var rsa = RSA.Create(3072);
    var raw = rsa.ExportPkcs8PrivateKey();
    try
    {
        var encrypted = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
        using var output = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(encrypted);
    }
    finally { CryptographicOperations.ZeroMemory(raw); }
    using var writer = new StreamWriter(new FileStream(publicPath, FileMode.CreateNew, FileAccess.Write));
    writer.WriteLine(rsa.ExportSubjectPublicKeyInfoPem());
    Console.WriteLine("当前 Windows 用户的发布密钥已初始化。请重新编译以嵌入公钥。");
}

static (string Version, UpdatePackage Package, string ManifestPath) IdentifyPackage(string path)
{
    var file = Path.GetFileName(path);
    var parts = file.Split('-');
    if (parts.Length >= 2)
    {
        var version = UpdateManifest.ParseVersion(parts[1]).ToString();
        foreach (var package in Enum.GetValues<UpdatePackage>())
            if (file == UpdateManifest.PackageName(version, package))
                return (version, package, Path.Combine(Path.GetDirectoryName(path)!, UpdateManifest.FeedName(package)));
    }
    throw new ArgumentException("安装包须命名为 CIM-x.y.z-win-x64-Setup.exe、CIM-x.y.z-linux-x64.deb 或 CIM-x.y.z-android.apk。");
}

[SupportedOSPlatform("windows")]
static void Sign(string keyPath, string path)
{
    var (version, package, target) = IdentifyPackage(path);
    if (!File.Exists(keyPath)) throw new InvalidOperationException("未找到签名私钥，请使用原 Windows 发布账户。");
    using var key = RSA.Create();
    var raw = ProtectedData.Unprotect(File.ReadAllBytes(keyPath), null, DataProtectionScope.CurrentUser);
    try { key.ImportPkcs8PrivateKey(raw, out _); }
    finally { CryptographicOperations.ZeroMemory(raw); }

    using var stream = File.OpenRead(path);
    if (stream.Length is <= 0 or > UpdateManifest.MaxPackageSize)
        throw new InvalidDataException("安装包不能为空或大于 1 GiB。");
    var manifest = new UpdateManifest(version, Path.GetFileName(path), stream.Length,
        Convert.ToHexString(SHA256.HashData(stream)), "").Sign(key);
    manifest.Verify(UpdateClient.ReadPublicKey(), package);
    var temp = target + "." + Guid.NewGuid().ToString("N");
    try
    {
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateManifest.Json));
        File.Move(temp, target, overwrite: true);
    }
    finally { File.Delete(temp); }
    Console.WriteLine($"已生成签名清单 {target}");
}

static void Verify(string path, Version installed)
{
    var (_, package, target) = IdentifyPackage(path);
    var info = new FileInfo(target);
    if (info.Length > UpdateManifest.MaxManifestSize) throw new InvalidDataException("更新清单过大。");
    var manifest = UpdateManifest.Parse(File.ReadAllBytes(info.FullName));
    var version = manifest.Verify(UpdateClient.ReadPublicKey(), package);
    if (version <= installed) throw new InvalidDataException($"版本 {version} 未高于 {installed}。");
    using var stream = File.OpenRead(path);
    if (Path.GetFileName(path) != manifest.FileName || stream.Length != manifest.Size ||
        Convert.ToHexString(SHA256.HashData(stream)) != manifest.Sha256)
        throw new InvalidDataException("安装包与签名清单不符。");
    Console.WriteLine($"签名、版本和安装包校验通过，版本 {version}，共 {manifest.Size} 字节。");
}

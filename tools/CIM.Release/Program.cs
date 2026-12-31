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
        case ["check", var installed]:
            var client = new UpdateClient();
            var update = await client.CheckAsync(Version.Parse(installed));
            if (update == null) Console.WriteLine("没有更新的版本。");
            else
            {
                var downloaded = await client.DownloadAsync(update);
                client.Discard(downloaded);
                Console.WriteLine($"更新源签名与安装包校验通过，版本 {update.Version}，共 {update.Size} 字节。");
            }
            break;
        default:
            Console.Error.WriteLine("""
                dotnet run --project tools/CIM.Release -c Release -- sign <CIM-x.y.z-win-x64-Setup.exe>
                dotnet run --project tools/CIM.Release -c Release -- verify <CIM-x.y.z-win-x64-Setup.exe> <已安装版本>
                dotnet run --project tools/CIM.Release -c Release -- check <已安装版本>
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

static (string Version, string ManifestPath) IdentifyPackage(string path)
{
    var file = Path.GetFileName(path);
    var parts = file.Split('-');
    if (parts.Length < 2 || !Version.TryParse(parts[1], out var version) || version.Build < 0 ||
        version.Revision >= 0 || file != UpdateManifest.PackageName(version.ToString()))
        throw new ArgumentException("安装包须命名为 CIM-x.y.z-win-x64-Setup.exe。");
    return (version.ToString(), Path.Combine(Path.GetDirectoryName(path)!, UpdateManifest.Feed));
}

[SupportedOSPlatform("windows")]
static void Sign(string keyPath, string path)
{
    var (version, target) = IdentifyPackage(path);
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
    manifest.Verify(UpdateClient.ReadPublicKey());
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
    var (_, target) = IdentifyPackage(path);
    var info = new FileInfo(target);
    if (info.Length > UpdateManifest.MaxManifestSize) throw new InvalidDataException("更新清单过大。");
    var manifest = UpdateManifest.Parse(File.ReadAllBytes(info.FullName));
    var version = manifest.Verify(UpdateClient.ReadPublicKey());
    if (version <= installed) throw new InvalidDataException($"版本 {version} 未高于 {installed}。");
    using var stream = File.OpenRead(path);
    if (Path.GetFileName(path) != manifest.FileName || stream.Length != manifest.Size ||
        Convert.ToHexString(SHA256.HashData(stream)) != manifest.Sha256)
        throw new InvalidDataException("安装包与签名清单不符。");
    Console.WriteLine($"签名、版本和安装包校验通过，版本 {version}，共 {manifest.Size} 字节。");
}

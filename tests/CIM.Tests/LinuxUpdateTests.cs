using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using CIM.Desktop;
using CIM.Infrastructure;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private sealed class LinuxFeed(Func<string, CancellationToken, Task<byte[]>> fetch) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(await fetch(request.RequestUri!.AbsoluteUri, token)) };
    }

    // Use the real signed-manifest and local verification paths. Both the release
    // server and the OS association are isolated from the machine running CI.
    private static void TestLinuxUpdates(MainWindow window, string staging, Action show)
    {
        var installed = typeof(App).Assembly.GetName().Version!;
        var next = new Version(installed.Major, installed.Minor, installed.Build + 1).ToString();
        var name = UpdateManifest.PackageName(next, UpdatePackage.Linux);
        var package = RandomNumberGenerator.GetBytes(90_000);
        using var key = RSA.Create(2048);
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        byte[] Sign(string version, UpdatePackage target = UpdatePackage.Linux) =>
            JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest(version, UpdateManifest.PackageName(version, target),
                package.Length, Convert.ToHexString(SHA256.HashData(package)), "").Sign(key), UpdateManifest.Json);
        var manifest = Sign(next);
        int checks = 0, downloads = 0, launches = 0;
        bool installerAvailable = false;
        string? opened = null, folder = null;
        CancellationToken downloadToken = default;
        using var http = new HttpClient(new LinuxFeed(async (uri, token) =>
        {
            if (uri == UpdateClient.Releases + "/latest/download/latest-deb.json")
            {
                checks++;
                return manifest;
            }
            if (uri != $"{UpdateClient.Releases}/download/v{next}/{name}") throw new IOException("错误的更新源");
            if (++downloads == 1)
            {
                downloadToken = token;
                await Task.Delay(Timeout.Infinite, token);
            }
            return downloads == 2 ? new byte[package.Length] : package;
        }));
        window.ConfigureLinuxUpdates(() => new UpdateClient(http, publicKey, staging, UpdatePackage.Linux),
            file => { launches++; opened = file.FullName; return Task.FromResult(installerAvailable); },
            directory => { folder = directory.FullName; return Task.FromResult(true); });
        show();
        T Get<T>(string id) where T : Control => window.FindControl<T>(id)!;
        var action = Get<Button>("UpgradeAction");
        var later = Get<Button>("UpdateLater");
        var status = Get<TextBlock>("UpgradeStatus");
        var path = Get<TextBox>("DebPath");
        var about = Get<Button>("ProfileUpdates");
        void Offer()
        {
            WaitUntil(() => Get<Grid>("UpgradeOverlay").IsVisible && action.IsVisible);
            if (Get<TextBlock>("ReleaseVersion").Text != $"CIM {next}" ||
                Get<TextBlock>("PackageSize").Text?.Contains("DEB") != true ||
                status.Text?.Contains("便携版") != true || path.IsVisible)
                throw new Exception("Linux 更新提示未说明安装类型、来源版本或包大小");
        }

        Offer();
        if (checks != 1 || downloads != 0 || !Get<Button>("UpdateButton").IsVisible)
            throw new Exception("启动更新检查应只获取签名清单");
        Click(later);
        Click(Get<Button>("SettingsButton"));
        Get<TabControl>("SettingsTabs").SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        if (!about.IsEffectivelyVisible) throw new Exception("关于页缺少 Linux 手动更新入口");
        Click(about);
        Offer();
        Click(action);
        WaitUntil(() => downloadToken.CanBeCanceled);
        Click(later);
        WaitUntil(() => downloadToken.IsCancellationRequested);
        if (!window.IsVisible || !Get<Grid>("Overlay").IsVisible || checks != 2 || launches != 0)
            throw new Exception("取消 DEB 下载应返回个人设置，保持程序运行");
        Click(about);
        Offer();
        Click(action);
        WaitUntil(() => action.IsVisible && status.Text?.Contains("校验失败") == true);
        if (launches != 0 || path.IsVisible) throw new Exception("未通过校验的 DEB 不能交给系统");

        foreach (bool available in new[] { false, true })
        {
            installerAvailable = available;
            if (available) { Click(about); Offer(); }
            Click(action);
            WaitUntil(() => path.IsVisible);
            if (!window.IsVisible || !path.IsReadOnly || path.Text != opened || Path.GetFileName(opened) != name ||
                !File.ReadAllBytes(opened!).AsSpan().SequenceEqual(package) ||
                status.Text?.Contains(available ? "已请求系统" : "手动打开") != true ||
                Get<TextBlock>("UpdateTitle").Text?.Contains("安装成功") == true)
                throw new Exception("交给系统处理 DEB 后必须保留已验证路径和窗口，并给出手动安装提示");
            Click(action);
            if (folder != Path.GetDirectoryName(opened) || launches != (available ? 2 : 1))
                throw new Exception("打开目录误操作为重新下载或启动安装器");
            Click(later);
        }
        manifest = Sign(next, UpdatePackage.Windows);
        Click(about);
        WaitUntil(() => Get<Button>("CheckUpdatesButton").IsVisible);
        if (action.IsVisible || downloads != 4 || launches != 2) throw new Exception("Linux 不应下载 Windows 安装包");
        manifest = Sign(installed.ToString(3));
        Click(Get<Button>("CheckUpdatesButton"));
        WaitUntil(() => Get<TextBlock>("UpdateTitle").Text == "已是最新版本");
        if (action.IsVisible || status.Text?.Contains("自动") != true || !File.Exists(opened))
            throw new Exception("Linux 重查版本结果或 DEB 缓存清理时机错误");
        Click(later);
        Click(Get<Button>("AltButton"));
        Console.WriteLine("通过  Linux 启动和手动更新、下载取消、校验拦截、DEB 交接与手动安装路径");
    }
}

using System.ComponentModel;
using System.Diagnostics;
using CIM.Desktop;

namespace CIM.Tests;

public static class StartupTests
{
    internal sealed class MemoryStore : IStartupStore
    {
        private string? _command;
        public bool ReadOnly { get; set; }
        public bool? Preference { get; private set; }
        public void SavePreference(bool enabled) => Preference = enabled;
        public string? Command
        {
            get => _command;
            set => _command = ReadOnly ? throw new UnauthorizedAccessException() : value;
        }
    }

    public static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "局域网 测试", "CIM.Desktop.exe");
        var store = new MemoryStore();
        var first = new WindowsStartup(store, path);
        first.Initialize();
        Check(first.Enabled && store.Preference == true && store.Command == $"\"{path}\" --startup", "首次登录设置");
        Check(WindowsStartup.IsLoginLaunch(["--startup"]) && !WindowsStartup.IsLoginLaunch([]) &&
            !WindowsStartup.IsLoginLaunch(["--startup", "other"]), "快捷方式与自启区分");

        first.SetEnabled(false);
        var restarted = new WindowsStartup(store, path);
        restarted.Initialize();
        Check(!restarted.Enabled && store.Preference == false && store.Command == null, "关闭后重启");
        restarted.SetEnabled(true);
        var moved = Path.Combine(Path.GetTempPath(), "新位置", "CIM.Desktop.exe");
        new WindowsStartup(store, moved).Initialize();
        Check(store.Command == $"\"{moved}\" --startup", "升级后安装目录变更");
        store.Command = null;
        new WindowsStartup(store, moved).Initialize();
        Check(store.Command == $"\"{moved}\" --startup", "重装后恢复偏好");
        store.ReadOnly = true;
        new WindowsStartup(store, moved).Initialize(); // an unchanged entry needs no write
        ExpectFailure(() => new WindowsStartup(store, moved).SetEnabled(false), "权限");
        Check(store.Preference == true && store.Command != null, "权限不足时原值保留");
        var unrelated = new MemoryStore { Command = "unrelated.exe" };
        ExpectFailure(() => new WindowsStartup(unrelated, path).Initialize(), "同名");
        Check(unrelated.Command == "unrelated.exe", "保留其他应用启动项");

        if (!OperatingSystem.IsWindows()) return;
        var invitation = Path.ChangeExtension(path, ".msrcIncident");
        var calls = 0;
        Assistance.Launch(invitation, start =>
        {
            calls++;
            Check(start.UseShellExecute && start.WindowStyle == ProcessWindowStyle.Normal &&
                start.FileName == Path.Combine(Environment.SystemDirectory, "msra.exe") &&
                start.WorkingDirectory == Environment.SystemDirectory &&
                start.ArgumentList.SequenceEqual(["/openfile", invitation]), "系统协助路径与参数");
            if (calls == 1)
            {
                Check(string.IsNullOrEmpty(start.Verb), "默认由系统按需授权");
                throw new Win32Exception(740);
            }
            Check(start.Verb == "runas", "仅在需要时提示授权");
        });
        Check(calls == 2, "仅重试一次");
        calls = 0;
        ExpectFailure(() => Assistance.Launch(null, start =>
        {
            calls++;
            Check(start.ArgumentList.Count == 0, "无邀请时只打开系统向导");
            throw new Win32Exception(1223);
        }), "已取消");
        Check(calls == 1, "用户取消后禁止重试");
    }

    private static void ExpectFailure(Action action, string reason)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(reason)) { return; }
        throw new Exception("预期提示：" + reason);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

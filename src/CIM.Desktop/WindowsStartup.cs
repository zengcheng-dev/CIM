using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace CIM.Desktop;

internal interface IStartupStore
{
    bool? Preference { get; }
    void SavePreference(bool enabled);
    string? Command { get; set; }
}

[SupportedOSPlatform("windows")]
internal sealed class CurrentUserStartupStore : IStartupStore
{
    private const string Settings = @"Software\CIM\Desktop";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public bool? Preference
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Settings);
            return key?.GetValue("StartupEnabled") is int state ? state == 1 : null;
        }
    }

    public void SavePreference(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Settings);
        key.SetValue("StartupEnabled", enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    public string? Command
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            return key?.GetValue("CIM", null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Run);
            if (value == null) key.DeleteValue("CIM", throwOnMissingValue: false);
            else key.SetValue("CIM", value, RegistryValueKind.String);
        }
    }
}

internal sealed class WindowsStartup(IStartupStore store, string executable)
{
    private const string Argument = "--startup";
    public static bool IsLoginLaunch(string[]? args) => args is [Argument];
    public bool Enabled { get; private set; }

    public void Initialize() => Apply(null);
    public void SetEnabled(bool enabled) => Apply(enabled);

    private void Apply(bool? choice)
    {
        try
        {
            var preference = store.Preference;
            var enable = choice ?? preference ?? true;
            var current = store.Command;
            var desired = $"\"{executable}\" {Argument}";
            var owned = current != null && current.StartsWith('"') &&
                current.EndsWith($"{Path.DirectorySeparatorChar}CIM.Desktop.exe\" {Argument}", StringComparison.OrdinalIgnoreCase) &&
                current.Count(c => c == '"') == 2;
            Enabled = string.Equals(current, desired, StringComparison.OrdinalIgnoreCase);
            if (enable && !Enabled)
            {
                if (current != null && !owned)
                    throw new InvalidOperationException("Windows 中已有同名启动项，无法为 CIM 开启自动启动。");
                if (!Path.IsPathFullyQualified(executable) || executable.Contains('"') || desired.Length > 260)
                    throw new InvalidOperationException("安装路径无效或过长，无法为 CIM 开启自动启动。");
                store.Command = desired;
                Enabled = true;
            }
            else if (!enable && owned)
            {
                store.Command = null;
                Enabled = false;
            }
            // Keep the choice across uninstall/reinstall, independently of the removable Run entry.
            if (preference != enable) store.SavePreference(enable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("无法保存开机自启动设置，请检查当前账户的 Windows 启动应用权限。", ex);
        }
    }
}

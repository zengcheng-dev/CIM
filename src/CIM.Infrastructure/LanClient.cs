using CIM.Core;

namespace CIM.Infrastructure;

public static class LanClient
{
    public static ChatNode Create(string directory, int discoveryPort = 45873, int tcpPort = 0, DeviceKind? device = null)
    {
        var store = new ChatStore(directory);
        try
        {
            var local = device ?? DetectDevice();
            var transport = new Transport(directory, tcpPort);
            return new ChatNode(store, transport,
                (id, name, port) => new Discovery(id, name, port, discoveryPort, local));
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public static DeviceKind AndroidDevice(int smallestScreenWidthDp) =>
        smallestScreenWidthDp >= 600 ? DeviceKind.AndroidTablet : DeviceKind.AndroidPhone;

    internal static DeviceKind DetectDevice()
    {
        if (OperatingSystem.IsWindows()) return DeviceKind.Windows;
        if (OperatingSystem.IsMacOS()) return DeviceKind.Mac;
        if (OperatingSystem.IsAndroid()) return DeviceKind.AndroidPhone;
        if (!OperatingSystem.IsLinux()) return DeviceKind.Unknown;
        try { return LinuxDevice(File.ReadLines("/etc/os-release")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DeviceKind.Linux; }
    }

    internal static DeviceKind LinuxDevice(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            int split = line.IndexOf('=');
            if (split <= 0) continue;
            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim().Trim('"', '\'');
            if (key == "ID" && value.Equals("kylin", StringComparison.OrdinalIgnoreCase) ||
                key is "NAME" or "PRETTY_NAME" &&
                (value.StartsWith("Kylin Linux", StringComparison.OrdinalIgnoreCase) ||
                 value.StartsWith("银河麒麟", StringComparison.Ordinal)))
                return DeviceKind.Kylin;
        }
        return DeviceKind.Linux;
    }
}

using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CIM.Core;

namespace CIM.Desktop;

internal static class Assistance
{
    private static string ProgramPath => Path.Combine(Environment.SystemDirectory, "msra.exe");
    public static bool Available { get; } = OperatingSystem.IsWindows() && File.Exists(ProgramPath);
    public static bool IsInvitation(string name) =>
        string.Equals(Path.GetExtension(name), ".msrcIncident", StringComparison.OrdinalIgnoreCase);

    public static void Validate(string path)
    {
        var file = new FileInfo(path);
        if (!IsInvitation(file.Name) || !file.Exists || file.Length is <= 0 or > 131072)
            throw new InvalidDataException("请选择 Windows 远程协助保存的有效邀请文件。");
    }

    public static void Show(string? invitation = null)
    {
        if (!Available) throw new InvalidOperationException("此电脑未安装 Windows 远程协助。");
        if (invitation != null) Validate(invitation);
        Launch(invitation, static start => Process.Start(start)?.Dispose());
    }

    internal static void Launch(string? invitation, Action<ProcessStartInfo> open)
    {
        var start = new ProcessStartInfo(ProgramPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.SystemDirectory,
            WindowStyle = ProcessWindowStyle.Normal
        };
        if (invitation != null)
        {
            start.ArgumentList.Add("/openfile");
            start.ArgumentList.Add(Path.GetFullPath(invitation));
        }
        try
        {
            try { open(start); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
            {
                // Only the interactive Windows wizard can request elevation. CIM stays unelevated.
                start.Verb = "runas";
                open(start);
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(ex.NativeErrorCode switch
            {
                1223 => "已取消 Windows 远程协助授权，未发起连接。",
                2 or 3 => "找不到 Windows 远程协助，请检查系统组件。",
                5 or 740 => "Windows 未授予远程协助所需的权限，请联系管理员。",
                1260 => "系统策略已禁用 Windows 远程协助，请联系管理员。",
                _ => $"无法打开 Windows 远程协助（错误代码 {ex.NativeErrorCode}）。"
            }, ex);
        }
    }
}

public partial class MainWindow
{
    private bool TrustedPeer(string room) => room != ChatNode.Lobby && !ChatNode.IsGroup(room)
        && _node.Online.ContainsKey(room) && _node.GetContact(room).Relation == Relationship.Friend;

    private void OpenAssistance(object? sender, RoutedEventArgs e)
    {
        var peer = _room;
        var name = RoomName.Text;
        if (!TrustedPeer(peer)) { ShowNotice("远程协助需要双方互为好友且在线。"); return; }
        Dialog("远程协助", $"邀请「{name}」协助这台电脑时，请在 Windows 远程协助窗口中选择“邀请信任的人帮助你”，将邀请另存为文件。\n\n要帮助对方，可请对方通过同一入口发起邀请。只有被协助者确认后才允许查看或控制，可随时在系统窗口中停止。",
            "打开远程协助", () =>
            {
                if (peer != _room || !TrustedPeer(peer)) { ShowNotice("好友已离线或会话已变化。"); return; }
                Assistance.Show();
                Dialog("发送协助邀请", $"请保持系统协助窗口打开，选择刚保存的邀请发送给「{name}」。核对好友身份后，请通过电话另行告知临时密码。", "选择邀请文件", () => PickInvitation(peer));
            }, alt: "请对方邀请我", alternative: () =>
            {
                Draft.Text = (Draft.Text ?? "") + "请点击聊天框上方的「远程协助」，发给我一份 Windows 远程协助邀请。";
                Draft.CaretIndex = Draft.Text.Length;
            });
    }

    private async void PickInvitation(string peer)
    {
        try
        {
            using var picker = BeginFilePicker();
            var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择远程协助邀请",
                FileTypeFilter = [new FilePickerFileType("Windows 远程协助") { Patterns = ["*.msrcIncident"] }]
            });
            if (items.Count == 0) return;
            var path = items[0].TryGetLocalPath() ?? throw new IOException("请选择本机保存的邀请文件。");
            Assistance.Validate(path);
            if (!TrustedPeer(peer) || peer != _room) throw new InvalidOperationException("好友已离线或会话已变化。");
            Dialog("确认发送邀请", $"仅发送给好友「{RoomName.Text}」。邀请文件会和其他附件一样保存在双方本机。", "发送邀请",
                () => { if (TrustedPeer(peer)) SendInvitation(peer, path); else ShowNotice("好友已离线。"); });
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private void AcceptAssistance(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessage { LocalPath: { } path } msg } ||
            msg.Room != msg.SenderId || msg.Room != _room || !TrustedPeer(msg.Room) ||
            !Path.GetFullPath(path).StartsWith(Path.GetFullPath(_node.FilesDirectory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            ShowNotice("仅可打开在线好友在当前私聊中发来的本机邀请。");
            return;
        }
        Dialog("协助好友", $"请先核对「{RoomName.Text}」的身份，再在 Windows 远程协助窗口中输入对方提供的临时密码。连接后可以请求控制，需对方另行同意。", "打开邀请",
            () => { if (msg.Room == _room && TrustedPeer(msg.Room)) Assistance.Show(path); else ShowNotice("好友已离线或会话已变化。"); });
    }
}

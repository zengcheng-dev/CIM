using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CIM.Core;

namespace CIM.Desktop;

internal static class Display
{
    public static string Summary(ChatMessage message)
    {
        var name = message.FileName;
        if (name == null) return message.Text.ReplaceLineEndings(" ");
        if (PictureDecoder.IsPicture(name)) return "[图片]";
        if (VideoPreviewWindow.IsVideoName(name)) return "[视频]";
        if (AudioBubble.IsAudioName(name)) return "[音频] " + name;
        return "[文件] " + name;
    }

    private static readonly IBrush[] Palette =
    [
        Brush.Parse("#BEE6E2"), Brush.Parse("#BCD9FC"), Brush.Parse("#FCE0B5"), Brush.Parse("#D6CAFA"),
        Brush.Parse("#FFD1CA"), Brush.Parse("#BDDCE5"), Brush.Parse("#CBDEF5"), Brush.Parse("#FFC9DF")
    ];

    private static readonly ConditionalWeakTable<Bitmap, ImageBrush> Photos = new();

    public static IBrush Avatar(string id, Bitmap? photo = null) => photo != null
        ? Photos.GetValue(photo, static image => new ImageBrush(image) { Stretch = Stretch.UniformToFill })
        : ChatNode.IsGroup(id) ? Brush.Parse("#6369DD") :
        id.Length < 2 || !byte.TryParse(id.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
        ? Brush.Parse("#317BFB") : Palette[key % Palette.Length];

    public static string Initial(string name, Bitmap? photo = null) =>
        photo != null || name.Length == 0 ? "" : StringInfo.GetNextTextElement(name).ToUpperInvariant();

    public static string When(DateTimeOffset time, bool compact = false)
    {
        var local = time.LocalDateTime;
        if (local.Date == DateTime.Today) return local.ToString("HH:mm");
        if (local.Date == DateTime.Today.AddDays(-1)) return compact ? "昨天" : "昨天 " + local.ToString("HH:mm");
        return local.ToString(compact ? "MM/dd" : "yyyy-MM-dd HH:mm");
    }

    public static string FileSize(long length) => length switch
    {
        >= 1073741824 => $"{length / 1073741824d:0.##} GB",
        >= 1048576 => $"{length / 1048576d:0.##} MB",
        >= 1024 => $"{length / 1024d:0.#} KB",
        _ => $"{length} B"
    };
}

public sealed record PersonRow(string Section, string Id = "", string Name = "", string Summary = "",
    string Time = "", bool Online = false, bool Current = false, int Count = 0, bool Live = false, Bitmap? Photo = null,
    bool Pinned = false, DeviceKind Device = DeviceKind.Unknown)
{
    public bool HasDevice => Device != DeviceKind.Unknown;
    public string DeviceLabel => Device.Label();
    public Glyph DeviceIcon => Device switch
    {
        DeviceKind.AndroidPhone => Glyph.Phone,
        DeviceKind.AndroidTablet => Glyph.Tablet,
        _ => Glyph.Computer
    };
    private static readonly IBrush UnreadColor = Brush.Parse("#FF5966");
    public IBrush UnreadBrush => UnreadColor;
    public bool Heading => Section.Length > 0;
    public bool IsLobby => Id == ChatNode.Lobby;
    public bool IsGroup => ChatNode.IsGroup(Id);
    public bool IsPerson => !Heading && !IsGroup && !IsLobby;
    public IBrush SummaryColor => Brush.Parse(Live ? "#1466DA" : "#717987");
    public IBrush Avatar => Display.Avatar(Id, Photo);
    public string Initial => Display.Initial(Name, Photo);
    public bool HasUnread => Count > 0;
    public string Unread => Count > 99 ? "99+" : Count.ToString();
}

public sealed class Bubble(ChatMessage message, bool mine, FileReceiveUpdate? transfer = null) : INotifyPropertyChanged
{
    private string _name = message.SenderName;
    private Bitmap? _photo;
    public ChatMessage Message { get; private set; } = message;
    public bool Mine { get; } = mine;
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Located
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Located)));
        }
    }

    // A receipt changes the caption, not the attachment or the text. Keep the
    // mounted control and its decoder. A newly saved file still needs a new template.
    internal bool TryRefresh(ChatMessage current)
    {
        if (Message == current) return true;
        if (Message with { Delivery = current.Delivery } != current) return false;
        Message = current;
        PropertyChanged?.Invoke(this, new(nameof(Message)));
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
        PropertyChanged?.Invoke(this, new(nameof(DetailColor)));
        return true;
    }

    public void UpdateTransfer(FileReceiveUpdate value)
    {
        if (transfer == value) return;
        var stateChanged = transfer?.State != value.State;
        transfer = value;
        PropertyChanged?.Invoke(this, new(stateChanged ? null : nameof(Percent)));
        if (!stateChanged) PropertyChanged?.Invoke(this, new(nameof(Size)));
    }

    internal void ShowSender(ChatNode node)
    {
        var name = node.DisplayName(Message.SenderId, Message.SenderName);
        var photo = AvatarImages.Get(node, Message.SenderId);
        if (name == _name && photo == _photo) return;
        _name = name;
        _photo = photo;
        PropertyChanged?.Invoke(this, new(nameof(Caption)));
        PropertyChanged?.Invoke(this, new(nameof(Initial)));
        PropertyChanged?.Invoke(this, new(nameof(Avatar)));
    }

    public int AvatarColumn => Mine ? 2 : 0;
    public string Initial => Display.Initial(_name, _photo);
    public IBrush Avatar => Display.Avatar(Message.SenderId, _photo);
    public HorizontalAlignment Align => Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    public string Caption => Mine ? "我" : _name;
    public CornerRadius Corners => Mine ? new(15, 6, 15, 15) : new(6, 15, 15, 15);
    public IBrush Background => HasPreview ? Brushes.Transparent : Mine ? Brush.Parse("#DCEBFF") : Brushes.White;
    public Thickness Padding => IsAudio ? new(8, 4) : File ? new(0) : new(14, 10);
    public bool File => Message.FileName != null;
    public bool Busy => transfer?.State is FileReceiveState.Queued or FileReceiveState.Receiving;
    public bool CanRetry => File && !Mine && !Archived && !Busy;
    public bool CanCancel => Busy || transfer?.State == FileReceiveState.Waiting;
    public string RetryText => transfer == null ? "重新下载" : "重试";
    public int Percent => transfer?.Percent ?? 0;
    public string? TransferError => transfer?.Error != null && Message.FileName is { } name &&
        PictureDecoder.IsPicture(name) ? "图片接收中断，请检查网络和保存位置后右键重试。" : transfer?.Error;
    public bool Archived => File && Message.LocalPath != null;
    public bool IsAudio => Archived && AudioBubble.IsSupported && AudioBubble.IsAudioName(Message.FileName!);
    public bool IsVideo => Archived && VideoPreviewWindow.IsSupported && VideoPreviewWindow.IsVideoName(Message.FileName!);
    public bool HasPreview => Archived && (IsVideo || PictureDecoder.IsPicture(Message.FileName!));
    public bool ShowFileCard => File && !HasPreview && !IsAudio;
    public string FileLabel => Message.FileName is { } name && PictureDecoder.IsPicture(name) ? "图片" : Message.FileName ?? "";
    public string PreviewHint => IsVideo ? "点击播放视频" : "点击查看大图";
    public bool CanOpen => Archived && ShowFileCard && AttachmentOpener.Supports(Message.FileName!, Message.LocalPath!);
    public string FileHint => !Archived ? "右键查看下载选项" :
        CanOpen ? "点击打开文件" : "右键打开所在文件夹";
    public string Size => Display.FileSize(Message.Size) + (transfer?.State switch
    {
        FileReceiveState.Queued => "  ·  等待自动下载",
        FileReceiveState.Waiting => "  ·  等待对方上线",
        FileReceiveState.Receiving when transfer.BytesPerSecond > 0 =>
            $"  ·  {Percent}%  ·  {Display.FileSize(transfer.BytesPerSecond)}/s",
        FileReceiveState.Receiving => $"  ·  自动下载中 {Percent}%",
        FileReceiveState.Failed => "  ·  接收失败",
        FileReceiveState.Cancelled => "  ·  已取消",
        _ => ""
    });
    private string Status => Message.Delivery.State switch
    {
        DeliveryState.Sending => "发送中",
        DeliveryState.Delivered when Message.Room == ChatNode.Lobby || ChatNode.IsGroup(Message.Room) =>
            $"已送达 {Message.Delivery.Reached}/{Message.Delivery.Total} 人",
        DeliveryState.Delivered => "已送达",
        DeliveryState.Failed => "发送失败",
        DeliveryState.Saved => "已保存",
        DeliveryState.Unconfirmed => "未确认送达",
        _ => ""
    };
    public string Detail => Display.When(Message.Time) + (Status.Length == 0 ? "" : "  ·  " + Status);
    public IBrush DetailColor => Brush.Parse(Message.Delivery.State == DeliveryState.Failed ||
        transfer?.State == FileReceiveState.Failed ? "#B53C44" : "#717987");
}

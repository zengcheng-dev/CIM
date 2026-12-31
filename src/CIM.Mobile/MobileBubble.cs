using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using CIM.Core;

namespace CIM.Mobile;

internal sealed class MobileBubble : Grid
{
    private static readonly IBrush[] Colors =
    [
        Brush.Parse("#BEE6E2"), Brush.Parse("#BCD9FC"), Brush.Parse("#FCE0B5"), Brush.Parse("#D6CAFA"),
        Brush.Parse("#FFD1CA"), Brush.Parse("#BDDCE5"), Brush.Parse("#CBDEF5"), Brush.Parse("#FFC9DF")
    ];
    private static readonly IBrush Muted = Brush.Parse("#697A93");
    private static readonly IBrush Failed = Brush.Parse("#BA3649");
    private static readonly IBrush Ink = Brush.Parse("#182A48");
    private static readonly IBrush Self = Brush.Parse("#DCEBFF");
    private static readonly IBrush Link = Brush.Parse("#105BCB");
    private TextBlock? _fileInfo;
    private ProgressBar? _progress;
    private readonly TextBlock _detail;
    private readonly Border _portrait;
    private readonly TextBlock? _sender;
    private byte[]? _photo;
    private string? _displayName;
    public ChatMessage Message { get; private set; }

    public MobileBubble(ChatNode node, ChatMessage message, bool mine, FileReceiveUpdate? state,
        Action<ChatMessage, Button> open, Action<ChatMessage, MessageLink?>? share, Action<Uri>? openLink)
    {
        Message = message;
        ColumnDefinitions = new("42,*,42");
        var side = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _portrait = new Border
        {
            Name = "MessageAvatar",
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = side,
            Width = 34, Height = 34, CornerRadius = new(11)
        };
        SetColumn(_portrait, mine ? 2 : 0);
        Children.Add(_portrait);

        var stack = new StackPanel { Spacing = 4, MaxWidth = 510, HorizontalAlignment = side };
        bool multi = message.Room == ChatNode.Lobby || ChatNode.IsGroup(message.Room);
        if (!mine && multi)
            stack.Children.Add(_sender = new TextBlock { Foreground = Muted, FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis });
        RefreshPerson(node);
        var bubble = new Border
        {
            HorizontalAlignment = side, ClipToBounds = true,
            CornerRadius = mine ? new(16, 5, 16, 16) : new(5, 16, 16, 16),
            Background = mine ? Self : Brushes.White
        };
        var held = false;
        MessageLink? pressed = null;
        IReadOnlyList<MessageLink>? links = null;
        MessageLink? LinkAt(Point position)
        {
            if (links == null || bubble.Child is not TextBlock text || !new Rect(text.Bounds.Size).Contains(position))
                return null;
            var layout = text.TextLayout;
            var index = layout.HitTestPoint(position).CharacterHit.FirstCharacterIndex;
            // IsInside can be false on later wrapped lines with a custom LineHeight.
            // Check the actual glyph bounds to avoid opening a link from blank space.
            foreach (var link in links)
                if (index >= link.Start && index < link.Start + link.Length &&
                    layout.HitTestTextPosition(index).Contains(position)) return link;
            return null;
        }
        Gestures.SetIsHoldingEnabled(bubble, true);
        bubble.Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            e.Handled = held = true;
            share?.Invoke(Message, pressed);
        };
        // Observe the initial hit without capturing or handling the pointer. The surrounding
        // ScrollViewer and Avalonia's tap recognizer still own the scroll/tap distinction.
        bubble.AddHandler(PointerPressedEvent, (_, e) =>
        {
            held = false;
            pressed = links != null ? LinkAt(e.GetPosition(bubble.Child)) : null;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        bubble.ContextRequested += (_, e) =>
        {
            if (!held) share?.Invoke(Message, pressed);
            held = true;
            e.Handled = true;
        };
        if (message.FileName is { } name)
        {
            bool picture = IsImage(name);
            var attachment = new Button
            {
                Name = "Attachment", Padding = new(0), BorderThickness = new(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent, CornerRadius = bubble.CornerRadius, MinHeight = 44
            };
            AutomationProperties.SetName(attachment, picture ? "图片" : name);
            Gestures.SetIsHoldingEnabled(attachment, true);
            attachment.Content = picture && message.LocalPath is { } path
                ? new MobileBubblePreview(path) : FileCard(picture ? "图片" : name, picture);
            attachment.Click += (_, _) => { if (!held) open(Message, attachment); };
            bubble.Child = attachment;
        }
        else
        {
            bubble.Padding = new(13, 10);
            var text = new TextBlock
            {
                FontSize = 16, TextWrapping = TextWrapping.Wrap,
                Foreground = Ink, LineHeight = 23
            };
            bubble.Child = text;
            var found = MessageLinks.Find(message.Text);
            if (found.Count == 0) text.Text = message.Text;
            else
            {
                text.Name = "LinkedText";
                links = found;
                int offset = 0;
                foreach (var link in found)
                {
                    if (link.Start > offset) text.Inlines!.Add(new Run(message.Text[offset..link.Start]));
                    text.Inlines!.Add(new Run(message.Text.Substring(link.Start, link.Length))
                    {
                        Foreground = Link, TextDecorations = TextDecorations.Underline
                    });
                    offset = link.Start + link.Length;
                }
                if (offset < message.Text.Length) text.Inlines!.Add(new Run(message.Text[offset..]));
                text.Tapped += (_, e) =>
                {
                    if (held || pressed is not { } target || LinkAt(e.GetPosition(text)) != target) return;
                    e.Handled = true;
                    pressed = null;
                    openLink?.Invoke(target.Uri);
                };
            }
        }
        stack.Children.Add(bubble);
        stack.Children.Add(_detail = new TextBlock
        {
            Text = Detail(message, multi), Foreground = message.Delivery.State == DeliveryState.Failed ? Failed : Muted,
            FontSize = 11, HorizontalAlignment = side, TextTrimming = TextTrimming.CharacterEllipsis
        });
        SetColumn(stack, 1);
        Children.Add(stack);
        UpdateTransfer(state);
    }

    internal void RefreshPerson(ChatNode node)
    {
        var id = Message.SenderId;
        var photo = node.Avatar(id);
        var title = node.DisplayName(id, id == node.Id ? node.Name : Message.SenderName);
        if (_photo == photo && title == _displayName) return;
        _photo = photo;
        _displayName = title;
        if (_sender != null) _sender.Text = title;
        if (photo != null && AvatarImages.Get(node, id) is { } image)
        {
            _portrait.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            _portrait.Child = null;
            return;
        }
        _portrait.Background = id == node.Id ? Colors[1] : AvatarColor(id);
        _portrait.Child = new TextBlock
        {
            Text = StringInfo.GetNextTextElement(title).ToUpperInvariant(), FontSize = 15,
            Foreground = Ink, FontWeight = MobileFont.Emphasis,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
    }

    public bool UpdateMessage(ChatMessage next)
    {
        if (Message == next) return true;
        // A delivery receipt changes only the label. Keep the current thumbnail and
        // its decoding job alive rather than tearing down the whole bubble.
        if (Message with { Delivery = next.Delivery } != next) return false;
        Message = next;
        _detail.Text = Detail(next, next.Room == ChatNode.Lobby || ChatNode.IsGroup(next.Room));
        _detail.Foreground = next.Delivery.State == DeliveryState.Failed ? Failed : Muted;
        return true;
    }

    internal static bool IsImage(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".heif";

    internal static IBrush AvatarColor(string id) => id.Length >= 2 &&
        byte.TryParse(id.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var color)
        ? Colors[color % Colors.Length] : Colors[1];

    private Grid FileCard(string label, bool picture)
    {
        var icon = picture ? "image" : Path.GetExtension(label).ToLowerInvariant() is
            ".mp4" or ".mov" or ".avi" or ".webm" or ".mkv" or ".m4v" ? "video" : "file";
        var card = new Grid { ColumnDefinitions = new("40,*"), MinWidth = 144, MaxWidth = 240, Margin = new(12, 11) };
        card.Children.Add(new Border
        {
            Width = 32, Height = 38, CornerRadius = new(9), HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brush.Parse("#EDF4FF"), Child = MobileIcon.Make(icon, 21, "#2169F5")
        });
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = MobileFont.Emphasis,
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Ink });
        _fileInfo = new TextBlock { FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
        _progress = new ProgressBar
        {
            Height = 3, Minimum = 0, Maximum = 100, IsVisible = false,
            Foreground = Brush.Parse("#2169F5"), Background = Brush.Parse("#C3D9F6")
        };
        labels.Children.Add(_fileInfo);
        labels.Children.Add(_progress);
        SetColumn(labels, 1);
        card.Children.Add(labels);
        return card;
    }

    public void UpdateTransfer(FileReceiveUpdate? update)
    {
        if (_fileInfo == null || _progress == null) return;
        _fileInfo.Text = SizeOf(Message.Size) + (update?.State switch
        {
            FileReceiveState.Queued => "  ·  等待下载",
            FileReceiveState.Waiting => "  ·  等待对方上线",
            FileReceiveState.Receiving when update.BytesPerSecond > 0 =>
                $"  ·  {update.Percent}%  ·  {SizeOf(update.BytesPerSecond)}/s",
            FileReceiveState.Receiving => $"  ·  下载中 {update.Percent}%",
            FileReceiveState.Cancelled => "  ·  已取消，点按重试",
            FileReceiveState.Failed => "  ·  失败，点按重试",
            _ => Message.LocalPath == null ? "  ·  点按下载" : ""
        });
        _fileInfo.Foreground = update?.State == FileReceiveState.Failed ? Failed : Muted;
        _progress.IsVisible = update?.State == FileReceiveState.Receiving;
        _progress.Value = update?.Percent ?? 0;
    }

    internal static string SizeOf(long size) => size switch
    {
        >= 1073741824 => $"{size / 1073741824d:0.##} GB",
        >= 1048576 => $"{size / 1048576d:0.##} MB",
        >= 1024 => $"{size / 1024d:0.#} KB",
        _ => $"{size} B"
    };

    private static string Detail(ChatMessage message, bool multi)
    {
        var local = message.Time.LocalDateTime;
        var stamp = local.Date == DateTime.Today ? local.ToString("HH:mm") :
            local.Date == DateTime.Today.AddDays(-1) ? $"昨天 {local:HH:mm}" : local.ToString("MM/dd HH:mm");
        return stamp + (message.Delivery.State switch
        {
            DeliveryState.Sending => "  ·  发送中",
            DeliveryState.Delivered when multi => $"  ·  已送达 {message.Delivery.Reached}/{message.Delivery.Total} 人",
            DeliveryState.Delivered => "  ·  已送达",
            DeliveryState.Failed => "  ·  发送失败",
            DeliveryState.Saved => "  ·  已保存",
            DeliveryState.Unconfirmed => "  ·  未确认送达",
            _ => ""
        });
    }
}

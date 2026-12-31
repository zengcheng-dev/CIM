using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace CIM.Desktop;

public partial class MainWindow
{
    private string _remarkPeer = "";
    private int _avatarEdit;
    private bool _avatarChanged;
    private byte[]? _avatarDraft;
    private Bitmap? _avatarPreviewBitmap;

    private void EditContactRemark(object? sender, RoutedEventArgs e)
    {
        var nickname = _node.Online.GetValueOrDefault(_remarkPeer)?.Name ?? _node.GetContact(_remarkPeer).Name;
        Dialog("设置备注", $"{nickname}  ·  {_remarkPeer[..8]}\n备注仅在本机显示。留空并保存即可清除。", "保存", null);
        RemarkEditor.IsVisible = true;
        EditRemark.Text = _node.Remark(_remarkPeer);
        EditRemark.Focus();
        EditRemark.SelectAll();
    }

    private void ClearRemarkText(object? sender, RoutedEventArgs e)
    {
        EditRemark.Text = "";
        EditRemark.Focus();
    }

    private void BeginAvatarEdit()
    {
        _avatarDraft = _node.Avatar(_node.Id);
        ShowAvatarPreview(AvatarImages.Get(_node, _node.Id));
    }

    private void EndAvatarEdit()
    {
        // Ignore a file picker or decode completing after cancel, close or a new edit.
        _avatarEdit++;
        AvatarPreview.Background = null;
        _avatarPreviewBitmap?.Dispose();
        _avatarPreviewBitmap = null;
        _avatarDraft = null;
        _avatarChanged = false;
        SetAvatarBusy(false);
    }

    private void ShowAvatarPreview(Bitmap? photo)
    {
        AvatarPreview.Background = Display.Avatar(_node.Id, photo);
        AvatarInitial.Text = Display.Initial(EditName.Text?.Trim() ?? "", photo);
        PickAvatar.Content = _avatarDraft == null ? "选择头像" : "更换头像";
        RemoveAvatar.IsVisible = _avatarDraft != null;
    }

    private void PreviewNickname(object? sender, Avalonia.Controls.TextChangedEventArgs e)
    {
        if (_avatarDraft == null) AvatarInitial.Text = Display.Initial(EditName.Text?.Trim() ?? "");
    }

    private void SetAvatarBusy(bool busy) =>
        ConfirmButton.IsEnabled = PickAvatar.IsEnabled = RemoveAvatar.IsEnabled = !busy;

    private async void ChooseAvatar(object? sender, RoutedEventArgs e)
    {
        var edit = _avatarEdit;
        using var picker = BeginFilePicker();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择头像", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("图片") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp", "*.gif", "*.bmp"] }]
            });
            if (edit != _avatarEdit || files.Count == 0) return;
            if (files[0].TryGetLocalPath() is not { } path) throw new IOException("请选择本机图片。");
            await PreviewAvatarAsync(path);
        }
        catch (Exception ex) { if (edit == _avatarEdit) ShowNotice(ex.Message); }
    }

    internal async Task PreviewAvatarAsync(string path)
    {
        var edit = _avatarEdit;
        SetAvatarBusy(true);
        try
        {
            var jpeg = await AvatarImages.PrepareAsync(path);
            if (edit != _avatarEdit) return;
            var photo = AvatarImages.Decode(jpeg) ?? throw new InvalidOperationException("无法预览头像，请换一张图片。");
            ChangeAvatarDraft(jpeg, photo);
        }
        finally { if (edit == _avatarEdit) SetAvatarBusy(false); }
    }

    private void RemoveAvatarDraft(object? sender, RoutedEventArgs e) => ChangeAvatarDraft(null, null);

    private void ChangeAvatarDraft(byte[]? jpeg, Bitmap? photo)
    {
        _avatarChanged = true;
        _avatarDraft = jpeg;
        ShowAvatarPreview(photo);
        _avatarPreviewBitmap?.Dispose();
        _avatarPreviewBitmap = photo;
    }
}

using Android.Content;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    public Task CopyTextAsync(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_activity.GetSystemService(Context.ClipboardService) is not ClipboardManager clipboard)
            throw new InvalidOperationException("系统剪贴板不可用");
        using var clip = ClipData.NewPlainText("CIM", text);
        clipboard.PrimaryClip = clip;
        return Task.CompletedTask;
    }

    public Task OpenWebLinkAsync(Uri uri)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("仅支持打开网页链接");
        using var address = Android.Net.Uri.Parse(uri.AbsoluteUri);
        using var view = new Intent(Intent.ActionView, address);
        view.AddCategory(Intent.CategoryBrowsable);
        // Resolve a generic browser instead of matching an app's domain-specific deep link.
        using var web = Android.Net.Uri.Parse(uri.Scheme + "://");
        using var browser = new Intent(Intent.ActionView, web);
        browser.AddCategory(Intent.CategoryBrowsable);
        view.Selector = browser;
        try { _activity.StartActivity(view); }
        catch (ActivityNotFoundException) { throw new InvalidOperationException("未找到浏览器，请复制链接后打开"); }
        return Task.CompletedTask;
    }
}

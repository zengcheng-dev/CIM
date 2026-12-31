using Android.App;
using Android.Content;
using Android.Webkit;
using Uri = Android.Net.Uri;

namespace CIM.Droid;

public sealed partial class AndroidFiles
{
    private const string ApkType = "application/vnd.android.package-archive";
    private const string BinaryType = "application/octet-stream";

    // Use the same associations for chat and downloaded files, even on devices
    // whose MIME registry omits e.g. WPS, OFD and archive types.
    private static string AttachmentType(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".apk" => ApkType,
            ".sh" or ".bat" or ".cmd" or ".ps1" or ".js" => "text/plain",
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" => "text/plain",
            ".csv" => "text/csv",
            ".rtf" => "application/rtf",
            ".doc" => "application/msword",
            ".xls" => "application/vnd.ms-excel",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".odt" => "application/vnd.oasis.opendocument.text",
            ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
            ".odp" => "application/vnd.oasis.opendocument.presentation",
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif",
            ".webp" => "image/webp", ".bmp" => "image/bmp", ".heic" => "image/heic", ".heif" => "image/heif",
            ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".avi" => "video/x-msvideo",
            ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".3gp" => "video/3gpp",
            ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".flac" => "audio/flac", ".wav" => "audio/wav",
            ".aac" => "audio/aac", ".ogg" or ".opus" => "audio/ogg",
            ".tif" or ".tiff" => "image/tiff", ".avif" => "image/avif",
            ".tsv" => "text/tab-separated-values", ".json" => "application/json",
            ".zip" => "application/zip", ".7z" => "application/x-7z-compressed",
            ".rar" => "application/vnd.rar", ".tar" => "application/x-tar",
            ".gz" => "application/gzip", ".bz2" => "application/x-bzip2", ".xz" => "application/x-xz",
            ".wps" => "application/vnd.ms-works", ".et" => "application/vnd.ms-excel",
            ".dps" => "application/vnd.ms-powerpoint", ".ofd" => "application/ofd",
            _ => MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext.TrimStart('.')) is { Length: > 0 } type
                && type != ApkType ? type : BinaryType
        };
    }

    // Call only on user action, with a validated FileProvider or MediaStore URI.
    // The Android installer handles source permission and confirmation itself.
    private static void OpenWithSystem(Activity activity, Uri uri, string name)
    {
        var type = AttachmentType(name);
        using var view = new Intent(Intent.ActionView);
        view.SetDataAndType(uri, type);
        view.AddFlags(ActivityFlags.GrantReadUriPermission);
        try
        {
            activity.StartActivity(view);
        }
        catch (ActivityNotFoundException)
        {
            if (type == ApkType)
                throw new InvalidOperationException("找不到系统安装器，请从文件管理器的“下载”中打开已保存的 APK。");

            // An unknown extension or a missing association should still allow
            // the user to choose a reader. Never send an APK to this fallback.
            view.SetDataAndType(uri, "*/*");
            using var chooser = Intent.CreateChooser(view, "选择打开方式");
            try { activity.StartActivity(chooser); }
            catch (ActivityNotFoundException)
            {
                throw new InvalidOperationException("未找到可打开此文件的应用。");
            }
        }
        catch (Java.Lang.SecurityException) when (type == ApkType)
        {
            throw new InvalidOperationException("系统未允许 CIM 请求安装，请在系统设置中检查“安装未知应用”权限。");
        }
    }
}

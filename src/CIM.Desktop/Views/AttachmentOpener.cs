namespace CIM.Desktop;

// Only a user click on a saved document can reach the system file association.
// Never interpret a peer-supplied string as a URI, command, or launch argument.
internal static class AttachmentOpener
{
    internal static bool Supports(string name, string path)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)) return false;
        return extension is
            ".pdf" or ".txt" or ".md" or ".csv" or ".tsv" or ".log" or ".rtf" or ".json" or
            ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or
            ".wps" or ".et" or ".dps" or ".ofd" or ".odt" or ".ods" or ".odp" or
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or
            ".dwg" or ".dxf" or ".psd" or ".tif" or ".tiff" or ".heic" or ".avif" or
            ".flac" or ".aac" or ".ogg" or ".opus" or ".wma" or ".wmv" or ".flv" or ".mpeg" or ".mpg"
            || VideoPreviewWindow.IsVideoName(name) || AudioBubble.IsAudioName(name);
    }

    internal static string Validate(string path, string name)
    {
        if (!Supports(name, path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\") ||
            path.StartsWith("//") || OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':'))
            throw new IOException("请右键打开所在文件夹并核对文件类型。");
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists || !Supports(name, file.FullName) || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("找不到原文件或文件已被替换。");
        for (var dir = file.Directory; dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持通过目录链接打开文件。");
        return file.FullName;
    }
}

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private void OpenArchive(object? sender, RoutedEventArgs e)
        => OpenLocalDirectory(_node.FilesDirectory);

    private void OpenProfileFolder(object? sender, RoutedEventArgs e)
        => OpenLocalDirectory(Path.GetDirectoryName(_node.FilesDirectory)!);

    private void OpenLocalDirectory(string directory)
    {
        try
        {
            var dir = Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(dir.FullName) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
    }

    private async void ExportFile(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatMessage { LocalPath: { } source } message } button) return;
        try
        {
            if (!File.Exists(source)) throw new IOException("找不到本机副本，请检查文件是否已移走。");
            using var picker = BeginFilePicker();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = "将本机副本另存为", SuggestedFileName = message.FileName });
            if (file == null) return;
            var destination = file.TryGetLocalPath() ?? throw new IOException("请选择本机目录。");
            if (File.Exists(destination)) throw new IOException("为保留原文件，请换一个未使用的文件名。");
            button.IsEnabled = false;
            await Task.Run(() => File.Copy(source, destination, overwrite: false));
            ShowNotice("文件已另存为 " + destination);
        }
        catch (Exception ex) { ShowNotice(ex.Message); }
        finally { button.IsEnabled = true; }
    }
}

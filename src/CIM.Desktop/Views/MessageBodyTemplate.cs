using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace CIM.Desktop;

// A message's kind is fixed for the lifetime of its Bubble. Download completion
// replaces it, while progress changes update the existing file card in place.
public sealed class MessageBodyTemplate : IDataTemplate
{
    public IDataTemplate Text { get; set; } = null!;
    public IDataTemplate Preview { get; set; } = null!;
    public IDataTemplate Audio { get; set; } = null!;
    public IDataTemplate File { get; set; } = null!;

    public bool Match(object? data) => data is Bubble;

    public Control? Build(object? data) => data switch
    {
        Bubble { File: false } => Text.Build(data),
        Bubble { HasPreview: true } => Preview.Build(data),
        Bubble { IsAudio: true } => Audio.Build(data),
        Bubble => File.Build(data),
        _ => null
    };
}

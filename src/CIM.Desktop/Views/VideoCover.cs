using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Media.Imaging;

namespace CIM.Desktop;

[SupportedOSPlatform("windows")]
internal static class VideoCover
{
    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(System.Drawing.Size size, uint flags, out nint bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bind, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint bitmap);

    public static Bitmap? Create(string path)
    {
        using var file = LocalVideo.Open(path);
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, 0, iid, out var factory) < 0) return null;
        nint bitmap = 0;
        try
        {
            const uint thumbnailOnly = 8;
            if (factory.GetImage(new(540, 540), thumbnailOnly, out bitmap) < 0 || bitmap == 0) return null;
            using var cover = System.Drawing.Image.FromHbitmap(bitmap);
            using var bytes = new MemoryStream();
            cover.Save(bytes, System.Drawing.Imaging.ImageFormat.Png);
            bytes.Position = 0;
            return new Bitmap(bytes);
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            Marshal.FinalReleaseComObject(factory);
        }
    }
}

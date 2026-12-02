using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Guixu.App.Spike;

/// <summary>列表里的一行。只保存显示需要的文本，图标按扩展名共用。</summary>
public sealed class FileRow(string path, string name, bool isFolder, long size, DateTime modified) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public string Path { get; } = path;
    public string Name { get; } = name;
    public bool IsFolder { get; } = isFolder;
    public string SizeText { get; } = isFolder ? "" : FormatSize(size);
    public string ModifiedText { get; } = modified.ToString("yyyy-MM-dd HH:mm");

    public bool IsImage => !IsFolder && System.IO.Path.GetExtension(Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp";

    /// <summary>有缩略图时用缩略图，否则用按扩展名缓存的系统图标。</summary>
    public ImageSource? Icon => _thumbnail ?? IconCache.Get(IsFolder ? "" : System.IO.Path.GetExtension(Name), IsFolder);

    public bool ThumbnailRequested { get; set; }

    public void SetThumbnail(ImageSource thumbnail)
    {
        _thumbnail = thumbnail;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string FormatSize(long size) => size switch
    {
        < 1024 => $"{size} B",
        < 1024 * 1024 => $"{size / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{size / 1048576.0:F1} MB",
        _ => $"{size / 1073741824.0:F2} GB",
    };
}

/// <summary>系统图标缓存：每种扩展名只向系统取一次，不访问磁盘上的具体文件。必须在界面线程上调用。</summary>
internal static partial class IconCache
{
    private const uint Icon = 0x100, SmallIcon = 0x1, UseFileAttributes = 0x10;
    private const uint AttributeNormal = 0x80, AttributeDirectory = 0x10;

    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static int Count => Cache.Count;

    public static ImageSource? Get(string extension, bool folder)
    {
        var key = folder ? "<folder>" : extension;
        if (!Cache.TryGetValue(key, out var source))
            Cache[key] = source = Load(folder ? "folder" : "file" + extension, folder ? AttributeDirectory : AttributeNormal);
        return source;
    }

    private static unsafe ImageSource? Load(string name, uint attributes)
    {
        var info = new ShFileInfo();
        if (SHGetFileInfo(name, attributes, ref info, (uint)sizeof(ShFileInfo), Icon | SmallIcon | UseFileAttributes) == 0 || info.IconHandle == 0)
            return null;
        try
        {
            const int size = 32;
            var pixels = new byte[size * size * 4];
            var header = new BitmapInfoHeader { Size = (uint)sizeof(BitmapInfoHeader), Width = size, Height = -size, Planes = 1, BitCount = 32 };
            var screen = GetDC(0);
            var memory = CreateCompatibleDC(screen);
            nint bits;
            var bitmap = CreateDIBSection(memory, ref header, 0, out bits, 0, 0);
            var previous = SelectObject(memory, bitmap);
            DrawIconEx(memory, 0, 0, info.IconHandle, size, size, 0, 0, 3);
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            _ = ReleaseDC(0, screen);
            var image = new WriteableBitmap(size, size);
            using (var stream = image.PixelBuffer.AsStream())
                stream.Write(pixels, 0, pixels.Length);
            image.Invalidate();
            return image;
        }
        finally
        {
            DestroyIcon(info.IconHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ShFileInfo
    {
        public nint IconHandle;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [LibraryImport("user32.dll")] private static partial nint GetDC(nint window);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateDIBSection(nint dc, ref BitmapInfoHeader header, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint handle);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint handle);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(nint dc);
}

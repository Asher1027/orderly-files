using System.Runtime.InteropServices;
using Guixu.App.Design;

namespace Guixu.App.Explorer;

/// <summary>地址栏面包屑的一节。</summary>
public sealed record Crumb(string Name, string Path)
{
    public override string ToString() => Name;
}

/// <summary>侧栏里的位置：常用文件夹和磁盘。路径从系统读取，因为用户可能已把“下载”等迁到别的盘。</summary>
public static partial class Places
{
    public sealed record Place(string Name, string Path, string Glyph);

    public sealed record Drive(string Name, string Path, long Free, long Total);

    public static List<Place> Common()
    {
        var places = new List<Place>();
        void Add(string name, string? path, string glyph)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                places.Add(new Place(name, path, glyph));
        }
        Add("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Design.Glyph.Desktop);
        Add("下载", KnownFolder(new Guid("374DE290-123F-4565-9164-39C4925E467B")), Design.Glyph.Download);
        Add("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Design.Glyph.Document);
        Add("图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Design.Glyph.Image);
        Add("音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Design.Glyph.Audio);
        Add("视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Design.Glyph.Video);
        return places;
    }

    /// <summary>已就绪的固定磁盘和移动磁盘。读卷标和容量可能慢（网络盘、休眠的移动硬盘），要在后台线程调用。</summary>
    public static List<Drive> Drives()
    {
        var drives = new List<Drive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                var letter = drive.Name.TrimEnd('\\');
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.DriveType == DriveType.Removable ? "移动磁盘" : "本地磁盘"
                    : drive.VolumeLabel;
                drives.Add(new Drive($"{label} ({letter})", drive.Name, drive.AvailableFreeSpace, drive.TotalSize));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        return drives;
    }

    /// <summary>系统给出的类型名称，例如“Microsoft Word 文档”。只按扩展名取，不读文件。</summary>
    public static unsafe string TypeName(string name, bool folder)
    {
        var info = new ShFileInfo();
        const uint TypeNameFlag = 0x400, UseFileAttributes = 0x10;
        var result = SHGetFileInfo(folder ? "folder" : name, folder ? 0x10u : 0x80u, ref info, (uint)sizeof(ShFileInfo), TypeNameFlag | UseFileAttributes);
        if (result == 0)
            return folder ? "文件夹" : "文件";
        return new string(info.TypeName);
    }

    private static string? KnownFolder(Guid id)
    {
        if (SHGetKnownFolderPath(id, 0, 0, out var pointer) != 0)
            return null;
        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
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

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}

using System.Runtime.InteropServices;

namespace Guixu.Core;

/// <summary>
/// 文件身份：卷序列号、128 位文件编号和创建时间。路径会因为改名或同盘移动而变，身份不变，
/// 收藏夹和标签都凭它在路径失效后重新找到原来的文件或文件夹。
/// </summary>
public readonly record struct FileIdentity(long Volume, long IdLow, ulong IdHigh, long Birth)
{
    public bool Known => IdLow != 0 || IdHigh != 0;

    /// <summary>取不到身份（例如网络位置）时返回 default，调用方照常记路径，只是改名后找不回来。</summary>
    public static FileIdentity Of(string path)
    {
        try
        {
            var stat = Files.Stat(path);
            return new FileIdentity(stat.Device, stat.FileId, stat.FileIdHigh, stat.BirthNs);
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            return default;
        }
    }

    /// <summary>
    /// 按文件编号在原来的盘上找（hint 是上次记下的路径，用来确定是哪个盘）。找到的必须还是同一个项目
    /// （创建时间相同、是文件还是文件夹也一样），并且不在归序回收区或 Windows 回收站里。找不到返回 null。
    /// </summary>
    public string? Locate(string hint, bool folder)
    {
        if (!Known)
            return null;
        var root = Path.GetPathRoot(hint);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return null;
        try
        {
            using var volume = Native.CreateFile(root, 0, Native.ShareAll, 0, Native.OpenExisting, Native.BackupSemantics, 0);
            if (volume.IsInvalid)
                return null;
            var id = new Native.FileIdDescriptor { Size = (uint)Marshal.SizeOf<Native.FileIdDescriptor>(), Type = 2, IdLow = unchecked((ulong)IdLow), IdHigh = IdHigh };
            using var handle = Native.OpenFileById(volume, id, Native.ReadAttributes, Native.ShareAll, 0, Native.BackupSemantics);
            if (handle.IsInvalid)
                return null;
            var found = Native.FinalPath(handle, hint);
            var stat = Files.Stat(found);
            if (stat.IsDirectory != folder || stat.Device != Volume || stat.BirthNs != Birth)
                return null;
            return InRecycle(found) ? null : found;
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            return null;
        }
    }

    public static bool InRecycle(string path)
    {
        var parts = path.Split('\\');
        return parts.Contains(RecycleArea.FolderName, StringComparer.OrdinalIgnoreCase) || parts.Contains("$Recycle.Bin", StringComparer.OrdinalIgnoreCase);
    }
}

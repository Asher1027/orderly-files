using System.Runtime.InteropServices;

namespace Guixu.Core;

/// <summary>不跟随链接读取到的文件状态。</summary>
public readonly record struct FileStat(long Size, long MtimeNs, long Device, long FileId, uint Attributes, long BirthNs = 0, ulong FileIdHigh = 0)
{
    /// <summary>
    /// 索引用的文件身份：(卷序列号, 文件编号, 创建时间)。前两项是十进制文本，与 1.4.0 的索引库一致。
    /// 改名和同盘移动不改变身份；同一路径换成另一个文件后身份不同。
    /// </summary>
    public (string Device, string Inode, long Birth) Identity =>
        (unchecked((ulong)Device).ToString(), new UInt128(FileIdHigh, unchecked((ulong)FileId)).ToString(), BirthNs);

    public bool IsDirectory => (Attributes & 0x10) != 0;
    public bool IsReparsePoint => (Attributes & 0x400) != 0;

    /// <summary>[大小, 修改时间(纳秒), 卷序列号, 文件编号]，与 1.4.0 日志中的格式一致。</summary>
    public long[] Signature => [Size, MtimeNs, Device, FileId];
}

public static class Files
{
    private const long UnixEpochFileTime = 116444736000000000;

    public static FileStat Stat(string path)
    {
        using var handle = Native.CreateFile(Native.LongPath(path), Native.ReadAttributes, Native.ShareAll, 0,
            Native.OpenExisting, Native.BackupSemantics | Native.OpenReparsePoint, 0);
        if (handle.IsInvalid)
            throw Native.Error(Marshal.GetLastPInvokeError(), path);
        if (!Native.GetFileInformationByHandle(handle, out var info))
            throw Native.Error(Marshal.GetLastPInvokeError(), path);
        var fileTime = ((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow;
        long device = info.VolumeSerialNumber;
        var fileId = unchecked((long)(((ulong)info.FileIndexHigh << 32) | info.FileIndexLow));
        ulong fileIdHigh = 0;
        var birthTime = ((long)info.CreationTimeHigh << 32) | info.CreationTimeLow;
        // 与 1.4.0 所用的 Python 3.12+ 取值一致：优先用 64 位卷序列号和扩展文件编号，
        // 文件系统不支持时退回上面的 32 位序列号。这样 1.4.0 的日志在 2.0 里可以核对和撤销。
        if (Native.GetFileInformationByHandleEx(handle, Native.FileIdInfoClass, out var extended, 24))
        {
            device = unchecked((long)extended.VolumeSerialNumber);
            fileId = unchecked((long)extended.FileIdLow);
            fileIdHigh = extended.FileIdHigh;
        }
        return new FileStat(
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            (fileTime - UnixEpochFileTime) * 100,
            device,
            fileId,
            info.FileAttributes,
            (birthTime - UnixEpochFileTime) * 100,
            fileIdHigh);
    }

    public static long[] Signature(string path) => Stat(path).Signature;

    public static bool SameSignature(long[]? left, long[]? right) =>
        left is not null && right is not null && left.AsSpan().SequenceEqual(right);

    /// <summary>普通文件：不是文件夹，也不带重解析点。路径不存在时抛出异常。</summary>
    public static bool IsRegular(string path)
    {
        var stat = Stat(path);
        return !stat.IsDirectory && !stat.IsReparsePoint;
    }

    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>文件是否正被其他进程占用（如下载器尚未写完或安装程序正在运行）。目录或不存在时返回 false。</summary>
    public static bool IsLocked(string path)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException exception) when (Errors.Win32Code(exception) is 32 or 33)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>符号链接或目录联接。</summary>
    public static bool IsLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.Exists && info.LinkTarget is not null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>扩展名（含点）。以点开头或以点结尾的名称视为没有扩展名。</summary>
    public static string Suffix(string name)
    {
        var index = name.LastIndexOf('.');
        return index <= 0 || index == name.Length - 1 ? "" : name[index..];
    }

    public static string Stem(string name) => name[..(name.Length - Suffix(name).Length)];

    /// <summary>小写、不带点的扩展名。</summary>
    public static string Extension(string name) => Suffix(name).ToLowerInvariant().TrimStart('.');

    /// <summary>系统元数据、隐藏点文件、Office 临时锁文件与未下载完临时文件，不参与自动分类与扫描。</summary>
    public static bool IsIgnoredSystemOrTemp(string name)
    {
        if (string.IsNullOrEmpty(name))
            return true;
        if (name.StartsWith('.') || name.StartsWith("~$", StringComparison.Ordinal))
            return true;
        if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ehthumbs.db", StringComparison.OrdinalIgnoreCase))
            return true;
        return Suffix(name).ToLowerInvariant() is ".tmp" or ".part" or ".crdownload" or ".opdownload" or ".partial";
    }

    public static string SkipReason(string source, IReadOnlySet<string>? allowed = null)
    {
        if (IsLink(source))
            return "文件或目录链接，未处理";
        if (!IsRegular(source))
            return "子文件夹或非普通文件，未处理";
        var name = Path.GetFileName(source);
        if (name.StartsWith('.'))
            return "隐藏名称，未处理";
        if (IsIgnoredSystemOrTemp(name))
            return "系统或临时文件，未处理";
        if (allowed is { Count: > 0 } && !allowed.Contains(Extension(name)))
            return "不符合扩展名筛选";
        return "";
    }

    /// <summary>按“名称 (2).扩展名”编号，直到不与磁盘上或本批已占用的目标重名。</summary>
    public static string FreeTarget(string directory, string name, ISet<string> reserved, out bool renamed)
    {
        var target = Path.Combine(directory, name);
        var number = 2;
        while (Exists(target) || reserved.Contains(target.ToLowerInvariant()))
        {
            target = Path.Combine(directory, $"{Stem(name)} ({number}){Suffix(name)}");
            number++;
        }
        reserved.Add(target.ToLowerInvariant());
        renamed = number > 2;
        return target;
    }
}

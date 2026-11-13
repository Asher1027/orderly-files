using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Guixu.Core;

/// <summary>核心库仅有的五个文件系统调用。窗口、外壳相关的调用不放在这里。</summary>
internal static partial class Native
{
    internal const uint ReadAttributes = 0x80;
    internal const uint ShareAll = 0x7;
    internal const uint OpenExisting = 3;
    internal const uint BackupSemantics = 0x02000000;
    internal const uint OpenReparsePoint = 0x00200000;
    internal const int ErrorNotSameDevice = 17;

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

    internal const int FileIdInfoClass = 18;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdInfo info, uint size);

    // 不带 MOVEFILE_COPY_ALLOWED 和 MOVEFILE_REPLACE_EXISTING：目标已存在或跨盘时失败，由调用方决定怎么办。
    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool MoveFileEx(string existing, string target, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    internal static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* buffer, uint length, uint flags);

    /// <summary>超过传统长度上限的本地路径加上 \\?\ 前缀。</summary>
    internal static string LongPath(string path) =>
        path.Length >= 240 && !path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + path : path;

    internal static Exception Error(int code, string path)
    {
        var message = $"{Marshal.GetPInvokeErrorMessage(code)} ({path})";
        return code switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            ErrorNotSameDevice => new CrossVolumeException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | code),
        };
    }
}

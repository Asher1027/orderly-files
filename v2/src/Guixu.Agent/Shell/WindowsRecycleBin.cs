using System.Runtime.InteropServices;
using Guixu.Core;
using Microsoft.Win32;
using Win32Registry = Microsoft.Win32.Registry;

namespace Guixu.Agent.Shell;

/// <summary>
/// Windows 回收站，经外壳的 SHFileOperation 放进去。
/// 放之前先排除系统会悄悄改成彻底删除的情况：网络位置和移动磁盘没有回收站；磁盘或组策略设成了“删除时不进回收站”；
/// 文件超过这个磁盘回收站的容量。另外带上“彻底删除前警告”标志，万一判断漏了，系统会弹窗而不是直接删。
/// </summary>
internal sealed partial class WindowsRecycleBin : ISystemRecycleBin
{
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    public string? Refusal(string path, long size)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return "网络位置没有回收站";
        DriveInfo drive;
        try
        {
            drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed)
                return "只有本机的固定磁盘有回收站";
        }
        catch (Exception exception) when (exception is ArgumentException or IOException)
        {
            return "无法确定所在的磁盘";
        }
        if (Number(Win32Registry.CurrentUser, Policies, "NoRecycleFiles") == 1 || Number(Win32Registry.LocalMachine, Policies, "NoRecycleFiles") == 1)
            return "组策略设成了删除时不进回收站";
        var volume = VolumeKey(root);
        var perVolume = volume is null ? null : $@"{BitBucket}\Volume\{volume}";
        var nuke = (perVolume is null ? null : Number(Win32Registry.CurrentUser, perVolume, "NukeOnDelete")) ?? Number(Win32Registry.CurrentUser, BitBucket, "NukeOnDelete");
        if (nuke == 1)
            return "这个磁盘设成了删除时不进回收站";
        // 容量以 MB 记；没有记录时按 Windows 的默认值估算为磁盘的 5%。
        var megabytes = (perVolume is null ? null : Number(Win32Registry.CurrentUser, perVolume, "MaxCapacity")) ?? Number(Win32Registry.CurrentUser, BitBucket, "MaxCapacity");
        long capacity;
        try
        {
            capacity = megabytes is { } mb ? mb * 1024L * 1024 : drive.TotalSize / 20;
        }
        catch (IOException)
        {
            return "无法读取磁盘容量";
        }
        return size > capacity ? $"大小超过这个磁盘回收站的容量（{capacity / 1048576:N0} MB）" : null;
    }

    public void Send(string path)
    {
        // 外壳的文件操作要在单线程套间里调用；后台服务的请求在线程池上，单开一个线程。
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SendHere(path);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw failure;
    }

    private static void SendHere(string path)
    {
        // pFrom 要以两个空字符结尾：StringToHGlobalUni 自己补一个，这里再加一个。
        var from = Marshal.StringToHGlobalUni(Path.GetFullPath(path) + "\0");
        try
        {
            var operation = new ShFileOperation
            {
                Function = 3,                                   // FO_DELETE
                From = from,
                // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING
                Flags = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x4000,
            };
            var result = SHFileOperationW(ref operation);
            if (result != 0)
                throw new IOException($"放进 Windows 回收站失败（代码 0x{result:X}）。");
            if (operation.AnyOperationsAborted != 0)
                throw new GuixuException("放进 Windows 回收站的操作被取消了。");
        }
        finally
        {
            Marshal.FreeHGlobal(from);
        }
    }

    private static int? Number(RegistryKey hive, string key, string name)
    {
        try
        {
            using var opened = hive.OpenSubKey(key);
            return opened?.GetValue(name) is int value ? value : null;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>回收站设置里每个磁盘的键名：卷的 GUID，例如 {3f2504e0-…}。</summary>
    private static unsafe string? VolumeKey(string root)
    {
        var buffer = stackalloc char[64];
        if (!GetVolumeNameForVolumeMountPointW(root.EndsWith('\\') ? root : root + "\\", buffer, 64))
            return null;
        var name = new string(buffer);   // \\?\Volume{GUID}\
        var start = name.IndexOf('{');
        var end = name.IndexOf('}');
        return start >= 0 && end > start ? name[start..(end + 1)] : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShFileOperation
    {
        public nint Window;
        public uint Function;
        public nint From;
        public nint To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHFileOperationW(ref ShFileOperation operation);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, char* volumeName, uint length);
}

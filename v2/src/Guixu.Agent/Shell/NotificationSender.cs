using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Guixu.Core;

namespace Guixu.Agent.Shell;

/// <summary>
/// 后台自动整理完成后的汇总通知。
/// 1. 先检查系统是否处于全屏独占/演示状态（游戏、投屏），全屏时暂缓不打扰；
/// 2. 确保当前用户的开始菜单里有带应用身份 Guixu.Workstation 的快捷方式（Windows 11 显示非商店通知的前提）；
/// 3. 唤起界面进程以无窗口模式发出带“撤销”和“打开位置”按钮的经典系统通知。
/// </summary>
internal static partial class NotificationSender
{
    public const string Aumid = "Guixu.Workstation";

    public static void NotifyAutoOrganized(TaskRecord record, string origin, AutomationSettings settings, string? pipeSuffix)
    {
        if (!settings.NotificationsEnabled || settings.DoNotDisturb)
            return;
        if (IsFullscreenOrBusy())
            return;
        var done = record.Items.Where(i => i.Status == OpStatus.Done && i.Target.Length > 0).ToList();
        if (done.Count == 0)
            return;
        var appExe = FindUiExecutable();
        if (appExe is null)
            return;

        // 测试沙箱（带自定义 --pipe）不改动真实用户的开始菜单，也不发桌面弹窗。
        if (!string.IsNullOrEmpty(pipeSuffix))
            return;

        EnsureStartMenuShortcut(appExe);

        var title = $"归序 · {origin}";
        var destinations = done.Select(i => Path.GetFileName(Path.GetDirectoryName(i.Target) ?? "")).Where(s => s.Length > 0).Distinct().Take(2).ToList();
        var whereText = destinations.Count > 0 ? "归入“" + string.Join("”和“", destinations) + "”" : "已完成归位";
        var body = done.Count == 1
            ? $"已把“{Path.GetFileName(done[0].Source)}”{whereText}"
            : $"已把 {done.Count} 个文件{whereText}";
        var revealTarget = done[0].Target;

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{title}\n{body}\n{record.Id}\n{revealTarget}"));
        try
        {
            using (Process.Start(new ProcessStartInfo(appExe, $"--send-toast {payload}") { UseShellExecute = false, CreateNoWindow = true }))
            {
            }
        }
        catch (Exception)
        {
        }
    }

    public static string? FindUiExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var beside = Path.Combine(baseDir, "Guixu.App.exe");
        if (File.Exists(beside))
            return beside;
        for (var folder = new DirectoryInfo(baseDir); folder is not null; folder = folder.Parent)
        {
            var dev = Path.Combine(folder.FullName, "src", "Guixu.App", "bin", "Release", "net10.0-windows10.0.19041.0", "win-x64", "Guixu.App.exe");
            if (File.Exists(dev))
                return dev;
        }
        return null;
    }

    /// <summary>
    /// 唤起界面进程：若界面已在运行，直接写命名管道在几十毫秒内弹出主窗口、搜索条或快速预览；
    /// 未运行时按需启动界面进程。
    /// </summary>
    public static void ActivateUi(string? openOrCommand, string? pageOrArg, string? cliFallbackArgs)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var pipeName = $"guixu-ui-{identity.User?.Value ?? Environment.UserName}";
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(90);
            var bytes = Encoding.UTF8.GetBytes($"{openOrCommand ?? ""}\n{pageOrArg ?? ""}");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return;
        }
        catch (Exception)
        {
        }

        if (FindUiExecutable() is { } uiExe)
        {
            try
            {
                Process.Start(new ProcessStartInfo(uiExe, cliFallbackArgs ?? "") { UseShellExecute = false })?.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    public static int QueryUserNotificationState() =>
        SHQueryUserNotificationState(out var state) == 0 ? state : -1;

    public static bool IsFullscreenOrBusy()
    {
        // QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4
        return QueryUserNotificationState() is 2 or 3 or 4;
    }

    private static void EnsureStartMenuShortcut(string appExe)
    {
        try
        {
            var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "归序.lnk");
            if (File.Exists(shortcut))
                return;
            ShortcutCreator.Create(shortcut, appExe, Aumid);
        }
        catch (Exception)
        {
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);
}

/// <summary>纯原生 COM 调用创建带 System.AppUserModel.ID 的开始菜单快捷方式，兼容 Native AOT。</summary>
internal static unsafe partial class ShortcutCreator
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid IidPersistFile = new("0000010b-0000-0000-C000-000000000046");

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1, Reserved2, Reserved3;
        public nint Value;
        public nint Extra;
    }

    public static void Create(string shortcutPath, string targetExe, string aumid)
    {
        if (CoCreateInstance(ClsidShellLink, 0, 1, IidShellLinkW, out var link) != 0 || link == 0)
            return;
        try
        {
            // IShellLinkW::SetPath is slot 20
            fixed (char* pTarget = targetExe)
            {
                var vtbl = *(nint**)link;
                ((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[20])(link, pTarget);
            }
            if (QueryInterface(link, IidPropertyStore, out var store) == 0 && store != 0)
            {
                try
                {
                    var key = new PropertyKey { Fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Pid = 5 };
                    var strPtr = Marshal.StringToCoTaskMemUni(aumid);
                    try
                    {
                        var pv = new PropVariant { Vt = 31, Value = strPtr };
                        var storeVtbl = *(nint**)store;
                        // IPropertyStore::SetValue slot 6, Commit slot 7
                        ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)storeVtbl[6])(store, &key, &pv);
                        ((delegate* unmanaged[Stdcall]<nint, int>)storeVtbl[7])(store);
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(strPtr);
                    }
                }
                finally
                {
                    Release(store);
                }
            }
            if (QueryInterface(link, IidPersistFile, out var persist) == 0 && persist != 0)
            {
                try
                {
                    fixed (char* pShortcut = shortcutPath)
                    {
                        var persistVtbl = *(nint**)persist;
                        // IPersistFile::Save slot 6
                        ((delegate* unmanaged[Stdcall]<nint, char*, int, int>)persistVtbl[6])(persist, pShortcut, 1);
                    }
                }
                finally
                {
                    Release(persist);
                }
            }
        }
        finally
        {
            Release(link);
        }
    }

    private static int QueryInterface(nint unk, in Guid iid, out nint result)
    {
        fixed (Guid* pIid = &iid)
        {
            nint outPtr = 0;
            var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, pIid, &outPtr);
            result = outPtr;
            return hr;
        }
    }

    private static void Release(nint unk) => ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unk)[2])(unk);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}

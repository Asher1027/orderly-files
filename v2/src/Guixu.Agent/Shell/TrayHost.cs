using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Guixu.Agent.Shell;

/// <summary>
/// 原生系统托盘图标与右键菜单（不依赖任何界面框架，常驻内存接近零）。
/// 菜单项：打开工作台、立即整理下载、查看建议（带数量）、暂停/恢复自动整理、显示/隐藏悬浮球、退出。
/// </summary>
internal sealed unsafe partial class TrayHost : IDisposable
{
    private const uint WmTrayCallback = 0x8000 + 42;
    private const uint WmTrayRefresh = 0x8000 + 43;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmCommand = 0x0111;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4;
    private const uint MfString = 0, MfSeparator = 0x800, MfChecked = 0x8;
    private const uint TpmRightButton = 0x0002, TpmReturnCmd = 0x0100;

    private const int CmdOpen = 1001;
    private const int CmdOrganizeDownloads = 1002;
    private const int CmdSuggestions = 1003;
    private const int CmdTogglePause = 1004;
    private const int CmdToggleBall = 1005;
    private const int CmdExit = 1006;
    private const int CmdSearch = 1007;
    private const int CmdNewWindow = 1008;

    private static TrayHost? _instance;

    private readonly Func<int> _pendingCount;
    private readonly Func<bool> _isPaused;
    private readonly Func<bool> _isBallVisible;
    private readonly Action<string?> _openUi;
    private readonly Action _openSearch;
    private readonly Action _organizeDownloads;
    private readonly Action _togglePause;
    private readonly Action _toggleBall;
    private readonly Action _exit;
    private nint _window;
    private nint _icon;

    public TrayHost(
        Func<int> pendingCount,
        Func<bool> isPaused,
        Func<bool> isBallVisible,
        Action<string?> openUi,
        Action openSearch,
        Action organizeDownloads,
        Action togglePause,
        Action toggleBall,
        Action exit)
    {
        _pendingCount = pendingCount;
        _isPaused = isPaused;
        _isBallVisible = isBallVisible;
        _openUi = openUi;
        _openSearch = openSearch;
        _organizeDownloads = organizeDownloads;
        _togglePause = togglePause;
        _toggleBall = toggleBall;
        _exit = exit;
    }

    public void Start()
    {
        var thread = new Thread(RunLoop) { IsBackground = true, Name = "GuixuTray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public void RefreshTooltip()
    {
        if (_window != 0)
            Win32.PostMessageW(_window, WmTrayRefresh, 0, 0);
    }

    public void Dispose()
    {
        if (_window != 0)
            Win32.PostMessageW(_window, Win32.WmClose, 0, 0);
    }

    private void RunLoop()
    {
        _instance = this;
        var module = Win32.GetModuleHandleW(0);
        fixed (char* className = "GuixuTrayHost")
        {
            var wc = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                WindowProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WndProc,
                Instance = module,
                ClassName = (nint)className,
            };
            Win32.RegisterClassExW(wc);
            _window = Win32.CreateWindowExW(0, className, className, 0, 0, 0, 0, 0, 0, 0, module, 0);
        }
        if (_window == 0)
            return;

        _icon = LoadAppIcon();
        AddOrUpdateIcon(NimAdd);
        while (Win32.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            Win32.TranslateMessage(msg);
            Win32.DispatchMessageW(msg);
        }
        RemoveIcon();
        if (_icon != 0)
            DestroyIcon(_icon);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WndProc(nint window, uint message, nuint wParam, nint lParam)
    {
        var host = _instance;
        if (host is not null)
        {
            if (message == WmTrayCallback)
            {
                var ev = (uint)(lParam & 0xFFFF);
                if (ev == WmLButtonDblClk)
                    host._openUi(null);
                else if (ev == WmRButtonUp)
                    host.ShowContextMenu();
                return 0;
            }
            if (message == WmTrayRefresh)
            {
                host.AddOrUpdateIcon(NimModify);
                return 0;
            }
            if (message == Win32.WmClose)
            {
                Win32.DestroyWindow(window);
                return 0;
            }
            if (message == Win32.WmDestroy)
            {
                Win32.PostQuitMessage(0);
                return 0;
            }
        }
        return Win32.DefWindowProcW(window, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0)
            return;
        try
        {
            var pending = _pendingCount();
            var paused = _isPaused();
            var ball = _isBallVisible();
            AppendMenu(menu, MfString, CmdOpen, "打开归序工作台");
            AppendMenu(menu, MfString, CmdNewWindow, "新建窗口");
            AppendMenu(menu, MfString, CmdSearch, "全局快速搜索");
            AppendMenu(menu, MfString, CmdOrganizeDownloads, "立即整理下载");
            AppendMenu(menu, MfString, CmdSuggestions, pending > 0 ? $"查看建议（{pending}）" : "查看建议");
            AppendMenu(menu, MfSeparator, 0, "");
            AppendMenu(menu, MfString | (paused ? MfChecked : 0), CmdTogglePause, paused ? "恢复自动整理" : "暂停自动整理 1 小时");
            AppendMenu(menu, MfString | (ball ? MfChecked : 0), CmdToggleBall, ball ? "隐藏悬浮球" : "显示悬浮球");
            AppendMenu(menu, MfSeparator, 0, "");
            AppendMenu(menu, MfString, CmdExit, "退出归序");

            GetCursorPos(out var pt);
            SetForegroundWindow(_window);
            var selected = TrackPopupMenu(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, 0, _window, 0);
            Win32.PostMessageW(_window, 0, 0, 0);
            switch (selected)
            {
                case CmdOpen: _openUi(null); break;
                case CmdNewWindow: _openUi("--new-window"); break;
                case CmdSearch: _openSearch(); break;
                case CmdOrganizeDownloads: Task.Run(_organizeDownloads); break;
                case CmdSuggestions: _openUi("--page automation"); break;
                case CmdTogglePause: Task.Run(_togglePause); break;
                case CmdToggleBall: _toggleBall(); break;
                case CmdExit: _exit(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void AddOrUpdateIcon(uint action)
    {
        var data = new NotifyIconData
        {
            Size = (uint)sizeof(NotifyIconData),
            Window = _window,
            Id = 1,
            Flags = NifMessage | NifIcon | NifTip,
            CallbackMessage = WmTrayCallback,
            Icon = _icon,
        };
        var pending = _pendingCount();
        var tip = _isPaused() ? "归序 · 自动整理已暂停" : pending > 0 ? $"归序 · 待处理建议 {pending} 项" : "归序 · 后台运行中";
        for (var i = 0; i < Math.Min(tip.Length, 127); i++)
            data.Tip[i] = tip[i];
        Shell_NotifyIconW(action, ref data);
    }

    private void RemoveIcon()
    {
        var data = new NotifyIconData { Size = (uint)sizeof(NotifyIconData), Window = _window, Id = 1 };
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private static nint LoadAppIcon()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            foreach (var rel in new[] { "Assets\\guixu.ico", "guixu.ico", "..\\assets\\guixu.ico" })
            {
                var candidate = Path.GetFullPath(Path.Combine(dir.FullName, rel));
                if (File.Exists(candidate))
                {
                    fixed (char* p = candidate)
                    {
                        var loaded = LoadImageW(0, p, 1, 32, 32, 0x0010);
                        if (loaded != 0)
                            return loaded;
                    }
                }
            }
        }
        return LoadIconW(0, 32512);
    }

    private static void AppendMenu(nint menu, uint flags, nuint id, string text)
    {
        fixed (char* p = text)
            AppendMenuW(menu, flags, id, p);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [LibraryImport("user32.dll")] private static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AppendMenuW(nint menu, uint flags, nuint id, char* text);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] private static partial int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32.dll")] private static partial nint LoadImageW(nint instance, char* name, uint type, int cx, int cy, uint load);
    [LibraryImport("user32.dll")] private static partial nint LoadIconW(nint instance, nint iconName);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);
}

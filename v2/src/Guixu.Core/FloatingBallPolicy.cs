namespace Guixu.Core;

/// <summary>悬浮球全屏检测所需的当前前台窗口快照（纯数据，便于跨进程复用与单元测试）。</summary>
public readonly record struct ForegroundWindowSnapshot(
    int QunsState,
    bool HasForeground,
    bool IsOwnWindow,
    bool IsVisible,
    bool IsCloaked,
    bool IsTransparentOverlay,
    bool IsDesktopChildOrOwned,
    bool SameMonitor,
    bool CoversMonitor,
    bool HasTaskbarGap,
    bool IsMaximizedWithCaption,
    string ClassName,
    string ProcessName);

/// <summary>
/// 悬浮球全屏隐藏判定策略：
/// 仅在同屏真正存在全屏独占游戏、全屏视频/演示等非桌面应用时隐藏；
/// 处于桌面（含动态壁纸软件如 Wallpaper Engine / Lively）、任务栏或 Windows 外壳浮层时绝不隐藏。
/// </summary>
public static class FloatingBallPolicy
{
    public const int QunsBusy = 2;
    public const int QunsRunningD3DFullScreen = 3;
    public const int QunsPresentationMode = 4;

    private static readonly HashSet<string> DesktopOrShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "SHELLDLL_DefView",
        "SysListView32",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Shell_InputSwitchTopLevelWindow",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "ForegroundStaging",
        "MultitaskingViewFrame",
        "XamlExplorerHostIslandWindow",
        "DesktopWindowXamlSource",
        "Windows.UI.Core.CoreWindow",
        "WPEVideoWallpaper",
        "WPETrayWindow",
        "WPEEventWindow",
    };

    private static readonly HashSet<string> DesktopOrShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "shellexperiencehost",
        "startmenuexperiencehost",
        "searchhost",
        "searchapp",
        "textinputhost",
        "shellhost",
        "widgetboard",
        "lockapp",
        "wallpaper32",
        "wallpaper64",
        "webwallpaper32",
        "lively",
        "livelywpf",
    };

    public static bool IsDesktopOrShellWindow(string? className, string? processName)
    {
        if (!string.IsNullOrEmpty(className) && DesktopOrShellClasses.Contains(className))
            return true;
        if (!string.IsNullOrEmpty(processName))
        {
            var stem = Path.GetFileNameWithoutExtension(processName);
            if (DesktopOrShellProcesses.Contains(stem))
                return true;
        }
        return false;
    }

    public static bool ShouldHideForFullscreen(in ForegroundWindowSnapshot s)
    {
        // Windows 显式演示模式（投影仪/演讲模式）始终隐藏。
        if (s.QunsState == QunsPresentationMode)
            return true;

        // 桌面无前台窗口、前台为自身、不可见、被 DWM 隐藏或纯穿透透明浮层时，绝不隐藏悬浮球。
        if (!s.HasForeground || s.IsOwnWindow || !s.IsVisible || s.IsCloaked || s.IsTransparentOverlay)
            return false;

        // 桌面 / 任务栏 / 外壳界面 / 动态壁纸窗口绝不算全屏独占应用（即使 QUNS 返回 BUSY/D3D）。
        if (s.IsDesktopChildOrOwned || IsDesktopOrShellWindow(s.ClassName, s.ProcessName))
            return false;

        // 仅在全屏窗口与悬浮球处于同一显示器时隐藏，避免副屏全屏隐藏主屏悬浮球。
        if (!s.SameMonitor)
            return false;

        // 真正位于同屏的非桌面应用处于 Direct3D 独占全屏时隐藏。
        if (s.QunsState == QunsRunningD3DFullScreen)
            return true;

        if (!s.CoversMonitor)
            return false;

        // 任务栏常驻时（Monitor 与 WorkArea 有差值），能铺满整个显示器即代表盖住了任务栏（真全屏）；
        // 任务栏自动隐藏时，常规带标题栏的最大化窗口不算全屏，无边框全屏或 QUNS_BUSY 才隐藏。
        return s.HasTaskbarGap || !s.IsMaximizedWithCaption || s.QunsState == QunsBusy;
    }
}

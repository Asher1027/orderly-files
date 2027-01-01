using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Guixu.Core;
using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

internal enum BallState
{
    Idle,
    Hover,
    Processing,
    Done,
    NeedsConfirm,
}

internal sealed class FloatingBallHost
{
    public required Func<IReadOnlyList<string>, string, string?, BallDropOutcome> ExecuteDrop { get; init; }
    public Func<string?, bool>? UndoTask { get; init; }
    public Func<int>? PendingCount { get; init; }
    public Func<bool>? IsPaused { get; init; }
    public Action? TogglePause { get; init; }
    public Func<IReadOnlyList<(string Id, string Name)>>? RecentLibraries { get; init; }
    public Func<IReadOnlyList<RecentOrganizedItem>>? RecentFiles { get; init; }
    public Action<string?>? OpenUi { get; init; }
    public Action<string?>? OpenSearchBar { get; init; }
    public Action<string>? OpenQuickPreview { get; init; }
    public Action<string>? RevealInExplorer { get; init; }
    public Func<(Dictionary<string, BallPlacement> Map, string? LastMonitor)>? LoadPlacements { get; init; }
    public Action<string, BallPlacement>? SavePlacement { get; init; }
    public Func<bool>? FullscreenDetector { get; init; }
}

/// <summary>
/// 阶段 3 悬浮球：置顶、不抢焦点、带逐像素透明度的原生分层窗口，运行在后台服务进程内，不依赖界面框架。
/// 支持：待机贴边半隐藏与角标、拖入放大展开四投放区、排队处理环形动画、完成对勾与 5 秒可撤销气泡、
/// 无规则命中时橙色待确认角标、单击展开快捷面板（搜索、最近 5 个整理文件含空格预览、建议、暂停开关）、
/// 双击打开工作台、全屏应用自动隐藏、多显示器与高分屏缩放记忆。
/// </summary>
internal sealed unsafe partial class FloatingBall
{
    private const int OrbLogical = 48;
    private const int OrbCanvasLogical = 58;
    private const int HoverWidthLogical = 268;
    private const int HoverHeightLogical = 226;
    private const int BubbleWidthLogical = 306;
    private const int PanelWidthLogical = 308;
    private const int PanelHeightLogical = 344;

    private const nuint DoneTimer = 1;
    private const nuint SpinTimer = 2;
    private const nuint ClickTimer = 3;
    private const nuint FullscreenTimer = 4;
    private const nuint RaiseTimer = 5;
    private const uint WmBallRefresh = 0x8000 + 50;
    private const uint WmDropCompleted = 0x8000 + 51;

    private static FloatingBall? _current;
    private static readonly StrategyBasedComWrappers Com = new();

    private readonly FloatingBallHost _host;
    private readonly ConcurrentQueue<(List<string> Paths, string Zone, string? LibraryId)> _queue = new();
    private readonly Lock _outcomeGate = new();
    private BallDropOutcome? _latestOutcome;
    private int _workerRunning;

    private nint _window;
    private nint _panelWindow;
    private nint _dropTarget;
    private nint _fgHook;
    private nint _minHook;
    private uint _dpi = 96;
    private bool _closing;

    // 锚点与贴边状态（始终记录完整圆球左上角在当前显示器上的基准坐标）
    private string _monitorName = "";
    private Rect _workArea;
    private int _orbX, _orbY;
    private string _edge = "right";
    private bool _docked = true;
    private bool _mouseInside;
    private bool _trackingLeave;

    // 鼠标拖动球体与单击/双击区分
    private bool _pointerDown;
    private bool _draggingBall;
    private Point _pressScreen;
    private int _dragStartOrbX, _dragStartOrbY;

    // 悬停四投放区
    private IReadOnlyList<(string Id, string Name)> _hoverLibs = [];
    public int ActiveZone { get; private set; }

    // 处理中与完成气泡
    private double _spinAngle;
    private string _bubbleText = "";
    private string? _lastTaskId;
    private bool _canUndoBubble;
    private Rect _bubbleBodyRect;
    private Rect _bubbleActionRect;
    private int _orbOffsetInWindowX;

    // 快捷面板状态
    private bool _panelOpen;
    private IReadOnlyList<RecentOrganizedItem> _panelFiles = [];
    private int _panelSelectedIndex = -1;
    private int _panelHoverRow = -1;
    private bool _panelHoverReveal;
    private bool _hiddenForFullscreen;

    public BallState State { get; private set; }
    public nint Window => _window;
    public bool DropRegistered { get; private set; }
    public bool PanelOpen => _panelOpen;
    public bool HiddenForFullscreen => _hiddenForFullscreen;
    public nint DropTargetPointer => _dropTarget;

    /// <summary>窗口消息的额外处理，自检用。返回 true 表示已处理。</summary>
    public Func<uint, nuint, bool>? MessageHook { get; set; }

    public FloatingBall(Action<IReadOnlyList<string>> onDrop)
        : this(new FloatingBallHost
        {
            ExecuteDrop = (paths, _, _) =>
            {
                onDrop(paths);
                return new BallDropOutcome(paths.Count, 0, 0, 1, $"已接收 {paths.Count} 项", null, false);
            },
        })
    {
    }

    public FloatingBall(FloatingBallHost host)
    {
        _host = host;
    }

    public Rect Bounds
    {
        get
        {
            GetWindowRect(_window, out var rect);
            return rect;
        }
    }

    private int S(double logical) => Math.Max(1, (int)Math.Round(logical * _dpi / 96.0));

    public void Refresh()
    {
        if (_window != 0)
            PostMessageW(_window, WmBallRefresh, 0, 0);
    }

    public void Close()
    {
        if (_window != 0)
            PostMessageW(_window, WmClose, 0, 0);
    }

    /// <summary>自检调用：展开或收起快捷面板。</summary>
    public void ToggleQuickPanel()
    {
        if (_panelOpen)
            HidePanel();
        else
            ShowPanel();
    }

    /// <summary>自检调用：立即执行一次全屏检测。</summary>
    public void CheckFullscreenNow() => UpdateFullscreenVisibility();

    public void Run(Action? ready = null)
    {
        _current = this;
        _ = OleInitialize(0);
        _dpi = GetDpiForSystem();
        if (_dpi == 0)
            _dpi = 96;

        InitializePlacement();

        var instance = GetModuleHandleW(0);
        var cursor = LoadCursorW(0, 32649);
        fixed (char* ballClass = "GuixuFloatingBall")
        fixed (char* panelClass = "GuixuFloatingBallPanel")
        {
            var wcBall = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Style = CsDblClks,
                WindowProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&BallWndProc,
                Instance = instance,
                Cursor = cursor,
                ClassName = (nint)ballClass,
            };
            RegisterClassExW(wcBall);

            var wcPanel = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Style = CsDblClks,
                WindowProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&PanelWndProc,
                Instance = instance,
                Cursor = cursor,
                ClassName = (nint)panelClass,
            };
            RegisterClassExW(wcPanel);

            var orbCanvas = S(OrbCanvasLogical);
            _window = CreateWindowExW(ExLayered | ExTopmost | ExToolWindow | ExNoActivate, ballClass, ballClass, WsPopup,
                _orbX, _orbY, orbCanvas, orbCanvas, 0, 0, instance, 0);
            _panelWindow = CreateWindowExW(ExLayered | ExTopmost | ExToolWindow, panelClass, panelClass, WsPopup,
                0, 0, S(PanelWidthLogical), S(PanelHeightLogical), 0, 0, instance, 0);
        }

        if (_window == 0)
            throw new InvalidOperationException("悬浮球窗口创建失败：" + Marshal.GetLastPInvokeError());

        var windowDpi = GetDpiForWindow(_window);
        if (windowDpi > 0 && windowDpi != _dpi)
        {
            _dpi = windowDpi;
            ApplyPlacementToMonitor(_workArea);
        }

        RenderBall();
        ShowWindow(_window, ShowNoActivate);
        SetWindowPos(_window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        SetTimer(_window, FullscreenTimer, 1000, 0);

        var hookProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, int, int, uint, uint, void>)&WinEventProc;
        _fgHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, hookProc, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);
        _minHook = SetWinEventHook(EventSystemMinimizeStart, EventSystemMinimizeEnd, 0, hookProc, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);

        var unknown = Com.GetOrCreateComInterfaceForObject(new DropTarget(this), CreateComInterfaceFlags.None);
        Marshal.QueryInterface(unknown, Iids.DropTarget, out _dropTarget);
        Marshal.Release(unknown);
        DropRegistered = RegisterDragDrop(_window, _dropTarget) == 0;

        ready?.Invoke();
        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(message);
            DispatchMessageW(message);
        }
        if (_fgHook != 0)
        {
            UnhookWinEvent(_fgHook);
            _fgHook = 0;
        }
        if (_minHook != 0)
        {
            UnhookWinEvent(_minHook);
            _minHook = 0;
        }
        if (_dropTarget != 0)
        {
            Marshal.Release(_dropTarget);
            _dropTarget = 0;
        }
        _current = null;
    }

    // ── 多显示器与贴边位置记忆 ───────────────────────────────

    private void InitializePlacement()
    {
        var saved = _host.LoadPlacements?.Invoke() ?? ([], null);
        SystemParametersInfoW(0x30, 0, out var fallbackWork, 0);
        _workArea = fallbackWork;
        _monitorName = "PRIMARY";

        // 寻找记忆的显示器或主显示器
        var pt = new Point { X = (fallbackWork.Left + fallbackWork.Right) / 2, Y = (fallbackWork.Top + fallbackWork.Bottom) / 2 };
        if (saved.LastMonitor is { Length: > 0 } lastMon && saved.Map.TryGetValue(lastMon, out var remembered))
        {
            pt = new Point { X = remembered.X, Y = remembered.Y };
        }
        UpdateMonitorFromPoint(pt);

        if (saved.Map.TryGetValue(_monitorName, out var placement))
        {
            _edge = placement.Edge;
            _docked = placement.Docked;
            ApplyRatioPlacement(placement);
        }
        else
        {
            _edge = "right";
            _docked = true;
            var canvas = S(OrbCanvasLogical);
            _orbX = _workArea.Right - canvas - S(4);
            _orbY = _workArea.Top + (_workArea.Bottom - _workArea.Top - canvas) / 2;
        }
    }

    private void UpdateMonitorFromPoint(Point pt)
    {
        var mon = MonitorFromPoint(pt, MonitorDefaultToNearest);
        if (mon == 0)
            return;
        var info = new MonitorInfoEx { Size = (uint)sizeof(MonitorInfoEx) };
        if (!GetMonitorInfoW(mon, ref info))
            return;
        _workArea = info.Work;
        var name = new string(info.DeviceName);
        var zero = name.IndexOf('\0');
        _monitorName = zero >= 0 ? name[..zero] : name;
        if (_monitorName.Length == 0)
            _monitorName = "PRIMARY";
    }

    private void ApplyRatioPlacement(BallPlacement p)
    {
        var canvas = S(OrbCanvasLogical);
        var workW = Math.Max(canvas, _workArea.Right - _workArea.Left);
        var workH = Math.Max(canvas, _workArea.Bottom - _workArea.Top);
        var ratio = Math.Clamp(p.Ratio, 0.05, 0.95);
        switch (p.Edge)
        {
            case "left":
                _orbX = _workArea.Left + S(4);
                _orbY = _workArea.Top + (int)((workH - canvas) * ratio);
                break;
            case "top":
                _orbX = _workArea.Left + (int)((workW - canvas) * ratio);
                _orbY = _workArea.Top + S(4);
                break;
            case "right":
                _orbX = _workArea.Right - canvas - S(4);
                _orbY = _workArea.Top + (int)((workH - canvas) * ratio);
                break;
            default:
                _orbX = Math.Clamp(p.X, _workArea.Left + S(4), _workArea.Right - canvas - S(4));
                _orbY = Math.Clamp(p.Y, _workArea.Top + S(4), _workArea.Bottom - canvas - S(4));
                break;
        }
    }

    private void ApplyPlacementToMonitor(Rect work)
    {
        var canvas = S(OrbCanvasLogical);
        _orbX = Math.Clamp(_orbX, work.Left, Math.Max(work.Left, work.Right - canvas));
        _orbY = Math.Clamp(_orbY, work.Top, Math.Max(work.Top, work.Bottom - canvas));
    }

    private void SnapAndPersistPlacement()
    {
        var canvas = S(OrbCanvasLogical);
        var center = new Point { X = _orbX + canvas / 2, Y = _orbY + canvas / 2 };
        UpdateMonitorFromPoint(center);

        var snapThreshold = S(32);
        var workW = Math.Max(canvas + 1, _workArea.Right - _workArea.Left);
        var workH = Math.Max(canvas + 1, _workArea.Bottom - _workArea.Top);
        _orbX = Math.Clamp(_orbX, _workArea.Left, _workArea.Right - canvas);
        _orbY = Math.Clamp(_orbY, _workArea.Top, _workArea.Bottom - canvas);

        double ratio;
        if (_orbX - _workArea.Left <= snapThreshold)
        {
            _edge = "left";
            _docked = true;
            _orbX = _workArea.Left + S(4);
            ratio = (double)(_orbY - _workArea.Top) / Math.Max(1, workH - canvas);
        }
        else if (_workArea.Right - (_orbX + canvas) <= snapThreshold)
        {
            _edge = "right";
            _docked = true;
            _orbX = _workArea.Right - canvas - S(4);
            ratio = (double)(_orbY - _workArea.Top) / Math.Max(1, workH - canvas);
        }
        else if (_orbY - _workArea.Top <= snapThreshold)
        {
            _edge = "top";
            _docked = true;
            _orbY = _workArea.Top + S(4);
            ratio = (double)(_orbX - _workArea.Left) / Math.Max(1, workW - canvas);
        }
        else
        {
            _edge = "none";
            _docked = false;
            ratio = (double)(_orbY - _workArea.Top) / Math.Max(1, workH - canvas);
        }

        _host.SavePlacement?.Invoke(_monitorName, new BallPlacement
        {
            Edge = _edge,
            Docked = _docked,
            Ratio = Math.Clamp(ratio, 0.02, 0.98),
            X = _orbX,
            Y = _orbY,
        });
    }

    // ── 全屏场景自动隐藏与桌面常态置顶维护 ───────────────────

    private void UpdateFullscreenVisibility(bool fromShellEvent = false)
    {
        if (_window == 0 || _closing)
            return;
        var shouldHide = DetectFullscreen();
        if (shouldHide != _hiddenForFullscreen)
        {
            _hiddenForFullscreen = shouldHide;
            if (shouldHide)
            {
                HidePanel();
                ShowWindow(_window, ShowHide);
            }
            else
            {
                ShowWindow(_window, ShowNoActivate);
                SetWindowPos(_window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
                RenderBall();
            }
            return;
        }

        if (!shouldHide)
            EnsureVisibleAndTopmost(forceTopmost: fromShellEvent && IsDesktopForeground());
    }

    /// <summary>
    /// 防止 Win+D（显示桌面）或桌面层抬升把悬浮球压到桌面/壁纸下方或意外隐藏。
    /// 仅在可见性丢失、置顶位丢失、被桌面窗口遮挡，或刚切回桌面时才做一次无焦点置顶恢复。
    /// </summary>
    private void EnsureVisibleAndTopmost(bool forceTopmost)
    {
        if (_window == 0 || _hiddenForFullscreen || _closing)
            return;
        var needRestore = !IsWindowVisible(_window) || IsIconic(_window);
        var lostTopmost = ((ulong)GetWindowLongPtrW(_window, GwlExStyle) & ExTopmost) == 0;
        if (!needRestore && !lostTopmost && !forceTopmost && !IsBuriedBehindDesktop())
            return;
        if (needRestore)
            ShowWindow(_window, ShowNoActivate);
        SetWindowPos(_window, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        if (_panelOpen && _panelWindow != 0)
            SetWindowPos(_panelWindow, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        if (needRestore)
            RenderBall();
    }

    private bool IsDesktopForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == 0)
            return true;
        var cls = ReadClassName(fg);
        var proc = ReadProcessName(fg);
        return IsDesktopAncestor(fg) || FloatingBallPolicy.IsDesktopOrShellWindow(cls, proc);
    }

    private bool IsBuriedBehindDesktop()
    {
        var prev = GetWindow(_window, GwHwndPrev);
        for (var i = 0; i < 64 && prev != 0; i++, prev = GetWindow(prev, GwHwndPrev))
        {
            if (!IsWindowVisible(prev))
                continue;
            var cls = ReadClassName(prev);
            if (cls is "Progman" or "WorkerW" or "WPEVideoWallpaper" or "SHELLDLL_DefView")
                return true;
        }
        return false;
    }

    private bool DetectFullscreen()
    {
        if (_host.FullscreenDetector is not null)
            return _host.FullscreenDetector();

        var quns = NotificationSender.QueryUserNotificationState();
        var fg = GetForegroundWindow();
        if (fg == 0)
        {
            return FloatingBallPolicy.ShouldHideForFullscreen(new ForegroundWindowSnapshot(
                quns, HasForeground: false, IsOwnWindow: false, IsVisible: false, IsCloaked: false,
                IsTransparentOverlay: false, IsDesktopChildOrOwned: false, SameMonitor: false,
                CoversMonitor: false, HasTaskbarGap: false, IsMaximizedWithCaption: false, "", ""));
        }

        var isOwn = fg == _window || fg == _panelWindow;
        var visible = IsWindowVisible(fg);
        var cloaked = DwmGetWindowAttribute(fg, DwmwaCloaked, out var cloakFlags, sizeof(int)) == 0 && cloakFlags != 0;
        var exStyle = (ulong)GetWindowLongPtrW(fg, GwlExStyle);
        var style = (ulong)GetWindowLongPtrW(fg, GwlStyle);
        var transparentOverlay = (exStyle & ExTransparent) != 0;
        var cls = ReadClassName(fg);
        var proc = ReadProcessName(fg);
        var desktopRelated = IsDesktopAncestor(fg);

        var mon = MonitorFromWindow(fg, MonitorDefaultToNearest);
        var ballMon = MonitorFromWindow(_window, MonitorDefaultToNearest);
        var sameMon = mon != 0 && mon == ballMon;
        var covers = false;
        var hasTaskbarGap = false;
        if (sameMon)
        {
            var info = new MonitorInfoEx { Size = (uint)sizeof(MonitorInfoEx) };
            if (GetMonitorInfoW(mon, ref info) && GetWindowRect(fg, out var rect))
            {
                covers = rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top
                    && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
                hasTaskbarGap = (info.Work.Left > info.Monitor.Left + 8)
                    || (info.Work.Top > info.Monitor.Top + 8)
                    || (info.Monitor.Right - info.Work.Right > 8)
                    || (info.Monitor.Bottom - info.Work.Bottom > 8);
            }
        }
        var maxWithCaption = IsZoomed(fg) && (style & WsCaption) == WsCaption;

        var snapshot = new ForegroundWindowSnapshot(
            quns, HasForeground: true, isOwn, visible, cloaked, transparentOverlay, desktopRelated,
            sameMon, covers, hasTaskbarGap, maxWithCaption, cls, proc);
        return FloatingBallPolicy.ShouldHideForFullscreen(snapshot);
    }

    private static string ReadClassName(nint hwnd)
    {
        var buf = stackalloc char[64];
        var len = GetClassNameW(hwnd, buf, 64);
        return len > 0 ? new string(buf, 0, len) : "";
    }

    private static string ReadProcessName(nint hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return "";
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0)
            return "";
        try
        {
            var buf = stackalloc char[260];
            uint size = 260;
            if (!QueryFullProcessImageNameW(handle, 0, buf, ref size) || size == 0)
                return "";
            return Path.GetFileName(new string(buf, 0, (int)size));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool IsDesktopAncestor(nint hwnd)
    {
        var root = GetAncestor(hwnd, GaRoot);
        if (root != 0 && root != hwnd && ReadClassName(root) is "Progman" or "WorkerW")
            return true;
        var rootOwner = GetAncestor(hwnd, GaRootOwner);
        return rootOwner != 0 && rootOwner != hwnd && ReadClassName(rootOwner) is "Progman" or "WorkerW";
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void WinEventProc(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        var ball = _current;
        if (ball is null || ball._window == 0 || ball._closing)
            return;
        if (hwnd == ball._window || hwnd == ball._panelWindow)
            return;
        SetTimer(ball._window, RaiseTimer, 80, 0);
    }

    // ── 排队执行拖入分类 ─────────────────────────────────────

    private void EnqueueDrop(List<string> paths, int zoneIndex)
    {
        string zone = "auto";
        string? libId = null;
        if (zoneIndex is 1 or 2)
        {
            var idx = zoneIndex - 1;
            if (idx < _hoverLibs.Count && !string.IsNullOrEmpty(_hoverLibs[idx].Id))
            {
                zone = "library";
                libId = _hoverLibs[idx].Id;
            }
        }
        else if (zoneIndex == 3)
        {
            zone = "inbox";
        }

        _queue.Enqueue((paths, zone, libId));
        SetState(BallState.Processing);

        if (Interlocked.CompareExchange(ref _workerRunning, 1, 0) == 0)
            Task.Run(ProcessQueue);
    }

    private void ProcessQueue()
    {
        try
        {
            while (_queue.TryDequeue(out var job))
            {
                BallDropOutcome outcome;
                try
                {
                    outcome = _host.ExecuteDrop(job.Paths, job.Zone, job.LibraryId);
                }
                catch (Exception ex) when (Errors.IsExpected(ex))
                {
                    outcome = new BallDropOutcome(0, 0, job.Paths.Count, 0, Errors.Text(ex), null, NeedsConfirm: true);
                }
                lock (_outcomeGate)
                    _latestOutcome = outcome;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _workerRunning, 0);
            if (_window != 0)
                PostMessageW(_window, WmDropCompleted, 0, 0);
        }
    }

    private void OnDropBatchCompleted()
    {
        if (!_queue.IsEmpty && Interlocked.CompareExchange(ref _workerRunning, 1, 0) == 0)
        {
            Task.Run(ProcessQueue);
            return;
        }
        BallDropOutcome? outcome;
        lock (_outcomeGate)
            outcome = _latestOutcome;
        if (outcome is null)
        {
            SetState(BallState.Idle);
            return;
        }
        _bubbleText = outcome.Summary;
        _lastTaskId = outcome.TaskId;
        _canUndoBubble = !string.IsNullOrEmpty(outcome.TaskId) && _host.UndoTask is not null;
        SetState(outcome.NeedsConfirm && outcome.MovedCount == 0 ? BallState.NeedsConfirm : BallState.Done);
    }

    private void SetState(BallState state)
    {
        KillTimer(_window, DoneTimer);
        if (state != BallState.Processing)
            KillTimer(_window, SpinTimer);

        State = state;
        if (state == BallState.Processing)
            SetTimer(_window, SpinTimer, 45, 0);
        else if (state is BallState.Done or BallState.NeedsConfirm)
            SetTimer(_window, DoneTimer, 5000, 0);

        RenderBall();
    }

    // ── 悬浮球与气泡绘制 ─────────────────────────────────────

    private void RenderBall()
    {
        if (_window == 0)
            return;

        int width, height, winX, winY;
        var orbCanvas = S(OrbCanvasLogical);
        _orbOffsetInWindowX = 0;
        _bubbleBodyRect = default;
        _bubbleActionRect = default;

        if (State == BallState.Hover)
        {
            width = S(HoverWidthLogical);
            height = S(HoverHeightLogical);
            winX = Math.Clamp(_orbX + orbCanvas / 2 - width / 2, _workArea.Left + S(6), Math.Max(_workArea.Left + S(6), _workArea.Right - width - S(6)));
            winY = Math.Clamp(_orbY + orbCanvas / 2 - height / 2, _workArea.Top + S(6), Math.Max(_workArea.Top + S(6), _workArea.Bottom - height - S(6)));
        }
        else if (State is BallState.Done or BallState.NeedsConfirm && !string.IsNullOrEmpty(_bubbleText))
        {
            width = S(BubbleWidthLogical);
            height = orbCanvas;
            var onRightHalf = _orbX + orbCanvas / 2 >= (_workArea.Left + _workArea.Right) / 2;
            if (onRightHalf)
            {
                winX = Math.Max(_workArea.Left + S(4), _orbX + orbCanvas - width);
                _orbOffsetInWindowX = width - orbCanvas;
            }
            else
            {
                winX = Math.Min(_workArea.Right - width - S(4), _orbX);
                _orbOffsetInWindowX = 0;
            }
            winY = _orbY;
        }
        else
        {
            width = orbCanvas;
            height = orbCanvas;
            winX = _orbX;
            winY = _orbY;
            // 贴边且鼠标未移入、未展开快捷面板时，向屏幕边缘收进一半（半隐藏待机）
            if (State == BallState.Idle && _docked && !_mouseInside && !_panelOpen && !_draggingBall)
            {
                var tuck = S(26);
                if (_edge == "right") winX = _workArea.Right - (orbCanvas - tuck);
                else if (_edge == "left") winX = _workArea.Left - tuck;
                else if (_edge == "top") winY = _workArea.Top - tuck;
            }
        }

        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(memory, header, 0, out var bits, 0, 0);
        var previous = SelectObject(memory, bitmap);
        var span = new Span<uint>((void*)bits, width * height);
        span.Clear();

        if (State == BallState.Hover)
            PaintHoverZones(span, width, height);
        else if (State is BallState.Done or BallState.NeedsConfirm && !string.IsNullOrEmpty(_bubbleText))
            PaintOrbWithBubble(span, width, height);
        else
            PaintOrb(span, width, _orbOffsetInWindowX, 0, orbCanvas, State, _host.PendingCount?.Invoke() ?? 0, _spinAngle);

        var pos = new Point { X = winX, Y = winY };
        var extent = new Point { X = width, Y = height };
        var origin = new Point();
        var blend = new BlendFunction { SourceAlpha = 255, Format = 1 };
        UpdateLayeredWindow(_window, screen, &pos, &extent, memory, &origin, 0, blend, 2);

        SelectObject(memory, previous);
        DeleteObject(bitmap);
        DeleteDC(memory);
        _ = ReleaseDC(0, screen);
    }

    internal static void Paint(Span<uint> pixels, int size, BallState state) =>
        PaintOrb(pixels, size, 0, 0, size, state, 0, 0);

    private static void PaintOrb(Span<uint> pixels, int stride, int offsetX, int offsetY, int boxSize, BallState state, int pendingCount, double spinAngle)
    {
        var (r, g, b, opacity) = state switch
        {
            BallState.Done => ((byte)46, (byte)160, (byte)90, 0.96),
            BallState.NeedsConfirm => ((byte)89, (byte)105, (byte)204, 0.94),
            BallState.Processing => ((byte)89, (byte)105, (byte)204, 0.94),
            _ => ((byte)89, (byte)105, (byte)204, 0.86),
        };
        double cx = offsetX + boxSize * 0.5, cy = offsetY + boxSize * 0.5;
        double outer = boxSize * (OrbLogical / (double)OrbCanvasLogical) * 0.5;
        double ring = outer * 0.54;
        double stroke = Math.Max(1.6, boxSize / 26.0);

        // 柔和底影与主体圆球
        LayeredCanvas.FillCircle(pixels, stride, cx, cy + 1.5, outer + 1.0, 15, 20, 35, 0.18 * opacity);
        LayeredCanvas.FillCircle(pixels, stride, cx, cy, outer, r, g, b, opacity);
        LayeredCanvas.StrokeCircle(pixels, stride, cx, cy, outer - 0.5, 1.0, 255, 255, 255, 0.25);

        if (state == BallState.Done)
        {
            LayeredCanvas.DrawSegment(pixels, stride, cx - ring * 0.68, cy + ring * 0.02, cx - ring * 0.12, cy + ring * 0.56, stroke * 1.15, 255, 255, 255, 0.98);
            LayeredCanvas.DrawSegment(pixels, stride, cx - ring * 0.12, cy + ring * 0.56, cx + ring * 0.78, cy - ring * 0.48, stroke * 1.15, 255, 255, 255, 0.98);
        }
        else if (state == BallState.Processing)
        {
            LayeredCanvas.StrokeCircle(pixels, stride, cx, cy, ring, stroke, 255, 255, 255, 0.28);
            LayeredCanvas.StrokeArc(pixels, stride, cx, cy, ring, stroke * 1.15, spinAngle, Math.PI * 1.15, 255, 255, 255, 0.96);
        }
        else
        {
            LayeredCanvas.StrokeCircle(pixels, stride, cx, cy, ring, stroke, 255, 255, 255, 0.92);
        }

        // 角标：待处理建议数或需要确认橙色角标
        if (pendingCount > 0 || state == BallState.NeedsConfirm)
        {
            var badgeR = Math.Max(8.0, boxSize * 0.165);
            double bx = cx + outer * 0.68, by = cy - outer * 0.68;
            var orange = state == BallState.NeedsConfirm || pendingCount > 0;
            byte br = orange ? (byte)217 : (byte)89;
            byte bg = orange ? (byte)119 : (byte)105;
            byte bb = orange ? (byte)6 : (byte)204;
            LayeredCanvas.FillCircle(pixels, stride, bx, by, badgeR + 1.2, 255, 255, 255, 0.95);
            LayeredCanvas.FillCircle(pixels, stride, bx, by, badgeR, br, bg, bb, 1.0);
            var label = pendingCount > 99 ? "99" : pendingCount > 0 ? pendingCount.ToString() : "!";
            LayeredCanvas.DrawText(pixels, stride, label, (int)(bx - badgeR), (int)(by - badgeR), (int)(badgeR * 2), (int)(badgeR * 2),
                Math.Max(10, (int)Math.Round(badgeR * 1.25)), bold: true, 255, 255, 255, 1.0, LayeredCanvas.DtCenter);
        }
    }

    private void PaintOrbWithBubble(Span<uint> pixels, int width, int height)
    {
        var orbCanvas = S(OrbCanvasLogical);
        PaintOrb(pixels, width, _orbOffsetInWindowX, 0, orbCanvas, State, _host.PendingCount?.Invoke() ?? 0, _spinAngle);

        int gap = S(6);
        int bubbleW = width - orbCanvas - gap;
        int bubbleH = S(40);
        int bubbleX = _orbOffsetInWindowX > 0 ? 0 : orbCanvas + gap;
        int bubbleY = (height - bubbleH) / 2;

        LayeredCanvas.FillRoundedRect(pixels, width, bubbleX, bubbleY + 1, bubbleW, bubbleH, S(10), 20, 24, 36, 0.16);
        LayeredCanvas.FillRoundedRect(pixels, width, bubbleX, bubbleY, bubbleW, bubbleH, S(10), 250, 251, 254, 0.97);
        LayeredCanvas.StrokeRoundedRect(pixels, width, bubbleX, bubbleY, bubbleW, bubbleH, S(10), 1.0, 212, 217, 230, 0.95);

        var actionLabel = State == BallState.NeedsConfirm ? "查看" : (_canUndoBubble ? "撤销" : "记录");
        int actionW = S(46);
        int textPad = S(12);
        LayeredCanvas.DrawText(pixels, width, _bubbleText, bubbleX + textPad, bubbleY, bubbleW - actionW - textPad * 2, bubbleH,
            S(12.5), bold: false, 30, 34, 45, 1.0, LayeredCanvas.DtLeft);

        int actX = bubbleX + bubbleW - actionW - S(6);
        int actY = bubbleY + S(6);
        int actH = bubbleH - S(12);
        byte ar = State == BallState.NeedsConfirm ? (byte)217 : (byte)89;
        byte ag = State == BallState.NeedsConfirm ? (byte)119 : (byte)105;
        byte ab = State == BallState.NeedsConfirm ? (byte)6 : (byte)204;
        LayeredCanvas.FillRoundedRect(pixels, width, actX, actY, actionW, actH, S(6), ar, ag, ab, 0.14);
        LayeredCanvas.DrawText(pixels, width, actionLabel, actX, actY, actionW, actH, S(12), bold: true, ar, ag, ab, 1.0, LayeredCanvas.DtCenter);

        _bubbleBodyRect = new Rect { Left = bubbleX, Top = bubbleY, Right = bubbleX + bubbleW, Bottom = bubbleY + bubbleH };
        _bubbleActionRect = new Rect { Left = actX, Top = actY, Right = actX + actionW, Bottom = actY + actH };
    }

    private void PaintHoverZones(Span<uint> pixels, int width, int height)
    {
        LayeredCanvas.FillRoundedRect(pixels, width, 1, 2, width - 2, height - 3, S(12), 18, 22, 34, 0.18);
        LayeredCanvas.FillRoundedRect(pixels, width, 1, 1, width - 2, height - 3, S(12), 249, 250, 253, 0.97);
        LayeredCanvas.StrokeRoundedRect(pixels, width, 1, 1, width - 2, height - 3, S(12), 1.2, 206, 212, 226, 0.95);

        string lib1 = _hoverLibs.Count > 0 ? _hoverLibs[0].Name : "常用库（自动分类）";
        string lib2 = _hoverLibs.Count > 1 ? _hoverLibs[1].Name : "次选库（自动分类）";

        var z0 = ZoneRect(0);
        var z1 = ZoneRect(1);
        var z2 = ZoneRect(2);
        var z3 = ZoneRect(3);

        DrawZoneCard(pixels, width, z0, "自动分类（默认）", "按分流规则归位 · 无匹配进建议", ActiveZone == 0, primary: true);
        DrawZoneCard(pixels, width, z1, lib1, _hoverLibs.Count > 0 ? "最近使用的库" : "按分流规则", ActiveZone == 1, primary: false);
        DrawZoneCard(pixels, width, z2, lib2, _hoverLibs.Count > 1 ? "最近使用的库" : "按分流规则", ActiveZone == 2, primary: false);
        DrawZoneCard(pixels, width, z3, "收集箱（稍后处理）", "暂存到收集箱，不分类", ActiveZone == 3, primary: false);
    }

    private void DrawZoneCard(Span<uint> pixels, int stride, Rect rect, string title, string subtitle, bool active, bool primary)
    {
        int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
        if (active)
        {
            LayeredCanvas.FillRoundedRect(pixels, stride, rect.Left, rect.Top, w, h, S(8), 89, 105, 204, 0.95);
            LayeredCanvas.DrawText(pixels, stride, title, rect.Left + S(10), rect.Top + S(6), w - S(20), S(22), S(primary ? 13.5 : 12.5), true, 255, 255, 255, 1.0);
            LayeredCanvas.DrawText(pixels, stride, subtitle, rect.Left + S(10), rect.Top + S(28), w - S(20), S(18), S(11), false, 235, 239, 255, 0.95);
        }
        else
        {
            LayeredCanvas.FillRoundedRect(pixels, stride, rect.Left, rect.Top, w, h, S(8), 238, 241, 248, 0.95);
            LayeredCanvas.StrokeRoundedRect(pixels, stride, rect.Left, rect.Top, w, h, S(8), 1.0, 216, 221, 234, 0.9);
            LayeredCanvas.DrawText(pixels, stride, title, rect.Left + S(10), rect.Top + S(6), w - S(20), S(22), S(primary ? 13.5 : 12.5), true, 32, 36, 48, 1.0);
            LayeredCanvas.DrawText(pixels, stride, subtitle, rect.Left + S(10), rect.Top + S(28), w - S(20), S(18), S(11), false, 108, 115, 132, 1.0);
        }
    }

    private Rect ZoneRect(int zone)
    {
        int pad = S(10), gap = S(8), w = S(HoverWidthLogical);
        int topH = S(68), midH = S(68), botH = S(54);
        int halfW = (w - pad * 2 - gap) / 2;
        return zone switch
        {
            0 => new Rect { Left = pad, Top = pad, Right = w - pad, Bottom = pad + topH },
            1 => new Rect { Left = pad, Top = pad + topH + gap, Right = pad + halfW, Bottom = pad + topH + gap + midH },
            2 => new Rect { Left = pad + halfW + gap, Top = pad + topH + gap, Right = w - pad, Bottom = pad + topH + gap + midH },
            _ => new Rect { Left = pad, Top = pad + topH + gap + midH + gap, Right = w - pad, Bottom = pad + topH + gap + midH + gap + botH },
        };
    }

    private int HitTestZone(Point screenPoint)
    {
        GetWindowRect(_window, out var win);
        int lx = screenPoint.X - win.Left, ly = screenPoint.Y - win.Top;
        for (var i = 0; i < 4; i++)
        {
            var r = ZoneRect(i);
            if (lx >= r.Left && lx <= r.Right && ly >= r.Top && ly <= r.Bottom)
                return i;
        }
        // 落在卡片内边距或间距缝隙里时，就近归入最近的投放区，防止手抖差几像素落空
        int bestZone = 0;
        double bestDist = double.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            var r = ZoneRect(i);
            double dx = lx < r.Left ? r.Left - lx : lx > r.Right ? lx - r.Right : 0;
            double dy = ly < r.Top ? r.Top - ly : ly > r.Bottom ? ly - r.Bottom : 0;
            double dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                bestZone = i;
            }
        }
        return bestZone;
    }

    // ── 单击快捷面板（搜索、最近 5 个文件、建议、暂停开关） ──

    private void ShowPanel()
    {
        if (_panelWindow == 0)
            return;
        _panelFiles = _host.RecentFiles?.Invoke() ?? [];
        _panelSelectedIndex = _panelFiles.Count > 0 ? 0 : -1;
        _panelHoverRow = -1;
        _panelOpen = true;
        RenderBall();
        RenderPanel();
        ShowWindow(_panelWindow, ShowNormal);
        SetForegroundWindow(_panelWindow);
    }

    private void HidePanel()
    {
        if (!_panelOpen)
            return;
        _panelOpen = false;
        if (_panelWindow != 0)
            ShowWindow(_panelWindow, ShowHide);
        RenderBall();
    }

    private void RenderPanel()
    {
        if (_panelWindow == 0 || !_panelOpen)
            return;
        int w = S(PanelWidthLogical), h = S(PanelHeightLogical);
        int orbCanvas = S(OrbCanvasLogical);
        var onRight = _orbX + orbCanvas / 2 >= (_workArea.Left + _workArea.Right) / 2;
        int px = onRight ? _orbX - w - S(8) : _orbX + orbCanvas + S(8);
        px = Math.Clamp(px, _workArea.Left + S(6), Math.Max(_workArea.Left + S(6), _workArea.Right - w - S(6)));
        int py = Math.Clamp(_orbY + orbCanvas / 2 - h / 2, _workArea.Top + S(6), Math.Max(_workArea.Top + S(6), _workArea.Bottom - h - S(6)));

        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(memory, header, 0, out var bits, 0, 0);
        var previous = SelectObject(memory, bitmap);
        var span = new Span<uint>((void*)bits, w * h);
        span.Clear();

        LayeredCanvas.FillRoundedRect(span, w, 1, 2, w - 2, h - 3, S(12), 18, 22, 34, 0.18);
        LayeredCanvas.FillRoundedRect(span, w, 1, 1, w - 2, h - 3, S(12), 250, 251, 254, 0.98);
        LayeredCanvas.StrokeRoundedRect(span, w, 1, 1, w - 2, h - 3, S(12), 1.2, 210, 215, 228, 0.96);

        int pad = S(12);
        // 1. 搜索入口框
        int searchY = S(12), searchH = S(34);
        LayeredCanvas.FillRoundedRect(span, w, pad, searchY, w - pad * 2, searchH, S(8), 238, 241, 248, 1.0);
        LayeredCanvas.StrokeRoundedRect(span, w, pad, searchY, w - pad * 2, searchH, S(8), 1.0, 214, 219, 232, 1.0);
        LayeredCanvas.DrawText(span, w, "搜索文件、拼音或命令…", pad + S(10), searchY, w - pad * 2 - S(20), searchH, S(12.5), false, 112, 118, 136, 1.0);

        // 2. 最近整理的 5 个文件
        LayeredCanvas.DrawText(span, w, "最近整理（方向键选择 · 空格预览）", pad, S(52), w - pad * 2, S(20), S(11.5), true, 120, 126, 142, 1.0);
        int listTop = S(74), rowH = S(34);
        if (_panelFiles.Count == 0)
        {
            LayeredCanvas.DrawText(span, w, "暂无最近整理的文件，拖文件到球上试试", pad, listTop + S(24), w - pad * 2, S(28), S(12), false, 140, 146, 160, 1.0, LayeredCanvas.DtCenter);
        }
        else
        {
            for (var i = 0; i < Math.Min(5, _panelFiles.Count); i++)
            {
                var item = _panelFiles[i];
                int ry = listTop + i * rowH;
                bool active = i == _panelSelectedIndex || i == _panelHoverRow;
                if (active)
                    LayeredCanvas.FillRoundedRect(span, w, pad - S(4), ry, w - (pad - S(4)) * 2, rowH - S(2), S(6), 89, 105, 204, 0.13);

                int btnW = S(44);
                LayeredCanvas.DrawText(span, w, item.Name, pad + S(4), ry + S(2), w - pad * 2 - btnW - S(12), S(18), S(12.5), active, 30, 34, 46, 1.0);
                LayeredCanvas.DrawText(span, w, $"→ {item.FolderName}", pad + S(4), ry + S(17), w - pad * 2 - btnW - S(12), S(15), S(10.5), false, 115, 122, 138, 1.0);

                int bx = w - pad - btnW, by = ry + S(5), bh = rowH - S(12);
                bool btnHot = i == _panelHoverRow && _panelHoverReveal;
                LayeredCanvas.FillRoundedRect(span, w, bx, by, btnW, bh, S(5), 89, 105, 204, btnHot ? 0.24 : 0.12);
                LayeredCanvas.DrawText(span, w, "位置", bx, by, btnW, bh, S(11), true, 89, 105, 204, 1.0, LayeredCanvas.DtCenter);
            }
        }

        // 3. 待处理建议行
        int sugY = S(252), sugH = S(36);
        int pending = _host.PendingCount?.Invoke() ?? 0;
        LayeredCanvas.FillRoundedRect(span, w, pad, sugY, w - pad * 2, sugH, S(8), 243, 245, 250, 1.0);
        var sugLabel = pending > 0 ? $"待处理建议 · {pending} 项" : "待处理建议 · 暂无";
        byte sr = pending > 0 ? (byte)217 : (byte)55;
        byte sg = pending > 0 ? (byte)119 : (byte)62;
        byte sb = pending > 0 ? (byte)6 : (byte)78;
        LayeredCanvas.DrawText(span, w, sugLabel, pad + S(10), sugY, w - pad * 2 - S(64), sugH, S(12.5), pending > 0, sr, sg, sb, 1.0);
        LayeredCanvas.DrawText(span, w, "查看 ›", w - pad - S(56), sugY, S(48), sugH, S(12), true, 89, 105, 204, 1.0, LayeredCanvas.DtRight);

        // 4. 自动整理暂停开关行
        int pauseY = S(296), pauseH = S(36);
        bool paused = _host.IsPaused?.Invoke() ?? false;
        LayeredCanvas.FillRoundedRect(span, w, pad, pauseY, w - pad * 2, pauseH, S(8), 243, 245, 250, 1.0);
        LayeredCanvas.DrawText(span, w, "后台自动整理", pad + S(10), pauseY, w - pad * 2 - S(90), pauseH, S(12.5), false, 35, 40, 52, 1.0);
        int pillW = S(76), pillX = w - pad - pillW - S(6), pillY = pauseY + S(6), pillH = pauseH - S(12);
        if (paused)
        {
            LayeredCanvas.FillRoundedRect(span, w, pillX, pillY, pillW, pillH, S(12), 217, 119, 6, 0.18);
            LayeredCanvas.DrawText(span, w, "已暂停 · 恢复", pillX, pillY, pillW, pillH, S(11), true, 217, 119, 6, 1.0, LayeredCanvas.DtCenter);
        }
        else
        {
            LayeredCanvas.FillRoundedRect(span, w, pillX, pillY, pillW, pillH, S(12), 46, 160, 90, 0.18);
            LayeredCanvas.DrawText(span, w, "运行中 · 暂停", pillX, pillY, pillW, pillH, S(11), true, 46, 160, 90, 1.0, LayeredCanvas.DtCenter);
        }

        var pos = new Point { X = px, Y = py };
        var extent = new Point { X = w, Y = h };
        var origin = new Point();
        var blend = new BlendFunction { SourceAlpha = 255, Format = 1 };
        UpdateLayeredWindow(_panelWindow, screen, &pos, &extent, memory, &origin, 0, blend, 2);

        SelectObject(memory, previous);
        DeleteObject(bitmap);
        DeleteDC(memory);
        _ = ReleaseDC(0, screen);
    }

    // ── 窗口过程 ─────────────────────────────────────────────

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint BallWndProc(nint window, uint message, nuint wParam, nint lParam)
    {
        var ball = _current;
        if (ball is null)
            return DefWindowProcW(window, message, wParam, lParam);
        if (ball.MessageHook?.Invoke(message, wParam) == true)
            return 0;

        switch (message)
        {
            case WmNcHitTest:
                return HitClient;

            case WmSysCommand when (wParam & 0xFFF0) == ScMinimize:
                // 拦截 Win+D / 全部最小化对悬浮球的最小化指令，保持常态贴边可见。
                return 0;

            case WmWindowPosChanging when lParam != 0 && !ball._hiddenForFullscreen && !ball._closing:
                var wp = (WindowPos*)lParam;
                wp->Flags &= ~SwpHideWindow;
                if ((wp->Flags & SwpNoZOrder) == 0 && wp->HwndInsertAfter != HwndTopmost && (ball._panelWindow == 0 || wp->HwndInsertAfter != ball._panelWindow))
                    wp->HwndInsertAfter = HwndTopmost;
                return 0;

            case WmMouseMove:
                if (!ball._trackingLeave)
                {
                    var tme = new TrackMouseEventOptions { Size = (uint)sizeof(TrackMouseEventOptions), Flags = TmeLeave, Window = window };
                    TrackMouseEvent(ref tme);
                    ball._trackingLeave = true;
                }
                if (!ball._mouseInside)
                {
                    ball._mouseInside = true;
                    if (ball.State == BallState.Idle && ball._docked)
                        ball.RenderBall();
                }
                if (ball._pointerDown && GetCursorPos(out var cur))
                {
                    int dx = cur.X - ball._pressScreen.X, dy = cur.Y - ball._pressScreen.Y;
                    if (!ball._draggingBall && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
                    {
                        ball._draggingBall = true;
                        ball.HidePanel();
                    }
                    if (ball._draggingBall)
                    {
                        ball._orbX = ball._dragStartOrbX + dx;
                        ball._orbY = ball._dragStartOrbY + dy;
                        ball._docked = false;
                        ball.RenderBall();
                    }
                }
                return 0;

            case WmMouseLeave:
                ball._trackingLeave = false;
                ball._mouseInside = false;
                if (ball.State == BallState.Idle && ball._docked && !ball._panelOpen)
                    ball.RenderBall();
                return 0;

            case WmLButtonDown:
                GetCursorPos(out ball._pressScreen);
                // 若当前显示完成气泡，点气泡按钮或气泡主体立即响应，不等单击计时器
                if (ball.State is BallState.Done or BallState.NeedsConfirm && !string.IsNullOrEmpty(ball._bubbleText))
                {
                    GetWindowRect(window, out var wr);
                    int lx = ball._pressScreen.X - wr.Left, ly = ball._pressScreen.Y - wr.Top;
                    if (Contains(ball._bubbleActionRect, lx, ly))
                    {
                        if (ball.State == BallState.NeedsConfirm)
                        {
                            ball._host.OpenUi?.Invoke("--page automation");
                            ball.SetState(BallState.Idle);
                        }
                        else if (ball._canUndoBubble && ball._host.UndoTask?.Invoke(ball._lastTaskId) == true)
                        {
                            ball._bubbleText = "已撤销回原位";
                            ball._canUndoBubble = false;
                            ball.RenderBall();
                            SetTimer(window, DoneTimer, 1800, 0);
                        }
                        else
                        {
                            ball._host.OpenUi?.Invoke("--page timeline");
                            ball.SetState(BallState.Idle);
                        }
                        return 0;
                    }
                    if (Contains(ball._bubbleBodyRect, lx, ly))
                    {
                        var page = ball.State == BallState.NeedsConfirm ? "--page automation" : "--page timeline";
                        ball._host.OpenUi?.Invoke(page);
                        ball.SetState(BallState.Idle);
                        return 0;
                    }
                }
                ball._pointerDown = true;
                ball._draggingBall = false;
                ball._dragStartOrbX = ball._orbX;
                ball._dragStartOrbY = ball._orbY;
                SetCapture(window);
                return 0;

            case WmLButtonUp:
                if (ball._pointerDown)
                {
                    ball._pointerDown = false;
                    ReleaseCapture();
                    if (ball._draggingBall)
                    {
                        ball._draggingBall = false;
                        ball.SnapAndPersistPlacement();
                        ball.RenderBall();
                    }
                    else
                    {
                        SetTimer(window, ClickTimer, 190, 0);
                    }
                }
                return 0;

            case WmLButtonDblClk:
                KillTimer(window, ClickTimer);
                ball._pointerDown = false;
                ball._draggingBall = false;
                ReleaseCapture();
                ball.HidePanel();
                ball._host.OpenUi?.Invoke(null);
                return 0;

            case WmTimer when wParam == ClickTimer:
                KillTimer(window, ClickTimer);
                ball.ToggleQuickPanel();
                return 0;

            case WmTimer when wParam == SpinTimer:
                ball._spinAngle += 0.38;
                ball.RenderBall();
                return 0;

            case WmTimer when wParam == DoneTimer:
                KillTimer(window, DoneTimer);
                ball._bubbleText = "";
                ball.SetState(BallState.Idle);
                return 0;

            case WmTimer when wParam == FullscreenTimer:
                ball.UpdateFullscreenVisibility(fromShellEvent: false);
                return 0;

            case WmTimer when wParam == RaiseTimer:
                KillTimer(window, RaiseTimer);
                ball.UpdateFullscreenVisibility(fromShellEvent: true);
                return 0;

            case WmBallRefresh:
                ball.RenderBall();
                if (ball._panelOpen)
                    ball.RenderPanel();
                return 0;

            case WmDropCompleted:
                ball.OnDropBatchCompleted();
                return 0;

            case WmDpiChanged:
                var newDpi = (uint)(wParam & 0xFFFF);
                if (newDpi > 0 && newDpi != ball._dpi)
                {
                    ball._dpi = newDpi;
                    if (lParam != 0)
                    {
                        var suggested = *(Rect*)lParam;
                        ball._orbX = suggested.Left;
                        ball._orbY = suggested.Top;
                    }
                    ball.SnapAndPersistPlacement();
                    ball.RenderBall();
                }
                return 0;

            case WmDisplayChange:
                ball.InitializePlacement();
                ball.RenderBall();
                return 0;

            case WmClose:
                ball._closing = true;
                KillTimer(window, FullscreenTimer);
                KillTimer(window, RaiseTimer);
                ball.HidePanel();
                if (ball._panelWindow != 0)
                {
                    DestroyWindow(ball._panelWindow);
                    ball._panelWindow = 0;
                }
                RevokeDragDrop(window);
                DestroyWindow(window);
                return 0;

            case WmDestroy:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint PanelWndProc(nint window, uint message, nuint wParam, nint lParam)
    {
        var ball = _current;
        if (ball is null || !ball._panelOpen)
            return DefWindowProcW(window, message, wParam, lParam);

        switch (message)
        {
            case WmActivate:
                if ((wParam & 0xFFFF) == 0 && lParam != ball._window)
                    ball.HidePanel();
                return 0;

            case WmMouseMove:
                int mx = (short)(lParam & 0xFFFF), my = (short)((lParam >> 16) & 0xFFFF);
                ball.OnPanelMouseMove(mx, my);
                return 0;

            case WmLButtonUp:
                int cx = (short)(lParam & 0xFFFF), cy = (short)((lParam >> 16) & 0xFFFF);
                ball.OnPanelClick(cx, cy);
                return 0;

            case WmKeyDown:
                ball.OnPanelKeyDown((int)wParam);
                return 0;

            case WmChar:
                char ch = (char)wParam;
                if (ch > ' ' && !char.IsControl(ch))
                {
                    ball.HidePanel();
                    ball._host.OpenSearchBar?.Invoke(ch.ToString());
                }
                return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private void OnPanelMouseMove(int mx, int my)
    {
        int listTop = S(74), rowH = S(34), pad = S(12), w = S(PanelWidthLogical), btnW = S(44);
        int row = my >= listTop && my < listTop + 5 * rowH ? (my - listTop) / rowH : -1;
        if (row >= _panelFiles.Count)
            row = -1;
        bool overReveal = row >= 0 && mx >= w - pad - btnW && mx <= w - pad;
        if (row != _panelHoverRow || overReveal != _panelHoverReveal)
        {
            _panelHoverRow = row;
            _panelHoverReveal = overReveal;
            if (row >= 0)
                _panelSelectedIndex = row;
            RenderPanel();
        }
    }

    private void OnPanelClick(int mx, int my)
    {
        int pad = S(12), w = S(PanelWidthLogical);
        if (mx < pad - S(4) || mx > w - pad + S(4))
            return;

        // 1. 搜索框
        if (my >= S(12) && my <= S(46))
        {
            HidePanel();
            _host.OpenSearchBar?.Invoke("");
            return;
        }

        // 2. 最近整理文件行
        int listTop = S(74), rowH = S(34), btnW = S(44);
        if (my >= listTop && my < listTop + 5 * rowH)
        {
            int row = (my - listTop) / rowH;
            if (row >= 0 && row < _panelFiles.Count)
            {
                var item = _panelFiles[row];
                HidePanel();
                if (mx >= w - pad - btnW)
                    RevealFile(item.Path);
                else
                    OpenFileDefault(item.Path);
            }
            return;
        }

        // 3. 待处理建议
        if (my >= S(252) && my <= S(288))
        {
            HidePanel();
            _host.OpenUi?.Invoke("--page automation");
            return;
        }

        // 4. 暂停/恢复开关
        if (my >= S(296) && my <= S(332))
        {
            _host.TogglePause?.Invoke();
            RenderPanel();
        }
    }

    private void OnPanelKeyDown(int vk)
    {
        switch (vk)
        {
            case 0x1B: // Esc
                HidePanel();
                break;
            case 0x26: // Up
                if (_panelFiles.Count > 0)
                {
                    _panelSelectedIndex = Math.Max(0, _panelSelectedIndex - 1);
                    RenderPanel();
                }
                break;
            case 0x28: // Down
                if (_panelFiles.Count > 0)
                {
                    _panelSelectedIndex = Math.Min(Math.Min(4, _panelFiles.Count - 1), _panelSelectedIndex + 1);
                    RenderPanel();
                }
                break;
            case 0x20: // Space -> 快速预览
                if (_panelSelectedIndex >= 0 && _panelSelectedIndex < _panelFiles.Count)
                {
                    var path = _panelFiles[_panelSelectedIndex].Path;
                    HidePanel();
                    _host.OpenQuickPreview?.Invoke(path);
                }
                break;
            case 0x0D: // Enter -> 打开选中文件或打开搜索条
                if (_panelSelectedIndex >= 0 && _panelSelectedIndex < _panelFiles.Count)
                {
                    var path = _panelFiles[_panelSelectedIndex].Path;
                    HidePanel();
                    OpenFileDefault(path);
                }
                else
                {
                    HidePanel();
                    _host.OpenSearchBar?.Invoke("");
                }
                break;
        }
    }

    private void RevealFile(string path)
    {
        if (_host.RevealInExplorer is not null)
        {
            _host.RevealInExplorer(path);
            return;
        }
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose(); } catch { }
    }

    private static void OpenFileDefault(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); } catch { }
    }

    private static bool Contains(Rect r, int x, int y) => x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    private static List<string> ReadPaths(IDataObject data)
    {
        var paths = new List<string>();
        if (data.GetData(FormatEtc.FileDrop, out var medium) != 0)
            return paths;
        try
        {
            var count = DragQueryFileW(medium.Handle, uint.MaxValue, null, 0);
            var buffer = stackalloc char[32768];
            for (uint index = 0; index < count; index++)
            {
                var length = DragQueryFileW(medium.Handle, index, buffer, 32768);
                if (length > 0)
                    paths.Add(new string(buffer, 0, (int)length));
            }
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
        return paths;
    }

    [GeneratedComClass]
    private sealed partial class DropTarget(FloatingBall ball) : IDropTarget
    {
        private bool _accepts;

        public int DragEnter(IDataObject data, uint keys, Point point, ref uint effect)
        {
            _accepts = data.QueryGetData(FormatEtc.FileDrop) == 0;
            effect = _accepts ? DropEffectCopy : DropEffectNone;
            if (_accepts)
            {
                ball.HidePanel();
                ball._hoverLibs = ball._host.RecentLibraries?.Invoke() ?? [];
                ball.ActiveZone = 0;
                ball.SetState(BallState.Hover);
                if (point.X != 0 || point.Y != 0)
                {
                    var z = ball.HitTestZone(point);
                    if (z != ball.ActiveZone)
                    {
                        ball.ActiveZone = z;
                        ball.RenderBall();
                    }
                }
            }
            return 0;
        }

        public int DragOver(uint keys, Point point, ref uint effect)
        {
            effect = _accepts ? DropEffectCopy : DropEffectNone;
            if (_accepts && (point.X != 0 || point.Y != 0))
            {
                var z = ball.HitTestZone(point);
                if (z != ball.ActiveZone)
                {
                    ball.ActiveZone = z;
                    ball.RenderBall();
                }
            }
            return 0;
        }

        public int DragLeave()
        {
            ball.SetState(ball._workerRunning != 0 ? BallState.Processing : BallState.Idle);
            return 0;
        }

        public int Drop(IDataObject data, uint keys, Point point, ref uint effect)
        {
            var paths = _accepts ? ReadPaths(data) : [];
            effect = paths.Count > 0 ? DropEffectCopy : DropEffectNone;
            var zone = (point.X != 0 || point.Y != 0) ? ball.HitTestZone(point) : ball.ActiveZone;
            if (paths.Count > 0)
                ball.EnqueueDrop(paths, zone);
            else
                ball.SetState(ball._workerRunning != 0 ? BallState.Processing : BallState.Idle);
            return 0;
        }
    }
}

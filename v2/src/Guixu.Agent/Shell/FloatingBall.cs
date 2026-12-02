using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

internal enum BallState
{
    Idle,
    Hover,
    Done,
}

/// <summary>
/// 悬浮球：一个置顶、不抢焦点、带逐像素透明度的小窗口，直接用系统分层窗口绘制，不依赖界面框架。
/// 可以拖动位置；把文件拖到球上会回调 <c>onDrop</c>。必须在它自己的单线程套间线程上运行。
/// 这是阶段 0 的小样：只有待机、文件悬停、完成三种外观，没有投放区和快捷面板。
/// </summary>
internal sealed unsafe partial class FloatingBall(Action<IReadOnlyList<string>> onDrop)
{
    private const int LogicalSize = 72;
    private const nuint DoneTimer = 1;

    private static FloatingBall? _current;
    private static readonly StrategyBasedComWrappers Com = new();

    private nint _window;
    private int _size;
    private nint _dropTarget;

    public BallState State { get; private set; }
    public nint Window => _window;
    public bool DropRegistered { get; private set; }

    /// <summary>窗口消息的额外处理，自检用。返回 true 表示已处理。</summary>
    public Func<uint, nuint, bool>? MessageHook { get; set; }

    public Rect Bounds
    {
        get
        {
            GetWindowRect(_window, out var rect);
            return rect;
        }
    }

    /// <summary>创建窗口并运行消息循环，直到窗口被关闭。</summary>
    public void Run(Action? ready = null)
    {
        _current = this;
        _ = OleInitialize(0);
        _size = (int)(LogicalSize * GetDpiForSystem() / 96.0);
        SystemParametersInfoW(0x30, 0, out var work, 0);
        var instance = GetModuleHandleW(0);
        fixed (char* className = "GuixuFloatingBall")
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                WindowProc = (nint)(delegate* unmanaged<nint, uint, nuint, nint, nint>)&WindowProc,
                Instance = instance,
                Cursor = LoadCursorW(0, 32649),
                ClassName = (nint)className,
            };
            RegisterClassExW(windowClass);
            _window = CreateWindowExW(ExLayered | ExTopmost | ExToolWindow | ExNoActivate, className, className, WsPopup,
                work.Right - _size - 8, work.Top + (work.Bottom - work.Top - _size) / 2, _size, _size, 0, 0, instance, 0);
        }
        if (_window == 0)
            throw new InvalidOperationException("悬浮球窗口创建失败：" + Marshal.GetLastPInvokeError());
        Render();
        ShowWindow(_window, ShowNoActivate);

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
        if (_dropTarget != 0)
            Marshal.Release(_dropTarget);
        _current = null;
    }

    /// <summary>可以从任意线程调用。</summary>
    public void Close() => PostMessageW(_window, WmClose, 0, 0);

    /// <summary>自检用：系统在拖放时调用的就是这个接口指针。</summary>
    public nint DropTargetPointer => _dropTarget;

    private void SetState(BallState state)
    {
        State = state;
        Render();
        if (state == BallState.Done)
            SetTimer(_window, DoneTimer, 1800, 0);
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
    {
        var ball = _current;
        if (ball is not null && ball.MessageHook?.Invoke(message, wParam) == true)
            return 0;
        switch (message)
        {
            case WmNcHitTest:
                // 整个球都当作标题栏，系统就会替我们处理拖动。
                return HitCaption;
            case WmTimer when wParam == DoneTimer && ball is not null:
                KillTimer(window, DoneTimer);
                ball.SetState(BallState.Idle);
                return 0;
            case WmClose:
                RevokeDragDrop(window);
                DestroyWindow(window);
                return 0;
            case WmDestroy:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    /// <summary>把当前状态画进一张带透明度的位图并交给系统合成。</summary>
    private void Render()
    {
        var size = _size;
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(memory, header, 0, out var bits, 0, 0);
        var previous = SelectObject(memory, bitmap);
        Paint(new Span<uint>((void*)bits, size * size), size, State);
        var extent = new Point { X = size, Y = size };
        var origin = new Point();
        var blend = new BlendFunction { SourceAlpha = 255, Format = 1 };
        UpdateLayeredWindow(_window, screen, null, &extent, memory, &origin, 0, blend, 2);
        SelectObject(memory, previous);
        DeleteObject(bitmap);
        DeleteDC(memory);
        _ = ReleaseDC(0, screen);
    }

    /// <summary>纯计算的绘制：圆面、内环，完成时画对勾。边缘按覆盖率抗锯齿，颜色预乘透明度。</summary>
    internal static void Paint(Span<uint> pixels, int size, BallState state)
    {
        var (red, green, blue, opacity, radius) = state switch
        {
            BallState.Hover => (89, 105, 204, 1.0, 0.47),
            BallState.Done => (46, 160, 90, 1.0, 0.40),
            _ => (89, 105, 204, 0.82, 0.33),
        };
        double center = size / 2.0, outer = size * radius, ring = outer * 0.52, stroke = Math.Max(1.5, size / 28.0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                double dx = x + 0.5 - center, dy = y + 0.5 - center, distance = Math.Sqrt(dx * dx + dy * dy);
                var coverage = Math.Clamp(outer - distance + 0.5, 0, 1) * opacity;
                if (coverage <= 0)
                {
                    pixels[y * size + x] = 0;
                    continue;
                }
                var mark = state == BallState.Done
                    ? Math.Max(Segment(dx, dy, -ring * 0.75, 0, -ring * 0.15, ring * 0.6, stroke), Segment(dx, dy, -ring * 0.15, ring * 0.6, ring * 0.85, -ring * 0.55, stroke))
                    : Math.Clamp(stroke - Math.Abs(distance - ring) + 0.5, 0, 1);
                double r = red + (255 - red) * mark, g = green + (255 - green) * mark, b = blue + (255 - blue) * mark;
                var alpha = (uint)Math.Round(coverage * 255);
                pixels[y * size + x] = (alpha << 24) | ((uint)(r * coverage) << 16) | ((uint)(g * coverage) << 8) | (uint)(b * coverage);
            }
        }
    }

    private static double Segment(double px, double py, double ax, double ay, double bx, double by, double stroke)
    {
        double vx = bx - ax, vy = by - ay, t = Math.Clamp(((px - ax) * vx + (py - ay) * vy) / (vx * vx + vy * vy), 0, 1);
        double dx = px - (ax + vx * t), dy = py - (ay + vy * t);
        return Math.Clamp(stroke - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
    }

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
                ball.SetState(BallState.Hover);
            return 0;
        }

        public int DragOver(uint keys, Point point, ref uint effect)
        {
            effect = _accepts ? DropEffectCopy : DropEffectNone;
            return 0;
        }

        public int DragLeave()
        {
            ball.SetState(BallState.Idle);
            return 0;
        }

        public int Drop(IDataObject data, uint keys, Point point, ref uint effect)
        {
            var paths = _accepts ? ReadPaths(data) : [];
            effect = paths.Count > 0 ? DropEffectCopy : DropEffectNone;
            ball.SetState(paths.Count > 0 ? BallState.Done : BallState.Idle);
            if (paths.Count > 0)
                ball._onDrop(paths);
            return 0;
        }
    }

    private readonly Action<IReadOnlyList<string>> _onDrop = onDrop;
}

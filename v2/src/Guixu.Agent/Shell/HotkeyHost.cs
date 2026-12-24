using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Guixu.Core;
using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 全局快速搜索热键宿主：在独立消息窗口上注册和动态切换热键，不占用界面内存；
/// 注册失败（例如本机已被其他工具占用）时记录冲突状态，供设置页提示用户另选。
/// </summary>
internal sealed unsafe class HotkeyHost : IDisposable
{
    private const int HotkeyId = 1;
    private const uint WmRebind = 0x8000 + 60;

    private static HotkeyHost? _instance;

    private readonly Action _onTriggered;
    private readonly Lock _gate = new();
    private readonly ManualResetEventSlim _ready = new();
    private nint _window;
    private string _hotkeySpec;
    private bool _registered;
    private bool _conflict;

    public HotkeyHost(string initialHotkey, Action onTriggered)
    {
        _hotkeySpec = string.IsNullOrWhiteSpace(initialHotkey) ? HotkeyParser.DefaultHotkey : initialHotkey;
        _onTriggered = onTriggered;
    }

    public (bool Registered, bool Conflict) State
    {
        get
        {
            lock (_gate)
                return (_registered, _conflict);
        }
    }

    public void Start()
    {
        var thread = new Thread(RunLoop) { IsBackground = true, Name = "GuixuHotkey" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public void UpdateHotkey(string spec)
    {
        lock (_gate)
            _hotkeySpec = string.IsNullOrWhiteSpace(spec) ? HotkeyParser.DefaultHotkey : spec;
        if (_window != 0)
            PostMessageW(_window, WmRebind, 0, 0);
    }

    public void Dispose()
    {
        if (_window != 0)
            PostMessageW(_window, WmClose, 0, 0);
    }

    private void RunLoop()
    {
        _instance = this;
        var instance = GetModuleHandleW(0);
        fixed (char* className = "GuixuHotkeyHost")
        {
            var wc = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                WindowProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WndProc,
                Instance = instance,
                ClassName = (nint)className,
            };
            RegisterClassExW(wc);
            _window = CreateWindowExW(0, className, className, 0, 0, 0, 0, 0, 0, 0, instance, 0);
        }
        if (_window == 0)
        {
            _ready.Set();
            return;
        }
        ApplyBinding();
        _ready.Set();

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(msg);
            DispatchMessageW(msg);
        }
        UnregisterHotKey(_window, HotkeyId);
        _window = 0;
    }

    private void ApplyBinding()
    {
        UnregisterHotKey(_window, HotkeyId);
        string spec;
        lock (_gate)
            spec = _hotkeySpec;
        if (!HotkeyParser.TryParse(spec, out var parsed, out _))
        {
            lock (_gate)
            {
                _registered = false;
                _conflict = true;
            }
            return;
        }
        var ok = RegisterHotKey(_window, HotkeyId, parsed.Modifiers | HotkeyParser.ModNoRepeat, parsed.VirtualKey);
        lock (_gate)
        {
            _registered = ok;
            _conflict = !ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint window, uint message, nuint wParam, nint lParam)
    {
        var host = _instance;
        if (host is not null)
        {
            if (message == WmHotkey && (int)wParam == HotkeyId)
            {
                Task.Run(host._onTriggered);
                return 0;
            }
            if (message == WmRebind)
            {
                host.ApplyBinding();
                return 0;
            }
            if (message == WmClose)
            {
                DestroyWindow(window);
                return 0;
            }
            if (message == WmDestroy)
            {
                PostQuitMessage(0);
                return 0;
            }
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }
}

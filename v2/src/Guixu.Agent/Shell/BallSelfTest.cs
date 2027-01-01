using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Guixu.Core;
using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 阶段 3 悬浮球自检：
/// 验证待机贴边、拖入展开四个投放区、悬停切换投放区、投放排队处理与完成气泡、
/// 无规则命中橙色待确认角标、单击快捷面板开关、以及全屏独占自动隐藏与恢复。
/// </summary>
internal static unsafe class BallSelfTest
{
    private static readonly Guid DataObjectHandler = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private const nuint StepEnter = 10, StepZones = 11, StepDropAuto = 12, StepCheckDone = 13, StepConfirm = 14, StepPanelAndFs = 15, StepQuit = 16;

    public static int Run(string file)
    {
        file = Path.GetFullPath(file);
        var received = new List<(string Path, string Zone, string? LibId)>();
        var states = new List<string>();
        var failures = new List<string>();
        var hotkey = false;
        var simulatedFullscreen = false;
        var forceConfirm = false;

        FloatingBall ball = null!;
        var host = new FloatingBallHost
        {
            ExecuteDrop = (paths, zone, libId) =>
            {
                foreach (var p in paths)
                    received.Add((p, zone, libId));
                Thread.Sleep(90);
                return forceConfirm
                    ? new BallDropOutcome(0, paths.Count, 0, 0, "未命中规则，已进建议列表", null, NeedsConfirm: true)
                    : new BallDropOutcome(paths.Count, 0, 0, 1, "已归入 1 个位置", "selftest-task", NeedsConfirm: false);
            },
            PendingCount = () => forceConfirm ? 1 : 0,
            RecentLibraries = () => [("lib-work", "办公票据"), ("lib-study", "学习资料")],
            RecentFiles = () => [new RecentOrganizedItem(file, Path.GetFileName(file), "办公票据", "selftest-task", "2026-12-06T22:00:00")],
            FullscreenDetector = () => simulatedFullscreen,
        };
        ball = new FloatingBall(host);

        var com = new StrategyBasedComWrappers();
        IDropTarget? target = null;
        IDataObject? data = null;

        ball.MessageHook = (message, id) =>
        {
            if (message != WmTimer || id < StepEnter)
                return false;
            KillTimer(ball.Window, id);
            var effect = DropEffectCopy;
            switch (id)
            {
                case StepEnter:
                    target = (IDropTarget)com.GetOrCreateObjectForComInstance(ball.DropTargetPointer, CreateObjectFlags.None);
                    data = ShellDataObject(com, file);
                    if (data is null)
                        failures.Add("系统没有为测试文件生成拖放数据");
                    else if (target.DragEnter(data, 0, default, ref effect) != 0 || effect != DropEffectCopy)
                        failures.Add("拖入未被接受");
                    states.Add(ball.State.ToString());
                    SetTimer(ball.Window, StepZones, 120, 0);
                    break;

                case StepZones:
                    // 验证四个投放区（0=自动分类，1=库1，3=收集箱）坐标命中切换
                    var r = ball.Bounds;
                    int w = r.Right - r.Left, h = r.Bottom - r.Top;
                    target!.DragOver(0, new Point { X = r.Left + w / 4, Y = r.Top + h / 2 }, ref effect);
                    if (ball.ActiveZone != 1)
                        failures.Add($"库1投放区未命中：{ball.ActiveZone}");
                    target.DragOver(0, new Point { X = r.Left + w * 3 / 4, Y = r.Top + h / 2 }, ref effect);
                    if (ball.ActiveZone != 2)
                        failures.Add($"库2投放区未命中：{ball.ActiveZone}");
                    target.DragOver(0, new Point { X = r.Left + w / 2, Y = r.Top + h * 7 / 8 }, ref effect);
                    if (ball.ActiveZone != 3)
                        failures.Add($"收集箱投放区未命中：{ball.ActiveZone}");
                    target.DragOver(0, new Point { X = r.Left + w / 2, Y = r.Top + h / 6 }, ref effect);
                    if (ball.ActiveZone != 0)
                        failures.Add($"默认自动分类投放区未命中：{ball.ActiveZone}");
                    SetTimer(ball.Window, StepDropAuto, 120, 0);
                    break;

                case StepDropAuto:
                    if (data is not null && target!.Drop(data, 0, default, ref effect) != 0)
                        failures.Add("放下失败");
                    states.Add(ball.State.ToString()); // Processing
                    SetTimer(ball.Window, StepCheckDone, 280, 0);
                    break;

                case StepCheckDone:
                    states.Add(ball.State.ToString()); // Done
                    forceConfirm = true;
                    target!.DragEnter(data!, 0, default, ref effect);
                    target.Drop(data!, 0, default, ref effect);
                    SetTimer(ball.Window, StepConfirm, 280, 0);
                    break;

                case StepConfirm:
                    states.Add(ball.State.ToString()); // NeedsConfirm
                    SetTimer(ball.Window, StepPanelAndFs, 120, 0);
                    break;

                case StepPanelAndFs:
                    // 验证非全屏下 Win+D / 外部最小化或压底指令不会把悬浮球隐藏或降层
                    SendMessageW(ball.Window, WmSysCommand, ScMinimize, 0);
                    SetWindowPos(ball.Window, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    ball.CheckFullscreenNow();
                    if (!IsWindowVisible(ball.Window) || IsIconic(ball.Window) || ((ulong)GetWindowLongPtrW(ball.Window, GwlExStyle) & ExTopmost) == 0)
                        failures.Add("非全屏下悬浮球未能保持常态可见与置顶");
                    ball.ToggleQuickPanel();
                    if (!ball.PanelOpen)
                        failures.Add("快捷面板未能展开");
                    simulatedFullscreen = true;
                    ball.CheckFullscreenNow();
                    if (!ball.HiddenForFullscreen || ball.PanelOpen)
                        failures.Add("全屏场景未自动隐藏悬浮球与快捷面板");
                    simulatedFullscreen = false;
                    ball.CheckFullscreenNow();
                    if (ball.HiddenForFullscreen || !IsWindowVisible(ball.Window))
                        failures.Add("退出全屏后悬浮球未自动恢复显示");
                    SetTimer(ball.Window, StepQuit, 120, 0);
                    break;

                default:
                    ball.Close();
                    break;
            }
            return true;
        };

        var thread = new Thread(() => ball.Run(() =>
        {
            var bounds = ball.Bounds;
            Console.WriteLine($"RECT {bounds.Left} {bounds.Top} {bounds.Right - bounds.Left} {bounds.Bottom - bounds.Top}");
            hotkey = RegisterHotKey(ball.Window, 1, 0x1 | 0x4000, 0x53);
            if (hotkey)
                UnregisterHotKey(ball.Window, 1);
            states.Add(ball.State.ToString());
            SetTimer(ball.Window, StepEnter, 120, 0);
        }));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (!ball.DropRegistered)
            failures.Add("拖放注册失败");
        if (received.Count != 2 || !string.Equals(received[0].Path, file, StringComparison.OrdinalIgnoreCase) || received[0].Zone != "auto")
            failures.Add($"收到的投放记录不对：{string.Join(" | ", received.Select(x => $"{x.Path}@{x.Zone}"))}");
        if (!states.SequenceEqual(["Idle", "Hover", "Processing", "Done", "NeedsConfirm"]))
            failures.Add($"状态顺序不对：{string.Join(" -> ", states)}");

        Console.WriteLine($"states   {string.Join(" -> ", states)}");
        Console.WriteLine($"received {string.Join(" | ", received.Select(x => $"{x.Zone}:{Path.GetFileName(x.Path)}"))}");
        Console.WriteLine($"hotkey   Alt+S {(hotkey ? "可注册" : "已被占用（设置页将提示改键）")}");
        Console.WriteLine(failures.Count == 0 ? "PASS" : "FAIL " + string.Join("；", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    private static IDataObject? ShellDataObject(StrategyBasedComWrappers com, string file)
    {
        if (SHCreateItemFromParsingName(file, 0, Iids.ShellItem, out var itemPointer) != 0)
            return null;
        try
        {
            var item = (IShellItem)com.GetOrCreateObjectForComInstance(itemPointer, CreateObjectFlags.None);
            if (item.BindToHandler(0, DataObjectHandler, Iids.DataObject, out var dataPointer) != 0)
                return null;
            try
            {
                return (IDataObject)com.GetOrCreateObjectForComInstance(dataPointer, CreateObjectFlags.None);
            }
            finally
            {
                Marshal.Release(dataPointer);
            }
        }
        finally
        {
            Marshal.Release(itemPointer);
        }
    }
}

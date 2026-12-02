using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 悬浮球自检：显示悬浮球，然后用系统为一个真实文件生成的拖放数据，
/// 通过注册给系统的那个接口指针依次调用“拖入”和“放下”，核对收到的路径。
/// 它覆盖了窗口创建、分层绘制、拖放注册和文件路径读取；没有覆盖的只有真实的鼠标拖动。
/// 每个状态停留约 2 秒，方便截图。
/// </summary>
internal static unsafe class BallSelfTest
{
    private static readonly Guid DataObjectHandler = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private const nuint EnterTimer = 10, DropTimer = 11, QuitTimer = 12;

    public static int Run(string file)
    {
        file = Path.GetFullPath(file);
        var received = new List<string>();
        var states = new List<string>();
        var failures = new List<string>();
        var hotkey = false;
        FloatingBall ball = null!;
        ball = new FloatingBall(received.AddRange);
        var com = new StrategyBasedComWrappers();
        IDropTarget? target = null;
        IDataObject? data = null;

        ball.MessageHook = (message, id) =>
        {
            if (message != WmTimer || id < EnterTimer)
                return false;
            KillTimer(ball.Window, id);
            var effect = DropEffectCopy;
            switch (id)
            {
                case EnterTimer:
                    target = (IDropTarget)com.GetOrCreateObjectForComInstance(ball.DropTargetPointer, CreateObjectFlags.None);
                    data = ShellDataObject(com, file);
                    if (data is null)
                        failures.Add("系统没有为测试文件生成拖放数据");
                    else if (target.DragEnter(data, 0, default, ref effect) != 0 || effect != DropEffectCopy)
                        failures.Add("拖入未被接受");
                    states.Add(ball.State.ToString());
                    SetTimer(ball.Window, DropTimer, 2000, 0);
                    break;
                case DropTimer:
                    if (data is not null && target!.Drop(data, 0, default, ref effect) != 0)
                        failures.Add("放下失败");
                    states.Add(ball.State.ToString());
                    SetTimer(ball.Window, QuitTimer, 2500, 0);
                    break;
                default:
                    states.Add(ball.State.ToString());
                    ball.Close();
                    break;
            }
            return true;
        };

        var thread = new Thread(() => ball.Run(() =>
        {
            var bounds = ball.Bounds;
            Console.WriteLine($"RECT {bounds.Left} {bounds.Top} {bounds.Right - bounds.Left} {bounds.Bottom - bounds.Top}");
            // 只探测 Alt+空格 能否注册为全局热键，立即注销，不占用它。
            hotkey = RegisterHotKey(ball.Window, 1, 0x1 | 0x4000, 0x20);
            if (hotkey)
                UnregisterHotKey(ball.Window, 1);
            states.Add(ball.State.ToString());
            SetTimer(ball.Window, EnterTimer, 2000, 0);
        }));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (!ball.DropRegistered)
            failures.Add("拖放注册失败");
        if (received.Count != 1 || !string.Equals(received[0], file, StringComparison.OrdinalIgnoreCase))
            failures.Add($"收到的路径不对：{string.Join(" | ", received)}");
        if (!states.SequenceEqual(["Idle", "Hover", "Done", "Idle"]))
            failures.Add($"状态顺序不对：{string.Join(",", states)}");
        Console.WriteLine($"states   {string.Join(" -> ", states)}");
        Console.WriteLine($"received {string.Join(" | ", received)}");
        Console.WriteLine($"hotkey   Alt+Space {(hotkey ? "可注册" : "已被占用")}");
        Console.WriteLine(failures.Count == 0 ? "PASS" : "FAIL " + string.Join("；", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>向系统外壳要一份代表这个文件的拖放数据，与资源管理器拖出文件时给出的是同一种对象。</summary>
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

using Guixu.App.Design;
using Guixu.App.Spike;
using Microsoft.UI.Xaml;

namespace Guixu.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        // 未处理的异常写进日志再退出，事后能查到原因（WinUI 默认只留下一个 0xC000027B 退出码）。
        UnhandledException += (_, e) => CrashLog.Write("界面线程", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("后台线程", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write("未等待的任务", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = SpikeOptions.Parse(Environment.GetCommandLineArgs());
        // 通知身份要在创建任何窗口之前设定，并且要和开始菜单快捷方式上的身份一致，Windows 才会显示通知。
        if (options.Aumid is not null)
            SetCurrentProcessExplicitAppUserModelID(options.Aumid);
        // 设计变量要在第一个窗口创建之前装进应用资源。
        Tokens.Install(Resources);
        _window = options.Design is not null
            ? new DesignWindow(options.Design, options.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light)
            : options.UseSpike
                ? new SpikeWindow(options)
                : new MainWindow(options);
        // 自检时窗口照常显示但不抢焦点，不打扰正在用电脑的人。
        if (options.SelfTest is not null)
            _window.AppWindow.Show(activateWindow: false);
        else
            _window.Activate();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
}

/// <summary>
/// 命令行：
///   --open &lt;目录&gt;     启动后直接打开这个文件夹（默认打开“下载”）
///   --pipe &lt;后缀&gt;     连接带这个后缀的后台服务管道
///   --agent &lt;程序&gt;    后台服务没在运行时启动这个 Guixu.Agent.exe（默认找同目录或 v2\artifacts\agent）
///   --data &lt;目录&gt;     自动启动后台服务时传给它的数据目录
///   --recycle &lt;目录&gt;  自动启动后台服务时传给它的回收区目录（测试用）
///   --selftest &lt;文件&gt; 主窗口自检：在 --open 指定的临时文件夹里做一遍基础操作，结果写成 JSON 后退出
///   --spike           打开阶段 0 的技术小样窗口，而不是主窗口
///   --report &lt;文件&gt;   （小样）把启动、列表、滚动和内存的实测结果写成 JSON
///   --exit            （小样）写完报告后自动退出
///   --notify          （小样）启动后发一条带“撤销”按钮的测试通知
///   --search &lt;输入&gt;   （小样）启动后向后台服务搜索并显示结果
///   --aumid &lt;身份&gt;    （小样）用这个应用身份发通知（经典通知接口）。需要开始菜单里有带同一身份的快捷方式
///   --design &lt;页面&gt;   显示一张设计稿：components、main、suggestions、timeline、recycle、search
///   --theme dark      设计稿用深色主题（默认浅色）
/// </summary>
public sealed record SpikeOptions(string? Open, string? Report, bool Exit, string? Pipe, bool Notify, string? Search, string? Design, string? Theme, string? Aumid,
    bool Spike = false, string? Agent = null, string? Data = null, string? Recycle = null, string? SelfTest = null)
{
    /// <summary>小样专用的选项出现时打开小样窗口：已有的实测脚本不用改。</summary>
    public bool UseSpike => Spike || Report is not null || Notify || Aumid is not null;

    /// <summary>自动启动后台服务时给它的参数：和界面用同一条管道、同一个数据目录。</summary>
    public string AgentArguments()
    {
        var parts = new List<string>();
        void Add(string name, string? value)
        {
            if (value is not null)
                parts.Add($"{name} \"{value.TrimEnd('\\')}\"");
        }
        Add("--pipe", Pipe);
        Add("--data", Data);
        Add("--recycle", Recycle);
        return string.Join(' ', parts);
    }

    public static SpikeOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        return new SpikeOptions(Value("--open"), Value("--report"), args.Contains("--exit"), Value("--pipe"), args.Contains("--notify"),
            Value("--search"), Value("--design"), Value("--theme"), Value("--aumid"),
            args.Contains("--spike"), Value("--agent"), Value("--data"), Value("--recycle"), Value("--selftest"));
    }
}

using Microsoft.UI.Xaml;

namespace Guixu.App;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow(SpikeOptions.Parse(Environment.GetCommandLineArgs()));
        _window.Activate();
    }
}

/// <summary>
/// 技术小样的命令行：
///   --open &lt;目录&gt;     启动后直接打开这个文件夹
///   --report &lt;文件&gt;   把启动、列表、滚动和内存的实测结果写成 JSON
///   --exit            写完报告后自动退出
///   --pipe &lt;后缀&gt;     连接带这个后缀的后台服务管道
///   --notify          启动后发一条带“撤销”按钮的测试通知
///   --search &lt;输入&gt;   启动后向后台服务搜索并显示结果
/// </summary>
public sealed record SpikeOptions(string? Open, string? Report, bool Exit, string? Pipe, bool Notify, string? Search)
{
    public static SpikeOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        return new SpikeOptions(Value("--open"), Value("--report"), args.Contains("--exit"), Value("--pipe"), args.Contains("--notify"), Value("--search"));
    }
}

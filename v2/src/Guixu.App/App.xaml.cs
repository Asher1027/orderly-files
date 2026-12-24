using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Guixu.App.Design;
using Guixu.App.Spike;
using Guixu.Ipc;
using Microsoft.UI.Xaml;

namespace Guixu.App;

public partial class App : Application
{
    private Window? _window;
    private MainWindow? _mainWindow;
    private SearchWindow? _searchWindow;
    private AgentLink? _standaloneAgent;
    private SpikeOptions _options = null!;
    private CancellationTokenSource? _instanceStop;

    public App()
    {
        InitializeComponent();
        // 未处理的异常写进日志再退出，事后能查到原因（WinUI 默认只留下一个 0xC000027B 退出码）。
        UnhandledException += (_, e) => CrashLog.Write("界面线程", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("后台线程", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write("未等待的任务", e.Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var options = SpikeOptions.Parse(Environment.GetCommandLineArgs());
        _options = options;
        var aumid = options.Aumid ?? "Guixu.Workstation";
        try
        {
            SetCurrentProcessExplicitAppUserModelID(aumid);
        }
        catch (Exception)
        {
        }

        // 无窗口模式：后台服务请求发送一条带“撤销”和“打开位置”按钮的经典系统通知。
        if (options.SendToast is { } encodedToast)
        {
            await SendToastAndListenAsync(encodedToast, aumid, options.Pipe);
            Exit();
            return;
        }

        // 单实例唤起：正常启动主窗口、搜索条或快速预览时，若已有运行中的界面进程则把请求传过去唤起它，本进程安静退出。
        var isNormalInstance = !options.UseSpike && options.Design is null && options.SelfTest is null && options.Pipe is null;
        if (isNormalInstance && await TryActivateExistingAsync(options))
        {
            Exit();
            return;
        }

        // 设计变量要在第一个窗口创建之前装进应用资源。
        Tokens.Install(Resources);

        // 仅唤起全局搜索条或空格快速预览时，不必先加载完整主窗口，保证冷启动在 1 秒以内完成。
        if (options.SearchBar is not null || options.QuickPreview is not null)
        {
            _standaloneAgent = new AgentLink(PipeNames.ForCurrentUser(options.Pipe), AgentLink.FindAgent(options.Agent), options.AgentArguments());
            _searchWindow = new SearchWindow(
                options,
                _standaloneAgent,
                EnsureMainAndLocateAsync,
                isStandalone: true,
                onDismissedStandalone: () =>
                {
                    if (_mainWindow is null)
                    {
                        _instanceStop?.Cancel();
                        Exit();
                    }
                });
            _window = _searchWindow;
            if (isNormalInstance)
            {
                _instanceStop = new CancellationTokenSource();
                _ = RunActivationServerAsync(_instanceStop.Token);
            }
            if (options.QuickPreview is { Length: > 0 } previewPath)
                await _searchWindow.ShowDirectPreviewAsync(previewPath, activate: options.SelfTest is null);
            else
                await _searchWindow.ShowSearchAsync(options.SearchBar, activate: options.SelfTest is null);
            return;
        }

        _window = options.Design is not null
            ? new DesignWindow(options.Design, options.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light)
            : options.UseSpike
                ? new SpikeWindow(options)
                : (_mainWindow = new MainWindow(options));

        if (isNormalInstance && _mainWindow is not null)
        {
            _instanceStop = new CancellationTokenSource();
            _ = RunActivationServerAsync(_instanceStop.Token);
            _mainWindow.Closed += (_, _) => _instanceStop.Cancel();
        }

        // 自检时窗口照常显示但不抢焦点，不打扰正在用电脑的人。
        if (options.SelfTest is not null)
            _window.AppWindow.Show(activateWindow: false);
        else
            _window.Activate();
    }

    private static string ActivationPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"guixu-ui-{identity.User?.Value ?? Environment.UserName}";
    }

    private static async Task<bool> TryActivateExistingAsync(SpikeOptions options)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", ActivationPipeName(), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(200);
            var text = options.QuickPreview is not null ? $"__preview__\n{options.QuickPreview}"
                : options.SearchBar is not null ? $"__search__\n{options.SearchBar}"
                : $"{options.Open ?? ""}\n{options.Page ?? ""}";
            var message = Encoding.UTF8.GetBytes(text);
            await pipe.WriteAsync(message);
            await pipe.FlushAsync();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task EnsureMainAndLocateAsync(string? folder, string? page, string? selectPath)
    {
        if (_mainWindow is null)
        {
            var initial = _options with { Open = folder ?? _options.Open, Page = page, SearchBar = null, QuickPreview = null };
            _mainWindow = new MainWindow(initial);
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                if (_searchWindow is null)
                    _instanceStop?.Cancel();
            };
            _mainWindow.Activate();
            if (!string.IsNullOrEmpty(selectPath))
            {
                await Task.Delay(250);
                await _mainWindow.HandleExternalActivationAsync(folder, page, selectPath);
            }
            return;
        }
        await _mainWindow.HandleExternalActivationAsync(folder, page, selectPath);
    }

    private async Task RunActivationServerAsync(CancellationToken cancellation)
    {
        var pipeName = ActivationPipeName();
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellation);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var payload = await reader.ReadToEndAsync(cancellation);
                var parts = payload.Split('\n');
                var first = parts.ElementAtOrDefault(0);
                var second = parts.ElementAtOrDefault(1);
                var dq = _mainWindow?.DispatcherQueue ?? _searchWindow?.DispatcherQueue;
                dq?.TryEnqueue(async () =>
                {
                    if (first == "__search__")
                    {
                        if (_mainWindow is not null)
                            await _mainWindow.OpenOwnedSearchWindowAsync(second);
                        else if (_searchWindow is not null)
                            await _searchWindow.ShowSearchAsync(second);
                    }
                    else if (first == "__preview__" && !string.IsNullOrEmpty(second))
                    {
                        if (_mainWindow is not null)
                            await _mainWindow.OpenOwnedQuickPreviewAsync(second);
                        else if (_searchWindow is not null)
                            await _searchWindow.ShowDirectPreviewAsync(second);
                    }
                    else
                    {
                        await EnsureMainAndLocateAsync(first, second, null);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }

    private static async Task SendToastAndListenAsync(string base64Payload, string aumid, string? pipeSuffix)
    {
        try
        {
            var lines = Encoding.UTF8.GetString(Convert.FromBase64String(base64Payload)).Split('\n');
            if (lines.Length < 4)
                return;
            var title = System.Security.SecurityElement.Escape(lines[0]);
            var body = System.Security.SecurityElement.Escape(lines[1]);
            var taskId = lines[2];
            var revealTarget = lines[3];

            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml($"""
                <toast launch="action=open">
                  <visual><binding template="ToastGeneric">
                    <text>{title}</text>
                    <text>{body}</text>
                  </binding></visual>
                  <actions>
                    <action content="撤销" arguments="action=undo" activationType="foreground"/>
                    <action content="打开位置" arguments="action=reveal" activationType="foreground"/>
                  </actions>
                </toast>
                """);
            var done = new TaskCompletionSource();
            var toast = new Windows.UI.Notifications.ToastNotification(xml) { Tag = "guixu-auto", Group = "guixu-auto" };
            toast.Activated += async (_, eventArgs) =>
            {
                var arg = (eventArgs as Windows.UI.Notifications.ToastActivatedEventArgs)?.Arguments ?? "";
                if (arg == "action=undo")
                {
                    try
                    {
                        await using var client = await AgentClient.ConnectAsync(PipeNames.ForCurrentUser(pipeSuffix), 1500);
                        await client.SendAsync(OpMethods.Undo, IpcJson.Element(new OpRequest { TaskId = taskId }, IpcJson.Default.OpRequest));
                    }
                    catch { }
                }
                else if (arg == "action=reveal" && File.Exists(revealTarget))
                {
                    try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{revealTarget}\"") { UseShellExecute = true })?.Dispose(); } catch { }
                }
                done.TrySetResult();
            };
            toast.Dismissed += (_, _) => done.TrySetResult();
            toast.Failed += (_, _) => done.TrySetResult();
            var notifier = Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier(aumid);
            notifier.Show(toast);
            await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        }
        catch (Exception)
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
}

public sealed record SpikeOptions(
    string? Open,
    string? Report,
    bool Exit,
    string? Pipe,
    bool Notify,
    string? Search,
    string? Design,
    string? Theme,
    string? Aumid,
    bool Spike = false,
    string? Agent = null,
    string? Data = null,
    string? Recycle = null,
    string? SelfTest = null,
    string? Page = null,
    string? SendToast = null,
    string? SearchBar = null,
    string? QuickPreview = null)
{
    public bool UseSpike => Spike || Report is not null || Notify || Aumid is not null;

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
        string? OptionalValue(string name)
        {
            var index = Array.IndexOf(args, name);
            if (index < 0)
                return null;
            return index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[index + 1] : "";
        }
        return new SpikeOptions(
            Value("--open"), Value("--report"), args.Contains("--exit"), Value("--pipe"), args.Contains("--notify"),
            Value("--search"), Value("--design"), Value("--theme"), Value("--aumid"),
            args.Contains("--spike"), Value("--agent"), Value("--data"), Value("--recycle"),
            Value("--selftest"), Value("--page"), Value("--send-toast"),
            OptionalValue("--search-bar"), Value("--quick-preview"));
    }
}

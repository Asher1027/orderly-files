using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Guixu.App.Design;
using Guixu.App.Spike;
using Guixu.Ipc;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace Guixu.App;

public partial class App : Application
{
    private Window? _debugWindow;
    private readonly List<MainWindow> _mainWindows = [];
    private MainWindow? _activeMainWindow;
    private SearchWindow? _searchWindow;
    private AgentLink? _searchAgent;
    private DispatcherQueue? _dispatcherQueue;
    private SpikeOptions _options = null!;
    private CancellationTokenSource? _instanceStop;
    private int _windowTopologyVersion;

    internal static new App Current => (App)Application.Current;

    internal int MainWindowCount => _mainWindows.Count;
    internal int WindowTopologyVersion => _windowTopologyVersion;

    internal bool IsLastMainWindow(MainWindow window) =>
        _mainWindows.Count <= 1 && (_mainWindows.Count == 0 || ReferenceEquals(_mainWindows[0], window));

    internal bool ShouldPersistTabs(MainWindow window) =>
        _mainWindows.Count <= 1 || ReferenceEquals(_mainWindows[0], window);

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
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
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

        // 多窗口同进程调度：已有运行中的界面进程时，把新窗口/搜索条/快速预览/功能页请求转发给它，本进程退出以节省内存。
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
            _searchWindow = EnsureSearchWindow(isStandalone: true);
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

        if (options.Design is not null)
        {
            _debugWindow = new DesignWindow(options.Design, options.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light);
            _debugWindow.Activate();
            return;
        }

        if (options.UseSpike)
        {
            _debugWindow = new SpikeWindow(options);
            _debugWindow.Activate();
            return;
        }

        if (isNormalInstance)
        {
            _instanceStop = new CancellationTokenSource();
            _ = RunActivationServerAsync(_instanceStop.Token);
        }

        var firstLaunch = new MainWindowLaunch(
            Folder: options.Open,
            Query: options.Search,
            Page: options.Page,
            RestoreSavedTabs: !options.NewWindow && options.Open is null && options.Search is null && options.SelfTest is null,
            AllowOnboarding: options.SelfTest is null,
            SuppressClosePrompt: options.SelfTest is not null);
        CreateMainWindow(options, firstLaunch, source: null, activate: options.SelfTest is null);
    }

    internal MainWindow OpenNewMainWindow(
        string? folder = null,
        string? page = null,
        string? query = null,
        string? tag = null,
        string? searchScope = null,
        MainWindow? source = null,
        bool activate = true,
        bool restoreSavedTabs = false)
    {
        var launchOptions = _options with
        {
            Open = null,
            Search = null,
            Page = null,
            SelfTest = null,
            SearchBar = null,
            QuickPreview = null,
            NewWindow = false,
        };
        var launch = new MainWindowLaunch(
            Folder: folder,
            Query: query,
            Tag: tag,
            SearchScope: searchScope,
            Page: page,
            RestoreSavedTabs: restoreSavedTabs,
            AllowOnboarding: restoreSavedTabs && _options.SelfTest is null,
            SuppressClosePrompt: _options.SelfTest is not null);
        return CreateMainWindow(launchOptions, launch, source ?? _activeMainWindow, activate && _options.SelfTest is null);
    }

    private MainWindow CreateMainWindow(SpikeOptions options, MainWindowLaunch launch, MainWindow? source, bool activate)
    {
        var window = new MainWindow(options, launch);
        if (source is not null)
            CascadeFrom(window, source);
        _mainWindows.Add(window);
        if (_mainWindows.Count > 1)
            _windowTopologyVersion++;
        _activeMainWindow = window;
        window.Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
                _activeMainWindow = window;
        };
        window.Closed += (_, _) =>
        {
            var wasPrimary = _mainWindows.Count > 0 && ReferenceEquals(_mainWindows[0], window);
            _mainWindows.Remove(window);
            if (_mainWindows.Count > 0)
                _windowTopologyVersion++;
            if (ReferenceEquals(_activeMainWindow, window))
                _activeMainWindow = _mainWindows.LastOrDefault();
            if (_mainWindows.Count == 0)
            {
                var search = _searchWindow;
                _searchWindow = null;
                search?.Close();
                if (_searchAgent is { } agent)
                {
                    _searchAgent = null;
                    _ = agent.DisposeAsync();
                }
                _instanceStop?.Cancel();
            }
            else if (wasPrimary)
            {
                _mainWindows[0].PersistTabsSnapshot();
            }
        };

        if (activate)
            window.Activate();
        else
            window.AppWindow.Show(activateWindow: false);
        return window;
    }

    private static void CascadeFrom(MainWindow window, MainWindow anchor)
    {
        try
        {
            if (anchor.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
                return;
            var pos = anchor.AppWindow.Position;
            if (pos.X < -10000 || pos.Y < -10000)
                return;
            var work = DisplayArea.GetFromWindowId(anchor.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var step = Math.Max(24, window.WindowDpiStep);
            var maximized = anchor.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
            var baseSize = maximized ? window.AppWindow.Size : anchor.AppWindow.Size;
            var width = Math.Clamp(baseSize.Width, 640, Math.Max(640, work.Width));
            var height = Math.Clamp(baseSize.Height, 480, Math.Max(480, work.Height));
            var x = maximized ? work.X + step : pos.X + step;
            var y = maximized ? work.Y + step : pos.Y + step;
            if (x + width > work.X + work.Width || y + height > work.Y + work.Height)
            {
                x = work.X + step;
                y = work.Y + step;
            }
            window.AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch (Exception)
        {
        }
    }

    internal SearchWindow EnsureSearchWindow(bool isStandalone = false)
    {
        if (_searchWindow is not null)
            return _searchWindow;
        _searchAgent ??= new AgentLink(PipeNames.ForCurrentUser(_options.Pipe), AgentLink.FindAgent(_options.Agent), _options.AgentArguments());
        var search = new SearchWindow(
            _options,
            _searchAgent,
            EnsureMainAndLocateAsync,
            isStandalone: isStandalone,
            onDismissedStandalone: isStandalone
                ? () =>
                {
                    if (_mainWindows.Count == 0)
                    {
                        _instanceStop?.Cancel();
                        if (_searchAgent is { } agent)
                        {
                            _searchAgent = null;
                            _ = agent.DisposeAsync();
                        }
                        Exit();
                    }
                }
                : null);
        search.Closed += (_, _) =>
        {
            if (ReferenceEquals(_searchWindow, search))
                _searchWindow = null;
            if (_mainWindows.Count == 0)
            {
                _instanceStop?.Cancel();
                if (_searchAgent is { } agent)
                {
                    _searchAgent = null;
                    _ = agent.DisposeAsync();
                }
            }
        };
        _searchWindow = search;
        return search;
    }

    internal async Task OpenSearchWindowAsync(string? query = null)
    {
        var win = EnsureSearchWindow();
        await win.ShowSearchAsync(query, activate: _options.SelfTest is null);
    }

    internal async Task OpenQuickPreviewAsync(string filePath)
    {
        var win = EnsureSearchWindow();
        await win.ShowDirectPreviewAsync(filePath, activate: _options.SelfTest is null);
    }

    private static string ActivationPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"guixu-ui-{identity.User?.Value ?? Environment.UserName}";
    }

    internal static string BuildActivationPayload(SpikeOptions options) =>
        options.QuickPreview is not null ? $"__preview__\n{options.QuickPreview}"
        : options.SearchBar is not null ? $"__search__\n{options.SearchBar}"
        : options.Page is not null && !options.NewWindow && options.Open is null ? $"\n{options.Page}"
        : $"__new_window__\n{options.Open ?? ""}\n{options.Page ?? ""}";

    private static async Task<bool> TryActivateExistingAsync(SpikeOptions options)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", ActivationPipeName(), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(200);
            var message = Encoding.UTF8.GetBytes(BuildActivationPayload(options));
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
        var target = _activeMainWindow ?? _mainWindows.LastOrDefault();
        if (target is null)
        {
            var hasTarget = !string.IsNullOrWhiteSpace(folder) || !string.IsNullOrWhiteSpace(page);
            target = OpenNewMainWindow(
                folder: string.IsNullOrWhiteSpace(folder) ? null : folder,
                page: string.IsNullOrWhiteSpace(page) ? null : page,
                source: null,
                activate: true,
                restoreSavedTabs: !hasTarget);
            target.BringToFront();
            if (!string.IsNullOrEmpty(selectPath))
            {
                await Task.Delay(250);
                await target.HandleExternalActivationAsync(folder, page, selectPath);
            }
            return;
        }
        await target.HandleExternalActivationAsync(folder, page, selectPath);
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
                var third = parts.ElementAtOrDefault(2);
                var dq = _dispatcherQueue ?? _activeMainWindow?.DispatcherQueue ?? _searchWindow?.DispatcherQueue;
                dq?.TryEnqueue(async () =>
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    try
                    {
                        if (first == "__search__")
                        {
                            await OpenSearchWindowAsync(second);
                        }
                        else if (first == "__preview__" && !string.IsNullOrEmpty(second))
                        {
                            await OpenQuickPreviewAsync(second);
                        }
                        else if (first == "__new_window__")
                        {
                            var openFolder = string.IsNullOrWhiteSpace(second) ? null : second;
                            var page = string.IsNullOrWhiteSpace(third) ? null : third;
                            var restoreTabs = _mainWindows.Count == 0 && openFolder is null && page is null;
                            var created = OpenNewMainWindow(
                                folder: openFolder,
                                page: page,
                                source: _activeMainWindow,
                                activate: true,
                                restoreSavedTabs: restoreTabs);
                            created.BringToFront();
                        }
                        else
                        {
                            await EnsureMainAndLocateAsync(first, second, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        CrashLog.Write("外部唤起", ex);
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
    string? QuickPreview = null,
    bool NewWindow = false)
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
        static string? NormalizeOpenPath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return raw;
            var trimmed = raw.Trim().Trim('"');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
                trimmed += "\\";
            try
            {
                return Path.GetFullPath(trimmed);
            }
            catch (Exception)
            {
                return trimmed;
            }
        }
        return new SpikeOptions(
            NormalizeOpenPath(Value("--open")), Value("--report"), args.Contains("--exit"), Value("--pipe"), args.Contains("--notify"),
            Value("--search"), Value("--design"), Value("--theme"), Value("--aumid"),
            args.Contains("--spike"), Value("--agent"), Value("--data"), Value("--recycle"),
            Value("--selftest"), Value("--page"), Value("--send-toast"),
            OptionalValue("--search-bar"), Value("--quick-preview"), args.Contains("--new-window"));
    }
}

public sealed record MainWindowLaunch(
    string? Folder = null,
    string? Query = null,
    string? Tag = null,
    string? SearchScope = null,
    string? Page = null,
    bool RestoreSavedTabs = true,
    bool AllowOnboarding = true,
    bool SuppressClosePrompt = false);

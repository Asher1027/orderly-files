using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Guixu.App.Spike;

/// <summary>
/// 阶段 0 的技术小样，不是最终界面。它回答四个问题：大文件夹列表够不够快、
/// 拖入拖出能不能用、能不能连上后台服务、非商店安装下带按钮的系统通知行不行。
/// 界面进程只读目录；任何改动都应当发给后台服务，这里没有改动磁盘的代码。
/// </summary>
public sealed partial class SpikeWindow : Window
{
    private readonly SpikeOptions _options;
    private readonly Dictionary<string, object?> _report = [];
    private List<FileRow> _rows = [];
    private string _folder = "";
    private TaskCompletionSource? _firstContainer;
    private bool _notificationsRegistered;

    public SpikeWindow(SpikeOptions options)
    {
        _options = options;
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 720));
        Root.Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            // 退出时撤销通知注册，不在系统里留下小样的登记项。
            if (_notificationsRegistered)
                AppNotificationManager.Default.UnregisterAll();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await NextFrame();
        using (var process = Process.GetCurrentProcess())
            _report["startupMs"] = Math.Round((DateTime.Now - process.StartTime).TotalMilliseconds);
        await ConnectAgentAsync();
        if (_options.Open is not null)
            await OpenAsync(_options.Open);
        if (_options.Search is not null)
        {
            AddressBox.Text = _options.Search;
            await SearchAsync(_options.Search);
        }
        if (_options.Notify)
        {
            OnNotify(this, new RoutedEventArgs());
            _report["notification"] = StatusText.Text;
        }
        if (_options.Report is null)
            return;
        await ScrollTestAsync();
        await Task.Delay(1500);
        using (var process = Process.GetCurrentProcess())
        {
            _report["workingSetMB"] = Math.Round(process.WorkingSet64 / 1048576.0, 1);
            _report["privateMB"] = Math.Round(process.PrivateMemorySize64 / 1048576.0, 1);
        }
        _report["iconKinds"] = IconCache.Count;
        File.WriteAllText(_options.Report, JsonSerializer.Serialize(_report, new JsonSerializerOptions { WriteIndented = true }));
        if (_options.Exit)
            Close();
    }

    // ── 打开文件夹 ─────────────────────────────────────────────

    private async Task OpenAsync(string folder)
    {
        if (!Directory.Exists(folder))
        {
            StatusText.Text = $"文件夹不存在：{folder}";
            return;
        }
        var clock = Stopwatch.StartNew();
        List<FileRow> rows;
        try
        {
            rows = await Task.Run(() => ReadFolder(folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = exception.Message;
            return;
        }
        var readMs = clock.Elapsed.TotalMilliseconds;
        _folder = folder;
        _rows = rows;
        AddressBox.Text = folder;
        _firstContainer = rows.Count > 0 ? new TaskCompletionSource() : null;
        FileList.ItemsSource = rows;
        if (_firstContainer is not null)
            await _firstContainer.Task;
        await NextFrame();
        var firstScreenMs = clock.Elapsed.TotalMilliseconds;
        StatusText.Text = $"{rows.Count:N0} 个项目 · 读取并排序 {readMs:F0} 毫秒 · 首屏 {firstScreenMs:F0} 毫秒";
        _report["items"] = rows.Count;
        _report["readAndSortMs"] = Math.Round(readMs);
        _report["firstScreenMs"] = Math.Round(firstScreenMs);
    }

    /// <summary>在后台线程读取目录。文件夹在前，名称按资源管理器的自然顺序排（文件2 排在 文件10 前面）。</summary>
    private static List<FileRow> ReadFolder(string folder)
    {
        var rows = new List<FileRow>();
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            var isFolder = (entry.Attributes & System.IO.FileAttributes.Directory) != 0;
            rows.Add(new FileRow(entry.FullName, entry.Name, isFolder, isFolder ? 0 : ((FileInfo)entry).Length, entry.LastWriteTime));
        }
        rows.Sort((left, right) => left.IsFolder != right.IsFolder ? (left.IsFolder ? -1 : 1) : StrCmpLogicalW(left.Name, right.Name));
        return rows;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
            return;
        _firstContainer?.TrySetResult();
        if (args.Item is FileRow { IsImage: true, ThumbnailRequested: false } row)
            LoadThumbnail(row);
    }

    /// <summary>只给滚到眼前的图片取缩略图；失败时保留按扩展名的图标。</summary>
    private static async void LoadThumbnail(FileRow row)
    {
        row.ThumbnailRequested = true;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(row.Path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.ListView, 40);
            if (thumbnail is null || thumbnail.Size == 0)
                return;
            var image = new BitmapImage();
            await image.SetSourceAsync(thumbnail);
            row.SetThumbnail(image);
        }
        catch (Exception)
        {
        }
    }

    private async Task ScrollTestAsync()
    {
        if (_rows.Count < 100)
            return;
        var gaps = new List<double>();
        var clock = new Stopwatch();
        for (var step = 1; step <= 40; step++)
        {
            clock.Restart();
            FileList.ScrollIntoView(_rows[(int)((long)_rows.Count * step / 41)], ScrollIntoViewAlignment.Leading);
            await NextFrame();
            await NextFrame();
            gaps.Add(clock.Elapsed.TotalMilliseconds);
        }
        gaps.Sort();
        _report["scrollJumpMedianMs"] = Math.Round(gaps[gaps.Count / 2], 1);
        _report["scrollJumpMaxMs"] = Math.Round(gaps[^1], 1);
    }

    // ── 导航 ─────────────────────────────────────────────────

    private async void OnOpen(object sender, RoutedEventArgs e) => await GoAsync(AddressBox.Text);

    private async void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
            await GoAsync(AddressBox.Text);
    }

    /// <summary>地址栏里是存在的文件夹就打开它，否则当作搜索交给后台服务。</summary>
    private Task GoAsync(string input)
    {
        var text = input.Trim().Trim('"');
        return Directory.Exists(text) ? OpenAsync(text) : SearchAsync(text);
    }

    private async Task MarkUsedAsync(string path)
    {
        try
        {
            await using var client = await AgentClient.ConnectAsync(PipeNames.ForCurrentUser(_options.Pipe), 500);
            await client.SendAsync(Methods.SearchUsed, IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest));
        }
        catch (Exception exception) when (exception is TimeoutException or IOException)
        {
        }
    }

    /// <summary>全局搜索：界面进程不碰索引，只把输入发给后台服务，再把结果画出来。</summary>
    private async Task SearchAsync(string text)
    {
        if (text.Length == 0)
            return;
        var clock = Stopwatch.StartNew();
        try
        {
            await using var client = await AgentClient.ConnectAsync(PipeNames.ForCurrentUser(_options.Pipe), 500);
            var payload = IpcJson.Element(new SearchRequest { Text = text, Limit = 200 }, IpcJson.Default.SearchRequest);
            var response = await client.SendAsync(Methods.Search, payload);
            if (response.Error is not null)
            {
                StatusText.Text = response.Error;
                return;
            }
            var reply = response.Payload!.Value.Deserialize(IpcJson.Default.SearchReply)!;
            _rows = [.. reply.Hits.Select(hit => new FileRow(hit.Path, hit.Name, hit.Folder, hit.Size, DateTime.UnixEpoch.AddTicks(hit.Mtime / 100).ToLocalTime()))];
            _folder = "";
            FileList.ItemsSource = _rows;
            StatusText.Text = $"搜索“{text}”：共 {reply.Total:N0} 个结果，显示前 {reply.Hits.Count} 个 · 后台服务 {reply.Micros / 1000.0:F1} 毫秒，往返 {clock.Elapsed.TotalMilliseconds:F0} 毫秒"
                + (reply.Note is null ? "" : " · " + reply.Note);
            _report["searchTotal"] = reply.Total;
            _report["searchRoundTripMs"] = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            _report["searchAgentMs"] = Math.Round(reply.Micros / 1000.0, 1);
            _report["searchFirst"] = reply.Hits.FirstOrDefault()?.Name;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException)
        {
            StatusText.Text = "后台服务未运行，无法搜索。";
        }
    }

    private async void OnUp(object sender, RoutedEventArgs e)
    {
        if (Path.GetDirectoryName(_folder) is { } parent)
            await OpenAsync(parent);
    }

    private async void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FileList.SelectedItem is not FileRow row)
            return;
        // 从搜索结果里打开的项目告诉后台服务一声，下次搜索时它会靠前。
        if (_folder.Length == 0)
            _ = MarkUsedAsync(row.Path);
        if (row.IsFolder)
            await OpenAsync(row.Path);
        else
            Process.Start(new ProcessStartInfo(row.Path) { UseShellExecute = true });
    }

    // ── 拖出与拖入 ───────────────────────────────────────────

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var paths = e.Items.OfType<FileRow>().Select(row => row.Path).ToList();
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        // 延迟提供：只有对方真的要文件时才去解析，拖动一大批文件时起手不卡。
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var items = new List<IStorageItem>();
                foreach (var path in paths)
                    items.Add(Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path));
                request.SetData(items);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "交给归序";
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            // 小样只确认拿得到路径；正式版在这里把路径发给后台服务去整理。
            StatusText.Text = $"收到拖入的 {items.Count} 个项目，第一个：{items.FirstOrDefault()?.Path}";
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ── 后台服务 ─────────────────────────────────────────────

    private async Task ConnectAgentAsync()
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await using var client = await AgentClient.ConnectAsync(PipeNames.ForCurrentUser(_options.Pipe), 500);
            var reply = await client.SendAsync(Methods.Ping);
            var version = reply.Payload?.GetProperty("version").GetString();
            AgentText.Text = $"后台服务 {version} 已连接（{clock.ElapsedMilliseconds} 毫秒）";
            _report["agentVersion"] = version;
            _report["agentPingMs"] = clock.ElapsedMilliseconds;
        }
        catch (Exception exception) when (exception is TimeoutException or IOException)
        {
            AgentText.Text = "后台服务未运行";
            _report["agentVersion"] = null;
        }
    }

    // ── 系统通知 ─────────────────────────────────────────────

    private void OnNotify(object sender, RoutedEventArgs e)
    {
        if (_options.Aumid is not null)
        {
            ShowClassicNotification(_options.Aumid);
            return;
        }
        try
        {
            if (!_notificationsRegistered)
            {
                AppNotificationManager.Default.NotificationInvoked += (_, args) =>
                    DispatcherQueue.TryEnqueue(() => StatusText.Text = args.Arguments.TryGetValue("action", out var action) && action == "undo"
                        ? "通知上的“撤销”被点击：正式版在这里请求后台服务撤销。"
                        : "通知被点击。");
                // 非商店安装的程序必须自己给出名称和图标。只调用 Register() 时，Windows 的登记里没有名称和图标，
                // 通知会被悄悄丢掉：不弹横幅，通知中心里也没有（2026-11-22 实测发现）。
                var icon = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "guixu.ico"));
                AppNotificationManager.Default.Register("归序", icon);
                _notificationsRegistered = true;
            }
            var setting = AppNotificationManager.Default.Setting;
            if (setting != AppNotificationSetting.Enabled)
            {
                StatusText.Text = setting switch
                {
                    AppNotificationSetting.DisabledForApplication => "系统设置里关闭了归序的通知，请在“设置 › 系统 › 通知”里打开。",
                    AppNotificationSetting.DisabledForUser => "系统设置里关闭了所有通知。",
                    AppNotificationSetting.DisabledByGroupPolicy => "通知被组策略禁止。",
                    _ => $"通知不可用：{setting}",
                };
                return;
            }
            AppNotificationManager.Default.Show(new AppNotificationBuilder()
                .AddText("归序小样 · 测试通知")
                .AddText("这是一条测试，没有文件被移动。")
                .AddButton(new AppNotificationButton("撤销").AddArgument("action", "undo"))
                .AddButton(new AppNotificationButton("打开位置").AddArgument("action", "reveal"))
                .BuildNotification());
            StatusText.Text = "测试通知已发送。请点通知上的“撤销”，看这里是否有反应。";
            _ = ReportDeliveredAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = "通知发送失败：" + exception.Message;
        }
    }

    private Windows.UI.Notifications.ToastNotification? _toast;

    /// <summary>
    /// 经典通知接口：用开始菜单快捷方式上的应用身份发通知。实测（Windows 11 26200）只在注册表里登记的身份，
    /// 通知会被收下但不显示；Windows App SDK 的通知接口在非商店安装时用的正是这种身份。
    /// 进程还在时，点通知上的按钮会触发 Activated 事件。
    /// </summary>
    private void ShowClassicNotification(string aumid)
    {
        try
        {
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml("""
                <toast launch="action=open">
                  <visual><binding template="ToastGeneric">
                    <text>归序小样 · 测试通知</text>
                    <text>这是一条测试，没有文件被移动。</text>
                  </binding></visual>
                  <actions>
                    <action content="撤销" arguments="action=undo" activationType="foreground"/>
                    <action content="打开位置" arguments="action=reveal" activationType="foreground"/>
                  </actions>
                </toast>
                """);
            _toast = new Windows.UI.Notifications.ToastNotification(xml) { Tag = "guixu-spike", Group = "guixu-spike" };
            _toast.Activated += (_, args) =>
            {
                var arguments = (args as Windows.UI.Notifications.ToastActivatedEventArgs)?.Arguments ?? "";
                DispatcherQueue.TryEnqueue(() => StatusText.Text = arguments == "action=undo"
                    ? "通知上的“撤销”被点击：正式版在这里请求后台服务撤销。"
                    : $"通知被点击（{arguments}）。");
            };
            var notifier = Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier(aumid);
            // 快捷方式身份在系统设置里还没有记录时，读 Setting 会报“找不到元素”（0x80070490），但通知照样能发；
            // 只有明确读到“被关闭”才不发。
            Windows.UI.Notifications.NotificationSetting? setting = null;
            try
            {
                setting = notifier.Setting;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }
            if (setting is { } known && known != Windows.UI.Notifications.NotificationSetting.Enabled)
            {
                StatusText.Text = $"这个应用身份的通知被关闭了：{known}";
                return;
            }
            notifier.Show(_toast);
            StatusText.Text = "测试通知已发送（经典接口）。请点通知上的“撤销”，看这里是否有反应。";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"通知发送失败：{exception.GetType().Name} 0x{exception.HResult:X8} {exception.Message}";
        }
    }

    /// <summary>问 Windows 现在留着几条归序的通知：发出去却是 0 条，说明系统收下后丢掉了。</summary>
    private async Task ReportDeliveredAsync()
    {
        try
        {
            await Task.Delay(1000);
            var delivered = await AppNotificationManager.Default.GetAllAsync();
            AgentText.Text = $"Windows 里现有 {delivered.Count} 条归序通知";
            _report["notificationsDelivered"] = delivered.Count;
        }
        catch (Exception exception)
        {
            AgentText.Text = "查询通知失败：" + exception.Message;
        }
    }

    // ── 工具 ─────────────────────────────────────────────────

    private static Task NextFrame()
    {
        var completion = new TaskCompletionSource();
        void Handler(object? sender, object e)
        {
            CompositionTarget.Rendering -= Handler;
            completion.TrySetResult();
        }
        CompositionTarget.Rendering += Handler;
        return completion.Task;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string left, string right);
}

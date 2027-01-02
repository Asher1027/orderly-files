using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Ipc;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.System;
using Windows.UI.Core;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 主窗口：文件浏览与基础操作。界面进程只读目录；新建、重命名、复制、移动、删除和撤销都发给后台服务执行。
/// 这个文件管导航、列表、预览和状态栏；操作在 MainWindow.Operations.cs，侧栏、工具条和功能页在 MainWindow.Chrome.cs。
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>浏览历史里的一步：一个文件夹、一次搜索（可限定范围），或按某个标签筛选。</summary>
    private sealed record Location(string? Folder, string? Query, string? Tag = null, string? SearchScope = null);

    private readonly SpikeOptions _options;
    private readonly MainWindowLaunch _launch;
    private readonly AgentLink _agent;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _refreshTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _toastTimer;
    private readonly List<Location> _back = [];
    private readonly List<Location> _forward = [];
    private Location? _current;
    private Ui _ui = new(Tokens.Light);
    private ObservableCollection<Entry> _entries = [];
    /// <summary>当前文件夹；显示搜索结果或标签视图时为空。</summary>
    private string _folder = "";
    private string _searchNote = "";
    private FileSystemWatcher? _watcher;
    private string _sort = "name";
    private bool _descending;
    private bool _showHidden;
    private List<Places.Drive> _drives = [];
    private int _previewVersion;
    private bool _searchGlobal = true;
    private string _lastBrowsedFolder = "";
    private IndexStatus? _indexStatus;
    private bool _syncingOnActivate;
    private int _syncedTopologyVersion;
    private bool _closed;
    private bool _closingInProgress;

    internal int WindowDpiStep { get; }
    internal string CurrentFolderForTest => _folder;
    internal IReadOnlyList<Entry> EntriesForTest => _entries;
    internal bool IsLoadedForTest => _tabsLoaded;

    public MainWindow(SpikeOptions options, MainWindowLaunch? launch = null)
    {
        _options = options;
        _launch = launch ?? new MainWindowLaunch(
            Folder: options.Open,
            Query: options.Search,
            Page: options.Page,
            RestoreSavedTabs: !options.NewWindow && options.Open is null && options.Search is null && options.SelfTest is null,
            AllowOnboarding: options.SelfTest is null,
            SuppressClosePrompt: options.SelfTest is not null);
        InitializeComponent();
        Tokens.StyleList(FileList.Resources);
        // 默认跟随系统；--theme 可以固定深色或浅色（设置页做好之前先用命令行）。
        if (options.Theme is "dark" or "light")
            Root.RequestedTheme = options.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light;
        _agent = new AgentLink(PipeNames.ForCurrentUser(options.Pipe), AgentLink.FindAgent(options.Agent), options.AgentArguments());
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(250);
        _refreshTimer.IsRepeating = false;
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(8);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => ToastSlot.Content = null;

        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        WindowDpiStep = Math.Max(24, (int)Math.Round(32 * scale));
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(1280 * scale), (int)(800 * scale)));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "guixu.ico"));

        Root.Loaded += OnLoaded;
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Root.KeyDown += OnRootKeyDown;
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), true);
        Activated += async (_, args) =>
        {
            // 插拔移动磁盘后回到窗口时更新侧栏和建议数量；多窗口时同步另一窗口对收藏夹/标签/回收区的修改。
            if (args.WindowActivationState == WindowActivationState.Deactivated || _closed || _ui is null || !Root.IsLoaded || _syncingOnActivate)
                return;
            _syncingOnActivate = true;
            try
            {
                await ReloadDrivesAsync();
                if (_closed)
                    return;
                await LoadAutomationStatusAsync();
                if (_closed)
                    return;
                var topology = App.Current.WindowTopologyVersion;
                if ((App.Current.MainWindowCount > 1 || _syncedTopologyVersion != topology) && !_onboardingActive)
                {
                    await SyncCrossWindowSidebarAsync();
                    _syncedTopologyVersion = topology;
                }
            }
            catch (Exception ex)
            {
                CrashLog.Write("窗口激活同步", ex);
            }
            finally
            {
                _syncingOnActivate = false;
            }
        };
        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _watcher?.Dispose();
            _watcher = null;
            _refreshTimer.Stop();
            _toastTimer.Stop();
            DisposeQuickPreviewOnClose();
            _ = _agent.DisposeAsync();
        };
    }

    private bool _allowClose;

    private async void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_allowClose || _options.SelfTest is not null || _launch.SuppressClosePrompt)
            return;
        if (_closingInProgress)
        {
            args.Cancel = true;
            return;
        }
        // 还有其他主窗口开着时，只关闭当前窗口，不弹驻留提示也不停后台服务。
        if (!App.Current.IsLastMainWindow(this))
            return;

        args.Cancel = true;
        _closingInProgress = true;
        try
        {
            await LoadAutomationStatusAsync();
            if (_closed)
                return;
            if (!App.Current.IsLastMainWindow(this))
            {
                _allowClose = true;
                Close();
                return;
            }
            if (_autoStatus is { Settings.ClosePromptShown: false } status)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "关闭主窗口时",
                    Content = "归序默认在关闭窗口后继续在系统托盘后台运行（仅占用几 MB 内存），用于监测下载文件夹和响应快捷整理。你也可以随时在“设置”里修改。",
                    PrimaryButtonText = "收到托盘继续运行（推荐）",
                    SecondaryButtonText = "直接退出归序",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    RequestedTheme = Root.ActualTheme,
                };
                var choice = await dialog.ShowAsync();
                if (choice == ContentDialogResult.None)
                    return;
                status.Settings.CloseToTray = choice == ContentDialogResult.Primary;
                status.Settings.ClosePromptShown = true;
                await SaveAutomationSettingsAsync(status.Settings);
                if (!status.Settings.CloseToTray && App.Current.IsLastMainWindow(this))
                    await _agent.SendAsync(Methods.Shutdown);
                _allowClose = true;
                Close();
                return;
            }
            if (_autoStatus is { Settings.CloseToTray: false } && App.Current.IsLastMainWindow(this))
                await _agent.SendAsync(Methods.Shutdown);
            _allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            CrashLog.Write("关闭主窗口", ex);
            _allowClose = true;
            Close();
        }
        finally
        {
            _closingInProgress = false;
        }
    }

    internal void BringToFront()
    {
        if (_options.SelfTest is not null || _launch.SuppressClosePrompt)
            return;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized })
            ShowWindow(hwnd, 9);   // SW_RESTORE 仅还原最小化窗口，避免打断已最大化窗口
        SetForegroundWindow(hwnd);
    }

    internal async Task HandleExternalActivationAsync(string? openFolder, string? page, string? selectPath = null)
    {
        BringToFront();
        if (!string.IsNullOrWhiteSpace(page))
        {
            await ShowPageAsync(page);
        }
        else if (!string.IsNullOrWhiteSpace(openFolder) && Directory.Exists(openFolder))
        {
            ClosePage();
            await NavigateAsync(new Location(openFolder, null));
            if (!string.IsNullOrWhiteSpace(selectPath))
                SelectPaths([selectPath]);
        }
    }

    internal SearchWindow EnsureOwnedSearchWindow() => App.Current.EnsureSearchWindow();

    internal Task OpenOwnedSearchWindowAsync(string? query = null) => App.Current.OpenSearchWindowAsync(query);

    internal Task OpenOwnedQuickPreviewAsync(string filePath) => App.Current.OpenQuickPreviewAsync(filePath);

    private Task<MainWindow> OpenNewWindowAsync(Location? target = null)
    {
        string? folder = target?.Folder;
        string? query = target?.Query;
        string? tag = target?.Tag;
        string? searchScope = target?.SearchScope;
        if (target is null)
        {
            folder = _folder.Length > 0 ? _folder : _lastBrowsedFolder.Length > 0 ? _lastBrowsedFolder : null;
        }
        var created = App.Current.OpenNewMainWindow(
            folder: folder,
            query: query,
            tag: tag,
            searchScope: searchScope,
            source: this,
            activate: _options.SelfTest is null && !_launch.SuppressClosePrompt,
            restoreSavedTabs: false);
        return Task.FromResult(created);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed)
            return;
        _drives = await Task.Run(Places.Drives);
        if (_closed)
            return;
        ApplyTheme();
        if (FindChild<ScrollViewer>(FileList) is { } scroller)
            scroller.ViewChanged += (_, _) => PositionRenameBox();
        var (ping, error) = await _agent.CallAsync(Methods.Ping, null, IpcJson.Default.PingReply);
        if (_closed)
            return;
        AgentText.Text = error ?? $"后台服务 {ping?.Version} 已连接";
        await LoadFavoritesAsync();
        await LoadLibrariesAsync();
        await LoadSmartFoldersAsync();
        await LoadTagSummaryAsync();
        await LoadAutomationStatusAsync();
        if (_closed)
            return;
        _indexStatus = (await _agent.CallAsync(Methods.IndexStatus, null, IpcJson.Default.IndexStatus)).Value;
        await UpdateRecycleSizeAsync();
        await OpenInitialTabsAsync();
        if (_closed)
            return;
        if ((_launch.Page ?? _options.Page) is { Length: > 0 } initialPage)
            await ShowPageAsync(initialPage);
        if (_options.SelfTest is null && !_launch.SuppressClosePrompt && _autoStatus is { SearchHotkeyConflict: true })
            ShowToast($"全局搜索热键 {_autoStatus.SearchHotkeyDisplay} 已被其他程序占用，可在“设置”中更换。", warning: true);
        UpdateStatus();
        FileList.Focus(FocusState.Programmatic);
        if (_launch.AllowOnboarding && _options.SelfTest is null && _autoStatus is { Settings.OnboardingShown: false })
            await StartOnboardingTourAsync();
        if (_options.SelfTest is { } report)
            await SelfTestAsync(report);
    }

    /// <summary>深浅主题切换：组件库按新配色重新拼，列表行的类别颜色重新取。</summary>
    private void ApplyTheme()
    {
        _ui = new Ui(Tokens.For(Root.ActualTheme));
        FileKinds.Use(_ui);
        BuildTabBar();
        BuildNavigation();
        BuildToolbar();
        BuildListHeader();
        BuildSidebar();
        var selected = SelectedPaths();
        FileList.ItemsSource = null;
        FileList.ItemsSource = _entries;
        Reselect(selected.ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (_dualPaneOpen)
            RenderDualPaneHost();
        else
            UpdatePreview();
        if (OrganizeOpen)
            RenderOrganizeDrawer(loading: false);
        if (QuickPreviewOpen && _quickEntry is { } previewing)
            _ = OpenQuickPreviewAsync(previewing);
        if (_onboardingActive)
            _ = RenderOnboardingStepAsync();
        else if (_page.Length > 0)
            _ = ShowPageAsync(_page);
    }

    // ── 导航 ─────────────────────────────────────────────────

    private async Task NavigateAsync(Location target)
    {
        if (!await LoadAsync(target))
            return;
        if (_current is not null && _current != target)
        {
            _back.Add(_current);
            _forward.Clear();
        }
        _current = target;
        AfterNavigate();
    }

    private async Task GoBackAsync() => await StepAsync(_back, _forward);

    private async Task GoForwardAsync() => await StepAsync(_forward, _back);

    private async Task StepAsync(List<Location> from, List<Location> to)
    {
        while (from.Count > 0)
        {
            var target = from[^1];
            from.RemoveAt(from.Count - 1);
            // 历史里的文件夹可能已经不在了：跳过它，再往前一步。
            if (!await LoadAsync(target))
                continue;
            if (_current is not null)
                to.Add(_current);
            _current = target;
            AfterNavigate();
            return;
        }
        UpdateNavigationButtons();
    }

    private async Task GoUpAsync()
    {
        if (_folder.Length == 0 || Path.GetDirectoryName(_folder) is not { } parent)
            return;
        var from = _folder;
        await NavigateAsync(new Location(parent, null));
        SelectPaths([from]);
    }

    private void AfterNavigate()
    {
        ClosePage();
        SyncActiveTab();
        BuildTabBar();
        UpdateNavigationButtons();
        BuildSidebar();
        _ = SaveTabsAsync();
    }

    private async Task<bool> LoadAsync(Location target)
    {
        EndRename();
        CloseQuickPreview();
        return target.Tag is { } tag ? await LoadTagViewAsync(tag)
            : target.Query is { } query ? await LoadSearchAsync(query, target.SearchScope)
            : await LoadFolderAsync(target.Folder!);
    }

    private async Task<bool> LoadFolderAsync(string folder)
    {
        List<Entry> rows;
        try
        {
            rows = await Task.Run(() => ReadFolder(folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ShowToast(exception is UnauthorizedAccessException ? $"没有权限打开“{folder}”。" : $"打不开“{folder}”：{exception.Message}", warning: true);
            return false;
        }
        _folder = folder;
        _lastBrowsedFolder = folder;
        _activeTag = "";
        SetEntries(rows);
        Watch(folder);
        SetCrumbs(folder);
        SearchBox.Text = "";
        UpdateSearchPlaceholder();
        Title = $"{DisplayName(folder)} - 归序";
        await LoadFolderTagsAsync(folder);
        return true;
    }

    private void UpdateSearchPlaceholder()
    {
        var scope = _folder.Length > 0 ? _folder : _lastBrowsedFolder;
        SearchBox.PlaceholderText = !_searchGlobal && scope.Length > 0
            ? $"在“{DisplayName(scope)}”中搜索（Ctrl+Shift+F 搜全部）"
            : "全局搜索名称、拼音或 #标签（Ctrl+F 搜当前）";
    }

    /// <summary>窗口内搜索：与全局快速搜索共用同一索引；支持限定当前文件夹（Ctrl+F）或搜索全部范围（Ctrl+Shift+F）。</summary>
    private async Task<bool> LoadSearchAsync(string query, string? scopeFolder = null)
    {
        var request = IpcJson.Element(new SearchRequest { Text = query, Limit = 500, ScopeFolder = scopeFolder }, IpcJson.Default.SearchRequest);
        var (reply, error) = await _agent.CallAsync(Methods.Search, request, IpcJson.Default.SearchReply);
        if (reply is null)
        {
            ShowToast(error ?? "搜索没有结果返回。", warning: true);
            return false;
        }
        _folder = "";
        _activeTag = "";
        _watcher?.Dispose();
        _watcher = null;
        var scopeLabel = string.IsNullOrWhiteSpace(scopeFolder) ? "全局搜索" : $"在“{DisplayName(scopeFolder)}”中搜索";
        _searchNote = $"{scopeLabel}“{query}”：共 {reply.Total:N0} 个结果"
            + (reply.Hits.Count < reply.Total ? $"，显示前 {reply.Hits.Count} 个" : "")
            + (reply.Note is null ? "" : " · " + reply.Note);
        SetEntries([.. reply.Hits.Select(hit => new Entry(hit.Path, hit.Name, hit.Folder, hit.Size, DateTime.UnixEpoch.AddTicks(hit.Mtime / 100).ToLocalTime()))]);
        Crumbs.ItemsSource = string.IsNullOrWhiteSpace(scopeFolder)
            ? new List<Crumb> { new($"搜索“{query}”", "") }
            : new List<Crumb> { new(DisplayName(scopeFolder), scopeFolder), new($"搜索“{query}”", "") };
        SearchBox.Text = query;
        UpdateSearchPlaceholder();
        Title = $"搜索“{query}” - 归序";
        return true;
    }

    /// <summary>在后台线程读取目录。默认不显示隐藏和系统项，也不显示归序自己的回收区和临时文件。</summary>
    private List<Entry> ReadFolder(string folder)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = _showHidden ? 0 : System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System,
        };
        var rows = new List<Entry>();
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            if (entry.Name.StartsWith(".guixu-", StringComparison.OrdinalIgnoreCase))
                continue;
            var isFolder = (entry.Attributes & System.IO.FileAttributes.Directory) != 0;
            rows.Add(new Entry(entry.FullName, entry.Name, isFolder, isFolder ? 0 : ((FileInfo)entry).Length, entry.LastWriteTime));
        }
        rows.Sort(Comparer());
        return rows;
    }

    /// <summary>文件夹总在前；名称按资源管理器的自然顺序；时间和大小相同时再按名称。</summary>
    private Comparison<Entry> Comparer()
    {
        var sort = _sort;
        var descending = _descending;
        static int ByName(Entry left, Entry right) => Format.Natural(left.Name, right.Name);
        Comparison<Entry> inner = sort switch
        {
            "modified" => (left, right) => left.Modified.CompareTo(right.Modified) is var c and not 0 ? c : ByName(left, right),
            "size" => (left, right) => left.Size.CompareTo(right.Size) is var c and not 0 ? c : ByName(left, right),
            "type" => (left, right) => string.Compare(Path.GetExtension(left.Name), Path.GetExtension(right.Name), StringComparison.OrdinalIgnoreCase) is var c and not 0 ? c : ByName(left, right),
            _ => ByName,
        };
        return (left, right) => left.IsFolder != right.IsFolder ? (left.IsFolder ? -1 : 1) : descending ? inner(right, left) : inner(left, right);
    }

    private void SetEntries(List<Entry> rows)
    {
        foreach (var row in rows)
            row.IsCut = _cutPaths.Contains(row.Path);
        _entries = new ObservableCollection<Entry>(rows);
        FileList.ItemsSource = _entries;
        AfterEntriesChanged();
    }

    private void AfterEntriesChanged()
    {
        EmptyText.Text = _activeTag.Length > 0 ? $"还没有带标签 #{_activeTag} 的项目。"
            : _folder.Length == 0 ? "没有找到。全局搜索只覆盖已加入索引的文件夹。"
            : "这个文件夹是空的。";
        EmptyText.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
        UpdatePreview();
        UpdateToolbarState();
    }

    // ── 刷新：当前文件夹有变化时只更新变了的行，滚动位置和选中不丢 ──

    private void Watch(string folder)
    {
        _watcher?.Dispose();
        _watcher = null;
        if (_closed)
            return;
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
            };
            watcher.Created += (_, _) => ScheduleRefresh();
            watcher.Deleted += (_, _) => ScheduleRefresh();
            watcher.Changed += (_, _) => ScheduleRefresh();
            watcher.Renamed += (_, _) => ScheduleRefresh();
            watcher.Error += (_, _) => ScheduleRefresh();
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 监听不了（网络位置等）也能浏览，只是不会自动刷新。
        }
    }

    private void ScheduleRefresh() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed)
            return;
        _refreshTimer.Stop();
        _refreshTimer.Start();
    });

    private async Task RefreshAsync()
    {
        _refreshTimer.Stop();
        if (_folder.Length == 0)
        {
            if (_current?.Tag is { } tag)
                await LoadTagViewAsync(tag);
            else if (_current?.Query is { } query)
                await LoadSearchAsync(query);
            return;
        }
        var folder = _folder;
        List<Entry> fresh;
        try
        {
            fresh = await Task.Run(() => ReadFolder(folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 当前文件夹被删除或改名了：退到还存在的上一级。
            if (folder == _folder && NearestExisting(folder) is { } parent)
                await NavigateAsync(new Location(parent, null));
            return;
        }
        if (folder != _folder)
            return;
        Merge(fresh);
        await LoadFolderTagsAsync(folder);
        var key = TreeKey(folder);
        if (_expandedTree.Contains(key))
        {
            _treeChildren[key] = await Task.Run(() => ReadSubfolders(folder));
            BuildSidebar();
        }
    }

    private void Merge(List<Entry> fresh)
    {
        var selected = SelectedPaths().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oldPaths = _entries.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newPaths = fresh.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int i = 0, j = 0;
        while (i < _entries.Count || j < fresh.Count)
        {
            if (j >= fresh.Count)
            {
                _entries.RemoveAt(i);
                continue;
            }
            var next = fresh[j];
            next.IsCut = _cutPaths.Contains(next.Path);
            if (i >= _entries.Count)
            {
                _entries.Add(next);
                i++;
                j++;
                continue;
            }
            var current = _entries[i];
            if (string.Equals(current.Path, next.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (!current.SameAs(next))
                    _entries[i] = next;
                i++;
                j++;
            }
            else if (!newPaths.Contains(current.Path))
            {
                _entries.RemoveAt(i);
            }
            else if (!oldPaths.Contains(next.Path))
            {
                _entries.Insert(i, next);
                i++;
                j++;
            }
            else
            {
                // 排序位置变了（例如按大小排时文件变大了）：整体替换。
                SetEntries(fresh);
                Reselect(selected);
                return;
            }
        }
        Reselect(selected);
        AfterEntriesChanged();
    }

    private static string? NearestExisting(string folder)
    {
        for (var parent = Path.GetDirectoryName(folder); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (Directory.Exists(parent))
                return parent;
        }
        return null;
    }

    // ── 选中、打开 ───────────────────────────────────────────

    private List<Entry> Selected() => [.. FileList.SelectedItems.OfType<Entry>()];

    private List<string> SelectedPaths() => [.. Selected().Select(entry => entry.Path)];

    private void Reselect(HashSet<string> paths)
    {
        if (paths.Count == 0)
            return;
        foreach (var entry in _entries)
        {
            if (paths.Contains(entry.Path) && !FileList.SelectedItems.Contains(entry))
                FileList.SelectedItems.Add(entry);
        }
    }

    /// <summary>只选中这些路径，并把第一个滚到眼前。</summary>
    private void SelectPaths(IEnumerable<string> paths)
    {
        var wanted = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        FileList.SelectedItems.Clear();
        Entry? first = null;
        foreach (var entry in _entries)
        {
            if (!wanted.Contains(entry.Path))
                continue;
            FileList.SelectedItems.Add(entry);
            first ??= entry;
        }
        if (first is not null)
            FileList.ScrollIntoView(first);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateStatus();
        UpdatePreview();
        UpdateToolbarState();
    }

    private async void OnListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is Entry entry)
            await OpenEntryAsync(entry);
    }

    private async Task OpenEntryAsync(Entry entry)
    {
        // 从搜索结果里打开的项目告诉后台服务一声，下次搜索时它会靠前。
        if (_folder.Length == 0)
            _ = _agent.SendAsync(Methods.SearchUsed, IpcJson.Element(new PathRequest { Path = entry.Path }, IpcJson.Default.PathRequest));
        if (entry.IsFolder)
        {
            await NavigateAsync(new Location(entry.Path, null));
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            ShowToast($"打不开“{entry.Name}”：{exception.Message}", warning: true);
        }
    }

    // ── 地址栏与搜索 ─────────────────────────────────────────

    private void SetCrumbs(string folder)
    {
        var crumbs = new List<Crumb>();
        for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent)
            crumbs.Insert(0, new Crumb(directory.Parent is null ? DriveName(directory.FullName) : directory.Name, directory.FullName));
        Crumbs.ItemsSource = crumbs;
    }

    private string DriveName(string root) =>
        _drives.FirstOrDefault(drive => string.Equals(drive.Path, root, StringComparison.OrdinalIgnoreCase))?.Name ?? root.TrimEnd('\\');

    private string DisplayName(string folder) =>
        Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : DriveName(folder);

    private async void OnCrumbClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is Crumb { Path.Length: > 0 } crumb && !Same(crumb.Path, _folder))
            await NavigateAsync(new Location(crumb.Path, null));
    }

    private void OnAddressTapped(object sender, TappedRoutedEventArgs e)
    {
        if (AddressBox.Visibility == Visibility.Visible)
            return;
        // 点在某一节上是跳转，由面包屑处理；点在空白处才改为输入路径。
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != AddressFrame; node = VisualTreeHelper.GetParent(node))
        {
            if (node is BreadcrumbBarItem)
                return;
        }
        BeginAddressEdit();
    }

    private void BeginAddressEdit()
    {
        Crumbs.Visibility = Visibility.Collapsed;
        AddressBox.Visibility = Visibility.Visible;
        AddressBox.Text = _folder;
        AddressBox.Focus(FocusState.Programmatic);
        AddressBox.SelectAll();
    }

    private void EndAddressEdit()
    {
        AddressBox.Visibility = Visibility.Collapsed;
        Crumbs.Visibility = Visibility.Visible;
    }

    private void OnAddressLostFocus(object sender, RoutedEventArgs e) => EndAddressEdit();

    private async void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            EndAddressEdit();
            FileList.Focus(FocusState.Programmatic);
            return;
        }
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        var text = Environment.ExpandEnvironmentVariables(AddressBox.Text.Trim().Trim('"'));
        EndAddressEdit();
        if (text.Length == 0)
            return;
        if (Guixu.Core.TerminalSpecs.TryParseAddressCommand(text, out var termKind))
        {
            var targetDir = _folder.Length > 0 ? _folder : _lastBrowsedFolder;
            if (targetDir.Length > 0 && Directory.Exists(targetDir))
                await OpenTerminalInFolderAsync(targetDir, termKind);
            else
                ShowToast("当前视图没有对应文件夹，无法启动终端。", warning: true);
            FileList.Focus(FocusState.Programmatic);
            return;
        }
        if (!Path.IsPathRooted(text) && _folder.Length > 0)
            text = Path.Combine(_folder, text);
        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowToast($"“{text}”不是有效的路径。", warning: true);
            return;
        }
        if (Directory.Exists(full))
        {
            await NavigateAsync(new Location(full, null));
        }
        else if (File.Exists(full))
        {
            await NavigateAsync(new Location(Path.GetDirectoryName(full)!, null));
            SelectPaths([full]);
        }
        else
        {
            ShowToast($"找不到“{text}”。", warning: true);
        }
        FileList.Focus(FocusState.Programmatic);
    }

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            SearchBox.Text = "";
            FileList.Focus(FocusState.Programmatic);
        }
        else if (e.Key == VirtualKey.Enter && SearchBox.Text.Trim() is { Length: > 0 } text)
        {
            e.Handled = true;
            var scope = !_searchGlobal ? (_folder.Length > 0 ? _folder : _lastBrowsedFolder) : null;
            if (string.IsNullOrWhiteSpace(scope))
                scope = null;
            await NavigateAsync(new Location(null, text, SearchScope: scope));
            FileList.Focus(FocusState.Programmatic);
        }
    }

    // ── 键盘与鼠标 ───────────────────────────────────────────

    private static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private bool EditingText => Root.XamlRoot is { } xamlRoot && FocusManager.GetFocusedElement(xamlRoot) is TextBox or PasswordBox;

    /// <summary>窗口级快捷键。新手引导、快速预览和整理面板打开时优先拦截；焦点在输入框里时不抢输入框自己的按键。</summary>
    private async void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Down(VirtualKey.Control);
        var alt = e.KeyStatus.IsMenuKeyDown;
        if (_onboardingActive)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                await FinishOnboardingTourAsync(skipped: true);
                return;
            }
            if (!EditingText)
            {
                if (e.Key is VirtualKey.Right or VirtualKey.Enter)
                {
                    e.Handled = true;
                    await AdvanceOnboardingStepAsync(+1);
                    return;
                }
                if (e.Key == VirtualKey.Left)
                {
                    e.Handled = true;
                    await AdvanceOnboardingStepAsync(-1);
                    return;
                }
            }
            return;
        }
        if (QuickPreviewOpen)
        {
            if (e.Key is VirtualKey.Space or VirtualKey.Escape)
            {
                e.Handled = true;
                CloseQuickPreview();
            }
            else if (e.Key == VirtualKey.Enter && _quickEntry is { } opening)
            {
                e.Handled = true;
                CloseQuickPreview();
                await OpenEntryAsync(opening);
            }
            else if ((e.Key == VirtualKey.Left && (!QuickPreviewScrollable || alt)) || (e.Key == VirtualKey.Up && !QuickPreviewScrollable))
            {
                e.Handled = true;
                await StepQuickPreviewAsync(-1);
            }
            else if ((e.Key == VirtualKey.Right && (!QuickPreviewScrollable || alt)) || (e.Key == VirtualKey.Down && !QuickPreviewScrollable))
            {
                e.Handled = true;
                await StepQuickPreviewAsync(1);
            }
            return;
        }
        if (OrganizeOpen && e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseOrganize();
            return;
        }
        if (ctrl && e.Key is VirtualKey.F or VirtualKey.E)
        {
            e.Handled = true;
            // Ctrl+F 搜索当前文件夹，Ctrl+Shift+F（或 Ctrl+E）搜索全部索引范围
            var activeScope = _folder.Length > 0 ? _folder : _lastBrowsedFolder;
            _searchGlobal = e.Key == VirtualKey.E || Down(VirtualKey.Shift) || activeScope.Length == 0;
            UpdateSearchPlaceholder();
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.SelectAll();
            return;
        }
        if ((ctrl && e.Key == VirtualKey.L) || (alt && e.Key == VirtualKey.D))
        {
            e.Handled = true;
            BeginAddressEdit();
            return;
        }
        if (EditingText)
            return;
        Func<Task>? action = (e.Key, ctrl, alt) switch
        {
            (VirtualKey.T, true, false) => () => NewTabAsync(),
            (VirtualKey.W, true, false) => () => CloseTabAsync(_activeTab),
            (VirtualKey.Tab, true, false) => () => StepTabAsync(Down(VirtualKey.Shift) ? -1 : 1),
            (VirtualKey.Left, false, true) => GoBackAsync,
            (VirtualKey.Right, false, true) => GoForwardAsync,
            (VirtualKey.Up, false, true) => GoUpAsync,
            (VirtualKey.F5, _, _) => RefreshAsync,
            (VirtualKey.N, true, false) when Down(VirtualKey.Shift) => NewFolderAsync,
            (VirtualKey.N, true, false) => () => OpenNewWindowAsync(),
            (VirtualKey.D, true, false) when Down(VirtualKey.Shift) => () => ToggleDualPaneAsync(),
            (VirtualKey.Z, true, false) => () => UndoAsync(),
            (VirtualKey.Enter, false, true) => () =>
            {
                var paths = SelectedPaths();
                if (paths.Count == 0 && _folder.Length > 0)
                    paths = [_folder];
                return paths.Count > 0 ? ShowPropertiesAsync(paths) : Task.CompletedTask;
            },
            (VirtualKey.C, true, false) when Down(VirtualKey.Shift) => () =>
            {
                var paths = SelectedPaths();
                if (paths.Count == 0 && _folder.Length > 0)
                    paths = [_folder];
                return paths.Count > 0 ? CopyPathsToClipboardAsync(paths) : Task.CompletedTask;
            },
            (VirtualKey.F10, false, false) when Down(VirtualKey.Shift) => () =>
            {
                ShowKeyboardContextMenu(isDualPane: false);
                return Task.CompletedTask;
            },
            (VirtualKey.Application, false, false) => () =>
            {
                ShowKeyboardContextMenu(isDualPane: false);
                return Task.CompletedTask;
            },
            _ => null,
        };
        if (action is null)
            return;
        e.Handled = true;
        await action();
    }

    /// <summary>列表里的按键：打开、空格快速预览、删除、重命名、剪贴板、返回上一级。</summary>
    private async void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_onboardingActive)
            return;
        var ctrl = Down(VirtualKey.Control);
        var shift = Down(VirtualKey.Shift);
        var alt = e.KeyStatus.IsMenuKeyDown;
        Func<Task>? action = (e.Key, ctrl, alt) switch
        {
            (VirtualKey.Space, false, false) => ToggleQuickPreviewAsync,
            (VirtualKey.Enter, false, true) => () =>
            {
                var paths = SelectedPaths();
                if (paths.Count == 0 && _folder.Length > 0)
                    paths = [_folder];
                return paths.Count > 0 ? ShowPropertiesAsync(paths) : Task.CompletedTask;
            },
            (VirtualKey.Enter, false, false) => OpenSelectionAsync,
            (VirtualKey.Delete, _, false) => shift ? new Func<Task>(PurgeSelectionAsync) : DeleteSelectionAsync,
            (VirtualKey.F2, false, false) => () => Selected().Count > 1 ? OpenBatchRenameDrawerAsync(SelectedPaths()) : BeginRenameAsync(),
            (VirtualKey.C, true, false) when shift => () => CopyPathsToClipboardAsync(SelectedPaths().Count > 0 ? SelectedPaths() : (_folder.Length > 0 ? [_folder] : [])),
            (VirtualKey.C, true, false) => () => ToClipboardAsync(cut: false),
            (VirtualKey.X, true, false) => () => ToClipboardAsync(cut: true),
            (VirtualKey.V, true, false) => PasteAsync,
            (VirtualKey.A, true, false) => () => { FileList.SelectAll(); return Task.CompletedTask; },
            (VirtualKey.Back, false, false) => GoUpAsync,
            _ => null,
        };
        if (action is null)
            return;
        e.Handled = true;
        await action();
    }

    private async Task OpenSelectionAsync()
    {
        var selected = Selected();
        if (selected.Count == 1)
        {
            await OpenEntryAsync(selected[0]);
            return;
        }
        foreach (var file in selected.Where(entry => !entry.IsFolder).Take(20))
            await OpenEntryAsync(file);
    }

    private async void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_onboardingActive)
            return;
        var properties = e.GetCurrentPoint(Root).Properties;
        if (properties.IsXButton1Pressed)
        {
            e.Handled = true;
            await GoBackAsync();
        }
        else if (properties.IsXButton2Pressed)
        {
            e.Handled = true;
            await GoForwardAsync();
        }
    }

    // ── 预览面板与状态栏 ─────────────────────────────────────

    private void UpdateStatus()
    {
        var selected = Selected();
        var text = _folder.Length == 0 ? _searchNote : $"{_entries.Count:N0} 个项目";
        if (selected.Count > 0)
        {
            text += $" · 已选 {selected.Count} 个";
            var bytes = selected.Where(entry => !entry.IsFolder).Sum(entry => entry.Size);
            if (bytes > 0)
                text += " · " + Format.Size(bytes);
        }
        var statusParts = new List<string>();
        if (_autoStatus is { } auto && (auto.Settings.DownloadWatchEnabled || auto.Watches.Any(w => w.Enabled) || _libraries.Any(l => l.Hosting is "suggest" or "auto")))
            statusParts.Add(auto.Paused ? "自动整理已暂停" : "✓ 自动整理已开启");
        if (_indexStatus is { } idx && (idx.Count > 0 || idx.Scanning))
        {
            if (idx.Scanning)
                statusParts.Add($"正在更新索引（{idx.Count:N0} 项）");
            else if (idx.LastScanned is { } ts)
                statusParts.Add($"索引 {idx.Count:N0} 项 · 更新于 {DateTimeOffset.FromUnixTimeSeconds((long)ts).ToLocalTime():HH:mm}");
            else
                statusParts.Add($"索引 {idx.Count:N0} 项");
        }
        if (statusParts.Count > 0)
            AgentText.Text = string.Join(" · ", statusParts);
        StatusText.Text = text;
    }

    private void UpdatePreview()
    {
        if (_dualPaneOpen)
            return;
        var version = ++_previewVersion;
        var p = _ui.P;
        var selected = Selected();
        Grid Property(string label, string value) => Ui.Columns("72,*", Space2, _ui.Caption(label), _ui.Text(value, wrap: true));
        StackPanel content;
        if (selected.Count == 1)
        {
            var entry = selected[0];
            var icon = _ui.KindIcon(entry.Kind, 56);
            var visual = new Border { Height = 190, Background = Ui.Brush(p.SurfaceSunken), CornerRadius = RadiusMedium, Child = icon };
            ToolTipService.SetToolTip(visual, "点击或按空格键快速预览");
            visual.Tapped += async (_, _) => await OpenQuickPreviewAsync(entry);
            var properties = Ui.V(Space2, Property("类型", Places.TypeName(entry.Name, entry.IsFolder)));
            if (!entry.IsFolder)
                properties.Children.Add(Property("大小", entry.Size < 1024 ? Format.Size(entry.Size) : $"{Format.Size(entry.Size)}（{entry.Size:N0} 字节）"));
            properties.Children.Add(Property("修改时间", entry.ModifiedText));
            properties.Children.Add(Property("位置", Path.GetDirectoryName(entry.Path) ?? entry.Path));
            if (!entry.IsFolder && Guixu.Core.ZoneIdentifier.Read(entry.Path) is { } origin && origin.Domain.Length > 0)
                properties.Children.Add(Property("来源", origin.Domain));
            var organize = _ui.Primary("整理到…", Glyph.Wand);
            organize.Click += async (_, _) => await OpenOrganizeToTargetAsync([entry.Path]);
            var open = _ui.Secondary("打开", Glyph.Open);
            open.Click += async (_, _) => await OpenEntryAsync(entry);
            var actions = Ui.V(Space2, organize, open);
            if (!entry.IsFolder)
            {
                var openWith = _ui.Subtle("打开方式…", Glyph.OpenWith);
                openWith.Click += (_, _) => ShellInterop.ShowOpenWithDialog(MainHwnd, entry.Path);
                actions.Children.Add(openWith);
            }
            var propBtn = _ui.Subtle("属性", Glyph.Info);
            propBtn.Click += async (_, _) => await ShowPropertiesAsync([entry.Path]);
            actions.Children.Add(propBtn);
            var titleBlock = Ui.V(2, _ui.Text(entry.Name, FontSubtitle, bold: true, wrap: true), _ui.Caption("按空格键快速预览"));
            content = Ui.V(Space3, visual, titleBlock, BuildPreviewTags(entry), _ui.Divider(), properties, _ui.Divider(), actions);
            if (entry.Kind is "image" or "video" || entry.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                _ = LoadThumbnailAsync(entry, visual, version);
        }
        else if (selected.Count > 1)
        {
            var files = selected.Count(entry => !entry.IsFolder);
            var bytes = selected.Where(entry => !entry.IsFolder).Sum(entry => entry.Size);
            var paths = selected.Select(entry => entry.Path).ToList();
            var organize = _ui.Primary("整理到…", Glyph.Wand);
            organize.Click += async (_, _) => await OpenOrganizeToTargetAsync(paths);
            var tag = _ui.Secondary("编辑标签…", Glyph.Tag);
            tag.Click += async (_, _) => await EditTagsDialogAsync(paths);
            content = Ui.V(Space3, _ui.Text($"已选 {selected.Count} 个项目", FontSubtitle, bold: true),
                _ui.Caption($"{selected.Count - files} 个文件夹，{files} 个文件" + (bytes > 0 ? $"，共 {Format.Size(bytes)}" : "")),
                _ui.Divider(), Ui.V(Space2, organize, tag));
        }
        else if (_folder.Length > 0)
        {
            var folders = _entries.Count(entry => entry.IsFolder);
            content = Ui.V(Space2, _ui.Text(DisplayName(_folder), FontSubtitle, bold: true, wrap: true),
                _ui.Caption($"{folders} 个文件夹，{_entries.Count - folders} 个文件"), _ui.Divider(), Property("位置", _folder));
        }
        else
        {
            content = Ui.V(Space2, _ui.Text(_activeTag.Length > 0 ? $"标签 #{_activeTag}" : "搜索结果", FontSubtitle, bold: true),
                _ui.Caption(_searchNote, p.TextSecondary));
        }
        PreviewSlot.Content = content;
    }

    /// <summary>图片、视频和 PDF 用系统缩略图；选中项已经换了就不再放上去。</summary>
    private async Task LoadThumbnailAsync(Entry entry, Border box, int version)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(entry.Path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 256);
            if (thumbnail is null || thumbnail.Size == 0 || version != _previewVersion)
                return;
            var image = new BitmapImage();
            await image.SetSourceAsync(thumbnail);
            if (version == _previewVersion)
                box.Child = new Image { Source = image, Stretch = Stretch.Uniform, Margin = new Thickness(Space2) };
        }
        catch (Exception)
        {
            // 取不到缩略图时保留类别图标。
        }
    }

    // ── 工具 ─────────────────────────────────────────────────

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null &&
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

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

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                return found;
            if (FindChild<T>(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
}

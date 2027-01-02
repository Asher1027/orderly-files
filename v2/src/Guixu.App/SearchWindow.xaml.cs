using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

public sealed class SearchRowItem
{
    public bool IsCommand { get; init; }
    public string CommandId { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Place { get; init; } = "";
    public string TimeText { get; init; } = "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public bool IsRecent { get; init; }
    public string Kind { get; init; } = "doc";
    public FrameworkElement? Visual { get; set; }

    public Entry ToEntry() => new(Path, Name, IsFolder, Size, Modified);
}

/// <summary>
/// 全局快速搜索条与命令入口窗口。
/// 不必先打开主窗口即可按拼音/首字母/筛选语法毫秒级找文件或直接执行命令；
/// 支持回车打开、Ctrl+回车在归序中定位、空格快速预览、Ctrl+C 复制路径、直接拖出到其他程序。
/// </summary>
public sealed partial class SearchWindow : Window
{
    private const int DefaultWidth = 740;
    private const int CompactHeight = 520;
    private const int PreviewHeight = 640;

    private readonly SpikeOptions _options;
    private readonly AgentLink _agent;
    private readonly Func<string?, string?, string?, Task> _openMain;
    private readonly Action? _onDismissedStandalone;
    private readonly bool _isStandalone;
    private readonly ObservableCollection<FrameworkElement> _visualRows = [];
    private readonly List<SearchRowItem> _items = [];

    private Ui _ui = new(Light);
    private QuickPreviewPresenter? _quickPresenter;
    private int _queryVersion;
    private bool _navigatingList;
    private bool _standalonePreviewOnly;
    private bool _suppressAutoHide;
    private AutomationStatusReply? _cachedAuto;

    internal IReadOnlyList<SearchRowItem> CurrentItems => _items;
    internal int ChipCount => FilterChips.Children.Count;
    internal string FooterSummary => SummaryText.Text;
    internal bool IsQuickPreviewOpen => QuickPresenter.IsOpen;

    public SearchWindow(
        SpikeOptions options,
        AgentLink agent,
        Func<string?, string?, string?, Task> openMain,
        bool isStandalone = false,
        Action? onDismissedStandalone = null)
    {
        _options = options;
        _agent = agent;
        _openMain = openMain;
        _isStandalone = isStandalone;
        _onDismissedStandalone = onDismissedStandalone;

        InitializeComponent();
        Tokens.StyleList(ResultList.Resources);
        ExtendsContentIntoTitleBar = true;
        if (options.Theme is "light" or "dark")
            Root.RequestedTheme = options.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        CenterOnCurrentMonitor(DefaultWidth, CompactHeight);

        ResultList.ItemsSource = _visualRows;
        Root.KeyDown += OnRootKeyDown;
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        Activated += OnWindowActivated;
        ApplyTheme();
    }

    private QuickPreviewPresenter QuickPresenter => _quickPresenter ??= new QuickPreviewPresenter(
        this,
        QuickPreviewHost,
        QuickPreviewSlot,
        () => _ui,
        () => [.. _items.Where(i => !i.IsCommand).Select(i => i.ToEntry())],
        SelectByEntry,
        OpenEntryDefaultAsync,
        async folder => await OpenMainAndDismissAsync(folder, null, null),
        OnPreviewClosed);

    private void ApplyTheme()
    {
        _ui = new Ui(Tokens.For(Root.ActualTheme));
        FileKinds.Use(_ui);
        SearchIconSlot.Content = _ui.Icon(Glyph.Search, 20, _ui.P.Accent);
        RebuildFilterChips(QueryBox.Text);
        RebuildVisualRows();
    }

    public async Task ShowSearchAsync(string? initialQuery = null, bool activate = true)
    {
        _suppressAutoHide = false;
        _standalonePreviewOnly = false;
        QuickPresenter.Close();
        CenterOnCurrentMonitor(DefaultWidth, CompactHeight);
        if (activate)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            AppWindow.Show(true);
            SetForegroundWindow(hwnd);
        }
        else
        {
            AppWindow.Show(false);
        }

        _cachedAuto = (await _agent.CallAsync(AutomationMethods.Status, null, IpcJson.Default.AutomationStatusReply)).Value;
        if (initialQuery is not null)
            QueryBox.Text = initialQuery;
        QueryBox.Focus(FocusState.Programmatic);
        QueryBox.SelectionStart = QueryBox.Text.Length;
        _navigatingList = false;
        await RunQueryAsync(QueryBox.Text);
    }

    public async Task ShowDirectPreviewAsync(string filePath, bool activate = true)
    {
        var full = Path.GetFullPath(filePath);
        if (!File.Exists(full) && !Directory.Exists(full))
            return;
        _standalonePreviewOnly = true;
        CenterOnCurrentMonitor(820, PreviewHeight);
        if (activate)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            AppWindow.Show(true);
            SetForegroundWindow(hwnd);
        }
        else
        {
            AppWindow.Show(false);
        }
        var isDir = Directory.Exists(full);
        FileSystemInfo info = isDir ? new DirectoryInfo(full) : new FileInfo(full);
        var entry = new Entry(full, info.Name, isDir, isDir ? 0 : ((FileInfo)info).Length, info.LastWriteTime);
        await QuickPresenter.OpenAsync(entry);
    }

    private void OnPreviewClosed()
    {
        if (_standalonePreviewOnly)
        {
            Dismiss();
            return;
        }
        ResizeHeight(CompactHeight);
        QueryBox.Focus(FocusState.Programmatic);
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated
            && !_suppressAutoHide
            && _options.SelfTest is null
            && !QuickPresenter.IsOpen)
        {
            Dismiss();
        }
    }

    public void Dismiss()
    {
        QuickPresenter.Close();
        AppWindow.Hide();
        if (_isStandalone)
            _onDismissedStandalone?.Invoke();
    }

    // ── 查询、命令匹配与筛选标签渲染 ─────────────────────────

    internal Task RunQueryForTestAsync(string text)
    {
        QueryBox.Text = text;
        return RunQueryAsync(text);
    }

    private async void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        _navigatingList = false;
        await RunQueryAsync(QueryBox.Text);
    }

    private async Task RunQueryAsync(string rawText)
    {
        var version = ++_queryVersion;
        RebuildFilterChips(rawText);

        var commands = SearchCommands.Match(
            rawText,
            paused: _cachedAuto?.Paused ?? false,
            pendingSuggestions: _cachedAuto?.PendingSuggestions ?? 0,
            ballVisible: _cachedAuto?.BallVisible ?? true);

        SearchReply? reply = null;
        string? error = null;
        if (!rawText.TrimStart().StartsWith('>'))
        {
            var req = IpcJson.Element(new SearchRequest { Text = rawText, Limit = 40 }, IpcJson.Default.SearchRequest);
            (reply, error) = await _agent.CallAsync(Methods.Search, req, IpcJson.Default.SearchReply);
        }
        if (version != _queryVersion)
            return;

        _items.Clear();
        foreach (var cmd in commands)
        {
            _items.Add(new SearchRowItem
            {
                IsCommand = true,
                CommandId = cmd.Id,
                Name = cmd.Title,
                Place = cmd.Subtitle,
                Kind = cmd.GlyphKey,
            });
        }

        if (reply is not null)
        {
            foreach (var hit in reply.Hits)
            {
                var modified = DateTime.UnixEpoch.AddTicks(hit.Mtime / 100).ToLocalTime();
                _items.Add(new SearchRowItem
                {
                    IsCommand = false,
                    Path = hit.Path,
                    Name = hit.Name,
                    Place = Path.GetDirectoryName(hit.Path) ?? hit.Path,
                    TimeText = FormatWhen(modified),
                    IsFolder = hit.Folder,
                    Size = hit.Size,
                    Modified = modified,
                    IsRecent = hit.Recent,
                    Kind = FileKinds.Of(hit.Name, hit.Folder),
                });
            }
        }

        RebuildVisualRows();
        if (_items.Count > 0)
            ResultList.SelectedIndex = 0;

        EmptyStateText.Text = error ?? (string.IsNullOrWhiteSpace(rawText)
            ? "输入文件名、拼音首字母（如 ht → 合同）、.pdf 本月，或 > 查看全部命令"
            : "没有匹配的文件或命令");
        EmptyStateText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (error is not null)
        {
            SummaryText.Text = error;
        }
        else if (string.IsNullOrWhiteSpace(rawText))
        {
            SummaryText.Text = _items.Count > 0 ? $"最近打开与整理的 {_items.Count} 个项目 · 输入文字开始搜索" : "准备就绪";
        }
        else if (rawText.TrimStart().StartsWith('>'))
        {
            SummaryText.Text = $"命令模式 · 共 {commands.Count} 条可执行命令";
        }
        else
        {
            var ms = (reply?.Micros ?? 0) / 1000.0;
            var total = (reply?.Total ?? 0) + commands.Count;
            SummaryText.Text = $"共 {total:N0} 个结果 · 后台服务 {ms:F1} 毫秒"
                + (reply?.Note is { Length: > 0 } note ? $" · {note}" : "");
        }
    }

    private void RebuildFilterChips(string rawText)
    {
        FilterChips.Children.Clear();
        if (string.IsNullOrWhiteSpace(rawText))
            return;
        var p = _ui.P;
        if (rawText.TrimStart().StartsWith('>'))
        {
            FilterChips.Children.Add(_ui.Chip("命令", p.Accent, Glyph.Wand));
            return;
        }
        var parsed = SearchQuery.Parse(rawText);
        foreach (var ext in parsed.Extensions)
            FilterChips.Children.Add(_ui.Chip("." + ext, p.Document));
        if (parsed.Tag is { Length: > 0 } tag)
            FilterChips.Children.Add(_ui.Chip("#" + tag, p.Accent, Glyph.Tag));
        if (parsed.MinSize is not null || parsed.MaxSize is not null)
        {
            var sizeLabel = (parsed.MinSize, parsed.MaxSize) switch
            {
                ({ } min, null) => $">{Format.Size(Math.Max(0, min - 1))}",
                (null, { } max) => $"<={Format.Size(max)}",
                _ => "大小筛选",
            };
            FilterChips.Children.Add(_ui.Chip(sizeLabel, p.Warning));
        }
        if (parsed.Since is not null || parsed.Until is not null)
        {
            var periodToken = rawText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(t => t is "今天" or "昨天" or "本周" or "上周" or "本月" or "上月" or "今年" or "去年") ?? "时间";
            FilterChips.Children.Add(_ui.Chip(periodToken, p.Accent, Glyph.Clock));
        }
    }

    private void RebuildVisualRows()
    {
        var prevIndex = ResultList.SelectedIndex;
        _visualRows.Clear();
        var p = _ui.P;
        foreach (var item in _items)
        {
            var icon = item.IsCommand ? BuildCommandIcon(item.Kind) : _ui.KindIcon(item.Kind, 32);
            var titleRow = Ui.H(Space2, _ui.Text(item.Name, bold: item.IsCommand));
            if (item.IsCommand)
                titleRow.Children.Add(_ui.Chip("命令", p.Accent));
            else if (item.IsRecent)
                titleRow.Children.Add(_ui.Chip("最近", p.Accent));

            var textCol = Ui.V(2, titleRow, _ui.Caption(item.Place));
            textCol.VerticalAlignment = VerticalAlignment.Center;

            UIElement trailing = item.IsCommand
                ? _ui.Caption("回车执行", p.Accent)
                : _ui.Number(item.TimeText);

            var grid = Ui.Columns("auto,*,auto", Space3, icon, textCol, trailing);
            grid.Height = 46;
            grid.Tag = item;
            item.Visual = grid;
            _visualRows.Add(grid);
        }
        if (prevIndex >= 0 && prevIndex < _visualRows.Count)
            ResultList.SelectedIndex = prevIndex;
    }

    private Border BuildCommandIcon(string key)
    {
        var p = _ui.P;
        var glyph = key switch
        {
            "wand" => Glyph.Wand,
            "pause" => Glyph.Pause,
            "recycle" => Glyph.Recycle,
            "automation" => Glyph.Automation,
            "clock" => Glyph.History,
            "undo" => Glyph.Undo,
            "settings" => Glyph.Settings,
            "folder" => Glyph.Folder,
            _ => Glyph.Wand,
        };
        return new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = RadiusMedium,
            Background = Ui.Brush(Ui.Tint(p.Accent, 0x20)),
            Child = _ui.Icon(glyph, 15, p.Accent),
        };
    }

    // ── 键盘、鼠标与拖出交互 ─────────────────────────────────

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private async void OnQueryPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (QuickPresenter.IsOpen)
            return;

        var ctrl = IsDown(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.Down:
                if (_items.Count > 0)
                {
                    e.Handled = true;
                    _navigatingList = true;
                    ResultList.SelectedIndex = Math.Min(_items.Count - 1, Math.Max(0, ResultList.SelectedIndex + 1));
                    ResultList.ScrollIntoView(ResultList.SelectedItem);
                }
                break;

            case VirtualKey.Up:
                if (_items.Count > 0)
                {
                    e.Handled = true;
                    _navigatingList = true;
                    ResultList.SelectedIndex = Math.Max(0, ResultList.SelectedIndex - 1);
                    ResultList.ScrollIntoView(ResultList.SelectedItem);
                }
                break;

            case VirtualKey.Space when !ctrl && (_navigatingList || QueryBox.Text.Length == 0):
                if (SelectedItem() is { IsCommand: false } previewTarget)
                {
                    e.Handled = true;
                    await OpenItemPreviewAsync(previewTarget);
                }
                break;

            case VirtualKey.Enter:
                e.Handled = true;
                await ExecuteSelectedAsync(locateInMain: ctrl);
                break;

            case VirtualKey.C when ctrl && QueryBox.SelectionLength == 0:
                if (CopySelectedPathText() is { } copied)
                {
                    e.Handled = true;
                    SummaryText.Text = $"已复制路径：{copied}";
                }
                break;

            case VirtualKey.Escape:
                e.Handled = true;
                Dismiss();
                break;
        }
    }

    private async void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = IsDown(VirtualKey.Control);
        var alt = e.KeyStatus.IsMenuKeyDown;

        if (QuickPresenter.IsOpen)
        {
            if (e.Key is VirtualKey.Space or VirtualKey.Escape)
            {
                e.Handled = true;
                QuickPresenter.Close();
            }
            else if (e.Key == VirtualKey.Enter && QuickPresenter.CurrentEntry is { } current)
            {
                e.Handled = true;
                QuickPresenter.Close();
                await OpenEntryDefaultAsync(current);
            }
            else if ((e.Key == VirtualKey.Left && (!QuickPresenter.IsScrollable || alt)) || (e.Key == VirtualKey.Up && !QuickPresenter.IsScrollable))
            {
                e.Handled = true;
                await QuickPresenter.StepAsync(-1);
            }
            else if ((e.Key == VirtualKey.Right && (!QuickPresenter.IsScrollable || alt)) || (e.Key == VirtualKey.Down && !QuickPresenter.IsScrollable))
            {
                e.Handled = true;
                await QuickPresenter.StepAsync(1);
            }
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
        else if (e.Key == VirtualKey.Space && !IsFocusInTextBox())
        {
            if (SelectedItem() is { IsCommand: false } item)
            {
                e.Handled = true;
                await OpenItemPreviewAsync(item);
            }
        }
        else if (alt && e.Key == VirtualKey.Enter)
        {
            if (SelectedItem() is { IsCommand: false } propItem)
            {
                e.Handled = true;
                ShowSearchItemProperties(propItem);
            }
        }
        else if (e.Key == VirtualKey.Enter && !IsFocusInTextBox())
        {
            e.Handled = true;
            await ExecuteSelectedAsync(locateInMain: ctrl);
        }
        else if (ctrl && e.Key == VirtualKey.C && QueryBox.SelectionLength == 0)
        {
            if (CopySelectedPathText() is { } copied)
            {
                e.Handled = true;
                SummaryText.Text = $"已复制路径：{copied}";
            }
        }
    }

    private bool IsFocusInTextBox() => Root.XamlRoot is { } xamlRoot && FocusManager.GetFocusedElement(xamlRoot) is TextBox;

    private void OnResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsFocusInTextBox())
            _navigatingList = true;
    }

    private async void OnResultDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        await ExecuteSelectedAsync(locateInMain: IsDown(VirtualKey.Control));

    private void OnResultRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        SearchRowItem? hit = null;
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { Tag: SearchRowItem tagged })
            {
                hit = tagged;
                break;
            }
        }
        if (hit is null || hit.IsCommand)
            return;
        var idx = _items.IndexOf(hit);
        if (idx >= 0)
            ResultList.SelectedIndex = idx;
        e.Handled = true;

        if (IsDown(VirtualKey.Shift))
        {
            ShowSearchNativeMenu(hit);
            return;
        }
        BuildSearchItemMenu(hit).ShowAt(ResultList, e.GetPosition(ResultList));
    }

    private MenuFlyout BuildSearchItemMenu(SearchRowItem item)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => _suppressAutoHide = true;
        menu.Closed += (_, _) => _suppressAutoHide = false;

        void Add(string text, string glyph, Func<Task> action, string? keys = null)
        {
            var mi = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = keys ?? "" };
            mi.Click += async (_, _) => await action();
            menu.Items.Add(mi);
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var avail = TerminalSpecs.Detect();
        var preferred = TerminalSpecs.ParseKind(_cachedAuto?.Settings.PreferredTerminal);

        Add("打开", Glyph.Open, async () => { await ExecuteSelectedAsync(locateInMain: false); }, "Enter");
        Add("快速预览", Glyph.Search, () => OpenItemPreviewAsync(item), "Space");
        Add("打开文件所在的位置", Glyph.Locate, async () => { await ExecuteSelectedAsync(locateInMain: true); }, "Ctrl+Enter");

        if (!item.IsFolder)
        {
            var openWith = new MenuFlyoutSubItem { Text = "打开方式", Icon = new FontIcon { Glyph = Glyph.OpenWith } };
            var apps = ShellInterop.EnumerateOpenWithHandlers(item.Path);
            foreach (var app in apps)
            {
                var captured = app;
                var appItem = new MenuFlyoutItem { Text = captured.DisplayName, Icon = new FontIcon { Glyph = Glyph.App } };
                appItem.Click += (_, _) =>
                {
                    if (ShellInterop.InvokeOpenWithHandler(item.Path, captured.HandlerKey) is { } err)
                        SummaryText.Text = err;
                    else
                        Dismiss();
                };
                openWith.Items.Add(appItem);
            }
            if (apps.Count > 0)
                openWith.Items.Add(new MenuFlyoutSeparator());
            var choose = new MenuFlyoutItem { Text = "选择其他应用…", Icon = new FontIcon { Glyph = Glyph.OpenWith } };
            choose.Click += (_, _) =>
            {
                _suppressAutoHide = true;
                try
                {
                    ShellInterop.ShowOpenWithDialog(hwnd, item.Path);
                    Dismiss();
                }
                finally
                {
                    _suppressAutoHide = false;
                }
            };
            openWith.Items.Add(choose);
            menu.Items.Add(openWith);

            if (ShellInterop.IsPowerShellScript(item.Path))
            {
                Add("使用 PowerShell 运行", Glyph.Play, () =>
                {
                    var spec = TerminalSpecs.BuildRunPowerShellScript(item.Path, preferred, elevated: false, avail);
                    if (ShellInterop.LaunchTerminal(spec) is { } err) SummaryText.Text = err;
                    else Dismiss();
                    return Task.CompletedTask;
                });
                Add("使用 PowerShell (管理员) 运行", Glyph.Shield, () =>
                {
                    var spec = TerminalSpecs.BuildRunPowerShellScript(item.Path, preferred, elevated: true, avail);
                    if (ShellInterop.LaunchTerminal(spec) is { } err) SummaryText.Text = err;
                    else Dismiss();
                    return Task.CompletedTask;
                });
            }
            else if (ShellInterop.CanRunAsAdmin(item.Path))
            {
                Add("以管理员身份运行", Glyph.Shield, () =>
                {
                    if (ShellInterop.RunAsAdmin(item.Path) is { } err) SummaryText.Text = err;
                    else Dismiss();
                    return Task.CompletedTask;
                });
            }
        }

        var termDir = item.IsFolder ? item.Path : (Path.GetDirectoryName(item.Path) ?? "");
        if (termDir.Length > 0 && Directory.Exists(termDir))
        {
            Add(item.IsFolder ? "在 PowerShell 中打开" : "在 PowerShell 中打开所在位置", Glyph.Terminal, () =>
            {
                var spec = TerminalSpecs.BuildOpenFolder(preferred, termDir, elevated: false, avail);
                if (ShellInterop.LaunchTerminal(spec) is { } err) SummaryText.Text = err;
                else Dismiss();
                return Task.CompletedTask;
            });
            Add("在 PowerShell 中打开 (管理员)", Glyph.Shield, () =>
            {
                var spec = TerminalSpecs.BuildOpenFolder(preferred, termDir, elevated: true, avail);
                if (ShellInterop.LaunchTerminal(spec) is { } err) SummaryText.Text = err;
                else Dismiss();
                return Task.CompletedTask;
            });
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        Add("复制文件地址", Glyph.Link, () =>
        {
            if (CopySelectedPathText() is { } copied)
                SummaryText.Text = $"已复制路径：{copied}";
            return Task.CompletedTask;
        }, "Ctrl+C");
        Add("在资源管理器中显示", Glyph.Folder, () =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true })?.Dispose();
            Dismiss();
            return Task.CompletedTask;
        });

        menu.Items.Add(new MenuFlyoutSeparator());
        Add("属性", Glyph.Info, () =>
        {
            ShowSearchItemProperties(item);
            return Task.CompletedTask;
        }, "Alt+Enter");
        Add("显示更多选项", Glyph.More, () =>
        {
            ShowSearchNativeMenu(item);
            return Task.CompletedTask;
        }, "Shift+右键");
        return menu;
    }

    private void ShowSearchItemProperties(SearchRowItem item)
    {
        _suppressAutoHide = true;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (ShellInterop.ShowProperties(hwnd, [item.Path]) is { } err)
                SummaryText.Text = err;
        }
        finally
        {
            _suppressAutoHide = false;
        }
    }

    private void ShowSearchNativeMenu(SearchRowItem item)
    {
        _suppressAutoHide = true;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            ShellInterop.ShowNativeContextMenu(hwnd, [item.Path], null);
        }
        finally
        {
            _suppressAutoHide = false;
        }
    }

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var paths = e.Items.OfType<FrameworkElement>()
            .Select(v => _items.FirstOrDefault(i => ReferenceEquals(i.Visual, v)))
            .Where(i => i is { IsCommand: false })
            .Select(i => i!.Path)
            .ToList();
        if (paths.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var storage = new List<IStorageItem>();
                foreach (var path in paths)
                {
                    try
                    {
                        storage.Add(Directory.Exists(path)
                            ? await StorageFolder.GetFolderFromPathAsync(path)
                            : await StorageFile.GetFileFromPathAsync(path));
                    }
                    catch
                    {
                    }
                }
                request.SetData(storage);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private SearchRowItem? SelectedItem() =>
        ResultList.SelectedIndex >= 0 && ResultList.SelectedIndex < _items.Count ? _items[ResultList.SelectedIndex] : null;

    internal async Task OpenSelectedPreviewForTestAsync()
    {
        if (SelectedItem() is { IsCommand: false } item)
            await OpenItemPreviewAsync(item);
    }

    private async Task OpenItemPreviewAsync(SearchRowItem item)
    {
        ResizeHeight(PreviewHeight);
        await QuickPresenter.OpenAsync(item.ToEntry());
    }

    private void SelectByEntry(Entry target)
    {
        var idx = _items.FindIndex(i => !i.IsCommand && string.Equals(i.Path, target.Path, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            ResultList.SelectedIndex = idx;
    }

    internal string? CopySelectedPathText()
    {
        if (SelectedItem() is not { IsCommand: false } item)
            return null;
        if (_options.SelfTest is null)
        {
            var pkg = new DataPackage();
            pkg.SetText(item.Path);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }
        return item.Path;
    }

    private async Task OpenMainAndDismissAsync(string? folder, string? page, string? selectPath)
    {
        var previous = _suppressAutoHide;
        _suppressAutoHide = true;
        try
        {
            await _openMain(folder, page, selectPath);
        }
        finally
        {
            _suppressAutoHide = previous;
        }
        Dismiss();
    }

    internal async Task<string?> ExecuteSelectedAsync(bool locateInMain = false)
    {
        var item = SelectedItem();
        if (item is null)
            return null;

        if (item.IsCommand)
            return await RunCommandAsync(item.CommandId);

        _ = _agent.SendAsync(Methods.SearchUsed, IpcJson.Element(new PathRequest { Path = item.Path }, IpcJson.Default.PathRequest));
        if (locateInMain)
        {
            var folder = item.IsFolder ? (Path.GetDirectoryName(item.Path) ?? item.Path) : (Path.GetDirectoryName(item.Path) ?? "");
            await OpenMainAndDismissAsync(folder, null, item.Path);
            return item.Path;
        }

        if (item.IsFolder)
        {
            await OpenMainAndDismissAsync(item.Path, null, null);
            return item.Path;
        }

        await OpenEntryDefaultAsync(item.ToEntry());
        Dismiss();
        return item.Path;
    }

    private async Task OpenEntryDefaultAsync(Entry entry)
    {
        if (entry.IsFolder)
        {
            await OpenMainAndDismissAsync(entry.Path, null, null);
            return;
        }
        if (_options.SelfTest is not null)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(entry.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            SummaryText.Text = "无法打开文件：" + ex.Message;
        }
    }

    private async Task<string> RunCommandAsync(string commandId)
    {
        _suppressAutoHide = true;
        try
        {
            switch (commandId)
            {
                case "organize_downloads":
                    var (dlReply, dlErr) = await _agent.CallAsync(AutomationMethods.OrganizeDownloads, null, IpcJson.Default.OpReply);
                    var msg = dlErr ?? dlReply?.Message ?? "已执行下载整理";
                    SummaryText.Text = msg;
                    return msg;

                case "toggle_pause":
                    var nextMinutes = (_cachedAuto?.Paused == true) ? 0 : 60;
                    var (status, pauseErr) = await _agent.CallAsync(AutomationMethods.Pause,
                        IpcJson.Element(new PauseRequest { Minutes = nextMinutes }, IpcJson.Default.PauseRequest),
                        IpcJson.Default.AutomationStatusReply);
                    _cachedAuto = status;
                    var pMsg = pauseErr ?? (status?.Paused == true ? "已暂停自动整理 1 小时" : "已恢复后台自动整理");
                    SummaryText.Text = pMsg;
                    await RunQueryAsync(QueryBox.Text);
                    return pMsg;

                case "undo_latest":
                    var (undoReply, undoErr) = await _agent.OperateAsync(OpMethods.Undo, new OpRequest());
                    var uMsg = undoErr ?? undoReply?.Message ?? "已撤销上一步操作";
                    SummaryText.Text = uMsg;
                    return uMsg;

                case "toggle_ball":
                    var (ballReply, ballErr) = await _agent.CallAsync(BallMethods.Toggle, null, IpcJson.Default.BallStatusReply);
                    if (_cachedAuto is not null && ballReply is not null)
                        _cachedAuto.BallVisible = ballReply.Visible;
                    var bMsg = ballErr ?? (ballReply?.Visible == true ? "已显示桌面悬浮球" : "已隐藏桌面悬浮球");
                    SummaryText.Text = bMsg;
                    await RunQueryAsync(QueryBox.Text);
                    return bMsg;

                case "open_recycle":
                    await OpenMainAndDismissAsync(null, "recycle", null);
                    return "recycle";

                case "open_suggestions":
                    await OpenMainAndDismissAsync(null, "automation", null);
                    return "automation";

                case "open_timeline":
                    await OpenMainAndDismissAsync(null, "timeline", null);
                    return "timeline";

                case "open_settings":
                    await OpenMainAndDismissAsync(null, "settings", null);
                    return "settings";

                default:
                    await OpenMainAndDismissAsync(null, null, null);
                    return "main";
            }
        }
        finally
        {
            _suppressAutoHide = false;
        }
    }

    private static string FormatWhen(DateTime local)
    {
        var now = DateTime.Now;
        if (local.Date == now.Date)
            return $"今天 {local:HH:mm}";
        if (local.Date == now.Date.AddDays(-1))
            return $"昨天 {local:HH:mm}";
        return local.Year == now.Year ? local.ToString("MM-dd HH:mm") : local.ToString("yyyy-MM-dd");
    }

    private void CenterOnCurrentMonitor(int logicalWidth, int logicalHeight)
    {
        GetCursorPos(out var pt);
        var display = DisplayArea.GetFromPoint(new PointInt32(pt.X, pt.Y), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var w = (int)Math.Round(logicalWidth * scale);
        var h = (int)Math.Round(logicalHeight * scale);
        var x = work.X + (work.Width - w) / 2;
        var y = work.Y + Math.Max(48, (work.Height - h) / 3);
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    private void ResizeHeight(int logicalHeight)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var cur = AppWindow.Size;
        AppWindow.Resize(new SizeInt32(cur.Width, (int)Math.Round(logicalHeight * scale)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
}

using Guixu.App.Design;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 设置页：关窗驻留托盘、开机后台自启、系统通知与免打扰、全局搜索索引范围管理、1.4.0 旧版数据发现与一键导入。
/// </summary>
public sealed partial class MainWindow
{
    private async Task<UIElement> SettingsPageAsync()
    {
        await LoadAutomationStatusAsync();
        var (indexStatus, _) = await _agent.CallAsync(Methods.IndexStatus, null, IpcJson.Default.IndexStatus);
        _indexStatus = indexStatus;
        UpdateStatus();
        var p = _ui.P;
        var settings = _autoStatus?.Settings ?? new AutomationSettingsDto();
        var panel = Ui.V(Space4);

        // 0. 全局热键冲突提示
        if (_autoStatus?.SearchHotkeyConflict == true)
        {
            var conflictBanner = _ui.Card(Ui.Columns("auto,*", Space3,
                _ui.Icon(Glyph.Warning, 20, p.Warning),
                Ui.V(2,
                    _ui.Text($"全局搜索热键“{_autoStatus.SearchHotkeyDisplay}”已被其他程序占用", bold: true),
                    _ui.Caption("请在下方“悬浮球与全局快速搜索”中一键切换为 Alt+Q 或 Ctrl+Alt+空格。"))), Space4);
            conflictBanner.Background = Ui.Brush(Ui.Tint(p.Warning, 0x1E));
            panel.Children.Add(conflictBanner);
        }

        // 1. 1.4.0 旧版数据发现与导入
        if (_autoStatus?.LegacyAvailable == true)
        {
            var importNow = _ui.Primary("一键导入 1.4.0 数据", Glyph.Download);
            importNow.Click += async (_, _) => await RunLegacyImportAsync(null);
            var banner = _ui.Card(Ui.Columns("auto,*,auto", Space3,
                _ui.Icon(Glyph.Info, 20, p.Accent),
                Ui.V(2,
                    _ui.Text("检测到本机有归序 1.4.0 的数据", bold: true),
                    _ui.Caption($"位置：{_autoStatus.LegacyPath}。导入会复制托管库、监测设置、历史记录和标签，不影响原 1.4.0 数据。")),
                importNow), Space4);
            banner.Background = Ui.Brush(p.AccentSubtle);
            panel.Children.Add(banner);
        }

        // 2. 后台常驻与启动
        var closeTray = new ToggleSwitch
        {
            Header = "关闭主窗口时收到系统托盘",
            OffContent = "直接退出窗口",
            OnContent = "后台继续监测下载与托管库（释放界面内存）",
            IsOn = settings.CloseToTray,
        };
        var autoStart = new ToggleSwitch
        {
            Header = "开机自动后台启动",
            OffContent = "关闭",
            OnContent = "登录 Windows 时启动后台服务（不弹主窗口）",
            IsOn = settings.AutoStart,
        };
        var notifyEnable = new ToggleSwitch
        {
            Header = "自动整理汇总通知",
            OffContent = "关闭",
            OnContent = "整理完成后弹出带“撤销”和“打开位置”的通知",
            IsOn = settings.NotificationsEnabled,
        };
        var dndToggle = new ToggleSwitch
        {
            Header = "免打扰",
            OffContent = "正常提醒",
            OnContent = "静默归位，不弹通知横幅",
            IsOn = settings.DoNotDisturb,
        };
        var contextMenuToggle = new ToggleSwitch
        {
            Header = "资源管理器右键菜单“用归序打开”",
            OffContent = "关闭",
            OnContent = "在文件夹右键菜单中添加“用归序打开”（仅当前用户，随时可关）",
            IsOn = settings.ContextMenuEnabled,
        };
        var keepDaysCombo = new ComboBox { Header = "回收区保留天数", Width = 220 };
        var keepOptions = new[] { 7, 30, 90 };
        foreach (var d in keepOptions)
            keepDaysCombo.Items.Add($"{d} 天（到期转入 Windows 回收站）");
        keepDaysCombo.SelectedIndex = Math.Max(0, Array.IndexOf(keepOptions, settings.RecycleKeepDays));

        var saveResident = _ui.Primary("保存后台、外壳与通知设置", Glyph.Accept);
        saveResident.Click += async (_, _) =>
        {
            settings.CloseToTray = closeTray.IsOn;
            settings.ClosePromptShown = true;
            settings.AutoStart = autoStart.IsOn;
            settings.NotificationsEnabled = notifyEnable.IsOn;
            settings.DoNotDisturb = dndToggle.IsOn;
            settings.ContextMenuEnabled = contextMenuToggle.IsOn;
            settings.RecycleKeepDays = keepOptions[Math.Max(0, keepDaysCombo.SelectedIndex)];
            if (await SaveAutomationSettingsAsync(settings))
                ShowToast("已保存后台、外壳与通知设置");
        };
        var openGuide = _ui.Subtle("查看三步新手引导", Glyph.Info);
        openGuide.Click += async (_, _) => await ShowOnboardingDialogAsync();
        panel.Children.Add(_ui.Card(Ui.V(Space3,
            _ui.Subtitle("后台常驻、系统集成与回收区"),
            Ui.Columns("*,*", Space4, closeTray, autoStart),
            Ui.Columns("*,*", Space4, notifyEnable, dndToggle),
            Ui.Columns("*,*", Space4, contextMenuToggle, keepDaysCombo),
            Ui.H(Space2, saveResident, openGuide)), Space4));

        // 2.5 桌面悬浮球与全局快速搜索热键
        var ballToggle = new ToggleSwitch
        {
            Header = "桌面悬浮球",
            OffContent = "已关闭（仍可通过主窗口拖入分类）",
            OnContent = "开启（贴边半隐藏、拖入展开四投放区、全屏游戏/演示时自动隐藏）",
            IsOn = settings.BallEnabled,
        };
        var inboxBox = new TextBox
        {
            Header = "悬浮球“收集箱（稍后处理）”路径",
            Text = settings.InboxFolder,
            PlaceholderText = @"留空默认使用 下载\收集箱",
        };
        var hotkeyBox = new TextBox
        {
            Header = "全局快速搜索热键（禁用 Ctrl+空格，避免与中文输入法冲突）",
            Text = settings.SearchHotkey,
            Width = 220,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var presetRow = Ui.H(Space2);
        foreach (var preset in HotkeyParser.Presets)
        {
            var code = preset;
            var btn = _ui.Subtle(HotkeyParser.DisplayText(code));
            btn.Click += (_, _) => hotkeyBox.Text = code;
            presetRow.Children.Add(btn);
        }
        var openSearchNow = _ui.Secondary("立即唤起搜索条", Glyph.Search);
        openSearchNow.Click += async (_, _) => await OpenOwnedSearchWindowAsync("");
        presetRow.Children.Add(openSearchNow);

        var hotkeyStateLabel = _autoStatus?.SearchHotkeyConflict == true
            ? _ui.Caption($"当前状态：{_autoStatus.SearchHotkeyDisplay} 注册失败（被其他程序占用），请改选上方其他组合并保存。", p.Warning)
            : _ui.Caption($"当前状态：{_autoStatus?.SearchHotkeyDisplay ?? HotkeyParser.DisplayText(settings.SearchHotkey)} 已就绪。说明：受 Windows 权限隔离限制，以管理员权限运行的程序拖出的文件无法投放到普通权限悬浮球。");

        var saveBallAndHotkey = _ui.Primary("保存悬浮球与热键设置", Glyph.Accept);
        saveBallAndHotkey.Click += async (_, _) =>
        {
            if (!HotkeyParser.TryParse(hotkeyBox.Text, out var parsed, out var hkErr))
            {
                ShowToast(hkErr!, warning: true);
                return;
            }
            settings.BallEnabled = ballToggle.IsOn;
            settings.InboxFolder = inboxBox.Text.Trim();
            settings.SearchHotkey = parsed.Canonical;
            if (await SaveAutomationSettingsAsync(settings))
            {
                ShowToast(_autoStatus?.SearchHotkeyConflict == true
                    ? $"已保存，但 {parsed.Display} 仍被其他程序占用，请换一个组合。"
                    : $"已保存悬浮球与全局搜索热键（{parsed.Display}）",
                    warning: _autoStatus?.SearchHotkeyConflict == true);
                await ShowPageAsync("settings");
            }
        };
        panel.Children.Add(_ui.Card(Ui.V(Space3,
            _ui.Subtitle("桌面悬浮球与全局快速搜索"),
            ballToggle,
            inboxBox,
            hotkeyBox,
            presetRow,
            hotkeyStateLabel,
            saveBallAndHotkey), Space4));

        // 3. 全局搜索索引范围管理
        var indexPanel = Ui.V(Space2, _ui.Subtitle("全局快速搜索索引"));
        if (indexStatus is not null)
        {
            var mb = indexStatus.MemoryBytes / 1048576.0;
            var lastTime = indexStatus.LastScanned is { } scannedUnix
                ? $" · 最后更新 {DateTimeOffset.FromUnixTimeSeconds((long)scannedUnix).ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : "";
            indexPanel.Children.Add(_ui.Caption($"当前已索引 {indexStatus.Count:N0} 个项目，内存表占用 {mb:F1} MB{lastTime}" + (indexStatus.Scanning ? " · 正在后台扫描…" : "")));
            indexPanel.Children.Add(_ui.Caption("系统目录（Windows、Program Files、AppData、回收站等）在全盘索引时默认自动排除。"));
            foreach (var root in indexStatus.Roots)
            {
                var path = root;
                var removeRoot = _ui.Subtle("移除", Glyph.Delete);
                removeRoot.Click += async (_, _) =>
                {
                    await _agent.CallAsync(Methods.IndexRemoveRoot, IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest), IpcJson.Default.IndexStatus);
                    await ShowPageAsync("settings");
                };
                indexPanel.Children.Add(_ui.Card(Ui.Columns("auto,*,auto", Space2, _ui.Icon(Glyph.Folder, 15, p.Warning), _ui.Text(path), removeRoot), Space2));
            }
        }
        var newRootBox = new TextBox { PlaceholderText = @"输入要加入全局搜索的目录路径，例如 D:\资料", Width = 340 };
        var addRoot = _ui.Secondary("添加索引目录", Glyph.Add);
        addRoot.Click += async (_, _) =>
        {
            var path = Environment.ExpandEnvironmentVariables(newRootBox.Text.Trim().Trim('"'));
            if (path.Length == 0)
                return;
            var (_, err) = await _agent.CallAsync(Methods.IndexAddRoot, IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest), IpcJson.Default.IndexStatus);
            if (err is not null)
                ShowToast(err, warning: true);
            else
                ShowToast($"已加入索引并在后台扫描：{path}");
            await ShowPageAsync("settings");
        };
        var rescan = _ui.Subtle("重新扫描全部", Glyph.Refresh);
        rescan.Click += async (_, _) =>
        {
            await _agent.CallAsync(Methods.IndexRescan, null, IpcJson.Default.IndexStatus);
            ShowToast("已开始后台重新扫描");
            await ShowPageAsync("settings");
        };
        indexPanel.Children.Add(Ui.H(Space2, newRootBox, addRoot, rescan));
        if (_drives.Count > 0)
        {
            var driveRow = Ui.H(Space2, _ui.Caption("快速扩大范围："));
            foreach (var d in _drives)
            {
                var drivePath = d.Path;
                if (indexStatus?.Roots.Any(r => Same(r, drivePath)) == true)
                    continue;
                var addDrive = _ui.Subtle($"索引整个 {drivePath.TrimEnd('\\')}", Glyph.Add);
                addDrive.Click += async (_, _) =>
                {
                    await _agent.CallAsync(Methods.IndexAddRoot, IpcJson.Element(new PathRequest { Path = drivePath }, IpcJson.Default.PathRequest), IpcJson.Default.IndexStatus);
                    ShowToast($"已将 {drivePath} 加入全局索引并在后台扫描");
                    await ShowPageAsync("settings");
                };
                driveRow.Children.Add(addDrive);
            }
            indexPanel.Children.Add(driveRow);
        }
        panel.Children.Add(_ui.Card(indexPanel, Space4));

        // 4. 配置导出导入（换机或重装恢复）
        var defaultExport = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "guixu-config.json");
        var bundleBox = new TextBox { PlaceholderText = @"配置文件路径，例如 D:\备份\guixu-config.json", Text = defaultExport, Width = 380 };
        var exportBtn = _ui.Secondary("导出配置", Glyph.Copy);
        exportBtn.Click += async (_, _) =>
        {
            var path = Environment.ExpandEnvironmentVariables(bundleBox.Text.Trim().Trim('"'));
            if (path.Length == 0)
                return;
            var (res, err) = await _agent.CallAsync(ToolMethods.ConfigExport,
                IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest),
                IpcJson.Default.ConfigTransferReply);
            if (res is null) ShowToast(err ?? "导出配置失败。", warning: true);
            else ShowToast($"已导出配置到 {res.Path}（托管库 {res.Profiles}、规则 {res.DispatchRules}、智能文件夹 {res.SmartFolders}）");
        };
        var importBundleBtn = _ui.Secondary("导入配置", Glyph.Download);
        importBundleBtn.Click += async (_, _) =>
        {
            var path = Environment.ExpandEnvironmentVariables(bundleBox.Text.Trim().Trim('"'));
            if (path.Length == 0)
                return;
            var (res, err) = await _agent.CallAsync(ToolMethods.ConfigImport,
                IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest),
                IpcJson.Default.ConfigTransferReply);
            if (res is null)
            {
                ShowToast(err ?? "导入配置失败。", warning: true);
                return;
            }
            await LoadLibrariesAsync();
            await LoadFavoritesAsync();
            await LoadSmartFoldersAsync();
            await LoadAutomationStatusAsync();
            ShowToast($"已导入配置：托管库 {res.Profiles}、规则 {res.DispatchRules}、智能文件夹 {res.SmartFolders}（自动监测已默认停用以保安全）");
            await ShowPageAsync("settings");
        };
        panel.Children.Add(_ui.Card(Ui.V(Space2,
            _ui.Subtitle("配置导出与导入"),
            _ui.Caption("把托管库、分流规则、收藏夹与智能文件夹导出为单个 JSON 文件，便于换电脑或重装系统恢复。"),
            Ui.H(Space2, bundleBox, exportBtn, importBundleBtn)), Space4));

        // 5. 手动导入 1.4.0 便携版数据
        var legacyBox = new TextBox { PlaceholderText = @"1.4.0 便携版“用户数据”目录路径（留空则用默认安装位置）", Width = 380 };
        var importCustom = _ui.Secondary("从指定目录导入 1.4.0 数据", Glyph.Download);
        importCustom.Click += async (_, _) => await RunLegacyImportAsync(legacyBox.Text.Trim().Trim('"'));
        panel.Children.Add(_ui.Card(Ui.V(Space2,
            _ui.Subtitle("1.4.0 数据迁移"),
            _ui.Caption("把归序 1.4.0 的托管库、监视设置、历史记录和标签复制进 2.0，原数据保留不动。"),
            Ui.H(Space2, legacyBox, importCustom)), Space4));

        return PageLayout("设置", "归序 · 文件工作台（2.0）后台常驻、通知、全局索引、配置迁移与旧版数据导入。", panel);
    }

    private async Task ShowOnboardingDialogAsync()
    {
        var settings = _autoStatus?.Settings;
        var enableDl = new CheckBox
        {
            Content = "开启下载文件夹监测（先给建议模式，不擅自移动）",
            IsChecked = settings?.DownloadWatchEnabled ?? false,
        };
        var body = Ui.V(Space3,
            _ui.Card(Ui.V(2,
                _ui.Text("1. 常用位置与双栏整理", bold: true),
                _ui.Caption("左侧已固定桌面、下载、文档等常用文件夹；随时可点顶部“双栏”（Ctrl+Shift+D）在两个文件夹间直接拖动整理。")), Space3),
            _ui.Card(Ui.V(Space1,
                _ui.Text("2. 设好目标与监控，新文件自动归位", bold: true),
                _ui.Caption("在“自动化”页先选几个目标文件夹，再把桌面、下载、微信等目录设为监控，新文件就会自动归入对应目录。"),
                enableDl), Space3),
            _ui.Card(Ui.V(2,
                _ui.Text("3. 悬浮球拖入与 Alt+S 全局快搜", bold: true),
                _ui.Caption("把任意文件拖到屏幕边缘悬浮球即可自动归位并 5 秒内一键撤销；任意界面按 Alt+S 立即搜索文件或输入“整理下载”执行命令。")), Space3));

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "欢迎使用归序 2.0 · 文件工作台",
            Content = body,
            PrimaryButtonText = "开始使用",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        var choice = await dialog.ShowAsync();
        if (settings is not null)
        {
            settings.OnboardingShown = true;
            if (choice == ContentDialogResult.Primary && enableDl.IsChecked == true)
            {
                settings.DownloadWatchEnabled = true;
                settings.DownloadMode = "suggest";
            }
            await SaveAutomationSettingsAsync(settings);
        }
    }

    private async Task RunLegacyImportAsync(string? path)
    {
        var payload = string.IsNullOrWhiteSpace(path) ? (System.Text.Json.JsonElement?)null : IpcJson.Element(new PathRequest { Path = path }, IpcJson.Default.PathRequest);
        var (reply, error) = await _agent.CallAsync(AutomationMethods.ImportLegacy, payload, IpcJson.Default.LegacyImportReply);
        if (reply is null)
        {
            ShowToast(error ?? "导入 1.4.0 数据失败。", warning: true);
            return;
        }
        await LoadLibrariesAsync();
        await LoadTagSummaryAsync();
        await LoadAutomationStatusAsync();
        ShowToast($"已导入 1.4.0 数据：托管库 {reply.Profiles} 个，监测 {reply.Watches} 个，历史 {reply.Tasks} 条，标签 {reply.Tags} 个");
        if (_page == "settings")
            await ShowPageAsync("settings");
    }
}

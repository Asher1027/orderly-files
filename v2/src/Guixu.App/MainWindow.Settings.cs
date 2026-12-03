using Guixu.App.Design;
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
        var p = _ui.P;
        var settings = _autoStatus?.Settings ?? new AutomationSettingsDto();
        var panel = Ui.V(Space4);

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
        var saveResident = _ui.Primary("保存后台与通知设置", Glyph.Accept);
        saveResident.Click += async (_, _) =>
        {
            settings.CloseToTray = closeTray.IsOn;
            settings.ClosePromptShown = true;
            settings.AutoStart = autoStart.IsOn;
            settings.NotificationsEnabled = notifyEnable.IsOn;
            settings.DoNotDisturb = dndToggle.IsOn;
            if (await SaveAutomationSettingsAsync(settings))
                ShowToast("已保存后台与通知设置");
        };
        panel.Children.Add(_ui.Card(Ui.V(Space3,
            _ui.Subtitle("后台常驻与系统通知"),
            Ui.Columns("*,*", Space4, closeTray, autoStart),
            Ui.Columns("*,*", Space4, notifyEnable, dndToggle),
            saveResident), Space4));

        // 3. 全局搜索索引范围管理
        var indexPanel = Ui.V(Space2, _ui.Subtitle("全局快速搜索索引"));
        if (indexStatus is not null)
        {
            var mb = indexStatus.MemoryBytes / 1048576.0;
            indexPanel.Children.Add(_ui.Caption($"当前已索引 {indexStatus.Count:N0} 个项目，内存表占用 {mb:F1} MB" + (indexStatus.Scanning ? " · 正在后台扫描…" : "")));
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
        panel.Children.Add(_ui.Card(indexPanel, Space4));

        // 4. 手动导入 1.4.0 便携版数据
        var legacyBox = new TextBox { PlaceholderText = @"1.4.0 便携版“用户数据”目录路径（留空则用默认安装位置）", Width = 380 };
        var importCustom = _ui.Secondary("从指定目录导入 1.4.0 数据", Glyph.Download);
        importCustom.Click += async (_, _) => await RunLegacyImportAsync(legacyBox.Text.Trim().Trim('"'));
        panel.Children.Add(_ui.Card(Ui.V(Space2,
            _ui.Subtitle("1.4.0 数据迁移"),
            _ui.Caption("把归序 1.4.0 的托管库、监视设置、历史记录和标签复制进 2.0，原数据保留不动。"),
            Ui.H(Space2, legacyBox, importCustom)), Space4));

        return PageLayout("设置", "归序 · 文件工作台（2.0）后台常驻、通知、全局索引与旧版数据迁移。", panel);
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

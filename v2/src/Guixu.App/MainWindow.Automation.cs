using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 自动化页：建议中心（逐条接受、改目标、忽略、习惯规则生成）、下载监测与分流规则、托管库三档与规则模板编辑、规则试运行。
/// </summary>
public sealed partial class MainWindow
{
    private AutomationStatusReply? _autoStatus;
    private string _autoTab = "overview";
    private string? _suggestionOriginFilter;
    private string _simFolder = "";
    private string? _simProfileId;
    private List<SimulationRowDto>? _simRows;

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Desktop,
            };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private UIElement FolderPathRow(TextBox box, Action<string>? onPicked = null, string buttonText = "选择文件夹…")
    {
        var pickBtn = _ui.Secondary(buttonText, Glyph.Folder);
        pickBtn.VerticalAlignment = VerticalAlignment.Bottom;
        pickBtn.Click += async (_, _) =>
        {
            var picked = await PickFolderAsync();
            if (!string.IsNullOrWhiteSpace(picked))
            {
                box.Text = picked;
                onPicked?.Invoke(picked);
            }
        };
        return Ui.Columns("*,auto", Space2, box, pickBtn);
    }

    private async Task OrganizeWatchNowAsync(string watchId, string label)
    {
        ShowToast($"正在整理“{label}”里的现有文件…", busy: true);
        var (reply, error) = await _agent.CallAsync(AutomationMethods.OrganizeWatch,
            IpcJson.Element(new PathRequest { Path = watchId }, IpcJson.Default.PathRequest),
            IpcJson.Default.OpReply);
        if (reply is null)
        {
            ShowToast(error ?? $"整理“{label}”没有完成。", warning: true);
            return;
        }
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status is not ("completed" or "skipped"));
        await RefreshAsync();
        await LoadAutomationStatusAsync();
        await LoadTagSummaryAsync();
        if (_page == "automation")
            await ShowPageAsync("automation");
    }

    private static string FormatAcceptSummary(string? accept)
    {
        var raw = accept?.Trim();
        if (string.IsNullOrEmpty(raw))
            return "未设条件";
        return raw is "*" or "全部" ? "全部剩余文件（兜底）" : raw;
    }

    private async Task LoadAutomationStatusAsync()
    {
        var (reply, _) = await _agent.CallAsync(AutomationMethods.Status, null, IpcJson.Default.AutomationStatusReply);
        if (reply is null)
            return;
        _autoStatus = reply;
        BuildSidebar();
        UpdateStatus();
    }

    private async Task OneClickOrganizeDownloadsAsync()
    {
        ShowToast("正在整理下载文件夹…", busy: true);
        var (reply, error) = await _agent.CallAsync(AutomationMethods.OrganizeDownloads, null, IpcJson.Default.OpReply);
        if (reply is null)
        {
            ShowToast(error ?? "整理下载文件夹没有完成。", warning: true);
            return;
        }
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status is not ("completed" or "skipped"));
        await RefreshAsync();
        await LoadAutomationStatusAsync();
        await LoadTagSummaryAsync();
    }

    /// <summary>拖入“自动分类”入口：按设置展示预览（可勾选“以后直接整理”）或直接按分流规则归位。</summary>
    private async Task HandleDropAutoClassifyAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        await LoadAutomationStatusAsync();
        if (_autoStatus?.Settings.DirectDropAuto == true)
        {
            var (preview, err) = await _agent.CallAsync(OrganizeMethods.Preview,
                IpcJson.Element(new OrganizePreviewRequest { Kind = "drop", Paths = [.. paths] }, IpcJson.Default.OrganizePreviewRequest),
                IpcJson.Default.OrganizePreviewReply);
            if (preview is null || preview.Rows.Count == 0)
            {
                ShowToast(err ?? "没有命中任何分流规则，文件保留在原处。", warning: true);
                return;
            }
            var (applied, applyErr) = await _agent.CallAsync(OrganizeMethods.Apply,
                IpcJson.Element(new OrganizeApplyRequest { Root = "", Origin = "拖入分类", Rows = preview.Rows }, IpcJson.Default.OrganizeApplyRequest),
                IpcJson.Default.OpReply);
            if (applied is null)
                ShowToast(applyErr ?? "自动分类没有完成。", warning: true);
            else
                ShowToast(applied.Message, applied.Undoable ? applied.TaskId : null, warning: applied.Status != "completed");
            await RefreshAsync();
            return;
        }
        await OpenDropClassifyDrawerAsync(paths);
    }

    private async Task<UIElement> AutomationPageAsync()
    {
        await LoadAutomationStatusAsync();
        await LoadLibrariesAsync();
        var p = _ui.P;

        // 顶部分段导航条
        var pending = _autoStatus?.PendingSuggestions ?? 0;
        var nav = Ui.H(Space2);
        foreach (var (key, label) in new[]
        {
            ("overview", "自动归档"),
            ("suggestions", pending > 0 ? $"建议中心 ({pending})" : "建议中心"),
            ("dispatch", "高级分流规则"),
            ("libraries", $"规则详情 ({_libraries.Count})"),
            ("simulate", "规则试运行"),
        })
        {
            var active = _autoTab == key;
            var btn = active ? _ui.Primary(label) : _ui.Secondary(label);
            var targetKey = key;
            btn.Click += async (_, _) =>
            {
                _autoTab = targetKey;
                await ShowPageAsync("automation");
            };
            nav.Children.Add(btn);
        }

        // 右上角快捷操作
        var rightActions = new List<UIElement>();
        if (_autoStatus is not null)
        {
            var pauseBtn = _ui.Secondary(_autoStatus.Paused ? "恢复自动整理" : "暂停 1 小时", _autoStatus.Paused ? Glyph.Accept : Glyph.Pause);
            pauseBtn.Click += async (_, _) =>
            {
                await _agent.CallAsync(AutomationMethods.Pause,
                    IpcJson.Element(new PauseRequest { Minutes = _autoStatus.Paused ? 0 : 60 }, IpcJson.Default.PauseRequest),
                    IpcJson.Default.AutomationStatusReply);
                await ShowPageAsync("automation");
            };
            rightActions.Add(pauseBtn);
        }
        var oneClick = _ui.Primary("立即整理下载", Glyph.Wand);
        oneClick.Click += async (_, _) =>
        {
            await OneClickOrganizeDownloadsAsync();
            if (_page == "automation")
                await ShowPageAsync("automation");
        };
        rightActions.Add(oneClick);

        UIElement subBody = _autoTab switch
        {
            "suggestions" => await BuildSuggestionsTabAsync(),
            "dispatch" => await BuildDispatchTabAsync(),
            "libraries" => BuildLibrariesTab(),
            "simulate" => BuildSimulateTab(),
            _ => await BuildOverviewTabAsync(),
        };

        var body = Ui.V(Space4, nav, subBody);
        var desc = _autoStatus?.Paused == true
            ? "自动归档已暂停；手动整理和建议中心仍可使用。"
            : "提前设好目标文件夹并添加监控文件夹，监控目录出现新文件时自动归入对应目标文件夹，随时可按 Ctrl+Z 撤销。";
        return PageLayout("自动化", desc, body, [.. rightActions]);
    }

    // ── 0. 自动归档总览（两步：目标文件夹 + 监控文件夹） ────────

    private async Task<UIElement> BuildOverviewTabAsync()
    {
        var p = _ui.P;
        var settings = _autoStatus?.Settings ?? new AutomationSettingsDto();
        var ai = settings.Ai ?? new AiConfigDto();
        var watches = _autoStatus?.Watches ?? [];
        var autoTargetCount = _libraries.Count(l => !string.IsNullOrWhiteSpace(l.Accept) || (ai.Enabled && !string.IsNullOrWhiteSpace(l.AiDescription)));
        var effectiveTargetCount = ai.Enabled ? _libraries.Count : autoTargetCount;
        var resolvedDl = settings.DownloadFolder;
        var watchesCoverDownload = !string.IsNullOrWhiteSpace(resolvedDl) && watches.Any(w => Same(w.Source, resolvedDl));
        var activeWatchCount = watches.Count(w => w.Enabled) + (settings.DownloadWatchEnabled && !watchesCoverDownload ? 1 : 0);

        var panel = Ui.V(Space4);

        // 顶部状态指引卡
        var aiSuffix = ai.Enabled ? "（规则 + AI 语义分析）" : "";
        var summaryTitle = _libraries.Count == 0
            ? "两步开启自动归档：先设好多个目标文件夹，再选多个监控文件夹"
            : activeWatchCount == 0
                ? $"已设好 {_libraries.Count} 个目标文件夹，去第二步添加监控文件夹即可自动归位"
                : $"自动归档运行中：正监控 {activeWatchCount} 个文件夹 → 自动分流到 {_libraries.Count} 个目标文件夹{aiSuffix}";
        var summarySub = _libraries.Count == 0
            ? "支持同时监控多个文件夹并分流到多个目标文件夹；可配规则也可接入 AI 语义分析，无需手动整理。"
            : "发现新文件稳定后自动移入对应目标文件夹；拿不准的进建议中心，每次移动均可按 Ctrl+Z 撤销。";
        var simQuick = _ui.Secondary("试运行预览", Glyph.Search);
        simQuick.Click += async (_, _) =>
        {
            if (watches.Count > 0)
                _simFolder = watches[0].Source;
            _autoTab = "simulate";
            await ShowPageAsync("automation");
        };
        var hero = _ui.Card(Ui.Columns("auto,*,auto", Space3,
            _ui.Icon(activeWatchCount > 0 ? Glyph.Accept : Glyph.Automation, 20, activeWatchCount > 0 ? p.Success : p.Accent),
            Ui.V(2, _ui.Text(summaryTitle, bold: true), _ui.Caption(summarySub)),
            simQuick), Space3);
        hero.Background = Ui.Brush(p.AccentSubtle);
        hero.BorderBrush = Ui.Brush(Ui.Tint(p.Accent, 0x55));
        panel.Children.Add(hero);

        // ── AI 智能分流配置卡 ─────────────────────────────────
        var aiStatusChip = ai.Enabled
            ? _ui.Chip($"● AI 已启用 · {ai.Model}", p.Success)
            : _ui.Chip("未开启");
        var aiStrategyChip = ai.Enabled
            ? _ui.Chip(ai.Strategy == "ai_first" ? "AI 优先" : "混合模式（规则优先）", p.Accent)
            : null;
        var aiSnippetChip = ai.Enabled
            ? _ui.Chip(ai.ReadSnippet ? "含轻量内容摘要" : "仅文件名与属性")
            : null;
        var aiHeaderRow = Ui.H(Space2, _ui.Subtitle("AI 智能分流"), aiStatusChip);
        if (aiStrategyChip is not null)
            aiHeaderRow.Children.Add(aiStrategyChip);
        if (aiSnippetChip is not null)
            aiHeaderRow.Children.Add(aiSnippetChip);

        var aiDescText = ai.Enabled
            ? (!string.IsNullOrWhiteSpace(ai.LastError)
                ? $"最近调用异常：{ai.LastError}"
                : $"阈值 {(int)Math.Round(ai.ConfidenceThreshold * 100)}%：高于阈值自动归位，低于阈值进建议中心；支持多个监控目录自动分析分流到多个目标文件夹。")
            : "支持 DeepSeek / 通义千问 / 智谱 / Kimi / 硅基流动 / OpenAI 及本地 Ollama；开启后只需给每个目标文件夹写一句说明，AI 会自动判断新文件去哪。";
        var aiDescBlock = _ui.Caption(aiDescText, !string.IsNullOrWhiteSpace(ai.LastError) && ai.Enabled ? p.Warning : (Color?)null);
        aiDescBlock.TextWrapping = TextWrapping.Wrap;

        var aiActions = Ui.H(Space1);
        if (ai.Enabled)
        {
            var testBtn = _ui.Subtle("测试连接", Glyph.Refresh);
            testBtn.Click += async (_, _) =>
            {
                ShowToast("正在测试 AI 接口连通性…", busy: true);
                var (testReply, err) = await _agent.CallAsync(AutomationMethods.TestAi,
                    IpcJson.Element(new AiTestRequest { BaseUrl = ai.BaseUrl, Model = ai.Model, TimeoutSeconds = ai.TimeoutSeconds }, IpcJson.Default.AiTestRequest),
                    IpcJson.Default.AiTestReply);
                if (testReply is null)
                    ShowToast(err ?? "测试失败。", warning: true);
                else
                    ShowToast(testReply.Message, warning: !testReply.Ok);
                await ShowPageAsync("automation");
            };
            var cfgBtn = _ui.Secondary("配置模型", Glyph.Settings);
            cfgBtn.Click += async (_, _) => await ConfigureAiDialogAsync();
            var offBtn = _ui.Subtle("关闭");
            offBtn.Click += async (_, _) =>
            {
                settings.Ai = ai;
                settings.Ai.Enabled = false;
                if (await SaveAutomationSettingsAsync(settings))
                {
                    ShowToast("已关闭 AI 分流（仍保留固定规则分流）");
                    await ShowPageAsync("automation");
                }
            };
            aiActions.Children.Add(testBtn);
            aiActions.Children.Add(cfgBtn);
            aiActions.Children.Add(offBtn);
        }
        else
        {
            var setupBtn = _ui.Secondary("配置并开启 AI 分流", Glyph.Wand);
            setupBtn.Click += async (_, _) => await ConfigureAiDialogAsync();
            aiActions.Children.Add(setupBtn);
        }
        panel.Children.Add(_ui.Card(Ui.Columns("auto,*,auto", Space3,
            _ui.Icon(Glyph.Wand, 20, ai.Enabled ? p.Success : p.Accent),
            Ui.V(Space1, aiHeaderRow, aiDescBlock),
            aiActions), Space3));

        // ── 第一步：目标文件夹 ───────────────────────────────
        var step1List = Ui.V(Space2);
        var addTargetBtn = _ui.Primary("添加目标文件夹", Glyph.Add);
        addTargetBtn.Click += async (_, _) => await EditTargetFolderDialogAsync(null);
        step1List.Children.Add(Ui.Columns("*,auto", Space2,
            Ui.V(2,
                _ui.Subtitle("第一步 · 目标文件夹（支持多个，决定文件自动去哪里）"),
                _ui.Caption("提前选好几个存放文件夹，可写“AI 分流说明”让 AI 按语义归类，也可设固定接收规则；默认直接放入不建空子目录。")),
            addTargetBtn));

        if (_libraries.Count == 0)
        {
            var firstBtn = _ui.Primary("选择第一个目标文件夹", Glyph.Folder);
            firstBtn.Click += async (_, _) => await EditTargetFolderDialogAsync(null);
            step1List.Children.Add(_ui.Card(Ui.V(Space2,
                _ui.Text("还没有设定目标文件夹", bold: true),
                _ui.Caption("例如：添加“课程资料”“财务发票”“项目方案”“图片收藏”等多个目标文件夹，并写明每个文件夹放什么文件。"),
                firstBtn), Space4));
        }
        else
        {
            foreach (var lib in _libraries)
            {
                var target = lib;
                var hasAccept = !string.IsNullOrWhiteSpace(target.Accept);
                var hasAiDesc = !string.IsNullOrWhiteSpace(target.AiDescription);
                var chipsRow = Ui.H(Space2, _ui.Text(target.Name, FontSubtitle, bold: true));
                if (hasAccept)
                    chipsRow.Children.Add(_ui.Chip($"规则：{FormatAcceptSummary(target.Accept)}", p.Success));
                if (hasAiDesc || (ai.Enabled && !hasAccept))
                    chipsRow.Children.Add(_ui.Chip(hasAiDesc ? "AI 语义接收" : "AI 按目录名判断", p.Accent));
                if (!hasAccept && !hasAiDesc && !ai.Enabled)
                    chipsRow.Children.Add(_ui.Chip("未设接收条件（点编辑设置）", p.Warning));
                chipsRow.Children.Add(_ui.Chip(target.Flat ? "直接放入" : "内部分子目录"));

                var openBtn = _ui.Subtle("打开", Glyph.Open);
                openBtn.Click += async (_, _) =>
                {
                    if (Directory.Exists(target.Path))
                        await NavigateAsync(new Location(target.Path, null));
                    else
                        ShowToast("该文件夹当前不存在。", warning: true);
                };
                var editBtn = _ui.Secondary("编辑", Glyph.Edit);
                editBtn.Click += async (_, _) => await EditTargetFolderDialogAsync(target);
                var removeBtn = _ui.Subtle("移除", Glyph.Delete);
                removeBtn.Click += async (_, _) =>
                {
                    if (!await ConfirmAsync($"移除目标文件夹“{target.Name}”？", "只取消自动归档目标配置，磁盘上的文件夹和文件完好保留。", "移除"))
                        return;
                    await _agent.CallAsync(OrganizeMethods.DeleteLibrary,
                        IpcJson.Element(new PathRequest { Path = target.Id }, IpcJson.Default.PathRequest),
                        IpcJson.Default.LibrariesReply);
                    await LoadLibrariesAsync();
                    await ShowPageAsync("automation");
                };

                var infoCol = Ui.V(Space1, chipsRow, _ui.Caption(target.Path));
                if (hasAiDesc)
                    infoCol.Children.Add(_ui.Caption($"AI 说明：{target.AiDescription}", p.Accent));
                var left = Ui.Columns("auto,*", Space3, _ui.Icon(Glyph.Folder, 20, p.Accent), infoCol);
                step1List.Children.Add(_ui.Card(Ui.Columns("*,auto", Space3, left, Ui.H(Space1, openBtn, editBtn, removeBtn)), Space3));
            }
        }
        panel.Children.Add(step1List);

        // ── 第二步：监控文件夹 ───────────────────────────────
        var step2List = Ui.V(Space2);
        var addMonitorBtn = _ui.Primary("添加监控文件夹", Glyph.Add);
        addMonitorBtn.Click += async (_, _) => await AddWatchDialogAsync();
        step2List.Children.Add(Ui.Columns("*,auto", Space2,
            Ui.V(2,
                _ui.Subtitle("第二步 · 监控文件夹（支持多个，有新文件就自动分析并移走）"),
                _ui.Caption("把桌面、下载、微信接收、截图等多个文件夹设为监控后，只要出现新文件，写入稳定即自动分流到最匹配的目标文件夹。")),
            addMonitorBtn));

        // 常用来源快捷加入条
        var (presetsReply, _) = await _agent.CallAsync(ToolMethods.Presets, null, IpcJson.Default.SourcePresetsReply);
        if (presetsReply is { Presets.Count: > 0 })
        {
            var quickRow = Ui.H(Space2, _ui.Caption("快捷监控常用目录："));
            var addedAny = false;
            foreach (var preset in presetsReply.Presets)
            {
                if (string.IsNullOrWhiteSpace(preset.DetectedPath))
                    continue;
                var detected = preset.DetectedPath;
                var alreadyMonitored = watches.Any(w => Same(w.Source, detected))
                    || (settings.DownloadWatchEnabled && !string.IsNullOrWhiteSpace(resolvedDl) && Same(resolvedDl, detected));
                if (alreadyMonitored)
                    continue;
                var quickBtn = _ui.Secondary($"+ 监控{preset.Name}", Glyph.Add);
                quickBtn.Click += async (_, _) => await AddWatchDialogAsync(prefillSource: detected);
                quickRow.Children.Add(quickBtn);
                addedAny = true;
            }
            if (addedAny)
                step2List.Children.Add(quickRow);
        }

        var shownAnyWatch = false;
        // 兼容展示“下载文件夹监测”（若开启且未在独立监控列表中重复）
        if (settings.DownloadWatchEnabled && !watchesCoverDownload && !string.IsNullOrWhiteSpace(resolvedDl))
        {
            shownAnyWatch = true;
            var isAuto = settings.DownloadMode == "auto";
            var statusChip = _ui.Chip(isAuto ? "● 自动归位中" : "先给建议", isAuto ? p.Success : p.Accent);
            var orgNow = _ui.Secondary("立即整理现有文件", Glyph.Wand);
            orgNow.Click += async (_, _) =>
            {
                await OneClickOrganizeDownloadsAsync();
                if (_page == "automation")
                    await ShowPageAsync("automation");
            };
            var toggleMode = _ui.Subtle(isAuto ? "切为先建议" : "切为自动归位");
            toggleMode.Click += async (_, _) =>
            {
                settings.DownloadMode = isAuto ? "suggest" : "auto";
                if (await SaveAutomationSettingsAsync(settings))
                    await ShowPageAsync("automation");
            };
            var disableDl = _ui.Subtle("关闭", Glyph.Close);
            disableDl.Click += async (_, _) =>
            {
                settings.DownloadWatchEnabled = false;
                if (await SaveAutomationSettingsAsync(settings))
                    await ShowPageAsync("automation");
            };
            var dlLeft = Ui.Columns("auto,*", Space3,
                _ui.Icon(Glyph.Download, 20, isAuto ? p.Success : p.Accent),
                Ui.V(Space1,
                    Ui.H(Space2, _ui.Text(DisplayName(resolvedDl), FontSubtitle, bold: true), statusChip),
                    _ui.Caption(resolvedDl),
                    _ui.Caption(effectiveTargetCount > 0
                        ? $"→ 自动分流到已设定的 {effectiveTargetCount} 个目标文件夹{aiSuffix}"
                        : "→ 按高级分流规则自动分流")));
            step2List.Children.Add(_ui.Card(Ui.Columns("*,auto", Space3, dlLeft, Ui.H(Space1, orgNow, toggleMode, disableDl)), Space3));
        }

        // 所有独立监控文件夹卡片
        foreach (var watch in watches)
        {
            shownAnyWatch = true;
            var currentWatch = watch;
            var isAutoDispatch = string.Equals(currentWatch.ProfileId, DispatchRule.AutoDispatchTarget, StringComparison.OrdinalIgnoreCase);
            var targetLib = isAutoDispatch ? null : _libraries.FirstOrDefault(l => l.Id == currentWatch.ProfileId);
            var (statusText, statusColor) = !currentWatch.Enabled
                ? ("已暂停", p.TextTertiary)
                : currentWatch.Mode == "suggest"
                    ? ("先给建议", p.Accent)
                    : ("● 自动归位中", p.Success);
            var routeText = isAutoDispatch
                ? (effectiveTargetCount > 0 ? $"→ 自动分流到已设定的 {effectiveTargetCount} 个目标文件夹{aiSuffix}" : "→ 自动分流（走高级分流规则）")
                : (targetLib is not null
                    ? $"→ 固定归入目标文件夹「{targetLib.Name}」" + (targetLib.Flat ? "（直接放入）" : "（按规则分子目录）")
                    : "→ 目标文件夹已移除（请点编辑重选）");
            routeText += currentWatch.NewOnly ? " · 仅自动处理开启后的新文件" : " · 包含已有文件";

            var folderLabel = DisplayName(currentWatch.Source);
            var organizeNow = _ui.Secondary("立即整理现有文件", Glyph.Wand);
            organizeNow.Click += async (_, _) => await OrganizeWatchNowAsync(currentWatch.Id, folderLabel);

            var simBtn = _ui.Subtle("试运行", Glyph.Search);
            simBtn.Click += async (_, _) =>
            {
                _simFolder = currentWatch.Source;
                _simProfileId = isAutoDispatch ? null : currentWatch.ProfileId;
                _autoTab = "simulate";
                await ShowPageAsync("automation");
            };

            var toggleBtn = _ui.Subtle(currentWatch.Enabled ? "暂停" : "开启");
            toggleBtn.Click += async (_, _) =>
            {
                var (reply, err) = await _agent.CallAsync(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto
                {
                    Id = currentWatch.Id,
                    Source = currentWatch.Source,
                    ProfileId = currentWatch.ProfileId,
                    Enabled = !currentWatch.Enabled,
                    NewOnly = currentWatch.NewOnly,
                    Mode = currentWatch.Mode,
                }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);
                if (reply is null) { ShowToast(err ?? "更新监控状态失败。", warning: true); return; }
                _autoStatus = reply;
                await ShowPageAsync("automation");
            };

            var editBtn = _ui.Subtle("编辑", Glyph.Edit);
            editBtn.Click += async (_, _) => await AddWatchDialogAsync(editing: currentWatch);

            var removeBtn = _ui.Subtle("移除", Glyph.Delete);
            removeBtn.Click += async (_, _) =>
            {
                await _agent.CallAsync(AutomationMethods.DeleteWatch,
                    IpcJson.Element(new PathRequest { Path = currentWatch.Id }, IpcJson.Default.PathRequest),
                    IpcJson.Default.AutomationStatusReply);
                ShowToast($"已取消监控“{folderLabel}”");
                await ShowPageAsync("automation");
            };

            var left = Ui.Columns("auto,*", Space3,
                _ui.Icon(Glyph.Automation, 20, currentWatch.Enabled && currentWatch.Mode != "suggest" ? p.Success : p.TextSecondary),
                Ui.V(Space1,
                    Ui.H(Space2, _ui.Text(folderLabel, FontSubtitle, bold: true), _ui.Chip(statusText, statusColor)),
                    _ui.Caption(currentWatch.Source),
                    _ui.Caption(routeText, p.Accent)));
            step2List.Children.Add(_ui.Card(Ui.Columns("*,auto", Space3, left, Ui.H(Space1, organizeNow, simBtn, toggleBtn, editBtn, removeBtn)), Space3));
        }

        if (!shownAnyWatch)
        {
            var pickMonitorBtn = _ui.Secondary("选择要监控的文件夹", Glyph.Folder);
            pickMonitorBtn.Click += async (_, _) => await AddWatchDialogAsync();
            step2List.Children.Add(_ui.Card(Ui.V(Space2,
                _ui.Text("还没有添加监控文件夹", bold: true),
                _ui.Caption("把桌面、下载、截图或微信接收等多个文件夹设为监控后，新放进去的文件会自动分析并归入第一步设好的目标文件夹。"),
                pickMonitorBtn), Space4));
        }
        panel.Children.Add(step2List);

        return panel;
    }

    private async Task ConfigureAiDialogAsync()
    {
        var p = _ui.P;
        var settings = _autoStatus?.Settings ?? new AutomationSettingsDto();
        var ai = settings.Ai ?? new AiConfigDto();
        var selectedProvider = string.IsNullOrWhiteSpace(ai.Provider) ? "deepseek" : ai.Provider;

        var enableToggle = new ToggleSwitch
        {
            Header = "AI 智能分流开关",
            OffContent = "已关闭（仅按固定规则分流）",
            OnContent = "已开启（支持多监控目录自动分析并分流到多个目标文件夹）",
            IsOn = true,
        };
        var baseUrlBox = new TextBox
        {
            Header = "接口地址（OpenAI 兼容 Base URL）",
            PlaceholderText = "例如 https://api.deepseek.com/v1 或 http://localhost:11434/v1",
            Text = ai.BaseUrl,
        };
        var modelBox = new TextBox
        {
            Header = "模型名称",
            PlaceholderText = "例如 deepseek-chat / qwen-plus / glm-4-flash / qwen2.5:7b",
            Text = ai.Model,
        };
        var apiKeyBox = new PasswordBox
        {
            Header = "API Key（使用 Windows DPAPI 本地加密保存，导出配置时自动剔除）",
            PlaceholderText = ai.HasApiKey
                ? $"已安全加密保存（{ai.ApiKeyHint}），留空则保持不变"
                : "云端模型必填；本地 Ollama 可留空",
        };
        var clearKeyCheck = new CheckBox
        {
            Content = "清除当前已保存的 API Key",
            Visibility = ai.HasApiKey ? Visibility.Visible : Visibility.Collapsed,
        };

        var presetRow1 = Ui.H(Space1);
        var presetRow2 = Ui.H(Space1);
        for (var i = 0; i < AiRouter.Presets.Count; i++)
        {
            var preset = AiRouter.Presets[i];
            var btn = _ui.Subtle(preset.Label);
            ToolTipService.SetToolTip(btn, preset.Note);
            btn.Click += (_, _) =>
            {
                selectedProvider = preset.Id;
                if (preset.BaseUrl.Length > 0)
                    baseUrlBox.Text = preset.BaseUrl;
                if (preset.DefaultModel.Length > 0)
                    modelBox.Text = preset.DefaultModel;
                if (!preset.RequiresApiKey)
                    apiKeyBox.PlaceholderText = "本地模型可留空；如需认证可填 API Key";
            };
            if (i < 4)
                presetRow1.Children.Add(btn);
            else
                presetRow2.Children.Add(btn);
        }

        var strategyCombo = new ComboBox { Header = "与固定规则的协作方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        strategyCombo.Items.Add("混合模式（推荐）：精确规则先秒分，未命中交给 AI 语义分析");
        strategyCombo.Items.Add("AI 优先模式：全部新文件先交 AI 判断，AI 不可用时回退规则");
        strategyCombo.SelectedIndex = ai.Strategy == "ai_first" ? 1 : 0;

        var thresholds = new[] { (0.65, "65%（更积极自动归位）"), (0.75, "75%（均衡推荐）"), (0.85, "85%（保守，拿不准进建议中心）") };
        var thresholdCombo = new ComboBox { Header = "自动归位置信度阈值", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (_, label) in thresholds)
            thresholdCombo.Items.Add(label);
        var bestIdx = 1;
        var minDiff = double.MaxValue;
        for (var i = 0; i < thresholds.Length; i++)
        {
            var diff = Math.Abs(thresholds[i].Item1 - ai.ConfidenceThreshold);
            if (diff < minDiff) { minDiff = diff; bestIdx = i; }
        }
        thresholdCombo.SelectedIndex = bestIdx;

        var snippetCheck = new CheckBox
        {
            Content = "允许只读提取文本/Office 文档前 600 字内容摘要提升分流准确率（不锁文件）",
            IsChecked = ai.ReadSnippet,
        };

        var testStatus = _ui.Caption("点“测试连接”可先验证当前地址、模型与 Key 是否可用。");
        testStatus.TextWrapping = TextWrapping.Wrap;
        var testBtn = _ui.Secondary("测试连接", Glyph.Refresh);
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testStatus.Text = "正在向模型发送连通性测试…";
            testStatus.Foreground = Ui.Brush(p.TextSecondary);
            var (reply, err) = await _agent.CallAsync(AutomationMethods.TestAi,
                IpcJson.Element(new AiTestRequest
                {
                    BaseUrl = baseUrlBox.Text.Trim(),
                    Model = modelBox.Text.Trim(),
                    ApiKey = string.IsNullOrWhiteSpace(apiKeyBox.Password) ? null : apiKeyBox.Password.Trim(),
                    TimeoutSeconds = ai.TimeoutSeconds,
                }, IpcJson.Default.AiTestRequest),
                IpcJson.Default.AiTestReply);
            testBtn.IsEnabled = true;
            if (reply is null)
            {
                testStatus.Text = err ?? "测试请求失败。";
                testStatus.Foreground = Ui.Brush(p.Danger);
            }
            else
            {
                testStatus.Text = (reply.Ok ? "✓ " : "✗ ") + reply.Message;
                testStatus.Foreground = Ui.Brush(reply.Ok ? p.Success : p.Danger);
            }
        };

        var content = new ScrollViewer
        {
            MaxHeight = 560,
            Content = Ui.V(Space2,
                enableToggle,
                _ui.Caption("一键填入常见服务商预设："),
                presetRow1,
                presetRow2,
                baseUrlBox,
                modelBox,
                apiKeyBox,
                clearKeyCheck,
                strategyCombo,
                thresholdCombo,
                snippetCheck,
                Ui.Columns("auto,*", Space2, testBtn, testStatus)),
        };

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "配置 AI 智能分流",
            Content = content,
            PrimaryButtonText = "保存 AI 设置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        settings.Ai = new AiConfigDto
        {
            Enabled = enableToggle.IsOn,
            Strategy = strategyCombo.SelectedIndex == 1 ? "ai_first" : "hybrid",
            Provider = selectedProvider,
            BaseUrl = baseUrlBox.Text.Trim(),
            Model = modelBox.Text.Trim(),
            ApiKey = string.IsNullOrWhiteSpace(apiKeyBox.Password) ? null : apiKeyBox.Password.Trim(),
            ClearApiKey = clearKeyCheck.IsChecked == true,
            ReadSnippet = snippetCheck.IsChecked == true,
            ConfidenceThreshold = thresholds[Math.Max(0, thresholdCombo.SelectedIndex)].Item1,
            TimeoutSeconds = ai.TimeoutSeconds,
        };
        if (await SaveAutomationSettingsAsync(settings))
        {
            ShowToast(enableToggle.IsOn ? $"已开启 AI 智能分流（{settings.Ai.Model}）" : "已保存 AI 分流设置");
            await ShowPageAsync("automation");
        }
    }

    private async Task EditTargetFolderDialogAsync(LibraryDto? existing)
    {
        var aiEnabled = _autoStatus?.Settings.Ai?.Enabled == true;
        var nameBox = new TextBox { Header = "目标文件夹名称", PlaceholderText = "例如：课程资料、财务发票、图片收藏", Text = existing?.Name ?? "" };
        var pathBox = new TextBox { Header = "目标文件夹路径", PlaceholderText = @"点右侧“选择文件夹…”直接选取，或输入路径", Text = existing?.Path ?? "" };
        var pathRow = FolderPathRow(pathBox, picked =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
                nameBox.Text = Path.GetFileName(picked.TrimEnd('\\'));
        });

        var aiDescBox = new TextBox
        {
            Header = "AI 分流说明（用自然语言告诉 AI 什么文件该进这里）",
            PlaceholderText = "例如：存放大学课程PPT、实验报告、课后作业；或 报销发票、合同协议与电子回单",
            TextWrapping = TextWrapping.Wrap,
            Text = existing?.AiDescription ?? "",
        };

        var acceptBox = new TextBox
        {
            Header = "精确匹配规则（可选：填了优先秒分；留空则由 AI 按说明语义判断）",
            PlaceholderText = "例如：类型=图片 或 关键词=发票,合同 或 扩展名=pdf,docx 或 *（可留空）",
            Text = existing is not null ? (existing.Accept ?? "") : (aiEnabled ? "" : "类型=图片"),
        };
        var presetRow1 = Ui.H(Space1);
        foreach (var (label, cond) in new[]
        {
            ("图片", "类型=图片"),
            ("文档/PDF", "类型=文档"),
            ("表格/演示", "类型=表格,演示文稿"),
            ("视频/音频", "类型=视频,音频"),
        })
        {
            var c = cond;
            var btn = _ui.Subtle(label);
            btn.Click += (_, _) => acceptBox.Text = c;
            presetRow1.Children.Add(btn);
        }
        var presetRow2 = Ui.H(Space1);
        foreach (var (label, cond) in new[]
        {
            ("压缩包", "类型=压缩包"),
            ("安装包", "扩展名=exe,msi,msix"),
            ("发票/合同", "关键词=发票,收据,合同,协议"),
            ("全部(兜底)", "*"),
            ("留空(交给AI)", ""),
        })
        {
            var c = cond;
            var btn = _ui.Subtle(label);
            btn.Click += (_, _) => acceptBox.Text = c;
            presetRow2.Children.Add(btn);
        }
        var condHint = _ui.Caption("混合模式：精确规则先 0 延迟命中；未命中或留空时由 AI 结合目录名、说明与已有文件自动判断。");
        condHint.TextWrapping = TextWrapping.Wrap;

        var flatCheck = new CheckBox
        {
            Content = "直接放进该文件夹（不建额外子目录）",
            IsChecked = existing?.Flat ?? true,
        };

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = existing is null ? "添加目标文件夹" : $"编辑目标文件夹 · {existing.Name}",
            Content = new ScrollViewer
            {
                MaxHeight = 560,
                Content = Ui.V(Space2, pathRow, nameBox, aiDescBox, _ui.Caption("精确规则快捷点选（可选）："), presetRow1, presetRow2, acceptBox, condHint, flatCheck),
            },
            PrimaryButtonText = "保存目标文件夹",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        var targetPath = Environment.ExpandEnvironmentVariables(pathBox.Text.Trim().Trim('"'));
        if (targetPath.Length == 0)
        {
            ShowToast("请先选择或填写目标文件夹路径。", warning: true);
            return;
        }
        var (reply, err) = await _agent.CallAsync(OrganizeMethods.SaveLibrary, IpcJson.Element(new CreateLibraryRequest
        {
            Id = existing?.Id,
            Name = nameBox.Text.Trim(),
            Path = targetPath,
            Standard = existing?.Standard ?? Standards.FileType,
            Fallback = existing?.Fallback ?? "其他",
            Hosting = existing?.Hosting ?? "index_only",
            Accept = acceptBox.Text.Trim(),
            AiDescription = aiDescBox.Text.Trim(),
            Flat = flatCheck.IsChecked == true,
            Rules = existing?.RuleItems is { Count: > 0 } items ? items : null,
        }, IpcJson.Default.CreateLibraryRequest), IpcJson.Default.LibrariesReply);
        if (reply is null)
        {
            ShowToast(err ?? "保存目标文件夹失败。", warning: true);
            return;
        }
        _libraries = reply.Libraries;
        BuildSidebar();
        ShowToast(existing is null ? "已添加目标文件夹" : "已更新目标文件夹设置");
        await ShowPageAsync("automation");
    }

    // ── 1. 建议中心 ──────────────────────────────────────────

    private async Task<UIElement> BuildSuggestionsTabAsync()
    {
        var p = _ui.P;
        var (reply, error) = await _agent.CallAsync(SuggestionMethods.List,
            _suggestionOriginFilter is null ? null : IpcJson.Element(new SuggestionActionRequest { Origin = _suggestionOriginFilter }, IpcJson.Default.SuggestionActionRequest),
            IpcJson.Default.SuggestionsReply);
        var panel = Ui.V(Space3);
        if (error is not null)
        {
            panel.Children.Add(_ui.Caption(error, p.Danger));
            return panel;
        }
        reply ??= new SuggestionsReply();

        // 来源筛选与批量动作行
        var totalAll = reply.Counts.Values.Sum();
        var filters = Ui.H(Space2);
        void AddFilter(string? origin, string label)
        {
            var active = _suggestionOriginFilter == origin;
            var chip = _ui.Chip(label, active ? p.Accent : (Color?)null);
            chip.Tapped += async (_, _) =>
            {
                _suggestionOriginFilter = origin;
                await ShowPageAsync("automation");
            };
            filters.Children.Add(chip);
        }
        AddFilter(null, $"全部 {totalAll}");
        foreach (var (origin, count) in reply.Counts.OrderByDescending(kv => kv.Value))
            AddFilter(origin, $"{origin} {count}");

        var acceptAll = _ui.Primary("全部接受", Glyph.Accept);
        acceptAll.IsEnabled = reply.Items.Count > 0;
        acceptAll.Click += async (_, _) => await AcceptSuggestionsAsync([.. reply.Items.Select(i => i.Id)]);
        var dryRunBtn = _ui.Secondary("规则试运行", Glyph.Search);
        dryRunBtn.Click += async (_, _) => { _autoTab = "simulate"; await ShowPageAsync("automation"); };
        panel.Children.Add(Ui.Columns("*,auto", Space2, filters, Ui.H(Space2, dryRunBtn, acceptAll)));

        // 习惯规则提示横幅（对照设计稿 Suggestions）
        if (reply.Habit is { } habit)
        {
            var adopt = _ui.Secondary("以后都这样处理", Glyph.Wand);
            adopt.Click += async (_, _) =>
            {
                await _agent.CallAsync(SuggestionMethods.CreateRule,
                    IpcJson.Element(new SuggestionActionRequest { PatternKey = habit.PatternKey }, IpcJson.Default.SuggestionActionRequest),
                    IpcJson.Default.SuggestionsReply);
                ShowToast($"已生成规则：含“{habit.Keyword}”自动归入 {habit.LibraryName}");
                await ShowPageAsync("automation");
            };
            var dismiss = _ui.Subtle("不再提示");
            dismiss.Click += async (_, _) =>
            {
                await _agent.CallAsync(SuggestionMethods.DismissHabit,
                    IpcJson.Element(new SuggestionActionRequest { PatternKey = habit.PatternKey }, IpcJson.Default.SuggestionActionRequest),
                    IpcJson.Default.SuggestionsReply);
                await ShowPageAsync("automation");
            };
            var banner = _ui.Card(Ui.Columns("auto,*,auto", Space3,
                _ui.Icon(Glyph.Info, 18, p.Accent),
                Ui.V(2,
                    _ui.Text($"你已经 {habit.Count} 次把含“{habit.Keyword}”的文件归入 {habit.LibraryName} › {habit.Subfolder}", bold: true),
                    _ui.Caption("可以生成一条分流规则，以后同类文件自动归位，每次仍然可以撤销。")),
                Ui.H(Space1, dismiss, adopt)), Space3);
            banner.Background = Ui.Brush(p.AccentSubtle);
            banner.BorderBrush = Ui.Brush(Ui.Tint(p.Accent, 0x55));
            panel.Children.Add(banner);
        }

        if (reply.Items.Count == 0)
        {
            var enableWatch = _ui.Secondary(_autoStatus?.Settings.DownloadWatchEnabled == true ? "调整分流规则" : "开启下载文件夹监测", Glyph.Download);
            enableWatch.Click += async (_, _) =>
            {
                if (_autoStatus?.Settings.DownloadWatchEnabled != true && _autoStatus is not null)
                {
                    _autoStatus.Settings.DownloadWatchEnabled = true;
                    await SaveAutomationSettingsAsync(_autoStatus.Settings);
                    ShowToast("已开启下载文件夹监测（默认先给建议）");
                }
                else
                {
                    _autoTab = "dispatch";
                }
                await ShowPageAsync("automation");
            };
            panel.Children.Add(_ui.Card(Ui.V(Space2,
                _ui.Subtitle("当前没有待处理的整理建议"),
                _ui.Caption("开启“下载监测”或把托管库设为“先建议”后，命中的新文件会列在这里由你确认；没有命中规则的文件留在原处。"),
                enableWatch), Space4));
        }

        foreach (var item in reply.Items)
            panel.Children.Add(SuggestionCard(item));

        if (_autoStatus is { Delayed.Count: > 0 })
        {
            panel.Children.Add(_ui.SidebarHeading("延迟等待中"));
            foreach (var delayed in _autoStatus.Delayed)
            {
                panel.Children.Add(_ui.Card(Ui.Columns("auto,*,auto", Space3,
                    _ui.KindIcon(FileKinds.Of(Path.GetFileName(delayed.Source), false), 28),
                    Ui.V(2, _ui.Text(Path.GetFileName(delayed.Source)), _ui.Caption($"将归入 {delayed.TargetLabel}")),
                    _ui.Chip($"约 {delayed.RemainingMinutes} 分钟后整理", p.TextSecondary, Glyph.Clock)), Space3));
            }
        }
        return panel;
    }

    private Border SuggestionCard(SuggestionDto item)
    {
        var p = _ui.P;
        var fileName = Path.GetFileName(item.Source);
        var fromFolder = DisplayName(Path.GetDirectoryName(item.Source) ?? item.Source);
        var route = Ui.H(Space2, _ui.Caption(fromFolder), _ui.Icon(Glyph.ChevronRight, 10, p.TextTertiary), _ui.Text(item.TargetLabel, FontCaption, p.Accent, bold: true));
        var left = Ui.Columns("auto,*", Space3,
            _ui.KindIcon(FileKinds.Of(fileName, false), 36),
            Ui.V(Space1,
                Ui.H(Space2, _ui.Text(fileName, bold: true), _ui.Chip(item.Origin), _ui.Caption(Format.Size(item.Size))),
                route,
                _ui.Caption("原因：" + item.Reason, p.TextTertiary)));

        var ignore = _ui.Subtle("忽略");
        ignore.Click += async (_, _) =>
        {
            await _agent.CallAsync(SuggestionMethods.Ignore,
                IpcJson.Element(new SuggestionActionRequest { Ids = [item.Id] }, IpcJson.Default.SuggestionActionRequest),
                IpcJson.Default.SuggestionsReply);
            await LoadAutomationStatusAsync();
            await ShowPageAsync("automation");
        };
        var retarget = _ui.Secondary("改目标");
        retarget.Click += async (_, _) => await RetargetSuggestionDialogAsync(item);
        var always = _ui.Subtle("以后都这样", Glyph.Wand);
        always.Click += async (_, _) => await AlwaysHandleLikeThisAsync(item);
        var accept = _ui.Primary("接受", Glyph.Accept);
        accept.Click += async (_, _) => await AcceptSuggestionsAsync([item.Id]);

        var actions = Ui.H(Space1, ignore, always, retarget, accept);
        actions.VerticalAlignment = VerticalAlignment.Center;
        return _ui.Card(Ui.Columns("*,auto", Space4, left, actions), Space3);
    }

    private async Task AcceptSuggestionsAsync(List<string> ids, string? customDestination = null)
    {
        var (reply, error) = await _agent.CallAsync(SuggestionMethods.Accept,
            IpcJson.Element(new SuggestionActionRequest { Ids = ids, CustomDestination = customDestination }, IpcJson.Default.SuggestionActionRequest),
            IpcJson.Default.OpReply);
        if (reply is null)
        {
            ShowToast(error ?? "接受建议失败。", warning: true);
            return;
        }
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status != "completed");
        await RefreshAsync();
        await LoadAutomationStatusAsync();
        if (_page == "automation")
            await ShowPageAsync("automation");
    }

    private async Task RetargetSuggestionDialogAsync(SuggestionDto item)
    {
        var box = new TextBox { Header = "改放到哪个文件夹", Text = Path.GetDirectoryName(item.TargetPath) ?? item.TargetRoot };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"更改目标 · {Path.GetFileName(item.Source)}",
            Content = FolderPathRow(box),
            PrimaryButtonText = "移动到这里",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var dest = Environment.ExpandEnvironmentVariables(box.Text.Trim().Trim('"'));
        if (dest.Length > 0)
            await AcceptSuggestionsAsync([item.Id], dest);
    }

    private async Task AlwaysHandleLikeThisAsync(SuggestionDto item)
    {
        var ext = Files.Extension(Path.GetFileName(item.Source));
        var defaultCond = ext.Length > 0 ? $"扩展名={ext}" : $"关键词={Path.GetFileNameWithoutExtension(item.Source)}";
        var condBox = new TextBox { Header = "匹配条件（支持 关键词/扩展名/类型/大小/来源/存放/正则）", Text = defaultCond };
        var nameBox = new TextBox { Header = "规则名称", Text = $"自动归入 {item.TargetLabel}" };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "生成自动分流规则",
            Content = Ui.V(Space2, nameBox, condBox),
            PrimaryButtonText = "保存并接受此建议",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var (_, err) = await _agent.CallAsync(SuggestionMethods.CreateRule,
            IpcJson.Element(new SuggestionActionRequest
            {
                RuleName = nameBox.Text.Trim(),
                Condition = condBox.Text.Trim(),
                TargetLibraryId = item.LibraryId ?? DispatchRule.InPlaceTarget,
            }, IpcJson.Default.SuggestionActionRequest),
            IpcJson.Default.SuggestionsReply);
        if (err is not null)
        {
            ShowToast(err, warning: true);
            return;
        }
        await AcceptSuggestionsAsync([item.Id]);
    }

    // ── 2. 下载监测与分流规则 ────────────────────────────────

    private async Task<UIElement> BuildDispatchTabAsync()
    {
        var p = _ui.P;
        var settings = _autoStatus?.Settings ?? new AutomationSettingsDto();
        var panel = Ui.V(Space3);

        // 下载监测卡片
        var enableToggle = new ToggleSwitch
        {
            Header = "监测下载文件夹",
            OffContent = "已关闭",
            OnContent = "已开启（新下载文件稳定 4 秒且未占用后处理）",
            IsOn = settings.DownloadWatchEnabled,
        };
        var folderBox = new TextBox { Header = "下载文件夹路径", Text = settings.DownloadFolder };
        var modeCombo = new ComboBox { Header = "处理方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        modeCombo.Items.Add("先给建议（推荐，进建议中心确认）");
        modeCombo.Items.Add("自动归位（完成后发可撤销通知）");
        modeCombo.SelectedIndex = settings.DownloadMode == "auto" ? 1 : 0;
        var dropAutoCheck = new CheckBox { Content = "把文件拖入“自动分类”时直接归位（不弹预览）", IsChecked = settings.DirectDropAuto };

        var saveDownload = _ui.Primary("保存下载监测设置", Glyph.Accept);
        saveDownload.Click += async (_, _) =>
        {
            settings.DownloadWatchEnabled = enableToggle.IsOn;
            settings.DownloadFolder = Environment.ExpandEnvironmentVariables(folderBox.Text.Trim().Trim('"'));
            settings.DownloadMode = modeCombo.SelectedIndex == 1 ? "auto" : "suggest";
            settings.DirectDropAuto = dropAutoCheck.IsChecked == true;
            if (await SaveAutomationSettingsAsync(settings))
            {
                ShowToast("已保存下载监测设置");
                await ShowPageAsync("automation");
            }
        };
        panel.Children.Add(_ui.Card(Ui.V(Space3,
            _ui.Subtitle("下载文件夹监测"),
            Ui.Columns("*,*", Space4, enableToggle, modeCombo),
            FolderPathRow(folderBox),
            Ui.Columns("*,auto", Space2, dropAutoCheck, saveDownload)), Space4));

        // 分流规则列表
        var addRule = _ui.Secondary("新建分流规则", Glyph.Add);
        addRule.Click += async (_, _) => await EditDispatchRuleDialogAsync(settings, null);
        panel.Children.Add(Ui.Columns("*,auto", Space2,
            Ui.V(2, _ui.Subtitle("分流规则（从上到下匹配，首条命中生效）"), _ui.Caption("全部未命中的文件默认留在原处，避免误移不认识的文件。")),
            addRule));

        for (var i = 0; i < settings.DispatchRules.Count; i++)
        {
            var index = i;
            var rule = settings.DispatchRules[i];
            var targetName = rule.TargetLibraryId == DispatchRule.InPlaceTarget
                ? "当前文件夹按类型子目录"
                : _libraries.FirstOrDefault(l => l.Id == rule.TargetLibraryId)?.Name ?? "（已删除的托管库）";
            var actionText = rule.Action switch
            {
                "delay" => $"延迟 {rule.DelayMinutes} 分钟后归位",
                "suggest" => "仅进建议中心",
                _ => "直接归位",
            };
            var up = _ui.IconButton(Glyph.Up);
            up.IsEnabled = index > 0;
            up.Click += async (_, _) =>
            {
                (settings.DispatchRules[index - 1], settings.DispatchRules[index]) = (settings.DispatchRules[index], settings.DispatchRules[index - 1]);
                await SaveAutomationSettingsAsync(settings);
                await ShowPageAsync("automation");
            };
            var down = _ui.IconButton(Glyph.ChevronDown);
            down.IsEnabled = index < settings.DispatchRules.Count - 1;
            down.Click += async (_, _) =>
            {
                (settings.DispatchRules[index + 1], settings.DispatchRules[index]) = (settings.DispatchRules[index], settings.DispatchRules[index + 1]);
                await SaveAutomationSettingsAsync(settings);
                await ShowPageAsync("automation");
            };
            var edit = _ui.Subtle("编辑", Glyph.Edit);
            edit.Click += async (_, _) => await EditDispatchRuleDialogAsync(settings, index);
            var del = _ui.Subtle("删除", Glyph.Delete);
            del.Click += async (_, _) =>
            {
                settings.DispatchRules.RemoveAt(index);
                await SaveAutomationSettingsAsync(settings);
                await ShowPageAsync("automation");
            };
            var left = Ui.V(2,
                Ui.H(Space2, _ui.Number($"#{index + 1}"), _ui.Text(rule.Name, bold: true), _ui.Chip(actionText, rule.Action == "delay" ? p.Warning : p.Accent)),
                _ui.Caption($"条件：{rule.Condition}   →   去向：{targetName}"));
            panel.Children.Add(_ui.Card(Ui.Columns("*,auto", Space2, left, Ui.H(Space1, up, down, edit, del)), Space3));
        }

        // 常见来源预设（桌面、下载、截图、微信、QQ 一键探测与添加）
        var (presetsReply, _) = await _agent.CallAsync(ToolMethods.Presets, null, IpcJson.Default.SourcePresetsReply);
        if (presetsReply is { Presets.Count: > 0 })
        {
            var presetWrap = Ui.V(Space2,
                _ui.Subtitle("常见来源预设"),
                _ui.Caption("自动探测本机常用文件堆积位置；未探测到时可手动选择文件夹。"));
            foreach (var preset in presetsReply.Presets)
            {
                var detected = preset.DetectedPath;
                var presetName = preset.Name;
                var btn = detected is not null ? _ui.Secondary("加入监测", Glyph.Add) : _ui.Subtle("手动指定", Glyph.Folder);
                btn.Click += async (_, _) => await AddWatchDialogAsync(detected);
                presetWrap.Children.Add(_ui.Card(Ui.Columns("*,auto", Space2,
                    Ui.V(1,
                        Ui.H(Space2, _ui.Text(presetName, bold: true), _ui.Chip(detected is not null ? "已探测" : "未探测到", detected is not null ? p.Success : p.TextTertiary)),
                        _ui.Caption(detected ?? preset.Description)),
                    btn), Space2));
            }
            panel.Children.Add(_ui.Card(presetWrap, Space3));
        }

        // 其他目录监测（1.4.0 watchers.json 兼容 + 常见来源预设）
        var addWatch = _ui.Secondary("添加监测目录", Glyph.Add);
        addWatch.Click += async (_, _) => await AddWatchDialogAsync();
        panel.Children.Add(Ui.Columns("*,auto", Space2,
            Ui.V(2, _ui.Subtitle("其他目录监测"), _ui.Caption("把桌面、截图等目录的新文件归入指定托管库（兼容 1.4.0 监测配置）。")),
            addWatch));
        foreach (var watch in _autoStatus?.Watches ?? [])
        {
            var isAutoDispatch = string.Equals(watch.ProfileId, DispatchRule.AutoDispatchTarget, StringComparison.OrdinalIgnoreCase);
            var libName = isAutoDispatch
                ? "自动分流到全部目标文件夹"
                : _libraries.FirstOrDefault(l => l.Id == watch.ProfileId)?.Name ?? watch.ProfileId;
            var remove = _ui.Subtle("移除", Glyph.Delete);
            var watchId = watch.Id;
            remove.Click += async (_, _) =>
            {
                await _agent.CallAsync(AutomationMethods.DeleteWatch, IpcJson.Element(new PathRequest { Path = watchId }, IpcJson.Default.PathRequest), IpcJson.Default.AutomationStatusReply);
                await ShowPageAsync("automation");
            };
            panel.Children.Add(_ui.Card(Ui.Columns("*,auto", Space2,
                Ui.V(2, Ui.H(Space2, _ui.Text(watch.Source, bold: true), _ui.Chip(watch.Mode == "suggest" ? "先建议" : "自动整理")),
                    _ui.Caption($"去向：{libName}" + (watch.NewOnly ? " · 仅监测开启后的新文件" : ""))),
                remove), Space3));
        }
        return panel;
    }

    private async Task<bool> SaveAutomationSettingsAsync(AutomationSettingsDto settings)
    {
        var (reply, error) = await _agent.CallAsync(AutomationMethods.SaveSettings,
            IpcJson.Element(settings, IpcJson.Default.AutomationSettingsDto),
            IpcJson.Default.AutomationStatusReply);
        if (reply is null)
        {
            ShowToast(error ?? "保存设置失败。", warning: true);
            return false;
        }
        _autoStatus = reply;
        BuildSidebar();
        UpdateStatus();
        return true;
    }

    private async Task EditDispatchRuleDialogAsync(AutomationSettingsDto settings, int? editIndex)
    {
        var existing = editIndex is { } idx ? settings.DispatchRules[idx] : new DispatchRuleDto { Action = "auto", DelayMinutes = 30 };
        var nameBox = new TextBox { Header = "规则名称", PlaceholderText = "例如：GitHub 开发资料", Text = existing.Name };
        var condBox = new TextBox
        {
            Header = "匹配条件（多条用分号 ; 分隔表示同时满足）",
            PlaceholderText = "例如：来源=github.com;扩展名=zip,pdf 或 大小=>100MB 或 正则=^IMG_\\d+",
            Text = existing.Condition,
        };
        var hint = _ui.Caption("可用条件键：关键词、扩展名、类型、月份、大小（>100MB / 1MB..50MB）、来源（如 github.com）、存放（>30天）、正则");
        hint.TextWrapping = TextWrapping.Wrap;

        var targetCombo = new ComboBox { Header = "目标去向", HorizontalAlignment = HorizontalAlignment.Stretch };
        var targetIds = new List<string> { DispatchRule.InPlaceTarget };
        targetCombo.Items.Add("当前文件夹按文件类型分子目录");
        foreach (var lib in _libraries)
        {
            targetIds.Add(lib.Id);
            targetCombo.Items.Add($"托管库：{lib.Name}（{lib.Path}）");
        }
        targetCombo.SelectedIndex = Math.Max(0, targetIds.IndexOf(existing.TargetLibraryId));

        var actionCombo = new ComboBox { Header = "命中后动作", HorizontalAlignment = HorizontalAlignment.Stretch };
        var actions = new[] { ("auto", "直接归位"), ("suggest", "仅进入建议中心"), ("delay", "延迟一段时间后再归位") };
        foreach (var (_, label) in actions)
            actionCombo.Items.Add(label);
        actionCombo.SelectedIndex = Math.Max(0, Array.FindIndex(actions, a => a.Item1 == existing.Action));
        var delayBox = new NumberBox { Header = "延迟分钟数（仅延迟模式生效）", Value = existing.DelayMinutes, Minimum = 1, Maximum = 10080 };

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = editIndex is null ? "新建分流规则" : "编辑分流规则",
            Content = Ui.V(Space2, nameBox, condBox, hint, targetCombo, Ui.Columns("*,*", Space2, actionCombo, delayBox)),
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        var candidate = new DispatchRuleDto
        {
            Id = existing.Id,
            Name = nameBox.Text.Trim(),
            Condition = condBox.Text.Trim(),
            TargetLibraryId = targetIds[Math.Max(0, targetCombo.SelectedIndex)],
            Action = actions[Math.Max(0, actionCombo.SelectedIndex)].Item1,
            DelayMinutes = double.IsNaN(delayBox.Value) ? 30 : (int)delayBox.Value,
            Enabled = true,
        };
        var copy = settings.DispatchRules.ToList();
        if (editIndex is { } i)
            copy[i] = candidate;
        else
            copy.Add(candidate);
        settings.DispatchRules = copy;
        if (await SaveAutomationSettingsAsync(settings))
            await ShowPageAsync("automation");
    }

    private async Task AddWatchDialogAsync(string? prefillSource = null, WatchDto? editing = null)
    {
        if (_libraries.Count == 0 && editing is null)
        {
            ShowToast("请先在第一步添加至少一个目标文件夹。", warning: true);
            return;
        }
        var presets = Places.Common().Where(p => p.Name is "桌面" or "下载" or "图片").ToList();
        var sourceBox = new TextBox
        {
            Header = "要监控的文件夹路径",
            PlaceholderText = @"点右侧“选择文件夹…”直接选取，或输入路径",
            Text = editing?.Source ?? prefillSource ?? presets.FirstOrDefault()?.Path ?? "",
        };
        var presetRow = Ui.H(Space1);
        foreach (var preset in presets)
        {
            var pPath = preset.Path;
            var btn = _ui.Subtle($"选{preset.Name}");
            btn.Click += (_, _) => sourceBox.Text = pPath;
            presetRow.Children.Add(btn);
        }

        var targetIds = new List<string> { DispatchRule.AutoDispatchTarget };
        var libCombo = new ComboBox { Header = "新文件自动去哪里", HorizontalAlignment = HorizontalAlignment.Stretch };
        libCombo.Items.Add("自动分流到全部已设定的目标文件夹（推荐）");
        foreach (var lib in _libraries)
        {
            targetIds.Add(lib.Id);
            var acceptSuffix = string.IsNullOrWhiteSpace(lib.Accept) ? "" : $" · {FormatAcceptSummary(lib.Accept)}";
            libCombo.Items.Add($"固定归入：{lib.Name}{acceptSuffix}");
        }
        var currentTarget = editing?.ProfileId ?? DispatchRule.AutoDispatchTarget;
        libCombo.SelectedIndex = Math.Max(0, targetIds.IndexOf(currentTarget));

        var modeCombo = new ComboBox { Header = "发现新文件时如何处理", HorizontalAlignment = HorizontalAlignment.Stretch };
        modeCombo.Items.Add("自动归位（无需手动整理，可随时 Ctrl+Z 撤销）");
        modeCombo.Items.Add("先给建议（放进建议中心，确认后再移动）");
        modeCombo.SelectedIndex = editing?.Mode == "suggest" ? 1 : 0;

        var newOnly = new CheckBox
        {
            Content = "仅自动处理开启后的新文件（不碰目录里已有的旧文件）",
            IsChecked = editing?.NewOnly ?? true,
        };
        var tip = _ui.Caption("开启后可随时点监控卡片上的“立即整理现有文件”，把已有旧文件也一次性归位。");
        tip.TextWrapping = TextWrapping.Wrap;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = editing is null ? "添加监控文件夹" : "编辑监控文件夹",
            Content = Ui.V(Space2, FolderPathRow(sourceBox), presetRow, libCombo, modeCombo, newOnly, tip),
            PrimaryButtonText = editing is null ? "开始监控" : "保存设置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var sourcePath = Environment.ExpandEnvironmentVariables(sourceBox.Text.Trim().Trim('"'));
        if (sourcePath.Length == 0)
        {
            ShowToast("请先选择或填写要监控的文件夹。", warning: true);
            return;
        }
        var (reply, err) = await _agent.CallAsync(AutomationMethods.SaveWatch, IpcJson.Element(new WatchDto
        {
            Id = editing?.Id ?? "",
            Source = sourcePath,
            ProfileId = targetIds[Math.Max(0, libCombo.SelectedIndex)],
            Mode = modeCombo.SelectedIndex == 1 ? "suggest" : "auto",
            NewOnly = newOnly.IsChecked == true,
            Enabled = editing?.Enabled ?? true,
        }, IpcJson.Default.WatchDto), IpcJson.Default.AutomationStatusReply);
        if (reply is null)
        {
            ShowToast(err ?? "保存监控文件夹失败。", warning: true);
            return;
        }
        _autoStatus = reply;
        ShowToast(editing is null ? $"已开始监控“{DisplayName(sourcePath)}”" : "已更新监控设置");
        await ShowPageAsync("automation");
    }

    // ── 3. 托管库三档与规则模板编辑 ──────────────────────────

    private UIElement BuildLibrariesTab()
    {
        var p = _ui.P;
        var panel = Ui.V(Space3);
        var create = _ui.Primary("新建托管库", Glyph.Add);
        create.Click += async (_, _) => await EditLibraryDialogAsync(null);
        panel.Children.Add(Ui.Columns("*,auto", Space2,
            Ui.V(2, _ui.Subtitle("托管库与文件夹托管三档"),
                _ui.Caption("每个托管库可选“仅索引”“先建议”“自动整理”三档：开启后库根目录出现新文件会自动按该库规则归入子文件夹。")),
            create));

        if (_libraries.Count == 0)
        {
            panel.Children.Add(_ui.Card(_ui.Caption("还没有托管库。点右上角“新建托管库”，可直接套用办公票据、学习资料或项目资料模板。"), Space4));
            return panel;
        }

        var hostingModes = new[] { ("index_only", "仅索引"), ("suggest", "先建议"), ("auto", "自动整理") };
        foreach (var lib in _libraries)
        {
            var library = lib;
            var hostingCombo = new ComboBox { Width = 132, VerticalAlignment = VerticalAlignment.Center };
            foreach (var (_, label) in hostingModes)
                hostingCombo.Items.Add(label);
            hostingCombo.SelectedIndex = Math.Max(0, Array.FindIndex(hostingModes, m => m.Item1 == library.Hosting));
            hostingCombo.SelectionChanged += async (_, _) =>
            {
                var next = hostingModes[Math.Max(0, hostingCombo.SelectedIndex)].Item1;
                if (next == library.Hosting)
                    return;
                await _agent.CallAsync(OrganizeMethods.SaveLibrary, IpcJson.Element(new CreateLibraryRequest
                {
                    Id = library.Id, Name = library.Name, Path = library.Path, Standard = library.Standard,
                    Fallback = library.Fallback, Hosting = next, Accept = library.Accept, AiDescription = library.AiDescription, Flat = library.Flat, Rules = library.RuleItems,
                }, IpcJson.Default.CreateLibraryRequest), IpcJson.Default.LibrariesReply);
                await LoadLibrariesAsync();
                ShowToast($"已将“{library.Name}”设为{hostingModes[hostingCombo.SelectedIndex].Item2}");
            };

            var edit = _ui.Secondary("编辑规则", Glyph.Edit);
            edit.Click += async (_, _) => await EditLibraryDialogAsync(library);
            var sim = _ui.Subtle("试运行", Glyph.Search);
            sim.Click += async (_, _) => { _simFolder = library.Path; _simProfileId = library.Id; _autoTab = "simulate"; await ShowPageAsync("automation"); };
            var remove = _ui.Subtle("移除", Glyph.Delete);
            remove.Click += async (_, _) =>
            {
                if (!await ConfirmAsync($"移除托管库“{library.Name}”？", "只取消托管配置，磁盘上的文件夹和文件完好保留。", "移除托管"))
                    return;
                await _agent.CallAsync(OrganizeMethods.DeleteLibrary, IpcJson.Element(new PathRequest { Path = library.Id }, IpcJson.Default.PathRequest), IpcJson.Default.LibrariesReply);
                await LoadLibrariesAsync();
                await ShowPageAsync("automation");
            };

            var rulesPreview = string.Join("  ·  ", library.RuleItems.Take(5).Select(r => $"{r.Name}（{r.Match}）"));
            var info = Ui.V(Space1,
                Ui.H(Space2, _ui.Text(library.Name, FontSubtitle, bold: true), _ui.Chip(library.Standard, p.Accent), _ui.Caption(library.Path)),
                _ui.Caption($"共 {library.Rules} 条规则，未匹配进“{library.Fallback}”：{rulesPreview}"));
            panel.Children.Add(_ui.Card(Ui.Columns("*,auto", Space3, info, Ui.H(Space2, hostingCombo, sim, edit, remove)), Space3));
        }
        return panel;
    }

    private async Task EditLibraryDialogAsync(LibraryDto? existing)
    {
        var nameBox = new TextBox { Header = "托管库名称", PlaceholderText = "例如：工作资料", Text = existing?.Name ?? "" };
        var pathBox = new TextBox { Header = "所在文件夹路径", PlaceholderText = @"例如 D:\工作资料", Text = existing?.Path ?? "" };
        var standardCombo = new ComboBox { Header = "分类标准", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var std in Standards.All)
            standardCombo.Items.Add(std);
        standardCombo.SelectedIndex = existing is null ? 4 : Math.Max(0, Standards.All.ToList().IndexOf(existing.Standard));
        var fallbackBox = new TextBox { Header = "未匹配文件放入子目录", Text = existing?.Fallback ?? "其他" };

        var hostingCombo = new ComboBox { Header = "文件夹托管档位", HorizontalAlignment = HorizontalAlignment.Stretch };
        var hostings = new[] { ("index_only", "仅索引（手动整理）"), ("suggest", "先建议（根目录新文件进建议中心）"), ("auto", "自动整理（根目录新文件自动归入子目录）") };
        foreach (var (_, label) in hostings)
            hostingCombo.Items.Add(label);
        hostingCombo.SelectedIndex = existing is null ? 0 : Math.Max(0, Array.FindIndex(hostings, h => h.Item1 == existing.Hosting));

        // 规则文本编辑（每行：子文件夹名 = 匹配条件）+ 一键套用内置模板
        var initialRules = existing?.RuleItems is { Count: > 0 } items
            ? string.Join("\n", items.Select(r => $"{r.Name} = {r.Match}"))
            : "合同 = 关键词=合同,协议;扩展名=pdf,doc,docx\n发票 = 关键词=发票,收据";
        var rulesBox = new TextBox
        {
            Header = "子文件夹规则（每行一条：子文件夹名 = 条件）",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 140,
            Text = initialRules,
        };
        var templateBar = Ui.H(Space1, _ui.Caption("套用模板："));
        foreach (var (tplName, tplRules) in ManagedRules.Templates)
        {
            var rulesText = string.Join("\n", tplRules.Select(r => $"{r.Name} = {r.Match}"));
            var btn = _ui.Subtle(tplName);
            btn.Click += (_, _) =>
            {
                standardCombo.SelectedIndex = Standards.All.ToList().IndexOf(Standards.Combined);
                rulesBox.Text = rulesText;
                if (nameBox.Text.Trim().Length == 0)
                    nameBox.Text = tplName;
            };
            templateBar.Children.Add(btn);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = existing is null ? "新建托管库" : $"编辑托管库 · {existing.Name}",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                Content = Ui.V(Space2, Ui.Columns("*,*", Space2, nameBox, fallbackBox), FolderPathRow(pathBox), Ui.Columns("*,*", Space2, standardCombo, hostingCombo), templateBar, rulesBox),
            },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        var parsedRules = new List<RuleDto>();
        foreach (var rawLine in rulesBox.Text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = rawLine.IndexOf('=');
            if (eq <= 0)
            {
                ShowToast($"规则格式有误：“{rawLine}”（应为 子文件夹名 = 条件）", warning: true);
                return;
            }
            parsedRules.Add(new RuleDto { Name = rawLine[..eq].Trim(), Match = rawLine[(eq + 1)..].Trim() });
        }

        var (reply, err) = await _agent.CallAsync(OrganizeMethods.SaveLibrary, IpcJson.Element(new CreateLibraryRequest
        {
            Id = existing?.Id,
            Name = nameBox.Text.Trim(),
            Path = Environment.ExpandEnvironmentVariables(pathBox.Text.Trim().Trim('"')),
            Standard = Standards.All[Math.Max(0, standardCombo.SelectedIndex)],
            Fallback = fallbackBox.Text.Trim(),
            Hosting = hostings[Math.Max(0, hostingCombo.SelectedIndex)].Item1,
            Accept = existing?.Accept,
            AiDescription = existing?.AiDescription,
            Flat = existing?.Flat ?? false,
            Rules = parsedRules,
        }, IpcJson.Default.CreateLibraryRequest), IpcJson.Default.LibrariesReply);
        if (reply is null)
        {
            ShowToast(err ?? "保存托管库失败。", warning: true);
            return;
        }
        _libraries = reply.Libraries;
        BuildSidebar();
        ShowToast("已保存托管库设置");
        await ShowPageAsync("automation");
    }

    // ── 4. 规则试运行 ────────────────────────────────────────

    private UIElement BuildSimulateTab()
    {
        var p = _ui.P;
        var aiEnabled = _autoStatus?.Settings.Ai?.Enabled == true;
        if (_simFolder.Length == 0)
            _simFolder = _autoStatus?.Settings.DownloadFolder ?? DefaultLocation().Folder ?? "";
        var folderBox = new TextBox { Header = "选择要模拟的文件夹（全程只读，不会移动任何文件）", Text = _simFolder };
        var scopeCombo = new ComboBox { Header = "使用的规则集", HorizontalAlignment = HorizontalAlignment.Stretch };
        var scopeIds = new List<string?> { null };
        scopeCombo.Items.Add(aiEnabled ? "多目标自动分流（规则 + AI 语义分析）" : "多目标自动分流（目标条件与分流规则）");
        foreach (var lib in _libraries)
        {
            scopeIds.Add(lib.Id);
            scopeCombo.Items.Add($"托管库规则：{lib.Name}（{lib.Standard}）");
        }
        scopeCombo.SelectedIndex = Math.Max(0, scopeIds.IndexOf(_simProfileId));

        var useAiCheck = new CheckBox
        {
            Content = aiEnabled ? $"启用 AI 参与本次试运行（{_autoStatus!.Settings.Ai!.Model}）" : "AI 智能分流未开启（可在“自动归档”页配置开启）",
            IsChecked = aiEnabled,
            IsEnabled = aiEnabled,
        };

        var runBtn = _ui.Primary(aiEnabled ? "开始 AI 试运行" : "开始试运行", Glyph.Search);
        runBtn.VerticalAlignment = VerticalAlignment.Bottom;
        runBtn.Click += async (_, _) =>
        {
            _simFolder = Environment.ExpandEnvironmentVariables(folderBox.Text.Trim().Trim('"'));
            _simProfileId = scopeIds[Math.Max(0, scopeCombo.SelectedIndex)];
            if (useAiCheck.IsChecked == true && _simProfileId is null)
                ShowToast("正在调用 AI 批量分析该目录文件…", busy: true);
            var (simReply, err) = await _agent.CallAsync(AutomationMethods.Simulate,
                IpcJson.Element(new SimulateRequest { Folder = _simFolder, ProfileId = _simProfileId, UseAi = useAiCheck.IsChecked == true }, IpcJson.Default.SimulateRequest),
                IpcJson.Default.SimulateReply);
            if (simReply is null)
            {
                ShowToast(err ?? "试运行失败。", warning: true);
                return;
            }
            _simRows = simReply.Rows;
            await ShowPageAsync("automation");
        };

        var panel = Ui.V(Space3, _ui.Card(Ui.V(Space2, FolderPathRow(folderBox), Ui.Columns("*,auto", Space2, scopeCombo, runBtn), useAiCheck), Space4));
        if (_simRows is not null)
        {
            var autoCount = _simRows.Count(r => r.Action == "auto");
            var suggestCount = _simRows.Count(r => r.Action == "suggest");
            var delayCount = _simRows.Count(r => r.Action == "delay");
            var stayCount = _simRows.Count(r => r.Action is "stay" or "skip");
            var aiCount = _simRows.Count(r => r.ByAi);
            var summaryRow = Ui.H(Space2,
                _ui.Chip($"共 {_simRows.Count} 项", p.Accent),
                _ui.Chip($"直接归位 {autoCount}", p.Success),
                _ui.Chip($"进建议中心 {suggestCount}", p.Accent),
                _ui.Chip($"延迟归位 {delayCount}", p.Warning),
                _ui.Chip($"留在原处/跳过 {stayCount}"));
            if (aiCount > 0)
                summaryRow.Children.Add(_ui.Chip($"AI 分析 {aiCount}", p.Accent));
            panel.Children.Add(summaryRow);

            if (_simRows.Count == 0)
                panel.Children.Add(_ui.Caption("这个文件夹里没有文件。"));

            foreach (var row in _simRows)
            {
                var (badgeText, tone) = row.Action switch
                {
                    "auto" => ("直接归位", p.Success),
                    "suggest" => ("先给建议", p.Accent),
                    "delay" => ($"延迟 {row.DelayMinutes} 分钟", p.Warning),
                    _ => ("留在原处", p.TextSecondary),
                };
                var name = Path.GetFileName(row.Source);
                var titleRow = Ui.H(Space2, _ui.Text(name, bold: true), _ui.Caption("→ " + row.TargetLabel, p.Accent));
                if (row.ByAi)
                {
                    var pctText = row.Confidence is { } c ? $"AI {(int)Math.Round(c * 100)}%" : "AI";
                    titleRow.Children.Add(_ui.Chip(pctText, p.Accent));
                }
                panel.Children.Add(_ui.Card(Ui.Columns("auto,*,auto", Space3,
                    _ui.KindIcon(FileKinds.Of(name, Directory.Exists(row.Source)), 28),
                    Ui.V(2, titleRow, _ui.Caption(row.Reason)),
                    _ui.Chip(badgeText, tone)), Space3));
            }
        }
        return panel;
    }
}

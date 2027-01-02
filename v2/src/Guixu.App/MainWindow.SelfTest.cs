using System.Diagnostics;
using System.Text.Json;
using Guixu.App.Explorer;

namespace Guixu.App;

/// <summary>
/// 自检：--selftest &lt;报告.json&gt; --open &lt;临时文件夹&gt;。窗口不抢焦点，按界面上的按钮和快捷键调用的同一批方法
/// 做一遍新建、重命名、删除、撤销、导航、排序、外部改动自动刷新和两个功能页，结果写成 JSON 后退出。
/// 不用剪贴板（不动用户的剪贴板），也不模拟鼠标和键盘。
/// </summary>
public sealed partial class MainWindow
{
    private async Task SelfTestAsync(string reportPath)
    {
        var steps = new List<Dictionary<string, object?>>();
        var clock = Stopwatch.StartNew();
        async Task Step(string name, Func<Task<string?>> body)
        {
            var started = clock.Elapsed.TotalMilliseconds;
            string? problem;
            try
            {
                problem = await body();
            }
            catch (Exception exception)
            {
                problem = $"{exception.GetType().Name}: {exception.Message}";
            }
            steps.Add(new() { ["step"] = name, ["ok"] = problem is null, ["problem"] = problem, ["ms"] = Math.Round(clock.Elapsed.TotalMilliseconds - started) });
        }
        Entry? Find(string name) => _entries.FirstOrDefault(entry => entry.Name == name);
        string Toast() => (ToastSlot.Content as Microsoft.UI.Xaml.Controls.Border)?.Child is Microsoft.UI.Xaml.Controls.Grid grid
            ? string.Join(" ", grid.Children.OfType<Microsoft.UI.Xaml.Controls.TextBlock>().Select(text => text.Text)) : "";
        bool ToastHasUndo() => (ToastSlot.Content as Microsoft.UI.Xaml.Controls.Border)?.Child is Microsoft.UI.Xaml.Controls.Grid grid
            && grid.Children.OfType<Microsoft.UI.Xaml.Controls.HyperlinkButton>().Any();
        async Task<bool> Eventually(Func<bool> condition, int milliseconds = 3000)
        {
            for (var waited = 0; waited < milliseconds; waited += 50)
            {
                if (condition())
                    return true;
                await Task.Delay(50);
            }
            return condition();
        }
        var root = _folder;

        await Step("打开文件夹", () => Task.FromResult(_entries.Count == 2 && Find("a.txt") is not null && Find("子文件夹") is not null
            ? null : $"列表应为 a.txt 和 子文件夹，实际 {string.Join("、", _entries.Select(entry => entry.Name))}"));

        await Step("新建文件夹并进入命名状态", async () =>
        {
            await NewFolderAsync();
            if (Find("新建文件夹") is null)
                return "列表里没有“新建文件夹”";
            if (_renaming?.Name != "新建文件夹" || RenameBox.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
                return "没有进入命名状态";
            if (RenameBox.SelectedText != "新建文件夹")
                return $"选中的文字是“{RenameBox.SelectedText}”";
            RenameBox.Text = "项目资料";
            await CommitRenameAsync();
            return Find("项目资料") is { IsFolder: true } && Find("新建文件夹") is null && Selected().SingleOrDefault()?.Name == "项目资料"
                ? null : $"改名后列表：{string.Join("、", _entries.Select(entry => entry.Name))}";
        });

        await Step("新建文本文件，默认只选中主文件名", async () =>
        {
            await NewFileAsync("新建文本文档.txt");
            if (RenameBox.SelectedText != "新建文本文档")
                return $"选中的文字是“{RenameBox.SelectedText}”";
            RenameBox.Text = "说明.txt";
            await CommitRenameAsync();
            return File.Exists(Path.Combine(root, "说明.txt")) && Find("说明.txt") is not null ? null : "没有得到 说明.txt";
        });

        await Step("非法名称在界面上就被拦下", async () =>
        {
            SelectPaths([Path.Combine(root, "说明.txt")]);
            await BeginRenameAsync();
            RenameBox.Text = "坏:名字.txt";
            await CommitRenameAsync();
            return Toast().Contains("不能包含") && File.Exists(Path.Combine(root, "说明.txt")) ? null : $"反馈条：{Toast()}";
        });

        await Step("删除到回收区，反馈条带撤销", async () =>
        {
            SelectPaths([Path.Combine(root, "说明.txt")]);
            await DeleteSelectionAsync();
            if (Find("说明.txt") is not null || File.Exists(Path.Combine(root, "说明.txt")))
                return "文件还在";
            return Toast().Contains("回收区") && ToastHasUndo() ? null : $"反馈条：{Toast()}";
        });

        await Step("Ctrl+Z 撤销删除", async () =>
        {
            await UndoAsync();
            return Find("说明.txt") is not null && Toast().Contains("已撤销") ? null : $"反馈条：{Toast()}";
        });

        await Step("外部新建的文件自动出现", async () =>
        {
            File.WriteAllText(Path.Combine(root, "外部写入.md"), "外部");
            return await Eventually(() => Find("外部写入.md") is not null) ? null : "1 秒内没有出现在列表里";
        });

        await Step("外部删除的文件自动消失，选中不受影响", async () =>
        {
            SelectPaths([Path.Combine(root, "a.txt")]);
            File.Delete(Path.Combine(root, "外部写入.md"));
            var gone = await Eventually(() => Find("外部写入.md") is null);
            return gone && Selected().SingleOrDefault()?.Name == "a.txt" ? null : $"消失：{gone}，选中：{Selected().SingleOrDefault()?.Name}";
        });

        await Step("进入文件夹、后退、前进、上一级", async () =>
        {
            await OpenEntryAsync(Find("子文件夹")!);
            if (!Same(_folder, Path.Combine(root, "子文件夹")) || Find("b.txt") is null)
                return $"没有进入子文件夹：{_folder}";
            await GoBackAsync();
            if (!Same(_folder, root))
                return "后退没有回到原文件夹";
            await GoForwardAsync();
            if (!Same(_folder, Path.Combine(root, "子文件夹")))
                return "前进没有回到子文件夹";
            await GoUpAsync();
            return Same(_folder, root) && Selected().SingleOrDefault()?.Name == "子文件夹" ? null : "上一级之后没有选中来时的文件夹";
        });

        await Step("按大小排序，文件夹仍在前", () =>
        {
            File.WriteAllText(Path.Combine(root, "大文件.bin"), new string('x', 5000));
            return Task.FromResult<string?>(null);
        });
        await Eventually(() => Find("大文件.bin") is not null);
        await Step("按大小排序结果", () =>
        {
            SortBy("size");
            var names = _entries.Select(entry => entry.Name).ToList();
            var foldersFirst = _entries.TakeWhile(entry => entry.IsFolder).Count() == _entries.Count(entry => entry.IsFolder);
            var firstFile = _entries.FirstOrDefault(entry => !entry.IsFolder)?.Name;
            SortBy("name");
            return Task.FromResult(foldersFirst && firstFile == "大文件.bin" ? null : $"顺序：{string.Join("、", names)}");
        });

        await Step("拖放判断：同盘移动、跨盘复制、修饰键、不能拖进自己", () =>
        {
            // 判断逻辑不依赖真实拖动：直接给出来源路径和目标（真实拖动见 tests\manual 的手测）。
            const Windows.ApplicationModel.DataTransfer.DataPackageOperation None = 0, Copy = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
                Move = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move, Both = Copy | Move;
            var sub = Path.Combine(root, "子文件夹");
            var file = Path.Combine(root, "a.txt");
            var otherDrive = (char.ToUpperInvariant(root[0]) == 'C' ? "D" : "C") + @":\别处\x.txt";
            var cases = new (string What, string[]? Paths, string Target, bool Ctrl, bool Shift, Windows.ApplicationModel.DataTransfer.DataPackageOperation Allowed, Windows.ApplicationModel.DataTransfer.DataPackageOperation Expected)[]
            {
                ("同盘默认移动", [file], sub, false, false, Both, Move),
                ("跨盘默认复制", [otherDrive], sub, false, false, Both, Copy),
                ("Ctrl 复制", [file], sub, true, false, Both, Copy),
                ("Shift 跨盘也移动", [otherDrive], sub, false, true, Both, Move),
                ("拖到自己身上", [sub], sub, false, false, Both, None),
                ("拖进自己里面", [root], sub, false, false, Both, None),
                ("移动到原来的文件夹", [file], root, false, false, Both, None),
                ("来源只允许复制", [file], sub, false, false, Copy, Copy),
                ("还没读到路径", null, sub, false, false, Both, Copy),
            };
            var wrong = cases.Where(c => DecideDrop(c.Paths, c.Target, c.Ctrl, c.Shift, c.Allowed) != c.Expected)
                .Select(c => $"{c.What}：得到 {DecideDrop(c.Paths, c.Target, c.Ctrl, c.Shift, c.Allowed)}").ToList();
            return Task.FromResult(wrong.Count == 0 ? null : string.Join("；", wrong));
        });

        await Step("时间线列出刚才的操作并可撤销", async () =>
        {
            await ShowPageAsync("timeline");
            var text = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            ClosePage();
            return text.Contains("已重命名为“项目资料”") && text.Contains("已撤销") ? null : $"时间线内容：{text[..Math.Min(text.Length, 300)]}";
        });

        await Step("回收区页面", async () =>
        {
            SelectPaths([Path.Combine(root, "a.txt")]);
            await DeleteSelectionAsync();
            await ShowPageAsync("recycle");
            var text = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            ClosePage();
            return text.Contains("a.txt") && text.Contains("原位置") ? null : $"回收区内容：{text[..Math.Min(text.Length, 300)]}";
        });

        await Step("预览面板显示选中项的属性", () =>
        {
            SelectPaths([Path.Combine(root, "大文件.bin")]);
            var text = string.Join("\n", Texts(PreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            return Task.FromResult(text.Contains("大文件.bin") && text.Contains("4.9 KB") && text.Contains("按空格键快速预览") ? null : $"预览：{text}");
        });

        await Step("收藏夹：固定、调整顺序、取消固定", async () =>
        {
            var project = Path.Combine(root, "项目资料");
            var before = _favorites.Count;
            await PinFavoriteAsync(project);
            if (!IsFavorite(project) || _favorites.Count != before + 1)
                return $"固定后数量 {_favorites.Count}";
            await MoveFavoriteAsync(project, 0);
            if (!Same(_favorites[0].Path, project))
                return "调整到第一位没有生效";
            await UnpinFavoriteAsync(project);
            return !IsFavorite(project) && _favorites.Count == before ? null : "取消固定没有生效";
        });

        await Step("文件夹树：懒加载展开与折叠", async () =>
        {
            await ToggleTreeNodeAsync(root);
            var key = TreeKey(root);
            if (!_expandedTree.Contains(key) || !_treeChildren.TryGetValue(key, out var children) || !children.Any(dir => DisplayName(dir) == "子文件夹"))
                return "展开文件夹树后没有列出子文件夹";
            await ToggleTreeNodeAsync(root);
            return !_expandedTree.Contains(key) ? null : "折叠文件夹树失败";
        });

        await Step("标签：打标签、行内显示、按标签筛选、回收区恢复后仍在", async () =>
        {
            var note = Path.Combine(root, "说明.txt");
            await ChangeTagsAsync([note], ["重要", "阶段1"], []);
            if (Find("说明.txt")?.TagSummary is not { Length: > 0 } badge || !badge.Contains("重要"))
                return $"列表行标签：{Find("说明.txt")?.TagSummary}";
            await NavigateAsync(new Location(null, null, "重要"));
            if (_entries.Count != 1 || _entries[0].Name != "说明.txt")
                return $"按标签筛选结果：{string.Join("、", _entries.Select(e => e.Name))}";
            await GoBackAsync();
            // 删除到回收区再撤销：标签自动跟着回来。
            SelectPaths([note]);
            await DeleteSelectionAsync();
            await UndoAsync();
            return Find("说明.txt")?.Tags.Contains("重要") == true ? null : "撤销删除后标签丢失";
        });

        await Step("空格键快速预览：Markdown、CSV、文件夹与关闭", async () =>
        {
            var md = Path.Combine(root, "笔记.md");
            var csv = Path.Combine(root, "清单.csv");
            File.WriteAllText(md, "# 阶段 1 预览\n\n- 支持排版\n- 只读不锁文件\n");
            File.WriteAllText(csv, "名称,数量\n合同,3\n发票,5\n");
            await RefreshAsync();
            SelectPaths([md]);
            await ToggleQuickPreviewAsync();
            await NextFrame();
            var mdText = string.Join("\n", Texts(QuickPreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!QuickPreviewOpen || !mdText.Contains("阶段 1 预览"))
                return $"Markdown 预览内容异常：{mdText}";
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".quickpreview.png"));
            await OpenQuickPreviewAsync(Find("清单.csv")!);
            var csvText = string.Join("\n", Texts(QuickPreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!csvText.Contains("合同") || !csvText.Contains("发票"))
                return $"CSV 预览内容异常：{csvText}";
            await OpenQuickPreviewAsync(Find("子文件夹")!);
            var folderText = string.Join("\n", Texts(QuickPreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            CloseQuickPreview();
            return !QuickPreviewOpen && folderText.Contains("最近修改的文件") ? null : $"文件夹预览：{folderText}";
        });

        await Step("原位整理预览、排除一项、执行并撤销", async () =>
        {
            await OpenOrganizeInPlaceAsync(root);
            await NextFrame();
            if (!OrganizeOpen || _orgPreview is null || _orgPreview.Rows.Count < 2)
                return $"预览项数不足：{_orgPreview?.Rows.Count ?? 0}";
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".organize.png"));
            // 排除第一项，只整理其余文件。
            var excluded = _orgPreview.Rows[0].Source;
            var kept = _orgPreview.Rows[1].Source;
            _orgExcluded.Add(0);
            var reply = await ApplyOrganizeAsync();
            if (reply is null || !reply.Undoable)
                return $"整理返回异常：{reply?.Message}";
            if (!File.Exists(excluded) || File.Exists(kept))
                return "排除项被移动，或勾选的项没有移动";
            await UndoAsync(reply.TaskId);
            return File.Exists(kept) && !OrganizeOpen ? null : "撤销整理后文件没有回到原处";
        });

        await Step("多标签页：新建、切换、持久化与关闭", async () =>
        {
            var sub = Path.Combine(root, "子文件夹");
            await NewTabAsync(new Location(sub, null));
            if (_tabs.Count != 2 || !Same(_folder, sub))
                return $"新建标签页后状态异常：{_tabs.Count} / {_folder}";
            await SwitchTabAsync(0);
            if (!Same(_folder, root))
                return $"切回第一个标签页失败：{_folder}";
            var (savedTabs, _) = await _agent.CallAsync(Guixu.Ipc.SessionMethods.TabsGet, null, Guixu.Ipc.IpcJson.Default.TabStateDto);
            if (savedTabs is null || savedTabs.Tabs.Count != 2)
                return $"标签页未保存：{savedTabs?.Tabs.Count}";
            await CloseTabAsync(1);
            return _tabs.Count == 1 && Same(_folder, root) ? null : $"关闭标签页后数量 {_tabs.Count}";
        });

        await Step("多窗口：同时多开、各自独立浏览文件夹与关窗不误停服务", async () =>
        {
            // 校验外部多开/唤起协议：裸启动、--open、--new-window 走新建窗口；单独 --page 走复用唤起。
            var barePayload = App.BuildActivationPayload(SpikeOptions.Parse(["Guixu.App.exe"]));
            var openPayload = App.BuildActivationPayload(SpikeOptions.Parse(["Guixu.App.exe", "--open", root]));
            var newWinPayload = App.BuildActivationPayload(SpikeOptions.Parse(["Guixu.App.exe", "--new-window"]));
            var pagePayload = App.BuildActivationPayload(SpikeOptions.Parse(["Guixu.App.exe", "--page", "automation"]));
            if (!barePayload.StartsWith("__new_window__\n", StringComparison.Ordinal)
                || openPayload != $"__new_window__\n{root}\n"
                || !newWinPayload.StartsWith("__new_window__\n", StringComparison.Ordinal)
                || pagePayload != "\nautomation")
                return $"激活协议编码异常：bare={barePayload}, open={openPayload}, page={pagePayload}";

            var sub = Path.Combine(root, "子文件夹");
            var project = Path.Combine(root, "项目资料");
            var second = await OpenNewWindowAsync(new Location(sub, null));
            try
            {
                if (App.Current.MainWindowCount != 2)
                    return $"打开新窗口后窗口数量应为 2，实际 {App.Current.MainWindowCount}";
                var loaded = await Eventually(() => second.IsLoadedForTest && Same(second.CurrentFolderForTest, sub), 5000);
                if (!loaded || !second.EntriesForTest.Any(e => e.Name == "b.txt"))
                    return $"第二窗口未正确加载子文件夹：{second.CurrentFolderForTest}";
                if (!Same(_folder, root))
                    return $"打开第二窗口影响了原窗口目录：{_folder}";

                await second.HandleExternalActivationAsync(project, null);
                if (!Same(second.CurrentFolderForTest, project) || !Same(_folder, root))
                    return $"两窗口目录未保持独立：主={_folder}，副={second.CurrentFolderForTest}";

                var (savedTabs, _) = await _agent.CallAsync(Guixu.Ipc.SessionMethods.TabsGet, null, Guixu.Ipc.IpcJson.Default.TabStateDto);
                if (savedTabs is null || savedTabs.Tabs.Count != 1 || !Same(savedTabs.Tabs[0].Folder, root))
                    return $"辅助窗口不应覆盖主窗口标签会话：{savedTabs?.Tabs.FirstOrDefault()?.Folder}";
            }
            finally
            {
                second.Close();
            }

            var closed = await Eventually(() => App.Current.MainWindowCount == 1, 3000);
            if (!closed)
                return $"关闭辅助窗口后窗口数量未恢复为 1：{App.Current.MainWindowCount}";
            var (pingAfter, pingErr) = await _agent.CallAsync(Guixu.Ipc.Methods.Ping, null, Guixu.Ipc.IpcJson.Default.PingReply);
            return pingAfter is not null && Same(_folder, root)
                ? null : $"关闭辅助窗口后主窗口或后台服务异常：{pingErr}";
        });

        var stage2LibDir = Path.Combine(Path.GetDirectoryName(root)!, "办公票据库");
        var stage2DlDir = Path.Combine(Path.GetDirectoryName(root)!, "模拟下载");
        Directory.CreateDirectory(stage2LibDir);
        Directory.CreateDirectory(stage2DlDir);
        string? stage2LibId = null;

        await Step("托管库模板、下载来源识别与规则试运行", async () =>
        {
            var (libs, err) = await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.CreateLibrary,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.CreateLibraryRequest { Name = "办公票据", Path = stage2LibDir, Template = "办公票据" }, Guixu.Ipc.IpcJson.Default.CreateLibraryRequest),
                Guixu.Ipc.IpcJson.Default.LibrariesReply);
            if (libs is null || libs.Libraries.Count == 0)
                return $"创建模板托管库失败：{err}";
            stage2LibId = libs.Libraries[0].Id;
            await LoadLibrariesAsync();

            var invoice = Path.Combine(stage2DlDir, "增值税发票_1203.pdf");
            File.WriteAllText(invoice, "pdf");
            Guixu.Core.ZoneIdentifier.Write(invoice, "https://mail.example.com/invoice.pdf");
            File.WriteAllText(Path.Combine(stage2DlDir, "setup.exe"), "exe");

            // 检查预览面板能显示 Zone.Identifier 下载来源域名。
            await NavigateAsync(new Location(stage2DlDir, null));
            SelectPaths([invoice]);
            var previewText = string.Join("\n", Texts(PreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!previewText.Contains("mail.example.com"))
                return $"预览面板未显示下载来源：{previewText}";
            await NavigateAsync(new Location(root, null));

            // 配置分流规则并试运行（只读不移动文件）。
            await LoadAutomationStatusAsync();
            var settings = _autoStatus!.Settings;
            settings.DownloadFolder = stage2DlDir;
            settings.DispatchRules.Insert(0, new Guixu.Ipc.DispatchRuleDto
            {
                Id = "s2-inv", Name = "票据合同归入办公库", Condition = "关键词=发票,合同", TargetLibraryId = stage2LibId, Action = "auto", Enabled = true,
            });
            await SaveAutomationSettingsAsync(settings);

            var (sim, simErr) = await _agent.CallAsync(Guixu.Ipc.AutomationMethods.Simulate,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.SimulateRequest { Folder = stage2DlDir }, Guixu.Ipc.IpcJson.Default.SimulateRequest),
                Guixu.Ipc.IpcJson.Default.SimulateReply);
            if (sim is null || sim.Rows.Count != 2)
                return $"试运行结果异常：{simErr} / {sim?.Rows.Count}";
            return File.Exists(invoice) ? null : "试运行移动了原文件";
        });

        await Step("下载监测进入建议中心、接受归位、撤销后防重复扫描", async () =>
        {
            var settings = _autoStatus!.Settings;
            settings.DownloadWatchEnabled = true;
            settings.DownloadMode = "suggest";
            await SaveAutomationSettingsAsync(settings);

            var suggested = false;
            for (var waited = 0; waited < 4000; waited += 100)
            {
                var (poll, _) = await _agent.CallAsync(Guixu.Ipc.SuggestionMethods.List, null, Guixu.Ipc.IpcJson.Default.SuggestionsReply);
                if (poll is { Items.Count: > 0 })
                {
                    suggested = true;
                    break;
                }
                await Task.Delay(100);
            }
            if (!suggested)
                return "下载监测未在稳定期后生成建议";

            _autoTab = "suggestions";
            await ShowPageAsync("automation");
            await NextFrame();
            await Task.Delay(200);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".automation.png"));
            var autoText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!autoText.Contains("增值税发票_1203.pdf") || !autoText.Contains("办公票据 › 发票"))
                return $"建议中心显示异常：{autoText[..Math.Min(300, autoText.Length)]}";

            var (listReply, _) = await _agent.CallAsync(Guixu.Ipc.SuggestionMethods.List, null, Guixu.Ipc.IpcJson.Default.SuggestionsReply);
            await AcceptSuggestionsAsync([listReply!.Items[0].Id]);
            var targetFile = Path.Combine(stage2LibDir, "发票", "增值税发票_1203.pdf");
            if (!File.Exists(targetFile))
                return "接受建议后文件没有移入目标库子文件夹";

            // 撤销后回到模拟下载目录，且排除清单阻止再次进入建议。
            await UndoAsync();
            await Task.Delay(700);
            var (afterUndo, _) = await _agent.CallAsync(Guixu.Ipc.SuggestionMethods.List, null, Guixu.Ipc.IpcJson.Default.SuggestionsReply);
            ClosePage();
            return File.Exists(Path.Combine(stage2DlDir, "增值税发票_1203.pdf")) && afterUndo is { Items.Count: 0 }
                ? null : $"撤销后文件或建议异常：{afterUndo?.Items.Count}";
        });

        await Step("自动归档两步页、独立 AI 配置上层标签页与目录结构扫描", async () =>
        {
            var autoPicTarget = Path.Combine(Path.GetDirectoryName(root)!, "目标图片库");
            var autoWorkTarget = Path.Combine(Path.GetDirectoryName(root)!, "已有结构目标库");
            var autoWatchDir = Path.Combine(Path.GetDirectoryName(root)!, "独立监控目录");
            Directory.CreateDirectory(autoPicTarget);
            Directory.CreateDirectory(Path.Combine(autoWorkTarget, "合同协议"));
            Directory.CreateDirectory(Path.Combine(autoWorkTarget, "财务发票"));
            File.WriteAllText(Path.Combine(autoWorkTarget, "合同协议", "历史框架合同.txt"), "历史合同");
            Directory.CreateDirectory(autoWatchDir);
            File.WriteAllText(Path.Combine(autoWatchDir, "测试截图.png"), "png");

            // 1. 扫描已有结构的文件夹，确认识别出已有子目录且保存时不塞入“文档/图片”空目录
            var (scanReply, scanErr) = await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.ScanFolder,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.FolderScanRequest { Path = autoWorkTarget, UseAi = false }, Guixu.Ipc.IpcJson.Default.FolderScanRequest),
                Guixu.Ipc.IpcJson.Default.FolderScanReply);
            if (scanReply is null || !scanReply.HasExistingCategories || scanReply.Subfolders.Count != 2)
                return $"文件夹结构扫描异常：{scanErr ?? scanReply?.LocalSummary}";

            var (workLibReply, workLibErr) = await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.SaveLibrary,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.CreateLibraryRequest
                {
                    Name = "已有结构库",
                    Path = autoWorkTarget,
                    AiDescription = "合同与协议放合同协议，报销和发票放财务发票",
                    FolderSummary = scanReply.LocalSummary,
                    PreferExistingFolders = true,
                    KnownSubfolders = scanReply.Subfolders,
                    Flat = false,
                }, Guixu.Ipc.IpcJson.Default.CreateLibraryRequest),
                Guixu.Ipc.IpcJson.Default.LibrariesReply);
            if (workLibReply is null)
                return $"保存已有结构托管库失败：{workLibErr}";
            if (Directory.Exists(Path.Combine(autoWorkTarget, "文档")) || Directory.Exists(Path.Combine(autoWorkTarget, "图片")))
                return "保存已有结构托管库时错误地创建了泛化“文档/图片”空目录";

            var (libsReply, libErr) = await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.SaveLibrary,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.CreateLibraryRequest
                {
                    Name = "图片目标", Path = autoPicTarget, Accept = "类型=图片", AiDescription = "存放截图和设计图片", Flat = true,
                }, Guixu.Ipc.IpcJson.Default.CreateLibraryRequest),
                Guixu.Ipc.IpcJson.Default.LibrariesReply);
            if (libsReply is null)
                return $"保存平铺目标文件夹失败：{libErr}";
            await LoadLibrariesAsync();

            var (watchReply, wErr) = await _agent.CallAsync(Guixu.Ipc.AutomationMethods.SaveWatch,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.WatchDto
                {
                    Source = autoWatchDir, ProfileId = Guixu.Core.DispatchRule.AutoDispatchTarget, Mode = "auto", NewOnly = true, Enabled = true,
                }, Guixu.Ipc.IpcJson.Default.WatchDto),
                Guixu.Ipc.IpcJson.Default.AutomationStatusReply);
            if (watchReply is null)
                return $"添加多目标监控失败：{wErr}";
            var watchId = watchReply.Watches.First(w => Same(w.Source, autoWatchDir)).Id;

            _autoTab = "overview";
            await ShowPageAsync("automation");
            await NextFrame();
            await Task.Delay(200);
            var overviewText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!overviewText.Contains("AI 配置") || !overviewText.Contains("AI 智能分流") || !overviewText.Contains("第一步 · 目标文件夹") || !overviewText.Contains("第二步 · 监控文件夹") || !overviewText.Contains("图片目标") || !overviewText.Contains("存放截图和设计图片") || !overviewText.Contains("沿用 2 个已有子目录") || !overviewText.Contains("● 自动归位中"))
                return $"自动归档两步页渲染不完整：{overviewText[..Math.Min(400, overviewText.Length)]}";

            // 2. 切到独立的“AI 配置”上层标签页验证渲染与截图
            _autoTab = "ai";
            await ShowPageAsync("automation");
            await NextFrame();
            await Task.Delay(200);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".automation-ai.png"));
            var aiTabText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            if (!aiTabText.Contains("AI 智能分类配置") || !aiTabText.Contains("模型服务商与接口") || !aiTabText.Contains("分类优先级与内容预读") || !aiTabText.Contains("测试连接") || !aiTabText.Contains("保存 AI 配置"))
                return $"独立 AI 配置标签页渲染不完整：{aiTabText[..Math.Min(400, aiTabText.Length)]}";

            await OrganizeWatchNowAsync(watchId, "独立监控目录");
            var movedPic = Path.Combine(autoPicTarget, "测试截图.png");
            var ok = File.Exists(movedPic) && Directory.GetDirectories(autoPicTarget).Length == 0;
            // 清理本步创建的监控与目标，避免影响后续测试
            await _agent.CallAsync(Guixu.Ipc.AutomationMethods.DeleteWatch,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = watchId }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.AutomationStatusReply);
            var picLibId = libsReply.Libraries.First(l => Same(l.Path, autoPicTarget)).Id;
            var workLibId = libsReply.Libraries.First(l => Same(l.Path, autoWorkTarget)).Id;
            await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.DeleteLibrary,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = picLibId }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.LibrariesReply);
            await _agent.CallAsync(Guixu.Ipc.OrganizeMethods.DeleteLibrary,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = workLibId }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.LibrariesReply);
            await LoadLibrariesAsync();
            ClosePage();
            return ok ? null : "多监控一键整理未将图片直接移入平铺目标文件夹";
        });

        await Step("一键整理下载、时间线自动来源标签与设置页", async () =>
        {
            var contract = Path.Combine(stage2DlDir, "年度采购合同.pdf");
            File.WriteAllText(contract, "contract");
            await OneClickOrganizeDownloadsAsync();
            var movedContract = Path.Combine(stage2LibDir, "合同", "年度采购合同.pdf");
            if (!File.Exists(movedContract))
                return "一键整理下载未将合同移入 办公票据\\合同";

            _timelineFilter = "auto";
            await ShowPageAsync("timeline");
            var timelineText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            _timelineFilter = "all";
            if (!timelineText.Contains("自动 · 一键整理下载"))
                return $"时间线缺少自动来源标记：{timelineText[..Math.Min(300, timelineText.Length)]}";

            await ShowPageAsync("settings");
            await NextFrame();
            await Task.Delay(200);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".settings.png"));
            var settingsText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            ClosePage();
            return settingsText.Contains("后台常驻、系统集成与回收区") && settingsText.Contains("全局快速搜索索引") && settingsText.Contains("桌面悬浮球与全局快速搜索") && settingsText.Contains("配置导出与导入")
                ? null : "设置页渲染不完整";
        });

        await Step("主按钮悬停可见性与新手引导聚光灯遮罩", async () =>
        {
            if (!_tools.TryGetValue("organize", out var orgBtn))
                return "缺少工具条主按钮 organize";
            if (orgBtn.Resources["ButtonBackgroundPointerOver"] is not Microsoft.UI.Xaml.Media.SolidColorBrush hoverBrush
                || hoverBrush.Color.A < 220)
                return "主按钮悬停背景色未正确配置";
            var c = hoverBrush.Color;
            if (Root.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Light && c.R > 210 && c.G > 210)
                return "浅色主题主按钮悬停背景过于泛白，存在淡化不可见风险";
            if (Root.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark && (c.B < 140 || c.R < 70 || c.R > 235))
                return $"深色主题主按钮悬停背景对比度异常：#{c.R:X2}{c.G:X2}{c.B:X2}";

            await StartOnboardingTourAsync(persistOnFinish: false);
            await NextFrame();
            if (OnboardingHost.Visibility != Microsoft.UI.Xaml.Visibility.Visible || !_onboardingActive)
                return "新手引导聚光灯浮层未显示";
            if (_onboardingHole.Width < 20 || _onboardingHole.Height < 20)
                return "第 1 步聚光灯挖孔区域为空";
            var step1Text = string.Join("\n", Texts(OnboardingHost));
            if (!step1Text.Contains("跳过引导") || !step1Text.Contains("第 1 / 5 步"))
                return $"新手引导第 1 步文案缺失：{step1Text}";

            await AdvanceOnboardingStepAsync(+1); // 第 2 步：整理此文件夹主按钮
            await NextFrame();
            if (_onboardingHole.Width < 40 || _onboardingHole.Height < 20)
                return "第 2 步整理按钮聚光灯挖孔异常";
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".onboarding.png"));

            await AdvanceOnboardingStepAsync(+1); // 第 3 步：侧栏自动化
            await NextFrame();
            if (_onboardingHole.Width < 60 || _onboardingHole.Height < 20)
                return "第 3 步侧栏自动化聚光灯挖孔异常";

            // 模拟用户直接点击高亮的侧栏「自动化」入口，验证自动推进到第 4 步
            await ShowPageAsync("automation");
            OnOnboardingAutomationOpened();
            await Task.Delay(120);
            await NextFrame();
            if (_onboardingStep != 3 || _onboardingHole.Width < 40 || _onboardingHole.Height < 20)
                return $"第 3 步点击自动化推进至第 4 步失败：step={_onboardingStep}, hole={_onboardingHole.Width:F0}x{_onboardingHole.Height:F0}";

            await AdvanceOnboardingStepAsync(+1); // 第 5 步：AI 配置标签
            await NextFrame();
            if (_onboardingHole.Width < 30 || _onboardingHole.Height < 20)
                return "第 5 步 AI 配置标签聚光灯挖孔异常";

            await FinishOnboardingTourAsync(skipped: true);
            await NextFrame();
            ClosePage();
            return OnboardingHost.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed && !_onboardingActive
                ? null : "跳过新手引导后浮层未关闭";
        });

        await Step("窗口内搜索：Ctrl+F 当前文件夹范围与全局范围", async () =>
        {
            var subScope = Path.Combine(root, "阶段3子目录");
            Directory.CreateDirectory(subScope);
            var innerContract = Path.Combine(subScope, "部门采购合同.md");
            var outerContract = Path.Combine(root, "集团框架合同.md");
            File.WriteAllText(innerContract, "# 部门采购合同\n\n第一条 交付周期");
            File.WriteAllText(outerContract, "# 集团框架合同");

            await _agent.CallAsync(Guixu.Ipc.Methods.IndexAddRoot,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = root }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.IndexStatus);
            for (var i = 0; i < 40; i++)
            {
                var (st, _) = await _agent.CallAsync(Guixu.Ipc.Methods.IndexStatus, null, Guixu.Ipc.IpcJson.Default.IndexStatus);
                if (st is { Scanning: false, Count: > 0 })
                    break;
                await Task.Delay(100);
            }

            // 模拟在子目录中按 Ctrl+F 仅搜索当前文件夹（拼音首字母 ht）
            await NavigateAsync(new Location(subScope, null));
            _searchGlobal = false;
            await NavigateAsync(new Location(null, "ht .md", SearchScope: subScope));
            if (_entries.Count != 1 || _entries[0].Name != "部门采购合同.md")
                return $"当前文件夹范围搜索结果不对：{string.Join(",", _entries.Select(e => e.Name))}";

            // 模拟 Ctrl+Shift+F 搜索全部范围
            _searchGlobal = true;
            await NavigateAsync(new Location(null, "ht .md", SearchScope: null));
            if (_entries.Count < 2)
                return $"全局范围搜索结果不足：{_entries.Count}";
            await NavigateAsync(new Location(root, null));
            return null;
        });

        await Step("全局快速搜索条：筛选标签、命令入口、空格快速预览与 Ctrl+回车定位", async () =>
        {
            var searchWin = EnsureOwnedSearchWindow();
            await searchWin.ShowSearchAsync("hetong .md", activate: false);
            await NextFrame();
            if (searchWin.ChipCount < 1 || !searchWin.CurrentItems.Any(i => i.Name == "部门采购合同.md"))
                return $"搜索条筛选标签或拼音匹配异常：chips={searchWin.ChipCount}, items={searchWin.CurrentItems.Count}";

            // 空格快速预览：打开并关闭
            await searchWin.OpenSelectedPreviewForTestAsync();
            if (!searchWin.IsQuickPreviewOpen)
                return "搜索条内未能打开空格快速预览";

            // 复制路径
            searchWin.Dismiss();
            await searchWin.ShowSearchAsync("部门采购合同 .md", activate: false);
            var copied = searchWin.CopySelectedPathText();
            if (copied is null || !copied.EndsWith("部门采购合同.md", StringComparison.OrdinalIgnoreCase))
                return $"搜索条复制路径异常：{copied}";

            // Ctrl+回车：在归序主窗口中定位并选中目标文件
            await searchWin.ExecuteSelectedAsync(locateInMain: true);
            if (!Same(_folder, Path.Combine(root, "阶段3子目录")) || !SelectedPaths().Any(p => p.EndsWith("部门采购合同.md", StringComparison.OrdinalIgnoreCase)))
                return $"Ctrl+回车未在主窗口中定位选中目标文件：folder={_folder}";

            // 搜索条兼作命令入口：输入拼音首字母或中文直接执行暂停与恢复
            await searchWin.ShowSearchAsync("暂停自动整理", activate: false);
            if (!searchWin.CurrentItems.Any(i => i.IsCommand && i.CommandId == "toggle_pause"))
                return "搜索条未识别“暂停自动整理”命令";
            var cmdRes = await searchWin.ExecuteSelectedAsync();
            if (cmdRes is null || !cmdRes.Contains("暂停"))
                return $"搜索条命令执行异常：{cmdRes}";
            await searchWin.ExecuteSelectedAsync(); // 恢复自动整理
            searchWin.Dismiss();
            await NavigateAsync(new Location(root, null));
            return null;
        });

        await Step("悬浮球四区投放、未命中规则进建议确认与一键撤销", async () =>
        {
            var ballSrc = Path.Combine(root, "悬浮球测试");
            var ballInbox = Path.Combine(root, "收集箱测试");
            Directory.CreateDirectory(ballSrc);
            var settings = _autoStatus!.Settings;
            settings.InboxFolder = ballInbox;
            await SaveAutomationSettingsAsync(settings);

            var unmatched = Path.Combine(ballSrc, "未知格式归档_xyz.dat");
            File.WriteAllText(unmatched, "xyz");
            var (unmatchedReply, err1) = await _agent.CallAsync(Guixu.Ipc.BallMethods.Drop,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.BallDropRequest { Paths = [unmatched], Zone = "auto" }, Guixu.Ipc.IpcJson.Default.BallDropRequest),
                Guixu.Ipc.IpcJson.Default.BallDropReply);
            if (unmatchedReply is null || !unmatchedReply.NeedsConfirm || !File.Exists(unmatched))
                return $"未命中规则的文件未进入待确认建议：{err1}";

            var inboxFile = Path.Combine(ballSrc, "稍后整理便签.txt");
            File.WriteAllText(inboxFile, "note");
            var (inboxReply, err2) = await _agent.CallAsync(Guixu.Ipc.BallMethods.Drop,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.BallDropRequest { Paths = [inboxFile], Zone = "inbox" }, Guixu.Ipc.IpcJson.Default.BallDropRequest),
                Guixu.Ipc.IpcJson.Default.BallDropReply);
            if (inboxReply is null || inboxReply.MovedCount != 1 || !File.Exists(Path.Combine(ballInbox, "稍后整理便签.txt")))
                return $"悬浮球收集箱投放失败：{err2}";

            var (ballStatus, _) = await _agent.CallAsync(Guixu.Ipc.BallMethods.Status, null, Guixu.Ipc.IpcJson.Default.BallStatusReply);
            if (ballStatus is null || !ballStatus.RecentFiles.Any(f => f.Name == "稍后整理便签.txt"))
                return "悬浮球快捷面板最近整理列表未更新";

            await UndoAsync(inboxReply.TaskId);
            if (!File.Exists(inboxFile))
                return "悬浮球投放记录无法一键撤销";

            File.Delete(unmatched);
            File.Delete(inboxFile);
            File.Delete(Path.Combine(root, "集团框架合同.md"));
            Directory.Delete(Path.Combine(root, "阶段3子目录"), recursive: true);
            Directory.Delete(ballSrc, recursive: true);
            if (Directory.Exists(ballInbox))
                Directory.Delete(ballInbox, recursive: true);
            await RefreshAsync();
            return null;
        });

        await Step("阶段4快速预览：压缩包目录树与 Office 独立隔离宿主（含崩溃/超时退回）", async () =>
        {
            var s4Dir = Path.Combine(root, "阶段4预览");
            Directory.CreateDirectory(s4Dir);
            var zipPath = Path.Combine(s4Dir, "示例包.zip");
            using (var zf = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var ze = zf.CreateEntry("内部目录/说明.txt");
                using var sw = new StreamWriter(ze.Open());
                sw.Write("zip content");
            }
            var docxPath = Path.Combine(s4Dir, "年度汇报.docx");
            using (var zf = System.IO.Compression.ZipFile.Open(docxPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var de = zf.CreateEntry("word/document.xml");
                using var sw = new StreamWriter(de.Open());
                sw.Write("<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>归序阶段四独立宿主预览正文</w:t></w:r></w:p></w:body></w:document>");
            }

            // 1. 压缩包只读预览（不解压）
            await OpenQuickPreviewAsync(new Guixu.App.Explorer.Entry(zipPath, "示例包.zip", false, new FileInfo(zipPath).Length, DateTime.Now));
            await NextFrame();
            var zipText = string.Join("\n", Texts(QuickPreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            CloseQuickPreview();
            if (!zipText.Contains("内部目录/说明.txt") || Directory.Exists(Path.Combine(s4Dir, "内部目录")))
                return $"压缩包预览异常：{zipText[..Math.Min(200, zipText.Length)]}";

            // 2. Office 独立进程只读预览
            await OpenQuickPreviewAsync(new Guixu.App.Explorer.Entry(docxPath, "年度汇报.docx", false, new FileInfo(docxPath).Length, DateTime.Now));
            await NextFrame();
            var officeText = string.Join("\n", Texts(QuickPreviewSlot.Content as Microsoft.UI.Xaml.DependencyObject));
            CloseQuickPreview();
            if (!officeText.Contains("归序阶段四独立宿主预览正文"))
                return $"Office 独立预览宿主未提取正文：{officeText[..Math.Min(200, officeText.Length)]}";

            // 3. 崩溃与超时隔离保护（主程序不受影响并给出退回说明）
            var hangRes = await QuickPreviewPresenter.RunIsolatedHostAsync(docxPath, "--simulate-hang", timeoutMs: 350);
            if (hangRes.Ok || !hangRes.FallbackNote.Contains("超时"))
                return $"预览宿主超时隔离失败：{hangRes.FallbackNote}";

            Directory.Delete(s4Dir, recursive: true);
            return null;
        });

        await Step("批量重命名、智能文件夹与双栏视图移动", async () =>
        {
            var s4Work = Path.Combine(root, "阶段4操作");
            var s4Right = Path.Combine(root, "阶段4右栏");
            Directory.CreateDirectory(s4Work);
            Directory.CreateDirectory(s4Right);
            var r1 = Path.Combine(s4Work, "photo_a.txt");
            var r2 = Path.Combine(s4Work, "photo_b.txt");
            File.WriteAllText(r1, "1");
            File.WriteAllText(r2, "2");

            // 批量重命名预览 + 执行 + 整批撤销
            var (brPrev, brErr) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.BatchRenamePreview,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.BatchRenamePreviewRequest { Paths = [r1, r2], Find = "photo", Replace = "trip", NumberEnabled = true, NumberPrefix = "_", StartNumber = 1, Digits = 2 }, Guixu.Ipc.IpcJson.Default.BatchRenamePreviewRequest),
                Guixu.Ipc.IpcJson.Default.BatchRenamePreviewReply);
            if (brPrev is null || brPrev.Rows.Count != 2 || brPrev.Rows[0].NewName != "trip_a_01.txt")
                return $"批量重命名预览失败：{brErr}";
            var (brApply, _) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.BatchRenameApply,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.BatchRenameApplyRequest { Rows = brPrev.Rows }, Guixu.Ipc.IpcJson.Default.BatchRenameApplyRequest),
                Guixu.Ipc.IpcJson.Default.OpReply);
            if (brApply is null || !File.Exists(Path.Combine(s4Work, "trip_a_01.txt")))
                return "批量重命名未生效";
            await UndoAsync(brApply.TaskId);
            if (!File.Exists(r1) || !File.Exists(r2))
                return "批量重命名整批撤销未还原";

            // 智能文件夹保存与侧栏刷新
            var (sfReply, _) = await _agent.CallAsync(Guixu.Ipc.SmartMethods.Save,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.SmartFolderDto { Id = "sf-selftest", Name = "自检文本", Query = ".txt" }, Guixu.Ipc.IpcJson.Default.SmartFolderDto),
                Guixu.Ipc.IpcJson.Default.SmartFoldersReply);
            if (sfReply is null || !sfReply.Items.Any(s => s.Id == "sf-selftest"))
                return "智能文件夹保存失败";
            await LoadSmartFoldersAsync();

            // 双栏视图开启、左栏移到右栏与撤销
            await NavigateAsync(new Location(s4Work, null));
            await ToggleDualPaneAsync(s4Right);
            if (!DualPaneOpen)
                return "双栏视图未打开";
            SelectPaths([r1]);
            await TransferDualSelectionAsync(toLeft: false);
            if (!File.Exists(Path.Combine(s4Right, "photo_a.txt")))
                return "双栏移动到右栏失败";
            await UndoAsync();
            await ToggleDualPaneAsync(); // 关闭双栏恢复预览面板
            await NavigateAsync(new Location(root, null));

            Directory.Delete(s4Work, recursive: true);
            Directory.Delete(s4Right, recursive: true);
            await RefreshAsync();
            return null;
        });

        await Step("工具与分析页（查重、空间分析、整理周报）与配置导出导入", async () =>
        {
            var s4Tools = Path.Combine(root, "阶段4分析");
            Directory.CreateDirectory(s4Tools);
            File.WriteAllText(Path.Combine(s4Tools, "dup1.txt"), "duplicate-body-content");
            File.WriteAllText(Path.Combine(s4Tools, "dup2.txt"), "duplicate-body-content");

            _dupScanFolder = s4Tools;
            _spaceScanFolder = s4Tools;
            var (dup, _) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.Duplicates,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.DuplicateScanRequest { Roots = [s4Tools] }, Guixu.Ipc.IpcJson.Default.DuplicateScanRequest),
                Guixu.Ipc.IpcJson.Default.DuplicateScanReply);
            _dupResult = dup;
            var (space, _) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.Space,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.SpaceAnalyzeRequest { Folder = s4Tools, LargeThresholdMB = 1 }, Guixu.Ipc.IpcJson.Default.SpaceAnalyzeRequest),
                Guixu.Ipc.IpcJson.Default.SpaceAnalyzeReply);
            _spaceResult = space;
            if (dup is null || dup.GroupCount != 1 || space is null || space.FileCount != 2)
                return $"查重或空间分析结果异常：dup={dup?.GroupCount}, space={space?.FileCount}";

            _toolsTab = "space";
            await ShowPageAsync("tools");
            await NextFrame();
            await Task.Delay(200);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".tools.png"));
            var spaceText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));

            _toolsTab = "weekly";
            await ShowPageAsync("tools");
            await NextFrame();
            var weeklyText = string.Join("\n", Texts(PageHost.Content as Microsoft.UI.Xaml.DependencyObject));
            ClosePage();

            var cfgPath = Path.Combine(s4Tools, "backup.json");
            var (exp, _) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.ConfigExport,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = cfgPath }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.ConfigTransferReply);
            var (imp, _) = await _agent.CallAsync(Guixu.Ipc.ToolMethods.ConfigImport,
                Guixu.Ipc.IpcJson.Element(new Guixu.Ipc.PathRequest { Path = cfgPath }, Guixu.Ipc.IpcJson.Default.PathRequest),
                Guixu.Ipc.IpcJson.Default.ConfigTransferReply);

            Directory.Delete(s4Tools, recursive: true);
            await RefreshAsync();
            return spaceText.Contains("按文件类型分布") && weeklyText.Contains("近 7 天整理文件") && exp is not null && imp is not null
                ? null : "工具分析页或配置导出导入校验失败";
        });

        await Step("资源管理器级右键菜单、打开方式、PowerShell 适配与可撤销 ZIP", async () =>
        {
            static List<string> MenuTexts(Microsoft.UI.Xaml.Controls.MenuFlyout menu)
            {
                var names = new List<string>();
                void Walk(IList<Microsoft.UI.Xaml.Controls.MenuFlyoutItemBase> items)
                {
                    foreach (var it in items)
                    {
                        if (it is Microsoft.UI.Xaml.Controls.MenuFlyoutSubItem sub)
                        {
                            names.Add(sub.Text);
                            Walk(sub.Items);
                        }
                        else if (it is Microsoft.UI.Xaml.Controls.MenuFlyoutItem leaf)
                        {
                            names.Add(leaf.Text);
                        }
                    }
                }
                Walk(menu.Items);
                return names;
            }

            var ctxWork = Path.Combine(root, "右键自检");
            Directory.CreateDirectory(ctxWork);
            var txtFile = Path.Combine(ctxWork, "hello.txt");
            var ps1File = Path.Combine(ctxWork, "run.ps1");
            File.WriteAllText(txtFile, "hello context menu");
            File.WriteAllText(ps1File, "Write-Host 'ok'");
            await NavigateAsync(new Location(ctxWork, null));

            // 1) 普通文件右键菜单：打开方式 + 选择其他应用 + 终端 + 压缩 + 属性 + 显示更多选项
            SelectPaths([txtFile]);
            var fileMenu = MenuTexts(BuildContextMenuForTest(onItems: true));
            foreach (var required in new[] { "打开方式", "选择其他应用…", "压缩为 ZIP 文件", "属性", "显示更多选项" })
            {
                if (!fileMenu.Contains(required))
                    return $"普通文件右键菜单缺少“{required}”：{string.Join("、", fileMenu)}";
            }

            // 2) .ps1 脚本右键菜单：PowerShell 运行 + 管理员运行 + 打开方式
            SelectPaths([ps1File]);
            var ps1Menu = MenuTexts(BuildContextMenuForTest(onItems: true));
            foreach (var required in new[] { "打开方式", "使用 PowerShell 运行", "使用 PowerShell (管理员) 运行", "属性", "显示更多选项" })
            {
                if (!ps1Menu.Contains(required))
                    return $".ps1 右键菜单缺少“{required}”：{string.Join("、", ps1Menu)}";
            }

            // 3) 空白处右键菜单：PowerShell、终端子菜单、新建 PowerShell 脚本、排序、查看、撤销、属性、显示更多选项
            var bgMenu = MenuTexts(BuildContextMenuForTest(onItems: false));
            foreach (var required in new[] { "新建", "PowerShell 脚本", "在 PowerShell 中打开", "终端与 PowerShell", "排序方式", "查看", "撤销", "属性", "显示更多选项" })
            {
                if (!bgMenu.Contains(required))
                    return $"空白处右键菜单缺少“{required}”：{string.Join("、", bgMenu)}";
            }

            // 4) 双栏右栏菜单一致性
            await ToggleDualPaneAsync(ctxWork);
            var dualBgMenu = MenuTexts(BuildDualContextMenuForTest(onItems: false));
            await ToggleDualPaneAsync();
            if (!dualBgMenu.Contains("在 PowerShell 中打开") || !dualBgMenu.Contains("显示更多选项"))
                return $"双栏右键菜单不完整：{string.Join("、", dualBgMenu)}";

            // 5) 打开方式推荐应用枚举（系统自带记事本等）
            var openWithApps = ShellInterop.EnumerateOpenWithHandlers(txtFile);
            if (openWithApps.Count == 0)
                return "未能从 SHAssocEnumHandlers 枚举到 .txt 的打开方式";

            // 6) 快捷方式 (.lnk) 创建与目标解析
            var lnk = ShellInterop.CreateShortcut(txtFile, ctxWork);
            var resolved = ShellInterop.ResolveShortcutTarget(lnk);
            if (!File.Exists(lnk) || !Same(resolved, txtFile))
                return $"快捷方式创建或解析异常：lnk={lnk}, resolved={resolved}";

            // 7) 经 IPC 压缩为 ZIP -> 解压到子文件夹 -> 撤销
            await CompressPathsAsync([txtFile], ctxWork, isDualPane: false);
            var zipPath = Path.Combine(ctxWork, "hello.zip");
            if (!File.Exists(zipPath))
                return "压缩为 ZIP 失败，未生成 hello.zip";
            await ExtractZipAsync(zipPath, ctxWork, intoSubfolder: true, isDualPane: false);
            var extractedDir = Path.Combine(ctxWork, "hello");
            if (!File.Exists(Path.Combine(extractedDir, "hello.txt")))
                return "解压到子文件夹失败";
            await UndoAsync();
            if (Directory.Exists(extractedDir))
                return "撤销 ZIP 解压未生效";
            await UndoAsync();
            if (File.Exists(zipPath))
                return "撤销 ZIP 压缩未生效";

            await NavigateAsync(new Location(root, null));
            Directory.Delete(ctxWork, recursive: true);
            await RefreshAsync();
            return null;
        });

        // 截图：主窗口、时间线和回收区各一张，和报告放在一起，用来对照设计稿。不碰屏幕，只渲染窗口自己的内容。
        await Step("截图", async () =>
        {
            SelectPaths([Path.Combine(root, "说明.txt")]);
            ShowToast("已把“说明.txt”移入回收区", "example");
            await NextFrame();
            await Task.Delay(300);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".main.png"));
            await ShowPageAsync("timeline");
            await Task.Delay(300);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".timeline.png"));
            await ShowPageAsync("recycle");
            await Task.Delay(300);
            await SaveShotAsync(Path.ChangeExtension(reportPath, ".recycle.png"));
            ClosePage();
            return null;
        });

        using (var process = Process.GetCurrentProcess())
        {
            var report = new Dictionary<string, object?>
            {
                ["passed"] = steps.Count(step => step["ok"] is true),
                ["failed"] = steps.Count(step => step["ok"] is false),
                ["steps"] = steps,
                ["status"] = StatusText.Text,
                ["agent"] = AgentText.Text,
                ["workingSetMB"] = Math.Round(process.WorkingSet64 / 1048576.0, 1),
            };
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        Close();
    }

    private async Task SaveShotAsync(string path)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(Root);
        var pixels = await bitmap.GetPixelsAsync();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
        stream.Seek(0);
        await using var file = File.Create(path);
        await System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream).CopyToAsync(file);
    }

    private static IEnumerable<string> Texts(Microsoft.UI.Xaml.DependencyObject? node)
    {
        if (node is null)
            yield break;
        if (node is Microsoft.UI.Xaml.Controls.TextBlock { Text.Length: > 0 } text)
            yield return text.Text;
        if (node is Microsoft.UI.Xaml.Controls.ScrollViewer { Content: Microsoft.UI.Xaml.DependencyObject content })
        {
            foreach (var inner in Texts(content))
                yield return inner;
            yield break;
        }
        if (node is Microsoft.UI.Xaml.Controls.ContentControl { Content: Microsoft.UI.Xaml.DependencyObject held })
        {
            foreach (var inner in Texts(held))
                yield return inner;
        }
        if (node is Microsoft.UI.Xaml.Controls.Border { Child: { } child })
        {
            foreach (var inner in Texts(child))
                yield return inner;
        }
        if (node is Microsoft.UI.Xaml.Controls.Panel panel)
        {
            foreach (var element in panel.Children)
            {
                foreach (var inner in Texts(element))
                    yield return inner;
            }
        }
    }
}

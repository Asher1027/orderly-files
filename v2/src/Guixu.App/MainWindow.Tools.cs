using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 工具与分析页：重复文件检查（只列出不自动删、删除进回收区）、空间分析与清理建议（文件夹与八类占比条、大文件/旧下载/旧安装包）、整理周报。
/// </summary>
public sealed partial class MainWindow
{
    private string _toolsTab = "duplicates";
    private string _dupScanFolder = "";
    private DuplicateScanReply? _dupResult;
    private readonly HashSet<string> _dupSelectedPaths = new(StringComparer.OrdinalIgnoreCase);

    private string _spaceScanFolder = "";
    private SpaceAnalyzeReply? _spaceResult;

    private async Task<UIElement> ToolsPageAsync()
    {
        var nav = Ui.H(Space2);
        foreach (var (key, label) in new[]
        {
            ("duplicates", "重复文件检查"),
            ("space", "空间分析与清理"),
            ("weekly", "整理周报"),
        })
        {
            var active = _toolsTab == key;
            var btn = active ? _ui.Primary(label) : _ui.Secondary(label);
            var target = key;
            btn.Click += async (_, _) =>
            {
                _toolsTab = target;
                await ShowPageAsync("tools");
            };
            nav.Children.Add(btn);
        }

        UIElement content = _toolsTab switch
        {
            "space" => BuildSpaceAnalysisTab(),
            "weekly" => await BuildWeeklyReportTabAsync(),
            _ => BuildDuplicatesTab(),
        };

        return PageLayout("工具与分析", "排查重复文件、可视化磁盘空间占用与清理建议、回顾过去 7 天整理成效；所有清理操作均进入归序回收区，随时可找回。", Ui.V(Space4, nav, content));
    }

    // ── 1. 重复文件检查 ──────────────────────────────────────

    private UIElement BuildDuplicatesTab()
    {
        var p = _ui.P;
        if (string.IsNullOrWhiteSpace(_dupScanFolder))
            _dupScanFolder = _folder.Length > 0 ? _folder : (_libraries.FirstOrDefault()?.Path ?? _lastBrowsedFolder);

        var folderBox = new TextBox { Text = _dupScanFolder, PlaceholderText = @"输入要扫描的文件夹路径（多个用 ; 分隔）", Width = 420 };
        var scanBtn = _ui.Primary("开始精确查重", Glyph.Search);
        scanBtn.Click += async (_, _) =>
        {
            _dupScanFolder = folderBox.Text.Trim();
            var roots = _dupScanFolder.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (roots.Count == 0)
            {
                ShowToast("请先输入至少一个要检查的文件夹路径。", warning: true);
                return;
            }
            ShowToast("正在按大小筛选并校验文件内容…", busy: true);
            var (reply, err) = await _agent.CallAsync(
                ToolMethods.Duplicates,
                IpcJson.Element(new DuplicateScanRequest { Roots = roots }, IpcJson.Default.DuplicateScanRequest),
                IpcJson.Default.DuplicateScanReply);
            if (reply is null)
            {
                ShowToast(err ?? "重复文件扫描失败。", warning: true);
                return;
            }
            _dupResult = reply;
            _dupSelectedPaths.Clear();
            ShowToast(reply.GroupCount > 0 ? $"发现 {reply.GroupCount} 组重复文件，可释放 {Format.Size(reply.ReclaimableBytes)}" : "未发现重复文件");
            await ShowPageAsync("tools");
        };

        var panel = Ui.V(Space3, _ui.Card(Ui.H(Space2, folderBox, scanBtn), Space3));

        if (_dupResult is null)
        {
            panel.Children.Add(_ui.Card(_ui.Caption("先按文件大小分组，再经头尾指纹与 SHA-256 内容校验精确比对；只列出结果，由你决定保留哪份，删除统一进入归序回收区。"), Space4));
            return panel;
        }

        var autoPick = _ui.Secondary("勾选全部多余副本（保留每组最早一份）", Glyph.Accept);
        autoPick.Click += async (_, _) =>
        {
            _dupSelectedPaths.Clear();
            foreach (var g in _dupResult.Groups)
                foreach (var f in g.Files.Where(f => !f.SuggestedKeep))
                    _dupSelectedPaths.Add(f.Path);
            await ShowPageAsync("tools");
        };
        var deleteSelected = _ui.Danger($"移入回收区（{_dupSelectedPaths.Count}）", Glyph.Delete);
        deleteSelected.IsEnabled = _dupSelectedPaths.Count > 0;
        deleteSelected.Click += async (_, _) =>
        {
            var targets = _dupSelectedPaths.ToList();
            var reply = await RunAsync(OpMethods.Delete, new OpRequest { Paths = targets }, "正在将多余副本移入回收区…");
            if (reply is not null)
            {
                _dupSelectedPaths.Clear();
                var roots = _dupScanFolder.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                var (refreshed, _) = await _agent.CallAsync(ToolMethods.Duplicates,
                    IpcJson.Element(new DuplicateScanRequest { Roots = roots }, IpcJson.Default.DuplicateScanRequest),
                    IpcJson.Default.DuplicateScanReply);
                _dupResult = refreshed;
                await ShowPageAsync("tools");
            }
        };

        panel.Children.Add(_ui.Card(Ui.Columns("*,auto,auto", Space3,
            Ui.V(2,
                _ui.Text($"已扫描 {_dupResult.ScannedFiles:N0} 个文件，发现 {_dupResult.GroupCount} 组重复（{_dupResult.DuplicateFileCount} 个多余副本）", bold: true),
                _ui.Caption($"可释放空间约 {Format.Size(_dupResult.ReclaimableBytes)}")),
            autoPick,
            deleteSelected), Space3));

        foreach (var group in _dupResult.Groups.Take(40))
        {
            var groupBox = Ui.V(Space1,
                Ui.Columns("*,auto", Space2,
                    _ui.Text($"每份 {Format.Size(group.Size)} · 共 {group.Files.Count} 份", bold: true),
                    _ui.Chip($"可释放 {Format.Size(group.ReclaimableBytes)}", p.Warning)));
            foreach (var file in group.Files)
            {
                var path = file.Path;
                var check = new CheckBox { IsChecked = _dupSelectedPaths.Contains(path), MinWidth = 28 };
                check.Checked += (_, _) => { _dupSelectedPaths.Add(path); deleteSelected.IsEnabled = _dupSelectedPaths.Count > 0; };
                check.Unchecked += (_, _) => { _dupSelectedPaths.Remove(path); deleteSelected.IsEnabled = _dupSelectedPaths.Count > 0; };
                UIElement badge = file.SuggestedKeep ? _ui.Chip("建议保留", p.Success) : _ui.Chip("副本", p.TextSecondary);
                groupBox.Children.Add(Ui.Columns("auto,*,auto,auto", Space2,
                    check,
                    Ui.V(1, _ui.Text(file.Name), _ui.Caption(file.Folder)),
                    _ui.Number(file.Modified),
                    badge));
            }
            panel.Children.Add(_ui.Card(groupBox, Space3));
        }

        return panel;
    }

    // ── 2. 空间分析与清理建议 ────────────────────────────────

    private UIElement BuildSpaceAnalysisTab()
    {
        var p = _ui.P;
        if (string.IsNullOrWhiteSpace(_spaceScanFolder))
            _spaceScanFolder = _folder.Length > 0 ? _folder : _lastBrowsedFolder;

        var folderBox = new TextBox { Text = _spaceScanFolder, PlaceholderText = @"输入要分析空间占用的文件夹或盘符，例如 D:\资料", Width = 420 };
        var analyzeBtn = _ui.Primary("分析空间占用", Glyph.Drive);
        analyzeBtn.Click += async (_, _) =>
        {
            _spaceScanFolder = folderBox.Text.Trim();
            if (_spaceScanFolder.Length == 0)
                return;
            ShowToast("正在统计目录空间占用与清理建议…", busy: true);
            var (reply, err) = await _agent.CallAsync(
                ToolMethods.Space,
                IpcJson.Element(new SpaceAnalyzeRequest { Folder = _spaceScanFolder, LargeThresholdMB = 50 }, IpcJson.Default.SpaceAnalyzeRequest),
                IpcJson.Default.SpaceAnalyzeReply);
            if (reply is null)
            {
                ShowToast(err ?? "空间分析失败。", warning: true);
                return;
            }
            _spaceResult = reply;
            ShowToast($"分析完成：共 {Format.Size(reply.TotalBytes)}（{reply.FileCount:N0} 个文件）");
            await ShowPageAsync("tools");
        };

        var panel = Ui.V(Space3, _ui.Card(Ui.H(Space2, folderBox, analyzeBtn), Space3));

        if (_spaceResult is null)
        {
            panel.Children.Add(_ui.Card(_ui.Caption("选择任意文件夹或磁盘进行只读空间统计，图形化展示子文件夹与八大文件类型占用，并列出大文件、超 90 天未动下载和旧安装包供一键移入回收区。"), Space4));
            return panel;
        }

        // 汇总指标卡
        panel.Children.Add(Ui.Columns("*,*,*", Space3,
            _ui.Card(Ui.V(2, _ui.Caption("总占用空间"), _ui.Title(Format.Size(_spaceResult.TotalBytes))), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("文件数量"), _ui.Title(_spaceResult.FileCount.ToString("N0"))), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("子文件夹数"), _ui.Title(_spaceResult.FolderCount.ToString("N0"))), Space3)));

        // 子文件夹占比 + 八大类别占比
        var folderBars = Ui.V(Space2, _ui.Subtitle("子文件夹空间排行"));
        foreach (var b in _spaceResult.TopFolders.Take(8))
        {
            var bucketPath = b.Path;
            var pct = $"{b.Ratio * 100:F1}%";
            var row = Ui.V(4,
                Ui.Columns("*,auto,auto", Space2, _ui.Text(b.Name, bold: true), _ui.Number(Format.Size(b.Bytes)), _ui.Caption(pct)),
                _ui.Meter(b.Ratio, p.Accent));
            var hit = new Border { Child = row, Background = Transparent, Padding = new Thickness(0, 2, 0, 2) };
            if (!string.IsNullOrEmpty(bucketPath) && Directory.Exists(bucketPath))
                hit.Tapped += async (_, _) => await NavigateAsync(new Location(bucketPath, null));
            folderBars.Children.Add(hit);
        }

        var catBars = Ui.V(Space2, _ui.Subtitle("按文件类型分布"));
        foreach (var c in _spaceResult.Categories)
        {
            var tone = CategoryTone(c.Name, p);
            catBars.Children.Add(Ui.V(4,
                Ui.Columns("*,auto,auto", Space2, _ui.Text($"{c.Name}（{c.FileCount:N0}）"), _ui.Number(Format.Size(c.Bytes)), _ui.Caption($"{c.Ratio * 100:F1}%")),
                _ui.Meter(c.Ratio, tone)));
        }
        panel.Children.Add(Ui.Columns("*,*", Space3, _ui.Card(folderBars, Space4), _ui.Card(catBars, Space4)));

        // 清理建议区块
        void AddCleanupSection(string title, string emptyText, List<CleanupCandidateDto> items)
        {
            var box = Ui.V(Space2, _ui.Subtitle($"{title}（{items.Count}）"));
            if (items.Count == 0)
            {
                box.Children.Add(_ui.Caption(emptyText));
            }
            else
            {
                foreach (var item in items.Take(15))
                {
                    var path = item.Path;
                    var trashBtn = _ui.Subtle("移入回收区", Glyph.Delete);
                    trashBtn.Click += async (_, _) =>
                    {
                        var r = await RunAsync(OpMethods.Delete, new OpRequest { Paths = [path] }, "正在移入回收区…");
                        if (r is not null)
                        {
                            var (refreshed, _) = await _agent.CallAsync(ToolMethods.Space,
                                IpcJson.Element(new SpaceAnalyzeRequest { Folder = _spaceScanFolder, LargeThresholdMB = 50 }, IpcJson.Default.SpaceAnalyzeRequest),
                                IpcJson.Default.SpaceAnalyzeReply);
                            _spaceResult = refreshed;
                            await ShowPageAsync("tools");
                        }
                    };
                    box.Children.Add(Ui.Columns("*,auto,auto,auto", Space2,
                        Ui.V(1, _ui.Text(item.Name), _ui.Caption($"{item.Folder} · {item.Reason}")),
                        _ui.Number(Format.Size(item.Size)),
                        _ui.Number(item.Modified),
                        trashBtn));
                }
            }
            panel.Children.Add(_ui.Card(box, Space4));
        }

        AddCleanupSection("大文件（≥ 50 MB）", "当前目录下没有超过 50 MB 的大文件。", _spaceResult.LargeFiles);
        AddCleanupSection("超过 90 天未动的下载", "下载目录很清爽，没有超 90 天未动的文件。", _spaceResult.StaleDownloads);
        AddCleanupSection("旧安装包（≥ 30 天）", "未发现超 30 天的旧安装包。", _spaceResult.OldInstallers);

        return panel;
    }

    private static Color CategoryTone(string groupName, Palette p) => groupName switch
    {
        "文档" => p.Document,
        "图片" => p.Image,
        "表格" => p.Sheet,
        "演示文稿" => p.Slides,
        "视频" => p.Video,
        "音频" => p.Audio,
        "压缩包" => p.Archive,
        "代码" => p.Code,
        _ => p.Accent,
    };

    // ── 3. 整理周报 ──────────────────────────────────────────

    private async Task<UIElement> BuildWeeklyReportTabAsync()
    {
        var p = _ui.P;
        var (reply, err) = await _agent.CallAsync(ToolMethods.WeeklyReport, null, IpcJson.Default.WeeklyReportReply);
        if (reply is null)
            return _ui.Card(_ui.Caption(err ?? "无法生成整理周报。", p.Danger), Space4);

        var cards = Ui.Columns("*,*,*,*", Space3,
            _ui.Card(Ui.V(2, _ui.Caption("近 7 天整理文件"), _ui.Title(reply.OrganizedFiles.ToString("N0"))), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("总操作记录"), _ui.Title(reply.TotalTasks.ToString("N0"))), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("已撤销次数"), _ui.Title(reply.UndoneTasks.ToString("N0"))), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("当前待处理建议"), _ui.Title(reply.PendingSuggestions.ToString("N0"))), Space3));

        var originPanel = Ui.V(Space2, _ui.Subtitle($"整理来源分布（{reply.PeriodLabel}）"));
        if (reply.ByOrigin.Count == 0)
            originPanel.Children.Add(_ui.Caption("近 7 天暂无整理记录。"));
        else
        {
            var max = Math.Max(1, reply.ByOrigin.Max(x => x.Count));
            foreach (var item in reply.ByOrigin)
                originPanel.Children.Add(Ui.V(4, Ui.Columns("*,auto", Space2, _ui.Text(item.Label), _ui.Number($"{item.Count} 个文件")), _ui.Meter((double)item.Count / max, p.Accent)));
        }

        var destPanel = Ui.V(Space2, _ui.Subtitle("主要归入位置"));
        if (reply.TopDestinations.Count == 0)
            destPanel.Children.Add(_ui.Caption("近 7 天暂无归档去向记录。"));
        else
        {
            var max = Math.Max(1, reply.TopDestinations.Max(x => x.Count));
            foreach (var item in reply.TopDestinations)
                destPanel.Children.Add(Ui.V(4, Ui.Columns("*,auto", Space2, _ui.Text(item.Label), _ui.Number($"{item.Count} 个文件")), _ui.Meter((double)item.Count / max, p.Success)));
        }

        return Ui.V(Space3, cards, Ui.Columns("*,*", Space3, _ui.Card(originPanel, Space4), _ui.Card(destPanel, Space4)));
    }
}

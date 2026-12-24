using Guixu.App.Design;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 批量重命名侧滑面板：支持查找替换（含正则）、序号、日期、大小写转换；
/// 执行前逐项预览原名与新名及冲突提示，确认后整批写入统一日志并支持 Ctrl+Z 整批撤销。
/// </summary>
public sealed partial class MainWindow
{
    private List<string> _batchRenamePaths = [];
    private BatchRenamePreviewRequest _batchRenameReq = new();
    private List<BatchRenameRowDto> _batchRenameRows = [];
    private StackPanel? _batchPreviewList;
    private TextBlock? _batchSummaryText;
    private Button? _batchApplyButton;

    internal async Task OpenBatchRenameDrawerAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        _batchRenamePaths = [.. paths];
        _batchRenameReq = new BatchRenamePreviewRequest { Paths = _batchRenamePaths };
        _batchRenameRows = [];

        OrganizeHost.Visibility = Visibility.Visible;
        RenderBatchRenameDrawer();
        await RefreshBatchRenamePreviewAsync();
    }

    private void RenderBatchRenameDrawer()
    {
        var p = _ui.P;
        var closeBtn = _ui.IconButton(Glyph.Cancel);
        closeBtn.Click += (_, _) => CloseOrganize();
        var header = Ui.Columns("*,auto", Space2,
            Ui.V(2, _ui.Subtitle($"批量重命名（{_batchRenamePaths.Count} 项）"), _ui.Caption("执行前逐项预览，确认后整批可按 Ctrl+Z 撤销。")),
            closeBtn);

        // 1. 查找与替换
        var findBox = new TextBox { Header = "查找", PlaceholderText = "要替换的文字或正则", Text = _batchRenameReq.Find };
        var replaceBox = new TextBox { Header = "替换为", PlaceholderText = "留空则删除匹配内容", Text = _batchRenameReq.Replace };
        var regexCheck = new CheckBox { Content = "正则表达式", IsChecked = _batchRenameReq.UseRegex };
        var extCheck = new CheckBox { Content = "同时修改扩展名", IsChecked = _batchRenameReq.IncludeExtension };

        // 2. 序号
        var numCheck = new CheckBox { Content = "添加序号", IsChecked = _batchRenameReq.NumberEnabled };
        var numPos = new ComboBox { Header = "位置", ItemsSource = new[] { "末尾加序号", "开头加序号", "仅保留序号" }, SelectedIndex = 0, Width = 132 };
        var numPrefix = new TextBox { Header = "序号前缀", PlaceholderText = "如 _ 或 照片_", Text = _batchRenameReq.NumberPrefix, Width = 110 };
        var numStart = new NumberBox { Header = "起始", Value = _batchRenameReq.StartNumber, Minimum = 0, Maximum = 99999, Width = 84 };
        var numDigits = new NumberBox { Header = "位数", Value = _batchRenameReq.Digits, Minimum = 1, Maximum = 6, Width = 72 };

        // 3. 日期与大小写
        var dateCheck = new CheckBox { Content = "添加日期", IsChecked = _batchRenameReq.DateEnabled };
        var dateSource = new ComboBox { Header = "日期来源", ItemsSource = new[] { "文件修改日期", "今天" }, SelectedIndex = 0, Width = 132 };
        var dateFmt = new TextBox { Header = "格式", Text = _batchRenameReq.DateFormat, Width = 110 };
        var caseCombo = new ComboBox { Header = "大小写", ItemsSource = new[] { "不改变", "全部小写", "全部大写", "单词首字母大写" }, SelectedIndex = 0, Width = 148 };

        async Task SyncAndPreviewAsync()
        {
            _batchRenameReq = new BatchRenamePreviewRequest
            {
                Paths = _batchRenamePaths,
                Find = findBox.Text,
                Replace = replaceBox.Text,
                UseRegex = regexCheck.IsChecked == true,
                IncludeExtension = extCheck.IsChecked == true,
                NumberEnabled = numCheck.IsChecked == true,
                NumberPosition = numPos.SelectedIndex switch { 1 => "prefix", 2 => "replace", _ => "suffix" },
                NumberPrefix = numPrefix.Text,
                StartNumber = double.IsNaN(numStart.Value) ? 1 : (int)numStart.Value,
                Digits = double.IsNaN(numDigits.Value) ? 2 : (int)numDigits.Value,
                DateEnabled = dateCheck.IsChecked == true,
                DateSource = dateSource.SelectedIndex == 1 ? "today" : "modified",
                DateFormat = dateFmt.Text,
                CaseMode = caseCombo.SelectedIndex switch { 1 => "lower", 2 => "upper", 3 => "title", _ => "none" },
            };
            await RefreshBatchRenamePreviewAsync();
        }

        findBox.TextChanged += async (_, _) => await SyncAndPreviewAsync();
        replaceBox.TextChanged += async (_, _) => await SyncAndPreviewAsync();
        regexCheck.Checked += async (_, _) => await SyncAndPreviewAsync();
        regexCheck.Unchecked += async (_, _) => await SyncAndPreviewAsync();
        extCheck.Checked += async (_, _) => await SyncAndPreviewAsync();
        extCheck.Unchecked += async (_, _) => await SyncAndPreviewAsync();
        numCheck.Checked += async (_, _) => await SyncAndPreviewAsync();
        numCheck.Unchecked += async (_, _) => await SyncAndPreviewAsync();
        numPos.SelectionChanged += async (_, _) => await SyncAndPreviewAsync();
        numPrefix.TextChanged += async (_, _) => await SyncAndPreviewAsync();
        numStart.ValueChanged += async (_, _) => await SyncAndPreviewAsync();
        numDigits.ValueChanged += async (_, _) => await SyncAndPreviewAsync();
        dateCheck.Checked += async (_, _) => await SyncAndPreviewAsync();
        dateCheck.Unchecked += async (_, _) => await SyncAndPreviewAsync();
        dateSource.SelectionChanged += async (_, _) => await SyncAndPreviewAsync();
        dateFmt.TextChanged += async (_, _) => await SyncAndPreviewAsync();
        caseCombo.SelectionChanged += async (_, _) => await SyncAndPreviewAsync();

        var controlsCard = _ui.Card(Ui.V(Space2,
            Ui.Columns("*,*", Space2, findBox, replaceBox),
            Ui.H(Space4, regexCheck, extCheck),
            _ui.Divider(),
            numCheck,
            Ui.H(Space2, numPos, numPrefix, numStart, numDigits),
            _ui.Divider(),
            dateCheck,
            Ui.H(Space2, dateSource, dateFmt, caseCombo)), Space3);

        _batchSummaryText = _ui.Caption("正在计算预览…");
        _batchPreviewList = Ui.V(Space1);
        var previewScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _batchPreviewList,
        };

        var cancelBtn = _ui.Secondary("取消");
        cancelBtn.Click += (_, _) => CloseOrganize();
        _batchApplyButton = _ui.Primary("应用批量重命名", Glyph.Accept);
        _batchApplyButton.Click += async (_, _) => await ApplyBatchRenameAsync();

        var footer = Ui.Columns("*,auto,auto", Space2, _batchSummaryText, cancelBtn, _batchApplyButton);

        var rootGrid = new Grid { RowSpacing = Space3 };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.Children.Add(header);
        Grid.SetRow(controlsCard, 1);
        rootGrid.Children.Add(controlsCard);
        Grid.SetRow(previewScroll, 2);
        rootGrid.Children.Add(previewScroll);
        Grid.SetRow(footer, 3);
        rootGrid.Children.Add(footer);

        OrganizeSlot.Content = rootGrid;
    }

    private async Task RefreshBatchRenamePreviewAsync()
    {
        var (reply, err) = await _agent.CallAsync(
            ToolMethods.BatchRenamePreview,
            IpcJson.Element(_batchRenameReq, IpcJson.Default.BatchRenamePreviewRequest),
            IpcJson.Default.BatchRenamePreviewReply);
        if (_batchPreviewList is null || _batchSummaryText is null || _batchApplyButton is null)
            return;

        _batchPreviewList.Children.Clear();
        if (reply is null)
        {
            _batchRenameRows = [];
            _batchSummaryText.Text = err ?? "预览计算失败。";
            _batchApplyButton.IsEnabled = false;
            return;
        }

        _batchRenameRows = reply.Rows;
        var p = _ui.P;
        var readyCount = _batchRenameRows.Count(r => r.Status == "ready");
        var conflictCount = _batchRenameRows.Count(r => r.Status is "conflict" or "invalid");

        foreach (var row in _batchRenameRows.Take(200))
        {
            var badgeColor = row.Status switch
            {
                "ready" => p.Accent,
                "unchanged" => p.TextTertiary,
                _ => p.Danger,
            };
            var badgeLabel = row.Status switch
            {
                "ready" => "重命名",
                "unchanged" => "不变",
                _ => row.Note,
            };
            _batchPreviewList.Children.Add(_ui.Card(Ui.Columns("*,auto", Space2,
                Ui.V(2,
                    _ui.Caption(row.OldName),
                    _ui.Text($"→ {row.NewName}", FontBody, row.Status == "ready" ? p.TextPrimary : p.TextSecondary, bold: row.Status == "ready")),
                _ui.Chip(badgeLabel, badgeColor)), Space2));
        }

        _batchSummaryText.Text = conflictCount > 0
            ? $"将重命名 {readyCount} 项，有 {conflictCount} 项冲突或无效（将自动跳过）"
            : $"将重命名 {readyCount} 项，共 {_batchRenameRows.Count} 项";
        _batchApplyButton.IsEnabled = readyCount > 0;
    }

    private async Task ApplyBatchRenameAsync()
    {
        var ready = _batchRenameRows.Where(r => r.Status == "ready").ToList();
        if (ready.Count == 0)
            return;
        ShowToast($"正在批量重命名 {ready.Count} 项…", busy: true);
        var (reply, err) = await _agent.CallAsync(
            ToolMethods.BatchRenameApply,
            IpcJson.Element(new BatchRenameApplyRequest { Rows = ready }, IpcJson.Default.BatchRenameApplyRequest),
            IpcJson.Default.OpReply);
        CloseOrganize();
        if (reply is null)
        {
            ShowToast(err ?? "批量重命名未完成。", warning: true);
            return;
        }
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status != "completed");
        await RefreshAsync();
    }
}

using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 整理预览侧滑面板：支持“整理此文件夹（原位整理）”和“整理到…（指定托管库或目标文件夹）”。
/// 预览里可逐项勾选或排除文件、查看命中原因和冲突标记，确认后经后台服务执行并支持整批撤销。
/// </summary>
public sealed partial class MainWindow
{
    private string _orgKind = "in_place";
    private string _orgFolder = "";
    private List<string> _orgPaths = [];
    private string _orgMode = "type";
    private string _orgExtensions = "";
    private string? _orgProfileId;
    private string _orgDestination = "";
    private string _orgStandard = Standards.FileType;
    private bool _orgRecursive;
    private bool _orgPreserveTree;
    private OrganizePreviewReply? _orgPreview;
    private HashSet<int> _orgExcluded = [];
    private string? _orgError;

    private bool OrganizeOpen => OrganizeHost.Visibility == Visibility.Visible;

    private void CloseOrganize()
    {
        if (!OrganizeOpen)
            return;
        OrganizeSlot.Content = null;
        OrganizeHost.Visibility = Visibility.Collapsed;
        FileList.Focus(FocusState.Programmatic);
    }

    private void OnOrganizeScrimTapped(object sender, TappedRoutedEventArgs e) => CloseOrganize();

    private async Task OpenOrganizeInPlaceAsync(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return;
        EndRename();
        CloseQuickPreview();
        _orgKind = "in_place";
        _orgFolder = folder;
        _orgPaths = [];
        _orgMode = "type";
        _orgExtensions = "";
        _orgPreview = null;
        _orgExcluded = [];
        _orgError = null;
        OrganizeHost.Visibility = Visibility.Visible;
        await RefreshOrganizePreviewAsync();
    }

    private async Task OpenOrganizeToTargetAsync(IReadOnlyList<string> paths, string? profileId = null)
    {
        if (paths.Count == 0)
            return;
        EndRename();
        CloseQuickPreview();
        await LoadLibrariesAsync();
        _orgPaths = [.. paths];
        _orgFolder = "";
        _orgExtensions = "";
        _orgRecursive = false;
        _orgPreserveTree = false;
        _orgStandard = Standards.FileType;
        if (profileId is not null)
        {
            _orgKind = "library";
            _orgProfileId = profileId;
        }
        else if (_libraries.Count > 0)
        {
            _orgKind = "library";
            _orgProfileId = _libraries[0].Id;
        }
        else
        {
            _orgKind = "folder";
            _orgProfileId = null;
            _orgDestination = _orgDestination.Length > 0 ? _orgDestination : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "归序资料库");
        }
        _orgPreview = null;
        _orgExcluded = [];
        _orgError = null;
        OrganizeHost.Visibility = Visibility.Visible;
        await RefreshOrganizePreviewAsync();
    }

    private async Task OpenDropClassifyDrawerAsync(IReadOnlyList<string> paths)
    {
        EndRename();
        CloseQuickPreview();
        _orgKind = "drop";
        _orgPaths = [.. paths];
        _orgFolder = "";
        _orgPreview = null;
        _orgExcluded = [];
        _orgError = null;
        OrganizeHost.Visibility = Visibility.Visible;
        await RefreshOrganizePreviewAsync();
    }

    private async Task RefreshOrganizePreviewAsync()
    {
        _orgError = null;
        _orgExcluded.Clear();
        RenderOrganizeDrawer(loading: true);
        var request = new OrganizePreviewRequest
        {
            Kind = _orgKind,
            Folder = _orgFolder.Length > 0 ? _orgFolder : null,
            Paths = _orgPaths.Count > 0 ? _orgPaths : null,
            Mode = _orgMode,
            Extensions = _orgExtensions,
            ProfileId = _orgProfileId,
            Destination = _orgKind == "folder" ? _orgDestination : null,
            Standard = _orgStandard,
            Recursive = _orgRecursive,
            PreserveTree = _orgPreserveTree,
        };
        var (reply, error) = await _agent.CallAsync(OrganizeMethods.Preview, IpcJson.Element(request, IpcJson.Default.OrganizePreviewRequest), IpcJson.Default.OrganizePreviewReply);
        _orgPreview = reply;
        _orgError = error;
        RenderOrganizeDrawer(loading: false);
    }

    private async Task<OpReply?> ApplyOrganizeAsync()
    {
        if (_orgPreview is null)
            return null;
        var rows = _orgPreview.Rows.Where((_, index) => !_orgExcluded.Contains(index)).ToList();
        if (rows.Count == 0)
        {
            ShowToast("请至少保留一个要整理的文件。", warning: true);
            return null;
        }
        ShowToast($"正在整理 {rows.Count} 个文件…", busy: true);
        var (reply, error) = await _agent.CallAsync(OrganizeMethods.Apply,
            IpcJson.Element(new OrganizeApplyRequest
            {
                Root = _orgPreview.Root,
                Origin = _orgKind == "drop" ? "拖入分类" : null,
                Rows = rows,
            }, IpcJson.Default.OrganizeApplyRequest),
            IpcJson.Default.OpReply);
        if (reply is null)
        {
            ShowToast(error ?? "整理没有完成。", warning: true);
            return null;
        }
        CloseOrganize();
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status != "completed");
        await RefreshAsync();
        await LoadTagSummaryAsync();
        await LoadAutomationStatusAsync();
        return reply;
    }

    private void RenderOrganizeDrawer(bool loading)
    {
        var p = _ui.P;
        var isInPlace = _orgKind == "in_place";
        var isDrop = _orgKind == "drop";
        var titleText = isInPlace ? $"整理此文件夹 · {DisplayName(_orgFolder)}"
            : isDrop ? $"自动分类预览（{_orgPaths.Count} 项）"
            : $"整理到指定目标（{_orgPaths.Count} 项）";
        var subtitleText = isInPlace ? _orgFolder : "确认预览后再移动文件，整批操作可按 Ctrl+Z 撤销。";

        var close = _ui.IconButton(Glyph.Cancel);
        close.Click += (_, _) => CloseOrganize();
        var header = Ui.Columns("*,auto", Space2, Ui.V(2, _ui.Subtitle(titleText), _ui.Caption(subtitleText)), close);

        // 配置区
        var config = Ui.V(Space2);
        if (isDrop)
        {
            var alwaysAuto = new CheckBox
            {
                Content = "以后拖入“自动分类”时直接归位，不再展示预览",
                IsChecked = _autoStatus?.Settings.DirectDropAuto == true,
            };
            alwaysAuto.Click += async (_, _) =>
            {
                if (_autoStatus is not null)
                {
                    _autoStatus.Settings.DirectDropAuto = alwaysAuto.IsChecked == true;
                    await SaveAutomationSettingsAsync(_autoStatus.Settings);
                }
            };
            config.Children.Add(alwaysAuto);
        }
        else if (isInPlace)
        {
            var modes = new ComboBox { Header = "分类方式", HorizontalAlignment = HorizontalAlignment.Stretch };
            var modeItems = new (string Key, string Label)[] { ("type", "按文件类型"), ("date", "按修改月份"), ("type_date", "先按类型再按月份") };
            foreach (var item in modeItems)
                modes.Items.Add(item.Label);
            modes.SelectedIndex = Math.Max(0, Array.FindIndex(modeItems, item => item.Key == _orgMode));
            modes.SelectionChanged += async (_, _) =>
            {
                if (modes.SelectedIndex >= 0 && modeItems[modes.SelectedIndex].Key != _orgMode)
                {
                    _orgMode = modeItems[modes.SelectedIndex].Key;
                    await RefreshOrganizePreviewAsync();
                }
            };
            var extBox = new TextBox { Header = "扩展名筛选（可选）", PlaceholderText = "如 pdf, docx", Text = _orgExtensions };
            var refresh = _ui.Secondary("刷新预览", Glyph.Refresh);
            refresh.VerticalAlignment = VerticalAlignment.Bottom;
            refresh.Click += async (_, _) =>
            {
                _orgExtensions = extBox.Text.Trim();
                await RefreshOrganizePreviewAsync();
            };
            modes.VerticalAlignment = VerticalAlignment.Bottom;
            config.Children.Add(Ui.Columns("*,*", Space2, modes, Ui.Columns("*,auto", Space1, extBox, refresh)));
        }
        else
        {
            var modeRow = Ui.H(Space2);
            var useLib = new RadioButton { Content = "整理到托管库", GroupName = "orgTarget", IsChecked = _orgKind == "library", IsEnabled = _libraries.Count > 0 };
            var useFolder = new RadioButton { Content = "整理到自定义文件夹", GroupName = "orgTarget", IsChecked = _orgKind == "folder" };
            useLib.Checked += async (_, _) =>
            {
                if (_orgKind == "library")
                    return;
                _orgKind = "library";
                _orgProfileId ??= _libraries.FirstOrDefault()?.Id;
                await RefreshOrganizePreviewAsync();
            };
            useFolder.Checked += async (_, _) =>
            {
                if (_orgKind == "folder")
                    return;
                _orgKind = "folder";
                await RefreshOrganizePreviewAsync();
            };
            modeRow.Children.Add(useLib);
            modeRow.Children.Add(useFolder);
            config.Children.Add(modeRow);

            if (_orgKind == "library" && _libraries.Count > 0)
            {
                var picker = new ComboBox { Header = "目标托管库", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var lib in _libraries)
                    picker.Items.Add($"{lib.Name}（{lib.Standard} · {lib.Path}）");
                picker.SelectedIndex = Math.Max(0, _libraries.FindIndex(lib => lib.Id == _orgProfileId));
                picker.SelectionChanged += async (_, _) =>
                {
                    if (picker.SelectedIndex >= 0 && _libraries[picker.SelectedIndex].Id != _orgProfileId)
                    {
                        _orgProfileId = _libraries[picker.SelectedIndex].Id;
                        await RefreshOrganizePreviewAsync();
                    }
                };
                config.Children.Add(picker);
            }
            else
            {
                var destBox = new TextBox { Header = "目标文件夹路径", Text = _orgDestination, PlaceholderText = @"例如 D:\工作资料" };
                var standardBox = new ComboBox { Header = "分类标准", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var std in Standards.All)
                    standardBox.Items.Add(std);
                standardBox.SelectedIndex = Math.Max(0, Standards.All.ToList().IndexOf(_orgStandard));
                standardBox.SelectionChanged += (_, _) =>
                {
                    if (standardBox.SelectedIndex >= 0)
                        _orgStandard = Standards.All[standardBox.SelectedIndex];
                };
                var previewBtn = _ui.Secondary("生成预览", Glyph.Refresh);
                previewBtn.VerticalAlignment = VerticalAlignment.Bottom;
                previewBtn.Click += async (_, _) =>
                {
                    _orgDestination = Environment.ExpandEnvironmentVariables(destBox.Text.Trim().Trim('"'));
                    await RefreshOrganizePreviewAsync();
                };
                var saveLib = _ui.Subtle("存为托管库", Glyph.Library);
                saveLib.VerticalAlignment = VerticalAlignment.Bottom;
                saveLib.Click += async (_, _) =>
                {
                    var path = Environment.ExpandEnvironmentVariables(destBox.Text.Trim().Trim('"'));
                    if (path.Length == 0)
                    {
                        ShowToast("请先输入目标文件夹路径。", warning: true);
                        return;
                    }
                    var (libs, err) = await _agent.CallAsync(OrganizeMethods.CreateLibrary,
                        IpcJson.Element(new CreateLibraryRequest { Path = path, Standard = _orgStandard }, IpcJson.Default.CreateLibraryRequest),
                        IpcJson.Default.LibrariesReply);
                    if (libs is null)
                    {
                        ShowToast(err ?? "创建托管库失败。", warning: true);
                        return;
                    }
                    _libraries = libs.Libraries;
                    _orgKind = "library";
                    _orgProfileId = _libraries.FirstOrDefault(item => Same(item.Path, path))?.Id ?? _libraries.LastOrDefault()?.Id;
                    BuildSidebar();
                    ShowToast($"已创建托管库“{DisplayName(path)}”");
                    await RefreshOrganizePreviewAsync();
                };
                config.Children.Add(destBox);
                config.Children.Add(Ui.Columns("*,auto,auto", Space2, standardBox, previewBtn, saveLib));
            }
            var rec = new CheckBox { Content = "包含子文件夹", IsChecked = _orgRecursive };
            var tree = new CheckBox { Content = "保留子目录结构", IsChecked = _orgPreserveTree };
            rec.Click += async (_, _) => { _orgRecursive = rec.IsChecked == true; await RefreshOrganizePreviewAsync(); };
            tree.Click += async (_, _) => { _orgPreserveTree = tree.IsChecked == true; await RefreshOrganizePreviewAsync(); };
            config.Children.Add(Ui.H(Space4, rec, tree));
        }

        // 预览列表区
        var body = Ui.V(Space2);
        var totalRows = _orgPreview?.Rows.Count ?? 0;
        var checkedCount = totalRows - _orgExcluded.Count;
        if (loading)
        {
            body.Children.Add(Ui.H(Space2, new ProgressRing { IsActive = true, Width = 18, Height = 18 }, _ui.Caption("正在生成整理预览…")));
        }
        else if (_orgError is not null)
        {
            body.Children.Add(_ui.Card(_ui.Text(_orgError, FontBody, p.Warning, wrap: true), Space3));
        }
        else if (_orgPreview is not null)
        {
            var skippedCount = _orgPreview.Skipped.Count;
            var selectAll = new CheckBox
            {
                Content = $"已选 {checkedCount} / {totalRows} 个文件" + (skippedCount > 0 ? $" · 跳过 {skippedCount} 项" : ""),
                IsChecked = totalRows > 0 && _orgExcluded.Count == 0,
                IsEnabled = totalRows > 0,
            };
            selectAll.Click += (_, _) =>
            {
                _orgExcluded.Clear();
                if (selectAll.IsChecked != true)
                {
                    for (var idx = 0; idx < totalRows; idx++)
                        _orgExcluded.Add(idx);
                }
                RenderOrganizeDrawer(loading: false);
            };
            body.Children.Add(selectAll);
            if (totalRows == 0)
            {
                body.Children.Add(_ui.Caption("没有需要移动的文件。"));
            }
            for (var i = 0; i < totalRows; i++)
            {
                var index = i;
                var row = _orgPreview.Rows[i];
                var check = new CheckBox { IsChecked = !_orgExcluded.Contains(index), MinWidth = 28, VerticalAlignment = VerticalAlignment.Center };
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true)
                        _orgExcluded.Remove(index);
                    else
                        _orgExcluded.Add(index);
                    RenderOrganizeDrawer(loading: false);
                };
                var name = Path.GetFileName(row.Source);
                var dest = _ui.Caption($"→ {row.RelativeTarget}", p.Accent);
                var meta = Ui.H(Space1);
                if (!string.IsNullOrEmpty(row.Reason))
                    meta.Children.Add(_ui.Chip(row.Reason, p.TextSecondary));
                if (!string.IsNullOrEmpty(row.Conflict))
                    meta.Children.Add(_ui.Chip(row.Conflict, p.Warning));
                var info = Ui.V(2, _ui.Text(name), dest);
                if (meta.Children.Count > 0)
                    info.Children.Add(meta);
                body.Children.Add(_ui.Card(Ui.Columns("auto,auto,*,auto", Space2, check, _ui.KindIcon(FileKinds.Of(name, false), 24), info, _ui.Number(Format.Size(row.Size))), Space2));
            }
            if (skippedCount > 0)
            {
                var heading = _ui.Caption($"已跳过（{skippedCount} 项）", p.TextTertiary);
                heading.Margin = new Thickness(0, Space2, 0, 0);
                body.Children.Add(heading);
                foreach (var skip in _orgPreview.Skipped.Take(20))
                    body.Children.Add(_ui.Caption($"• {Path.GetFileName(skip.Source)}：{skip.Reason}"));
            }
        }

        // 底部按钮
        var cancel = _ui.Secondary("取消");
        cancel.Click += (_, _) => CloseOrganize();
        var apply = _ui.Primary(checkedCount > 0 ? $"开始整理（{checkedCount}）" : "开始整理", Glyph.Wand);
        apply.IsEnabled = !loading && _orgPreview is not null && checkedCount > 0;
        apply.Click += async (_, _) => await ApplyOrganizeAsync();
        var footer = new Border
        {
            Padding = new Thickness(0, Space3, 0, 0),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Ui.Brush(p.Stroke),
            Child = Ui.Columns("*,auto,auto", Space2, _ui.Caption("不覆盖重名文件，整批可撤销"), cancel, apply),
        };

        var scroller = new ScrollViewer { Content = body, Padding = new Thickness(0, Space2, Space2, Space2) };
        var layout = new Grid { RowSpacing = Space3 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(header);
        Grid.SetRow(config, 1);
        layout.Children.Add(config);
        Grid.SetRow(scroller, 2);
        layout.Children.Add(scroller);
        Grid.SetRow(footer, 3);
        layout.Children.Add(footer);
        OrganizeSlot.Content = layout;
    }
}

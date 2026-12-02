using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 文件和文件夹的标签界面：按文件夹加载行内标签、按标签筛选视图、预览面板的标签条、编辑/重命名/删除标签。
/// 标签数据全部经后台服务读写；不改动文件本身。
/// </summary>
public sealed partial class MainWindow
{
    private string _activeTag = "";

    private async Task LoadTagSummaryAsync()
    {
        var (reply, _) = await _agent.CallAsync(TagMethods.Summary, null, IpcJson.Default.TagSummaryReply);
        _tagSummary = reply?.Tags ?? [];
        BuildSidebar();
    }

    private async Task LoadFolderTagsAsync(string folder)
    {
        if (folder.Length == 0)
            return;
        var (reply, _) = await _agent.CallAsync(TagMethods.InFolder, IpcJson.Element(new TagRequest { Path = folder }, IpcJson.Default.TagRequest), IpcJson.Default.FolderTagsReply);
        if (reply is null || !Same(folder, _folder))
            return;
        foreach (var entry in _entries)
            entry.SetTags(reply.Items.TryGetValue(entry.Name, out var list) ? list : []);
        UpdatePreview();
    }

    private async Task<bool> LoadTagViewAsync(string tag)
    {
        var (reply, error) = await _agent.CallAsync(TagMethods.Items, IpcJson.Element(new TagRequest { Tag = tag }, IpcJson.Default.TagRequest), IpcJson.Default.TagItemsReply);
        if (reply is null)
        {
            ShowToast(error ?? $"读取标签“{tag}”失败。", warning: true);
            return false;
        }
        _folder = "";
        _activeTag = tag;
        _watcher?.Dispose();
        _watcher = null;
        var rows = new List<Entry>();
        var missing = 0;
        foreach (var item in reply.Items)
        {
            if (item.Missing)
            {
                missing++;
                continue;
            }
            var name = Path.GetFileName(item.Path.TrimEnd('\\'));
            long size = 0;
            var modified = DateTime.MinValue;
            try
            {
                if (item.Folder)
                    modified = Directory.GetLastWriteTime(item.Path);
                else
                {
                    var info = new FileInfo(item.Path);
                    size = info.Length;
                    modified = info.LastWriteTime;
                }
            }
            catch (Exception)
            {
            }
            var entry = new Entry(item.Path, name, item.Folder, size, modified);
            entry.SetTags(item.Tags);
            rows.Add(entry);
        }
        rows.Sort(Comparer());
        _searchNote = $"标签 #{tag}：共 {rows.Count} 项" + (missing > 0 ? $"（另有 {missing} 项已找不到）" : "");
        SetEntries(rows);
        Crumbs.ItemsSource = new List<Crumb> { new($"标签 #{tag}", "") };
        SearchBox.Text = "";
        Title = $"#{tag} - 归序";
        return true;
    }

    private async Task ChangeTagsAsync(IReadOnlyList<string> paths, IReadOnlyList<string> add, IReadOnlyList<string> remove)
    {
        var (reply, error) = await _agent.CallAsync(TagMethods.Change, IpcJson.Element(new TagRequest
        {
            Paths = [.. paths],
            Add = [.. add],
            Remove = [.. remove],
        }, IpcJson.Default.TagRequest), IpcJson.Default.TagSummaryReply);
        if (reply is null)
        {
            ShowToast(error ?? "更新标签失败。", warning: true);
            return;
        }
        _tagSummary = reply.Tags;
        BuildSidebar();
        if (_folder.Length > 0)
            await LoadFolderTagsAsync(_folder);
        else if (_activeTag.Length > 0)
            await LoadTagViewAsync(_activeTag);
        else
            await RefreshEntryTagsAsync(paths);
    }

    private async Task RefreshEntryTagsAsync(IReadOnlyList<string> paths)
    {
        var (reply, _) = await _agent.CallAsync(TagMethods.For, IpcJson.Element(new TagRequest { Paths = [.. paths] }, IpcJson.Default.TagRequest), IpcJson.Default.FolderTagsReply);
        if (reply is null)
            return;
        foreach (var entry in _entries.Where(item => paths.Any(p => Same(p, item.Path))))
            entry.SetTags(reply.Items.TryGetValue(entry.Path, out var list) ? list : []);
        UpdatePreview();
    }

    /// <summary>右侧预览面板里的标签行：已有标签可点按筛选或点 × 移除，末尾带“+ 添加标签”。</summary>
    private UIElement BuildPreviewTags(Entry entry)
    {
        var p = _ui.P;
        var row = Ui.H(Space1);
        var container = Ui.V(Space2);
        var tones = new[] { p.Danger, p.Accent, p.Success, p.Warning, p.Image, p.Archive };
        foreach (var tag in entry.Tags)
        {
            var tagName = tag;
            var tone = tones[Math.Abs(tag.GetHashCode()) % tones.Length];
            var label = _ui.Text(tag, FontCaption, tone);
            label.Tapped += async (_, _) => await NavigateAsync(new Location(null, null, tagName));
            var remove = new Button
            {
                Content = _ui.Icon(Glyph.Cancel, 9, tone),
                Background = Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                MinWidth = 16,
                MinHeight = 16,
                CornerRadius = RadiusSmall,
            };
            ToolTipService.SetToolTip(remove, $"移除标签“{tag}”");
            remove.Click += async (_, _) => await ChangeTagsAsync([entry.Path], [], [tagName]);
            var pill = new Border
            {
                Background = Ui.Brush(Ui.Tint(tone, 0x24)),
                CornerRadius = RadiusSmall,
                Padding = new Thickness(Space2, 2, 4, 2),
                Child = Ui.H(Space1, label, remove),
            };
            row.Children.Add(pill);
            if (row.Children.Count >= 3)
            {
                container.Children.Add(row);
                row = Ui.H(Space1);
            }
        }
        var add = _ui.Subtle("添加标签", Glyph.Add);
        add.Padding = new Thickness(Space2, 2, Space2, 2);
        add.MinHeight = 24;
        add.Click += async (_, _) => await EditTagsDialogAsync([entry.Path]);
        row.Children.Add(add);
        container.Children.Add(row);
        return container;
    }

    private async Task EditTagsDialogAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        var (current, _) = await _agent.CallAsync(TagMethods.For, IpcJson.Element(new TagRequest { Paths = [.. paths] }, IpcJson.Default.TagRequest), IpcJson.Default.FolderTagsReply);
        var existing = paths.Count == 1 && current is not null && current.Items.TryGetValue(paths[0], out var list) ? list : [];
        var selected = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);

        var body = Ui.V(Space3);
        var input = new TextBox
        {
            Header = "输入标签（多个用逗号分隔）",
            PlaceholderText = "例如：重要, 合同, 待审",
            Text = string.Join(", ", existing),
        };
        body.Children.Add(input);

        if (_tagSummary.Count > 0)
        {
            body.Children.Add(_ui.Caption("常用标签（点击添加或取消）"));
            var wrap = Ui.V(Space1);
            var line = Ui.H(Space1);
            foreach (var item in _tagSummary.Take(16))
            {
                var tag = item.Tag;
                var button = new ToggleButton
                {
                    Content = $"{tag} ({item.Count})",
                    IsChecked = selected.Contains(tag),
                    CornerRadius = RadiusSmall,
                    Padding = new Thickness(Space2, 4, Space2, 4),
                    FontSize = FontCaption,
                };
                button.Click += (_, _) =>
                {
                    var parts = Catalog.NormalizedTags(input.Text).Values.ToList();
                    if (button.IsChecked == true)
                    {
                        if (!parts.Any(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)))
                            parts.Add(tag);
                    }
                    else
                    {
                        parts.RemoveAll(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase));
                    }
                    input.Text = string.Join(", ", parts);
                };
                line.Children.Add(button);
                if (line.Children.Count >= 4)
                {
                    wrap.Children.Add(line);
                    line = Ui.H(Space1);
                }
            }
            if (line.Children.Count > 0)
                wrap.Children.Add(line);
            body.Children.Add(wrap);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = paths.Count == 1 ? $"标签 · {DisplayName(paths[0])}" : $"为 {paths.Count} 个项目设置标签",
            Content = body,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        List<string> wanted;
        try
        {
            wanted = [.. Catalog.NormalizedTags(input.Text).Values];
        }
        catch (GuixuException exception)
        {
            ShowToast(exception.Message, warning: true);
            return;
        }
        var toRemove = existing.Where(old => !wanted.Any(next => string.Equals(next, old, StringComparison.OrdinalIgnoreCase))).ToList();
        await ChangeTagsAsync(paths, wanted, toRemove);
        ShowToast(wanted.Count > 0 ? $"已更新标签：{string.Join("、", wanted)}" : "已清空标签");
    }

    private async Task RenameTagDialogAsync(string oldTag)
    {
        var box = new TextBox { Header = "新标签名称", Text = oldTag };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"重命名标签“{oldTag}”",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var next = box.Text.Trim();
        if (next.Length == 0 || next == oldTag)
            return;
        var (reply, error) = await _agent.CallAsync(TagMethods.Rename, IpcJson.Element(new TagRequest { From = oldTag, To = next }, IpcJson.Default.TagRequest), IpcJson.Default.TagSummaryReply);
        if (reply is null)
        {
            ShowToast(error ?? "重命名标签失败。", warning: true);
            return;
        }
        _tagSummary = reply.Tags;
        if (string.Equals(_activeTag, oldTag, StringComparison.OrdinalIgnoreCase))
            await NavigateAsync(new Location(null, null, next));
        else
        {
            BuildSidebar();
            if (_folder.Length > 0)
                await LoadFolderTagsAsync(_folder);
        }
        ShowToast($"已把标签“{oldTag}”改为“{next}”");
    }

    private async Task DeleteTagAsync(string tag)
    {
        if (!await ConfirmAsync($"删除标签“{tag}”？", "会从所有带这个标签的文件上移除，不改动文件本身。", "删除标签"))
            return;
        var (reply, error) = await _agent.CallAsync(TagMethods.Delete, IpcJson.Element(new TagRequest { Tag = tag }, IpcJson.Default.TagRequest), IpcJson.Default.TagSummaryReply);
        if (reply is null)
        {
            ShowToast(error ?? "删除标签失败。", warning: true);
            return;
        }
        _tagSummary = reply.Tags;
        if (string.Equals(_activeTag, tag, StringComparison.OrdinalIgnoreCase))
            await NavigateAsync(DefaultLocation());
        else
        {
            BuildSidebar();
            if (_folder.Length > 0)
                await LoadFolderTagsAsync(_folder);
        }
        ShowToast($"已删除标签“{tag}”");
    }
}

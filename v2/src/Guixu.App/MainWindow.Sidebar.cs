using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 左侧栏：收藏夹（可固定、取消固定、排序、失效重新定位）、此电脑与懒加载文件夹树、托管库、标签，以及底部的操作时间线与回收区。
/// </summary>
public sealed partial class MainWindow
{
    private List<PlaceDto> _favorites = [];
    private List<LibraryDto> _libraries = [];
    private List<SmartFolderDto> _smartFolders = [];
    private List<TagCountDto> _tagSummary = [];
    private readonly HashSet<string> _expandedTree = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _treeChildren = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _treeLoading = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, (string Name, string Glyph)> _knownPlaces = new(StringComparer.OrdinalIgnoreCase);
    private string? _draggingFavorite;
    private Border? _sidebarAutoItem;

    // ── 收藏夹 ───────────────────────────────────────────────

    private async Task LoadFavoritesAsync()
    {
        var common = Places.Common();
        _knownPlaces = common.ToDictionary(place => Path.TrimEndingDirectorySeparator(place.Path), place => (place.Name, place.Glyph), StringComparer.OrdinalIgnoreCase);
        var (reply, _) = await _agent.CallAsync(PlaceMethods.List, null, IpcJson.Default.PlacesReply);
        if (reply is null)
        {
            _favorites = [.. common.Select(place => new PlaceDto { Path = place.Path })];
            BuildSidebar();
            return;
        }
        if (!reply.Initialized)
        {
            // 首次启动：把系统常用位置放进收藏夹，之后用户可自由删减和调整顺序。
            foreach (var place in common)
                (reply, _) = await _agent.CallAsync(PlaceMethods.Pin, IpcJson.Element(new PlaceRequest { Path = place.Path }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        }
        _favorites = reply?.Items ?? [];
        var moved = _favorites.Count(item => item.Moved);
        if (moved > 0)
            ShowToast($"已自动找回 {moved} 个改名或移动过的收藏夹位置");
        BuildSidebar();
    }

    private async Task PinFavoriteAsync(string path)
    {
        var (reply, error) = await _agent.CallAsync(PlaceMethods.Pin, IpcJson.Element(new PlaceRequest { Path = path }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        if (reply is null)
        {
            ShowToast(error ?? "固定到收藏夹失败。", warning: true);
            return;
        }
        _favorites = reply.Items;
        BuildSidebar();
        ShowToast($"已把“{DisplayName(path)}”固定到收藏夹");
    }

    private async Task UnpinFavoriteAsync(string path)
    {
        var (reply, error) = await _agent.CallAsync(PlaceMethods.Unpin, IpcJson.Element(new PlaceRequest { Path = path }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        if (reply is null)
        {
            ShowToast(error ?? "取消固定失败。", warning: true);
            return;
        }
        _favorites = reply.Items;
        BuildSidebar();
        ShowToast($"已从收藏夹移除“{DisplayName(path)}”");
    }

    private async Task MoveFavoriteAsync(string path, int index)
    {
        var (reply, error) = await _agent.CallAsync(PlaceMethods.Move, IpcJson.Element(new PlaceRequest { Path = path, Index = index }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        if (reply is null)
        {
            ShowToast(error ?? "调整收藏夹顺序失败。", warning: true);
            return;
        }
        _favorites = reply.Items;
        BuildSidebar();
    }

    private async Task RelocateFavoriteAsync(string missingPath)
    {
        var box = new TextBox { Header = "新的文件夹路径", Text = Path.GetDirectoryName(missingPath) ?? "", PlaceholderText = @"例如 D:\工作资料" };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"重新定位“{DisplayName(missingPath)}”",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var target = Environment.ExpandEnvironmentVariables(box.Text.Trim().Trim('"'));
        if (target.Length == 0)
            return;
        var (reply, error) = await _agent.CallAsync(PlaceMethods.Relocate, IpcJson.Element(new PlaceRequest { Path = missingPath, NewPath = target }, IpcJson.Default.PlaceRequest), IpcJson.Default.PlacesReply);
        if (reply is null)
        {
            ShowToast(error ?? "重新定位失败。", warning: true);
            return;
        }
        _favorites = reply.Items;
        BuildSidebar();
        ShowToast($"已重新定位到“{DisplayName(target)}”");
    }

    private bool IsFavorite(string path) => _favorites.Any(item => Same(item.Path, path));

    private (string Name, string Glyph) FavoritePresentation(string path)
    {
        var key = Path.TrimEndingDirectorySeparator(path);
        return _knownPlaces.TryGetValue(key, out var known) ? known : (DisplayName(path), Glyph.Pin);
    }

    // ── 文件夹树 ─────────────────────────────────────────────

    private async Task ToggleTreeNodeAsync(string path)
    {
        var key = TreeKey(path);
        if (_expandedTree.Remove(key))
        {
            BuildSidebar();
            return;
        }
        _expandedTree.Add(key);
        if (!_treeChildren.ContainsKey(key) && _treeLoading.Add(key))
        {
            BuildSidebar();
            var children = await Task.Run(() => ReadSubfolders(path));
            _treeLoading.Remove(key);
            _treeChildren[key] = children;
        }
        BuildSidebar();
    }

    private List<string> ReadSubfolders(string folder)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = _showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            };
            var dirs = new DirectoryInfo(folder).EnumerateDirectories("*", options)
                .Where(dir => !dir.Name.StartsWith(".guixu-", StringComparison.OrdinalIgnoreCase))
                .Select(dir => dir.FullName)
                .ToList();
            dirs.Sort((left, right) => Format.Natural(Path.GetFileName(left), Path.GetFileName(right)));
            return dirs;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string TreeKey(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        return path.Length > root.Length ? path.TrimEnd('\\') : path;
    }

    // ── 托管库列表 ───────────────────────────────────────────

    private async Task LoadLibrariesAsync()
    {
        var (reply, _) = await _agent.CallAsync(OrganizeMethods.Libraries, null, IpcJson.Default.LibrariesReply);
        _libraries = reply?.Libraries ?? [];
        BuildSidebar();
    }

    // ── 智能文件夹 ───────────────────────────────────────────

    private async Task LoadSmartFoldersAsync()
    {
        var (reply, _) = await _agent.CallAsync(SmartMethods.List, null, IpcJson.Default.SmartFoldersReply);
        _smartFolders = reply?.Items ?? [];
        BuildSidebar();
    }

    private async Task SaveCurrentSearchAsSmartFolderAsync()
    {
        var query = _current?.Query;
        if (string.IsNullOrWhiteSpace(query))
            return;
        var nameBox = new TextBox { Header = "智能文件夹名称", Text = query, PlaceholderText = "例如：最近 7 天的 PDF" };
        var queryBox = new TextBox { Header = "搜索条件", Text = query };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "保存为智能文件夹",
            Content = Ui.V(Space2, nameBox, queryBox),
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var (reply, err) = await _agent.CallAsync(SmartMethods.Save,
            IpcJson.Element(new SmartFolderDto { Name = nameBox.Text.Trim(), Query = queryBox.Text.Trim(), ScopeFolder = _current?.SearchScope }, IpcJson.Default.SmartFolderDto),
            IpcJson.Default.SmartFoldersReply);
        if (reply is null)
        {
            ShowToast(err ?? "保存智能文件夹失败。", warning: true);
            return;
        }
        _smartFolders = reply.Items;
        BuildSidebar();
        ShowToast($"已保存智能文件夹“{nameBox.Text.Trim()}”");
    }

    private MenuFlyout SmartFolderContextMenu(SmartFolderDto smart)
    {
        var menu = new MenuFlyout();
        var openTab = new MenuFlyoutItem { Text = "在新标签页中打开", Icon = new FontIcon { Glyph = Glyph.Add } };
        openTab.Click += async (_, _) => await NewTabAsync(new Location(null, smart.Query, SearchScope: smart.ScopeFolder));
        menu.Items.Add(openTab);
        var openWin = new MenuFlyoutItem { Text = "在新窗口中打开", Icon = new FontIcon { Glyph = Glyph.NewWindow } };
        openWin.Click += async (_, _) => await OpenNewWindowAsync(new Location(null, smart.Query, SearchScope: smart.ScopeFolder));
        menu.Items.Add(openWin);
        var remove = new MenuFlyoutItem { Text = "删除智能文件夹", Icon = new FontIcon { Glyph = Glyph.Delete } };
        remove.Click += async (_, _) =>
        {
            var (reply, _) = await _agent.CallAsync(SmartMethods.Delete,
                IpcJson.Element(new PathRequest { Path = smart.Id }, IpcJson.Default.PathRequest),
                IpcJson.Default.SmartFoldersReply);
            if (reply is not null)
            {
                _smartFolders = reply.Items;
                BuildSidebar();
                ShowToast($"已移除智能文件夹“{smart.Name}”");
            }
        };
        menu.Items.Add(remove);
        return menu;
    }

    // ── 侧栏绘制 ─────────────────────────────────────────────

    private void BuildSidebar()
    {
        var p = _ui.P;
        SidebarTop.Children.Clear();
        SidebarBottom.Children.Clear();

        // 1. 收藏夹
        SidebarTop.Children.Add(_ui.SidebarHeading("收藏夹"));
        for (var i = 0; i < _favorites.Count; i++)
        {
            var index = i;
            var favorite = _favorites[i];
            var (name, glyph) = FavoritePresentation(favorite.Path);
            var selected = _page.Length == 0 && _folder.Length > 0 && Same(_folder, favorite.Path);
            UIElement? trailing = favorite.Missing ? _ui.Caption("已失效", p.Warning) : null;
            if (!favorite.Missing && name == "下载")
            {
                // 侧栏“下载”旁的一键“整理”按钮（对照设计稿与规划）。
                var quick = new Button
                {
                    Content = Ui.H(3, _ui.Icon(Glyph.Wand, 11, p.Accent), _ui.Text("整理", 11, p.Accent)),
                    Background = Ui.Brush(Ui.Tint(p.Accent, 0x20)),
                    BorderThickness = new Thickness(0),
                    CornerRadius = RadiusSmall,
                    Padding = new Thickness(6, 2, 6, 2),
                    MinHeight = 22,
                };
                ToolTipService.SetToolTip(quick, "一键按分流规则整理下载文件夹");
                quick.Click += async (_, _) => await OneClickOrganizeDownloadsAsync();
                trailing = quick;
            }
            var item = _ui.SidebarItem(glyph, name, selected, iconColor: favorite.Missing ? p.TextTertiary : (Color?)null, trailing: trailing);
            if (favorite.Missing)
                item.Opacity = 0.65;
            ToolTipService.SetToolTip(item, favorite.Missing ? $"{favorite.Path}（路径已失效，点击或右键重新定位）" : favorite.Path);
            var visual = Clickable(item,
                favorite.Missing ? () => RelocateFavoriteAsync(favorite.Path) : () => NavigateAsync(new Location(favorite.Path, null)),
                favorite.Missing ? null : favorite.Path,
                favorite.Missing ? null : new Location(favorite.Path, null));
            // 支持拖动收藏项调整顺序。
            visual.CanDrag = true;
            visual.DragStarting += (_, args) =>
            {
                _draggingFavorite = favorite.Path;
                args.Data.RequestedOperation = DataPackageOperation.Move;
                args.Data.SetText(favorite.Path);
            };
            visual.DragOver += (_, args) =>
            {
                if (_draggingFavorite is not null && !Same(_draggingFavorite, favorite.Path))
                {
                    args.AcceptedOperation = DataPackageOperation.Move;
                    args.DragUIOverride.Caption = "调整顺序";
                    args.Handled = true;
                }
            };
            visual.Drop += async (_, args) =>
            {
                if (_draggingFavorite is { } source && !Same(source, favorite.Path))
                {
                    args.Handled = true;
                    _draggingFavorite = null;
                    await MoveFavoriteAsync(source, index);
                }
            };
            visual.RightTapped += async (_, args) =>
            {
                args.Handled = true;
                if (!favorite.Missing && Down(Windows.System.VirtualKey.Shift))
                {
                    await ShowNativeContextMenuAsync([favorite.Path], null, refreshDual: false);
                    return;
                }
                FavoriteContextMenu(favorite, index).ShowAt(visual, args.GetPosition(visual));
            };
            SidebarTop.Children.Add(visual);
        }

        // 2. 此电脑 + 文件夹树
        SidebarTop.Children.Add(_ui.SidebarHeading("此电脑"));
        foreach (var drive in _drives)
        {
            var key = TreeKey(drive.Path);
            var expanded = _expandedTree.Contains(key);
            var used = drive.Total > 0 ? 1 - (double)drive.Free / drive.Total : 0;
            var selected = _page.Length == 0 && _folder.Length > 0 && Same(_folder, drive.Path);
            var chevron = TreeChevron(expanded, () => ToggleTreeNodeAsync(drive.Path));
            var item = new Border
            {
                Padding = new Thickness(Space1, Space1, Space2, Space2),
                CornerRadius = RadiusSmall,
                Background = selected ? Ui.Brush(p.AccentSubtle) : Transparent,
                Child = Ui.V(Space1,
                    Ui.Columns("20,20,*,auto", Space1, chevron, _ui.Icon(Glyph.Drive, 15, selected ? p.Accent : (Color?)null), _ui.Text(drive.Name, bold: selected), _ui.Caption($"剩余 {Format.Size(drive.Free)}")),
                    _ui.Meter(used, used > 0.9 ? p.Danger : p.Accent)),
            };
            var visual = Clickable(item, () => NavigateAsync(new Location(drive.Path, null)), drive.Path, new Location(drive.Path, null));
            visual.RightTapped += async (_, args) =>
            {
                args.Handled = true;
                if (Down(Windows.System.VirtualKey.Shift))
                {
                    await ShowNativeContextMenuAsync([drive.Path], null, refreshDual: false);
                    return;
                }
                FolderTreeContextMenu(drive.Path).ShowAt(visual, args.GetPosition(visual));
            };
            SidebarTop.Children.Add(visual);
            if (expanded)
                RenderTreeChildren(drive.Path, 1);
        }

        // 3. 托管库（已有时显示，拖放文件到上面可直接打开整理预览）
        if (_libraries.Count > 0)
        {
            SidebarTop.Children.Add(_ui.SidebarHeading("托管库"));
            var tones = new[] { p.Document, p.Sheet, p.Image, p.Code, p.Slides, p.Archive };
            for (var i = 0; i < _libraries.Count; i++)
            {
                var library = _libraries[i];
                var selected = _page.Length == 0 && _folder.Length > 0 && Same(_folder, library.Path);
                var item = _ui.SidebarItem(Glyph.Library, library.Name, selected, iconColor: tones[i % tones.Length]);
                ToolTipService.SetToolTip(item, $"{library.Path}（{library.Standard}；可拖入文件按规则整理）");
                var visual = Clickable(item, () => NavigateAsync(new Location(library.Path, null)), null, new Location(library.Path, null));
                visual.RightTapped += async (_, args) =>
                {
                    args.Handled = true;
                    if (Down(Windows.System.VirtualKey.Shift))
                    {
                        await ShowNativeContextMenuAsync([library.Path], null, refreshDual: false);
                        return;
                    }
                    LibraryContextMenu(library).ShowAt(visual, args.GetPosition(visual));
                };
                AttachLibraryDropTarget(visual, library);
                SidebarTop.Children.Add(visual);
            }
        }

        // 4. 智能文件夹
        if (_smartFolders.Count > 0)
        {
            SidebarTop.Children.Add(_ui.SidebarHeading("智能文件夹"));
            foreach (var smart in _smartFolders)
            {
                var sf = smart;
                var selected = _page.Length == 0 && string.Equals(_current?.Query, sf.Query, StringComparison.OrdinalIgnoreCase);
                var item = _ui.SidebarItem(Glyph.Star, sf.Name, selected, iconColor: p.Accent);
                ToolTipService.SetToolTip(item, $"搜索条件：{sf.Query}");
                var loc = new Location(null, sf.Query, SearchScope: sf.ScopeFolder);
                var visual = Clickable(item, () => NavigateAsync(loc), null, loc);
                visual.RightTapped += (_, args) =>
                {
                    args.Handled = true;
                    SmartFolderContextMenu(sf).ShowAt(visual, args.GetPosition(visual));
                };
                SidebarTop.Children.Add(visual);
            }
        }

        // 5. 标签
        if (_tagSummary.Count > 0)
        {
            SidebarTop.Children.Add(_ui.SidebarHeading("标签"));
            foreach (var tag in _tagSummary)
            {
                var selected = _page.Length == 0 && string.Equals(_activeTag, tag.Tag, StringComparison.OrdinalIgnoreCase);
                var item = _ui.SidebarItem(Glyph.Tag, tag.Tag, selected, trailing: _ui.Caption(tag.Count.ToString()));
                var visual = Clickable(item, () => NavigateAsync(new Location(null, null, tag.Tag)), null, new Location(null, null, tag.Tag));
                visual.RightTapped += (_, args) =>
                {
                    args.Handled = true;
                    TagContextMenu(tag.Tag).ShowAt(visual, args.GetPosition(visual));
                };
                SidebarTop.Children.Add(visual);
            }
        }

        var pending = _autoStatus?.PendingSuggestions ?? 0;
        var autoItem = Clickable(
            _ui.SidebarItem(Glyph.Automation, "自动化", _page == "automation", badge: pending > 0 ? pending.ToString() : null),
            async () =>
            {
                await ShowPageAsync("automation");
                OnOnboardingAutomationOpened();
            });
        _sidebarAutoItem = autoItem;
        ToolTipService.SetToolTip(autoItem, "建议中心、下载监测与分流规则；也可把文件拖到这里按分流规则自动分类");
        AttachAutoClassifyDropTarget(autoItem);
        SidebarBottom.Children.Add(autoItem);
        SidebarBottom.Children.Add(Clickable(_ui.SidebarItem(Glyph.Drive, "工具与分析", _page == "tools"), () => ShowPageAsync("tools")));
        SidebarBottom.Children.Add(Clickable(_ui.SidebarItem(Glyph.History, "时间线", _page == "timeline"), () => ShowPageAsync("timeline")));
        var recycleSize = _recycleBytes > 0 ? _ui.Caption(Format.Size(_recycleBytes)) : null;
        SidebarBottom.Children.Add(Clickable(_ui.SidebarItem(Glyph.Recycle, "回收区", _page == "recycle", trailing: recycleSize), () => ShowPageAsync("recycle")));
        SidebarBottom.Children.Add(Clickable(_ui.SidebarItem(Glyph.Settings, "设置", _page == "settings"), () => ShowPageAsync("settings")));
    }

    private void AttachAutoClassifyDropTarget(FrameworkElement element)
    {
        element.AllowDrop = true;
        element.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = "按分流规则自动分类";
            e.DragUIOverride.IsCaptionVisible = true;
        };
        element.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            List<string> paths = [];
            var deferral = e.GetDeferral();
            try
            {
                paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(item => item.Path).Where(path => path.Length > 0)];
            }
            catch (Exception)
            {
            }
            finally
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                deferral.Complete();
            }
            if (paths.Count > 0)
                await HandleDropAutoClassifyAsync(paths);
        };
    }

    private void RenderTreeChildren(string parent, int depth)
    {
        if (depth > 8)
            return;
        var p = _ui.P;
        var key = TreeKey(parent);
        if (_treeLoading.Contains(key))
        {
            var loading = _ui.Caption("正在读取…", p.TextTertiary);
            loading.Margin = new Thickness(Space2 + depth * 14, 2, 0, 2);
            SidebarTop.Children.Add(loading);
            return;
        }
        if (!_treeChildren.TryGetValue(key, out var children) || children.Count == 0)
            return;
        const int cap = 120;
        foreach (var child in children.Take(cap))
        {
            var childKey = TreeKey(child);
            var expanded = _expandedTree.Contains(childKey);
            var selected = _page.Length == 0 && _folder.Length > 0 && Same(_folder, child);
            var chevron = TreeChevron(expanded, () => ToggleTreeNodeAsync(child));
            var row = new Border
            {
                Height = 28,
                CornerRadius = RadiusSmall,
                Padding = new Thickness(Space1 + depth * 14, 0, Space2, 0),
                Background = selected ? Ui.Brush(p.AccentSubtle) : Transparent,
                Child = Ui.Columns("18,18,*", Space1, chevron, _ui.Icon(Glyph.Folder, 14, selected ? p.Accent : p.Warning), _ui.Text(DisplayName(child), FontCaption, bold: selected)),
            };
            ToolTipService.SetToolTip(row, child);
            var visual = Clickable(row, () => NavigateAsync(new Location(child, null)), child, new Location(child, null));
            visual.RightTapped += async (_, args) =>
            {
                args.Handled = true;
                if (Down(Windows.System.VirtualKey.Shift))
                {
                    await ShowNativeContextMenuAsync([child], null, refreshDual: false);
                    return;
                }
                FolderTreeContextMenu(child).ShowAt(visual, args.GetPosition(visual));
            };
            SidebarTop.Children.Add(visual);
            if (expanded)
                RenderTreeChildren(child, depth + 1);
        }
        if (children.Count > cap)
        {
            var more = _ui.Caption($"还有 {children.Count - cap} 个子文件夹…", p.TextTertiary);
            more.Margin = new Thickness(Space2 + depth * 14, 2, 0, 2);
            SidebarTop.Children.Add(more);
        }
    }

    private Button TreeChevron(bool expanded, Func<Task> toggle)
    {
        var button = new Button
        {
            Content = _ui.Icon(expanded ? Glyph.ChevronDown : Glyph.ChevronRight, 10, _ui.P.TextTertiary),
            Background = Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2),
            MinWidth = 18,
            MinHeight = 18,
            CornerRadius = RadiusSmall,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += async (_, _) => await toggle();
        return button;
    }

    private MenuFlyout FavoriteContextMenu(PlaceDto favorite, int index)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        if (favorite.Missing)
        {
            Add("重新定位…", Glyph.Folder, () => RelocateFavoriteAsync(favorite.Path));
        }
        else
        {
            Add("在新标签页中打开", Glyph.Add, () => NewTabAsync(new Location(favorite.Path, null)));
            Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(new Location(favorite.Path, null)));
            Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(favorite.Path));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("上移", Glyph.Up, () => MoveFavoriteAsync(favorite.Path, index - 1), index > 0);
        Add("下移", Glyph.ChevronDown, () => MoveFavoriteAsync(favorite.Path, index + 1), index < _favorites.Count - 1);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("取消固定", Glyph.Cancel, () => UnpinFavoriteAsync(favorite.Path));
        if (!favorite.Missing)
            AppendFolderShellMenuItems(menu, favorite.Path);
        return menu;
    }

    private MenuFlyout FolderTreeContextMenu(string folder)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        Add("在新标签页中打开", Glyph.Add, () => NewTabAsync(new Location(folder, null)));
        Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(new Location(folder, null)));
        if (IsFavorite(folder))
            Add("从收藏夹移除", Glyph.Cancel, () => UnpinFavoriteAsync(folder));
        else
            Add("固定到收藏夹", Glyph.Pin, () => PinFavoriteAsync(folder));
        Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(folder));
        AppendFolderShellMenuItems(menu, folder);
        return menu;
    }

    private MenuFlyout LibraryContextMenu(LibraryDto library)
    {
        var menu = new MenuFlyout();
        var openTab = new MenuFlyoutItem { Text = "在新标签页中打开", Icon = new FontIcon { Glyph = Glyph.Add } };
        openTab.Click += async (_, _) => await NewTabAsync(new Location(library.Path, null));
        menu.Items.Add(openTab);
        var openWin = new MenuFlyoutItem { Text = "在新窗口中打开", Icon = new FontIcon { Glyph = Glyph.NewWindow } };
        openWin.Click += async (_, _) => await OpenNewWindowAsync(new Location(library.Path, null));
        menu.Items.Add(openWin);
        AppendFolderShellMenuItems(menu, library.Path);
        return menu;
    }

    private MenuFlyout TagContextMenu(string tag)
    {
        var menu = new MenuFlyout();
        var openTab = new MenuFlyoutItem { Text = "在新标签页中打开", Icon = new FontIcon { Glyph = Glyph.Add } };
        openTab.Click += async (_, _) => await NewTabAsync(new Location(null, null, tag));
        menu.Items.Add(openTab);
        var openWin = new MenuFlyoutItem { Text = "在新窗口中打开", Icon = new FontIcon { Glyph = Glyph.NewWindow } };
        openWin.Click += async (_, _) => await OpenNewWindowAsync(new Location(null, null, tag));
        menu.Items.Add(openWin);
        var rename = new MenuFlyoutItem { Text = "重命名标签…", Icon = new FontIcon { Glyph = Glyph.Rename } };
        rename.Click += async (_, _) => await RenameTagDialogAsync(tag);
        menu.Items.Add(rename);
        var remove = new MenuFlyoutItem { Text = "删除标签", Icon = new FontIcon { Glyph = Glyph.Delete } };
        remove.Click += async (_, _) => await DeleteTagAsync(tag);
        menu.Items.Add(remove);
        return menu;
    }

    private void AttachLibraryDropTarget(FrameworkElement element, LibraryDto library)
    {
        element.AllowDrop = true;
        element.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = $"按“{library.Name}”规则整理";
            e.DragUIOverride.IsCaptionVisible = true;
        };
        element.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            List<string> paths = [];
            var deferral = e.GetDeferral();
            try
            {
                paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(item => item.Path).Where(path => path.Length > 0)];
            }
            catch (Exception)
            {
            }
            finally
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                deferral.Complete();
            }
            if (paths.Count > 0)
                await OpenOrganizeToTargetAsync(paths, library.Id);
        };
    }

    /// <summary>侧栏项：悬停变底色，点击执行，中键新标签打开；给了路径的还能接收拖放。</summary>
    private Border Clickable(Border visual, Func<Task> action, string? dropTarget = null, Location? middleTab = null)
    {
        var resting = visual.Background;
        var idle = resting is SolidColorBrush { Color.A: 0 } || resting is null;
        visual.PointerEntered += (_, _) =>
        {
            if (idle)
                visual.Background = Ui.Brush(_ui.P.Hover);
        };
        visual.PointerExited += (_, _) => visual.Background = resting;
        visual.Tapped += async (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && HasAncestor<Button>(source, visual))
                return;
            await action();
        };
        if (middleTab is not null)
        {
            visual.PointerPressed += async (_, e) =>
            {
                if (e.GetCurrentPoint(visual).Properties.IsMiddleButtonPressed)
                {
                    e.Handled = true;
                    await NewTabAsync(middleTab);
                }
            };
        }
        if (dropTarget is not null)
            AttachDropTarget(visual, dropTarget);
        return visual;
    }

    /// <summary>多窗口切换焦点时，仅在数据确实有变化时重建一次侧栏，避免无意义的滚动条跳动。</summary>
    private async Task SyncCrossWindowSidebarAsync()
    {
        if (_closed)
            return;
        var changed = false;
        var (favReply, _) = await _agent.CallAsync(PlaceMethods.List, null, IpcJson.Default.PlacesReply);
        if (_closed)
            return;
        if (favReply is not null)
        {
            var nextFav = favReply.Items;
            if (!nextFav.Select(x => (x.Path, x.Missing)).SequenceEqual(_favorites.Select(x => (x.Path, x.Missing))))
            {
                _favorites = nextFav;
                changed = true;
            }
        }
        var (libReply, _) = await _agent.CallAsync(OrganizeMethods.Libraries, null, IpcJson.Default.LibrariesReply);
        if (_closed)
            return;
        if (libReply is not null)
        {
            var nextLib = libReply.Libraries;
            if (!nextLib.Select(x => (x.Id, x.Name, x.Path)).SequenceEqual(_libraries.Select(x => (x.Id, x.Name, x.Path))))
            {
                _libraries = nextLib;
                changed = true;
            }
        }
        var (smartReply, _) = await _agent.CallAsync(SmartMethods.List, null, IpcJson.Default.SmartFoldersReply);
        if (_closed)
            return;
        if (smartReply is not null)
        {
            var nextSmart = smartReply.Items;
            if (!nextSmart.Select(x => (x.Id, x.Name, x.Query, x.ScopeFolder)).SequenceEqual(_smartFolders.Select(x => (x.Id, x.Name, x.Query, x.ScopeFolder))))
            {
                _smartFolders = nextSmart;
                changed = true;
            }
        }
        var (tagReply, _) = await _agent.CallAsync(TagMethods.Summary, null, IpcJson.Default.TagSummaryReply);
        if (_closed)
            return;
        if (tagReply is not null)
        {
            var nextTags = tagReply.Tags;
            if (!nextTags.Select(x => (x.Tag, x.Count)).SequenceEqual(_tagSummary.Select(x => (x.Tag, x.Count))))
            {
                _tagSummary = nextTags;
                changed = true;
            }
        }
        var (recycleReply, _) = await _agent.CallAsync(OpMethods.RecycleList, null, IpcJson.Default.RecycleReply);
        if (_closed)
            return;
        var nextBytes = recycleReply?.TotalSize ?? -1;
        if (nextBytes != _recycleBytes)
        {
            _recycleBytes = nextBytes;
            changed = true;
        }
        if (changed && !_closed)
            BuildSidebar();
    }
}

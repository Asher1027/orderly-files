using System.Diagnostics;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 完整资源管理器级右键菜单与系统外壳操作（主列表、双栏右栏、侧栏共用）：
/// 打开方式（推荐应用 + 选择其他应用）、PowerShell 与终端适配、原生属性、ZIP 压缩/解压、
/// 快捷方式、设为壁纸、系统共享、排序/查看/撤销，以及 Shift+右键 / 显示更多选项的 Windows 原生菜单。
/// </summary>
public sealed partial class MainWindow
{
    private TerminalAvailability? _terminalAvailability;

    private nint MainHwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private TerminalAvailability TerminalAvail => _terminalAvailability ??= TerminalSpecs.Detect();

    private TerminalKind PreferredTerminalKind => TerminalSpecs.ParseKind(_autoStatus?.Settings.PreferredTerminal);

    // ── 右键入口（主列表 / 键盘菜单键） ───────────────────────

    private async void HandleMainListRightTapped(RightTappedRoutedEventArgs e)
    {
        var entry = (e.OriginalSource as FrameworkElement)?.DataContext as Entry;
        if (entry is null)
            FileList.SelectedItems.Clear();
        else if (!FileList.SelectedItems.Contains(entry))
            SelectPaths([entry.Path]);
        e.Handled = true;

        var selected = Selected();
        if (Down(VirtualKey.Shift))
        {
            await ShowNativeContextMenuAsync(
                selected.Count > 0 ? [.. selected.Select(i => i.Path)] : null,
                selected.Count == 0 ? _folder : null,
                refreshDual: false);
            return;
        }

        var menu = selected.Count > 0
            ? BuildItemContextMenu(selected, _folder, isDualPane: false, isSearchOrTagView: _folder.Length == 0)
            : BuildBackgroundContextMenu(_folder, isDualPane: false);
        menu.ShowAt(FileList, e.GetPosition(FileList));
    }

    private void ShowKeyboardContextMenu(bool isDualPane)
    {
        var list = isDualPane ? _dualListView : FileList;
        if (list is null)
            return;
        var selected = isDualPane ? DualSelected() : Selected();
        var folder = isDualPane ? _dualFolder : _folder;
        var menu = selected.Count > 0
            ? BuildItemContextMenu(selected, folder, isDualPane, isSearchOrTagView: !isDualPane && _folder.Length == 0)
            : BuildBackgroundContextMenu(folder, isDualPane);
        var anchor = selected.FirstOrDefault() is { } first && list.ContainerFromItem(first) is FrameworkElement container
            ? container
            : (FrameworkElement)list;
        menu.ShowAt(anchor);
    }

    internal MenuFlyout BuildContextMenuForTest(bool onItems) =>
        onItems
            ? BuildItemContextMenu(Selected(), _folder, isDualPane: false, isSearchOrTagView: _folder.Length == 0)
            : BuildBackgroundContextMenu(_folder, isDualPane: false);

    internal MenuFlyout BuildDualContextMenuForTest(bool onItems) =>
        onItems
            ? BuildItemContextMenu(DualSelected(), _dualFolder, isDualPane: true, isSearchOrTagView: false)
            : BuildBackgroundContextMenu(_dualFolder, isDualPane: true);

    // ── 菜单构建：选中项（文件 / 文件夹 / 多选） ──────────────

    private MenuFlyout BuildItemContextMenu(IReadOnlyList<Entry> selected, string currentFolder, bool isDualPane, bool isSearchOrTagView)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action, string? keys = null, bool enabled = true)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph },
                KeyboardAcceleratorTextOverride = keys ?? "",
                IsEnabled = enabled,
            };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        void Separator() => menu.Items.Add(new MenuFlyoutSeparator());

        if (selected.Count == 0)
            return BuildBackgroundContextMenu(currentFolder, isDualPane);

        var paths = selected.Select(entry => entry.Path).ToList();
        var single = selected.Count == 1 ? selected[0] : null;
        var targetFolder = currentFolder.Length > 0 ? currentFolder : (Path.GetDirectoryName(paths[0]) ?? "");

        // 1. 打开、快速预览、打开方式、脚本/提权运行
        if (single is not null)
        {
            Add("打开", Glyph.Open, () => OpenItemFromPaneAsync(single, isDualPane), "Enter");
            Add("快速预览", Glyph.Search, () => OpenQuickPreviewAsync(single), "Space");
            if (single.IsFolder)
            {
                Add("在新标签页中打开", Glyph.Add, () => NewTabAsync(new Location(single.Path, null)));
                Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(new Location(single.Path, null)));
            }
            else
            {
                menu.Items.Add(BuildOpenWithSubMenu(single.Path));
                if (ShellInterop.IsPowerShellScript(single.Path))
                {
                    Add("使用 PowerShell 运行", Glyph.Play, () => RunPowerShellScriptAsync(single.Path, elevated: false));
                    Add("使用 PowerShell (管理员) 运行", Glyph.Shield, () => RunPowerShellScriptAsync(single.Path, elevated: true));
                }
                else if (ShellInterop.CanRunAsAdmin(single.Path))
                {
                    Add("以管理员身份运行", Glyph.Shield, () => RunAsAdminAsync(single.Path));
                }
            }

            if (ShellInterop.IsShortcut(single.Path))
                Add("打开文件所在的位置", Glyph.Locate, () => LocateShortcutTargetAsync(single.Path));
            else if (isSearchOrTagView)
                Add("打开文件所在的位置", Glyph.Locate, () => LocatePathInMainAsync(single.Path));
        }
        else if (selected.Any(e => !e.IsFolder))
        {
            Add("打开", Glyph.Open, () => OpenMultipleFilesAsync(selected), "Enter");
        }

        // 2. PowerShell 与终端适配
        var terminalDir = single is { IsFolder: true } ? single.Path : (Path.GetDirectoryName(paths[0]) ?? targetFolder);
        if (terminalDir.Length > 0 && Directory.Exists(terminalDir))
        {
            if (single is { IsFolder: true })
            {
                Add("在 PowerShell 中打开", Glyph.Terminal, () => OpenTerminalInFolderAsync(terminalDir));
                menu.Items.Add(BuildTerminalSubMenu(terminalDir, "终端与 PowerShell"));
            }
            else
            {
                menu.Items.Add(BuildTerminalSubMenu(terminalDir, "在 PowerShell / 终端中打开所在位置"));
            }
        }

        Separator();

        // 3. 剪贴板、路径、重命名、删除
        Add("剪切", Glyph.Cut, () => ToClipboardAsync(cut: true, selected), "Ctrl+X");
        Add("复制", Glyph.Copy, () => ToClipboardAsync(cut: false, selected), "Ctrl+C");
        Add("复制文件地址", Glyph.Link, () => CopyPathsToClipboardAsync(paths), "Ctrl+Shift+C");
        Add("重命名", Glyph.Rename, () => isDualPane ? BeginDualRenameAsync(single!) : BeginRenameAsync(), "F2", single is not null);
        Add("批量重命名…", Glyph.Edit, () => OpenBatchRenameDrawerAsync(paths), selected.Count > 1 ? "F2" : null);
        Add("删除", Glyph.Delete, () => DeletePathsAsync(paths, isDualPane), "Delete");
        Add("彻底删除…", Glyph.Delete, () => PurgePathsAsync(paths, isDualPane), "Shift+Delete");

        Separator();

        // 4. 压缩与解压（走统一操作引擎，不覆盖且可撤销）
        Add("压缩为 ZIP 文件", Glyph.Archive, () => CompressPathsAsync(paths, targetFolder, isDualPane), enabled: targetFolder.Length > 0);
        if (single is { IsFolder: false } && ShellInterop.IsZipArchive(single.Path))
        {
            var extractName = Files.Stem(single.Name);
            if (string.IsNullOrWhiteSpace(extractName))
                extractName = "解压结果";
            Add($"解压到“{extractName}\\”", Glyph.Archive, () => ExtractZipAsync(single.Path, targetFolder, intoSubfolder: true, isDualPane));
            Add("解压到当前文件夹", Glyph.Archive, () => ExtractZipAsync(single.Path, targetFolder, intoSubfolder: false, isDualPane));
        }

        // 5. 更多文件操作（快捷方式 / 壁纸 / 系统共享）
        var moreFileOps = new MenuFlyoutSubItem { Text = "更多文件操作", Icon = new FontIcon { Glyph = Glyph.More } };
        void AddMore(string text, string glyph, Func<Task> action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += async (_, _) => await action();
            moreFileOps.Items.Add(item);
        }
        AddMore("创建快捷方式", Glyph.Shortcut, () => CreateShortcutsAsync(paths, targetFolder, isDualPane), enabled: targetFolder.Length > 0);
        AddMore("发送到桌面（创建快捷方式）", Glyph.Desktop, () => CreateShortcutsAsync(paths, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), isDualPane: false));
        if (single is { IsFolder: false } && ShellInterop.IsWallpaperImage(single.Path))
            AddMore("设为桌面背景", Glyph.Wallpaper, () => SetWallpaperAsync(single.Path));
        AddMore("共享…", Glyph.Share, () => SharePathsAsync(paths));
        menu.Items.Add(moreFileOps);

        Separator();

        // 6. 归序工作台特色能力
        if (single is { IsFolder: true })
        {
            if (IsFavorite(single.Path))
                Add("从收藏夹移除", Glyph.Cancel, () => UnpinFavoriteAsync(single.Path));
            else
                Add("固定到收藏夹", Glyph.Pin, () => PinFavoriteAsync(single.Path));
            Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(single.Path));
        }
        Add("整理到…", Glyph.Wand, () => OpenOrganizeToTargetAsync(paths));
        Add("按分流规则自动分类", Glyph.Automation, () => HandleDropAutoClassifyAsync(paths));
        Add("编辑标签…", Glyph.Tag, () => EditTagsDialogAsync(paths));
        Add("在资源管理器中显示", Glyph.Folder, () =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{paths[0]}\"") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });

        Separator();

        // 7. 属性与 Windows 原生完整菜单（第三方 Shell 扩展兜底）
        Add("属性", Glyph.Info, () => ShowPropertiesAsync(paths), "Alt+Enter");
        Add("显示更多选项", Glyph.More, () => ShowNativeContextMenuAsync(paths, null, isDualPane), "Shift+右键");
        return menu;
    }

    // ── 菜单构建：目录空白处 ──────────────────────────────────

    private MenuFlyout BuildBackgroundContextMenu(string folder, bool isDualPane)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action, string? keys = null, bool enabled = true)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph },
                KeyboardAcceleratorTextOverride = keys ?? "",
                IsEnabled = enabled,
            };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        void Separator() => menu.Items.Add(new MenuFlyoutSeparator());

        var hasFolder = folder.Length > 0 && Directory.Exists(folder);

        var create = new MenuFlyoutSubItem { Text = "新建", Icon = new FontIcon { Glyph = Glyph.Add }, IsEnabled = hasFolder };
        var source = NewMenuFor(folder, isDualPane);
        var items = source.Items.ToList();
        source.Items.Clear();
        foreach (var item in items)
            create.Items.Add(item);
        menu.Items.Add(create);

        var hasClipboardFiles = ClipboardHasFiles();
        Add("粘贴", Glyph.Paste, () => PasteIntoFolderAsync(folder, isDualPane), "Ctrl+V", hasFolder && hasClipboardFiles);
        Add("粘贴快捷方式", Glyph.Shortcut, () => PasteShortcutsIntoFolderAsync(folder, isDualPane), enabled: hasFolder && hasClipboardFiles);
        Add("撤销", Glyph.Undo, () => UndoAndRefreshPaneAsync(isDualPane), "Ctrl+Z");

        Separator();

        if (hasFolder)
        {
            Add("在 PowerShell 中打开", Glyph.Terminal, () => OpenTerminalInFolderAsync(folder));
            menu.Items.Add(BuildTerminalSubMenu(folder, "终端与 PowerShell"));
            Separator();
        }

        if (!isDualPane)
        {
            var sortSub = new MenuFlyoutSubItem { Text = "排序方式", Icon = new FontIcon { Glyph = Glyph.Sort } };
            foreach (var (key, text) in new[] { ("name", "名称"), ("modified", "修改时间"), ("size", "大小"), ("type", "类型") })
            {
                var radio = new RadioMenuFlyoutItem { Text = text, GroupName = "ctx_sort", IsChecked = _sort == key };
                radio.Click += (_, _) => SortBy(key);
                sortSub.Items.Add(radio);
            }
            sortSub.Items.Add(new MenuFlyoutSeparator());
            var asc = new RadioMenuFlyoutItem { Text = "递增", GroupName = "ctx_dir", IsChecked = !_descending };
            asc.Click += (_, _) => SetSortDirection(descending: false);
            var desc = new RadioMenuFlyoutItem { Text = "递减", GroupName = "ctx_dir", IsChecked = _descending };
            desc.Click += (_, _) => SetSortDirection(descending: true);
            sortSub.Items.Add(asc);
            sortSub.Items.Add(desc);
            menu.Items.Add(sortSub);

            var viewSub = new MenuFlyoutSubItem { Text = "查看", Icon = new FontIcon { Glyph = Glyph.List } };
            var hidden = new ToggleMenuFlyoutItem { Text = "显示隐藏的项目", IsChecked = _showHidden };
            hidden.Click += async (_, _) =>
            {
                _showHidden = hidden.IsChecked;
                await RefreshAsync();
            };
            viewSub.Items.Add(hidden);
            var dualToggle = new ToggleMenuFlyoutItem { Text = "双栏文件视图", IsChecked = _dualPaneOpen };
            dualToggle.Click += async (_, _) => await ToggleDualPaneAsync();
            viewSub.Items.Add(dualToggle);
            menu.Items.Add(viewSub);
        }

        Add("刷新", Glyph.Refresh, () => isDualPane ? LoadDualFolderAsync(folder) : RefreshAsync(), "F5", hasFolder || !isDualPane);
        Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(hasFolder ? new Location(folder, null) : null), "Ctrl+N", hasFolder);

        Separator();

        Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(folder), enabled: hasFolder);
        if (hasFolder)
        {
            if (IsFavorite(folder))
                Add("从收藏夹移除", Glyph.Cancel, () => UnpinFavoriteAsync(folder));
            else
                Add("固定当前文件夹到收藏夹", Glyph.Pin, () => PinFavoriteAsync(folder));
        }
        Add("在资源管理器中打开", Glyph.Folder, () =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        }, enabled: hasFolder);

        Separator();

        Add("属性", Glyph.Info, () => ShowPropertiesAsync([folder]), "Alt+Enter", hasFolder);
        Add("显示更多选项", Glyph.More, () => ShowNativeContextMenuAsync(null, folder, isDualPane), "Shift+右键", hasFolder);
        return menu;
    }

    // ── 子菜单：打开方式 & 终端/PowerShell ────────────────────

    private MenuFlyoutSubItem BuildOpenWithSubMenu(string filePath)
    {
        var sub = new MenuFlyoutSubItem { Text = "打开方式", Icon = new FontIcon { Glyph = Glyph.OpenWith } };
        var apps = ShellInterop.EnumerateOpenWithHandlers(filePath);
        foreach (var app in apps)
        {
            var captured = app;
            var item = new MenuFlyoutItem { Text = captured.DisplayName, Icon = new FontIcon { Glyph = Glyph.App } };
            item.Click += (_, _) =>
            {
                if (ShellInterop.InvokeOpenWithHandler(filePath, captured.HandlerKey) is { } err)
                    ShowToast(err, warning: true);
            };
            sub.Items.Add(item);
        }
        if (apps.Count > 0)
            sub.Items.Add(new MenuFlyoutSeparator());
        var choose = new MenuFlyoutItem { Text = "选择其他应用…", Icon = new FontIcon { Glyph = Glyph.OpenWith } };
        choose.Click += (_, _) => ShellInterop.ShowOpenWithDialog(MainHwnd, filePath);
        sub.Items.Add(choose);
        return sub;
    }

    private MenuFlyoutSubItem BuildTerminalSubMenu(string folder, string title)
    {
        var avail = TerminalAvail;
        var sub = new MenuFlyoutSubItem { Text = title, Icon = new FontIcon { Glyph = Glyph.Terminal } };
        void AddTerm(string text, string glyph, TerminalKind kind, bool elevated = false)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) => await OpenTerminalInFolderAsync(folder, kind, elevated);
            sub.Items.Add(item);
        }

        if (avail.HasPowerShell7)
            AddTerm("在 PowerShell 7 中打开", Glyph.Terminal, TerminalKind.PowerShell7);
        if (avail.HasWindowsPowerShell)
            AddTerm("在 Windows PowerShell 中打开", Glyph.Terminal, TerminalKind.WindowsPowerShell);
        AddTerm("在 PowerShell 中打开 (管理员)", Glyph.Shield, avail.HasPowerShell7 ? TerminalKind.PowerShell7 : TerminalKind.WindowsPowerShell, elevated: true);

        if (avail.HasWindowsTerminal)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            AddTerm("在 Windows Terminal 中打开", Glyph.Terminal, TerminalKind.WindowsTerminal);
            AddTerm("在 Windows Terminal 中打开 (管理员)", Glyph.Shield, TerminalKind.WindowsTerminal, elevated: true);
        }

        sub.Items.Add(new MenuFlyoutSeparator());
        AddTerm("在命令提示符 (CMD) 中打开", Glyph.Terminal, TerminalKind.Cmd);
        AddTerm("在命令提示符 (CMD) 中打开 (管理员)", Glyph.Shield, TerminalKind.Cmd, elevated: true);
        return sub;
    }

    /// <summary>给侧栏（收藏夹、此电脑、文件夹树、托管库）统一补齐 PowerShell、复制路径、属性与原生扩展菜单。</summary>
    private void AppendFolderShellMenuItems(MenuFlyout menu, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;
        void Add(string text, string glyph, Func<Task> action, string? keys = null)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = keys ?? "" };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("在 PowerShell 中打开", Glyph.Terminal, () => OpenTerminalInFolderAsync(folder));
        menu.Items.Add(BuildTerminalSubMenu(folder, "终端与 PowerShell"));
        Add("复制文件地址", Glyph.Link, () => CopyPathsToClipboardAsync([folder]));
        Add("在资源管理器中打开", Glyph.Folder, () =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("属性", Glyph.Info, () => ShowPropertiesAsync([folder]), "Alt+Enter");
        Add("显示更多选项", Glyph.More, () => ShowNativeContextMenuAsync([folder], null, refreshDual: false), "Shift+右键");
    }

    // ── 动作执行 ──────────────────────────────────────────────

    private Task OpenTerminalInFolderAsync(string folder, TerminalKind? kindOverride = null, bool elevated = false)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            ShowToast("目标文件夹不存在。", warning: true);
            return Task.CompletedTask;
        }
        var kind = kindOverride ?? PreferredTerminalKind;
        var spec = TerminalSpecs.BuildOpenFolder(kind, folder, elevated, TerminalAvail);
        if (ShellInterop.LaunchTerminal(spec) is { } err)
            ShowToast(err, warning: true);
        return Task.CompletedTask;
    }

    private Task RunPowerShellScriptAsync(string scriptPath, bool elevated)
    {
        if (!File.Exists(scriptPath))
        {
            ShowToast("脚本文件不存在。", warning: true);
            return Task.CompletedTask;
        }
        var spec = TerminalSpecs.BuildRunPowerShellScript(scriptPath, PreferredTerminalKind, elevated, TerminalAvail);
        if (ShellInterop.LaunchTerminal(spec) is { } err)
            ShowToast(err, warning: true);
        return Task.CompletedTask;
    }

    private Task RunAsAdminAsync(string filePath)
    {
        if (ShellInterop.RunAsAdmin(filePath) is { } err)
            ShowToast(err, warning: true);
        return Task.CompletedTask;
    }

    private Task ShowPropertiesAsync(IReadOnlyList<string> paths)
    {
        if (ShellInterop.ShowProperties(MainHwnd, paths) is { } err)
            ShowToast(err, warning: true);
        return Task.CompletedTask;
    }

    private async Task ShowNativeContextMenuAsync(IReadOnlyList<string>? itemPaths, string? backgroundFolder, bool refreshDual)
    {
        var invoked = ShellInterop.ShowNativeContextMenu(MainHwnd, itemPaths, backgroundFolder);
        if (!invoked)
            return;
        // 第三方扩展（如 7-Zip/Git）可能异步修改文件，稍候刷新列表。
        await Task.Delay(350);
        await RefreshAsync();
        if (refreshDual && _dualPaneOpen && _dualFolder.Length > 0)
            await LoadDualFolderAsync(_dualFolder);
    }

    private Task CopyPathsToClipboardAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return Task.CompletedTask;
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, paths));
        Clipboard.SetContent(package);
        Clipboard.Flush();
        ShowToast(paths.Count == 1 ? "已复制文件地址" : $"已复制 {paths.Count} 个文件地址");
        return Task.CompletedTask;
    }

    private async Task LocateShortcutTargetAsync(string lnkPath)
    {
        var target = ShellInterop.ResolveShortcutTarget(lnkPath);
        if (string.IsNullOrEmpty(target) || !Files.Exists(target))
        {
            ShowToast("无法解析快捷方式的目标位置或目标已不存在。", warning: true);
            return;
        }
        await LocatePathInMainAsync(target);
    }

    private async Task LocatePathInMainAsync(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            if (Directory.Exists(path))
                await NavigateAsync(new Location(path, null));
            return;
        }
        await NavigateAsync(new Location(parent, null));
        SelectPaths([path]);
    }

    private async Task OpenItemFromPaneAsync(Entry entry, bool isDualPane)
    {
        if (isDualPane && entry.IsFolder)
        {
            await LoadDualFolderAsync(entry.Path);
            return;
        }
        await OpenEntryAsync(entry);
    }

    private async Task OpenMultipleFilesAsync(IReadOnlyList<Entry> selected)
    {
        foreach (var file in selected.Where(entry => !entry.IsFolder).Take(20))
            await OpenEntryAsync(file);
    }

    private async Task CompressPathsAsync(IReadOnlyList<string> paths, string targetFolder, bool isDualPane)
    {
        if (paths.Count == 0 || targetFolder.Length == 0)
            return;
        var reply = await RunAsync(OpMethods.Compress, new OpRequest { Paths = [.. paths], Destination = targetFolder }, "正在压缩为 ZIP…");
        if (isDualPane && _dualPaneOpen && _dualFolder.Length > 0)
            await LoadDualFolderAsync(_dualFolder);
        if (!isDualPane && Done(reply) is [var created] && Same(Path.GetDirectoryName(created), _folder))
            SelectPaths([created]);
    }

    private async Task ExtractZipAsync(string archivePath, string targetFolder, bool intoSubfolder, bool isDualPane)
    {
        if (!File.Exists(archivePath) || targetFolder.Length == 0)
            return;
        var reply = await RunAsync(
            OpMethods.Extract,
            new OpRequest { Path = archivePath, Destination = targetFolder, IntoSubfolder = intoSubfolder },
            "正在解压 ZIP…");
        if (isDualPane && _dualPaneOpen && _dualFolder.Length > 0)
            await LoadDualFolderAsync(_dualFolder);
        if (!isDualPane && Done(reply) is { Count: > 0 } created && Same(targetFolder, _folder))
            SelectPaths(created);
    }

    private async Task CreateShortcutsAsync(IReadOnlyList<string> paths, string destinationFolder, bool isDualPane)
    {
        if (paths.Count == 0 || string.IsNullOrWhiteSpace(destinationFolder))
            return;
        var created = new List<string>();
        try
        {
            foreach (var path in paths)
                created.Add(ShellInterop.CreateShortcut(path, destinationFolder));
        }
        catch (Exception ex)
        {
            ShowToast($"创建快捷方式失败：{ex.Message}", warning: true);
            return;
        }
        ShowToast(created.Count == 1 ? $"已创建快捷方式“{Path.GetFileName(created[0])}”" : $"已创建 {created.Count} 个快捷方式");
        if (Same(destinationFolder, _folder))
        {
            await RefreshAsync();
            SelectPaths(created);
        }
        if (isDualPane && _dualPaneOpen && Same(destinationFolder, _dualFolder))
            await LoadDualFolderAsync(_dualFolder);
    }

    private async Task PasteShortcutsIntoFolderAsync(string folder, bool isDualPane)
    {
        if (folder.Length == 0 || !Directory.Exists(folder))
            return;
        var view = Clipboard.GetContent();
        if (!view.Contains(StandardDataFormats.StorageItems))
        {
            ShowToast("剪贴板里没有文件。", warning: true);
            return;
        }
        List<string> paths;
        try
        {
            paths = [.. (await view.GetStorageItemsAsync()).Select(item => item.Path).Where(p => p.Length > 0)];
        }
        catch (Exception ex)
        {
            ShowToast($"读不到剪贴板里的文件：{ex.Message}", warning: true);
            return;
        }
        await CreateShortcutsAsync(paths, folder, isDualPane);
    }

    private Task SetWallpaperAsync(string imagePath)
    {
        if (ShellInterop.SetDesktopWallpaper(imagePath) is { } err)
            ShowToast(err, warning: true);
        else
            ShowToast("已设为桌面背景");
        return Task.CompletedTask;
    }

    private async Task SharePathsAsync(IReadOnlyList<string> paths)
    {
        if (await ShellInterop.ShowShareUiAsync(MainHwnd, paths) is { } err)
            ShowToast(err, warning: true);
    }

    private async Task UndoAndRefreshPaneAsync(bool isDualPane)
    {
        await UndoAsync();
        if (isDualPane && _dualPaneOpen && _dualFolder.Length > 0)
            await LoadDualFolderAsync(_dualFolder);
    }

    private void SetSortDirection(bool descending)
    {
        if (_descending == descending)
            return;
        _descending = descending;
        SyncActiveTab();
        BuildListHeader();
        var selected = SelectedPaths().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = _entries.ToList();
        rows.Sort(Comparer());
        SetEntries(rows);
        Reselect(selected);
    }

    private static bool ClipboardHasFiles()
    {
        try
        {
            return Clipboard.GetContent().Contains(StandardDataFormats.StorageItems);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

using System.Diagnostics;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Storage;
using Windows.System;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>主窗口里的文件操作。每一步都发给后台服务执行，结果显示在列表底部的反馈条上，能撤销的带“撤销”。</summary>
public sealed partial class MainWindow
{
    /// <summary>剪切后还没粘贴的项目，列表里淡显。</summary>
    private readonly HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);
    private Entry? _renaming;
    private DataPackageView? _dragView;
    private List<string>? _dragPaths;

    /// <summary>发一个操作请求，显示结果并刷新列表。失败时返回 null。</summary>
    private async Task<OpReply?> RunAsync(string method, OpRequest args, string busy)
    {
        ShowToast(busy, busy: true);
        var (reply, error) = await _agent.OperateAsync(method, args);
        if (reply is null)
        {
            ShowToast(error ?? "后台服务没有回复。", warning: true);
            return null;
        }
        ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status != "completed");
        await RefreshAsync();
        if (method is OpMethods.Delete or OpMethods.Purge)
            await UpdateRecycleSizeAsync();
        if (method is OpMethods.Delete or OpMethods.Purge or OpMethods.Rename or OpMethods.Move)
            await LoadTagSummaryAsync();
        return reply;
    }

    private static List<string> Done(OpReply? reply) =>
        reply is null ? [] : [.. reply.Items.Where(item => item.Status == OpStatus.Done && item.Target.Length > 0).Select(item => item.Target)];

    private async Task UndoAsync(string? taskId = null, int? itemIndex = null)
    {
        EndRename();
        ShowToast("正在撤销…", busy: true);
        var (reply, error) = await _agent.OperateAsync(OpMethods.Undo, new OpRequest { TaskId = taskId, ItemIndex = itemIndex });
        if (reply is null)
        {
            ShowToast(error ?? "撤销没有完成。", warning: true);
            return;
        }
        ShowToast(reply.Message, warning: reply.Message.Contains("保留"));
        await RefreshAsync();
        await UpdateRecycleSizeAsync();
        await LoadTagSummaryAsync();
        await LoadAutomationStatusAsync();
        if (_page.Length > 0)
            await ShowPageAsync(_page);
    }

    // ── 新建 ─────────────────────────────────────────────────

    private async Task NewFolderAsync()
    {
        if (_folder.Length == 0)
            return;
        var reply = await RunAsync(OpMethods.NewFolder, new OpRequest { Parent = _folder }, "正在新建文件夹…");
        if (Done(reply) is [var created])
            await BeginRenameAsync(created);
    }

    private async Task NewFileAsync(string name)
    {
        if (_folder.Length == 0)
            return;
        var reply = await RunAsync(OpMethods.NewFile, new OpRequest { Parent = _folder, Name = name }, "正在新建文件…");
        if (Done(reply) is [var created])
            await BeginRenameAsync(created);
    }

    /// <summary>“新建”菜单：文件夹、常用文档，以及模板文件夹里其他扩展名的模板。</summary>
    private MenuFlyout NewMenu()
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action, string? accelerator = null)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = accelerator ?? "" };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        Add("文件夹", Glyph.NewFolder, NewFolderAsync, "Ctrl+Shift+N");
        menu.Items.Add(new MenuFlyoutSeparator());
        var builtIn = new (string Text, string Name)[]
        {
            ("文本文档", "新建文本文档.txt"), ("Markdown 文档", "新建 Markdown 文档.md"), ("Word 文档", "新建 Word 文档.docx"),
            ("Excel 工作表", "新建 Excel 工作表.xlsx"), ("PowerPoint 演示文稿", "新建 PowerPoint 演示文稿.pptx"),
        };
        foreach (var (text, name) in builtIn)
            Add(text, FileKinds.Glyph(FileKinds.Of(name, false)), () => NewFileAsync(name));
        // 用户放进模板文件夹的其他类型：按模板的文件名新建。
        var templates = TemplatesFolder;
        var known = builtIn.Select(entry => Path.GetExtension(entry.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(templates))
            {
                foreach (var template in Directory.EnumerateFiles(templates).Where(file => known.Add(Path.GetExtension(file))).Take(20))
                {
                    var name = "新建 " + Path.GetFileName(template);
                    Add(Path.GetFileNameWithoutExtension(template), FileKinds.Glyph(FileKinds.Of(template, false)), () => NewFileAsync(name));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("打开模板文件夹", Glyph.Open, () =>
        {
            Directory.CreateDirectory(templates);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{templates}\"") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });
        return menu;
    }

    /// <summary>模板放在数据目录里；后台服务从同一个位置取模板。</summary>
    private string TemplatesFolder => Path.Combine(
        _options.Data ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Guixu2"), "templates");

    // ── 重命名：输入框盖在那一行的名称上 ─────────────────────

    private async Task BeginRenameAsync(string? path = null)
    {
        var entry = path is null ? Selected().FirstOrDefault() : _entries.FirstOrDefault(item => Same(item.Path, path));
        if (entry is null)
            return;
        if (path is not null)
            SelectPaths([path]);
        FileList.ScrollIntoView(entry);
        await NextFrame();
        _renaming = entry;
        if (!PositionRenameBox())
        {
            _renaming = null;
            return;
        }
        RenameBox.Text = entry.Name;
        RenameBox.Visibility = Visibility.Visible;
        RenameBox.Focus(FocusState.Programmatic);
        // 默认只选中主文件名，改名时不会误删扩展名。
        var stem = entry.IsFolder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length;
        RenameBox.Select(0, stem == 0 ? entry.Name.Length : stem);
    }

    /// <summary>把输入框放到正在改名的那一行上；列表滚动时跟着走，那一行滚出视野就结束改名。</summary>
    private bool PositionRenameBox()
    {
        if (_renaming is null)
            return false;
        if (FileList.ContainerFromItem(_renaming) is not ListViewItem container || container.ActualHeight == 0)
        {
            _ = CommitRenameAsync();
            return false;
        }
        var origin = container.TransformToVisual(Overlay).TransformPoint(new Windows.Foundation.Point(0, 0));
        if (origin.Y < -container.ActualHeight || origin.Y > Overlay.ActualHeight)
        {
            _ = CommitRenameAsync();
            return false;
        }
        const double nameColumn = 12 + 32 + 8;   // 行的左内边距 + 图标列 + 列间距
        Canvas.SetLeft(RenameBox, origin.X + nameColumn - 7);
        Canvas.SetTop(RenameBox, origin.Y + (container.ActualHeight - RenameBox.Height) / 2);
        RenameBox.Width = Math.Max(160, container.ActualWidth - nameColumn - 12 - 90 - 140 - 16 + 7);
        return true;
    }

    private void EndRename()
    {
        _renaming = null;
        RenameBox.Visibility = Visibility.Collapsed;
    }

    private async Task CommitRenameAsync()
    {
        if (_renaming is not { } entry)
            return;
        var name = RenameBox.Text.Trim();
        EndRename();
        if (name.Length == 0 || name == entry.Name)
            return;
        try
        {
            Names.Check(name);
        }
        catch (GuixuException exception)
        {
            ShowToast(exception.Message, warning: true);
            return;
        }
        var reply = await RunAsync(OpMethods.Rename, new OpRequest { Path = entry.Path, Name = name }, "正在重命名…");
        if (Done(reply) is [var renamed])
            SelectPaths([renamed]);
    }

    private async void OnRenameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            FileList.Focus(FocusState.Programmatic);
            await CommitRenameAsync();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            EndRename();
            FileList.Focus(FocusState.Programmatic);
        }
    }

    private async void OnRenameLostFocus(object sender, RoutedEventArgs e) => await CommitRenameAsync();

    // ── 删除 ─────────────────────────────────────────────────

    /// <summary>Delete：移入归序回收区，可以撤销，不用确认。</summary>
    private async Task DeleteSelectionAsync()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0)
            return;
        var index = FileList.SelectedIndex;
        await RunAsync(OpMethods.Delete, new OpRequest { Paths = paths }, paths.Count == 1 ? "正在移入回收区…" : $"正在把 {paths.Count} 个项目移入回收区…");
        // 选中原位置附近的一项，便于连续删除。
        if (_entries.Count > 0 && FileList.SelectedItems.Count == 0)
            FileList.SelectedIndex = Math.Clamp(index, 0, _entries.Count - 1);
        FileList.Focus(FocusState.Programmatic);
    }

    /// <summary>Shift+Delete：彻底删除，不能撤销，先单独确认。</summary>
    private async Task PurgeSelectionAsync()
    {
        var paths = SelectedPaths();
        if (paths.Count == 0)
            return;
        var what = paths.Count == 1 ? $"“{Path.GetFileName(paths[0])}”" : $"这 {paths.Count} 个项目";
        if (!await ConfirmAsync("彻底删除？", $"{what}将被彻底删除，不进回收区，也不能撤销。", "彻底删除"))
            return;
        await RunAsync(OpMethods.Purge, new OpRequest { Paths = paths }, "正在彻底删除…");
        FileList.Focus(FocusState.Programmatic);
    }

    private async Task<bool> ConfirmAsync(string title, string body, string action)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = action,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = Root.ActualTheme,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ── 剪贴板：与资源管理器互通 ─────────────────────────────

    private async Task ToClipboardAsync(bool cut)
    {
        var selected = Selected();
        if (selected.Count == 0)
            return;
        var items = new List<IStorageItem>();
        foreach (var entry in selected)
        {
            try
            {
                items.Add(entry.IsFolder ? await StorageFolder.GetFolderFromPathAsync(entry.Path) : await StorageFile.GetFileFromPathAsync(entry.Path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        if (items.Count == 0)
            return;
        var package = new DataPackage { RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy };
        package.SetStorageItems(items, readOnly: false);
        Clipboard.SetContent(package);
        Clipboard.Flush();
        MarkCut(cut ? selected.Select(entry => entry.Path) : []);
        ShowToast(cut ? $"已剪切 {items.Count} 个项目，到目标文件夹按 Ctrl+V 粘贴" : $"已复制 {items.Count} 个项目");
    }

    private void MarkCut(IEnumerable<string> paths)
    {
        _cutPaths.Clear();
        _cutPaths.UnionWith(paths);
        foreach (var entry in _entries)
            entry.IsCut = _cutPaths.Contains(entry.Path);
    }

    /// <summary>粘贴剪贴板里的文件：资源管理器里剪切的是移动，复制的是复制。重名时保留两者。</summary>
    private async Task PasteAsync()
    {
        if (_folder.Length == 0)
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
            paths = [.. (await view.GetStorageItemsAsync()).Select(item => item.Path).Where(path => path.Length > 0)];
        }
        catch (Exception exception)
        {
            ShowToast("读不到剪贴板里的文件：" + exception.Message, warning: true);
            return;
        }
        if (paths.Count == 0)
            return;
        var move = (view.RequestedOperation & DataPackageOperation.Move) != 0;
        var reply = await RunAsync(move ? OpMethods.Move : OpMethods.Copy, new OpRequest { Paths = paths, Destination = _folder },
            move ? $"正在移动 {paths.Count} 个项目…" : $"正在复制 {paths.Count} 个项目…");
        if (reply is null)
            return;
        if (move)
        {
            // 和资源管理器一样：剪切的内容粘贴一次后就清掉。
            Clipboard.Clear();
            MarkCut([]);
        }
        SelectPaths(Done(reply));
    }

    // ── 拖放 ─────────────────────────────────────────────────

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _ = CommitRenameAsync();
        var paths = e.Items.OfType<Entry>().Select(entry => entry.Path).ToList();
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
        // 延迟提供：只有对方真的要文件时才去解析，拖动一大批文件时起手不卡。
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var items = new List<IStorageItem>();
                foreach (var path in paths)
                    items.Add(Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path));
                request.SetData(items);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private async void OnListDragEnter(object sender, DragEventArgs e) => await CacheDragAsync(e);

    private async void OnRowDragEnter(object sender, DragEventArgs e) => await CacheDragAsync(e);

    /// <summary>拖进来时读一次路径，之后拖动过程中据此判断是移动还是复制。</summary>
    private async Task CacheDragAsync(DragEventArgs e)
    {
        if (ReferenceEquals(e.DataView, _dragView) || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        _dragView = e.DataView;
        _dragPaths = null;
        var deferral = e.GetDeferral();
        try
        {
            _dragPaths = [.. (await e.DataView.GetStorageItemsAsync()).Select(item => item.Path).Where(path => path.Length > 0)];
        }
        catch (Exception)
        {
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// 和资源管理器的习惯一致：同盘拖动是移动，跨盘是复制；按住 Ctrl 复制，按住 Shift 移动。
    /// 拖到自己或自己里面、或者移动到原来所在的文件夹，不接受。
    /// </summary>
    private DataPackageOperation DropOperation(DragEventArgs e, string target)
    {
        if (target.Length == 0 || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return DataPackageOperation.None;
        var paths = ReferenceEquals(e.DataView, _dragView) ? _dragPaths : null;
        return DecideDrop(paths, target, e.Modifiers.HasFlag(DragDropModifiers.Control), e.Modifiers.HasFlag(DragDropModifiers.Shift), e.DataView.RequestedOperation);
    }

    /// <summary>拖放的判断本身，不依赖真实的拖动（自检直接调用）。paths 为空表示还没读到来源路径，这时按复制处理。</summary>
    internal static DataPackageOperation DecideDrop(IReadOnlyList<string>? paths, string target, bool ctrl, bool shift, DataPackageOperation allowed)
    {
        if (paths is not null && paths.Any(path => Same(path, target) || IsInside(target, path)))
            return DataPackageOperation.None;
        var wanted = ctrl ? DataPackageOperation.Copy
            : shift ? DataPackageOperation.Move
            : paths is { Count: > 0 } && paths.All(path => string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                ? DataPackageOperation.Move : DataPackageOperation.Copy;
        if (allowed != DataPackageOperation.None && (allowed & wanted) == 0)
            wanted = (allowed & DataPackageOperation.Copy) != 0 ? DataPackageOperation.Copy : DataPackageOperation.Move;
        if (wanted == DataPackageOperation.Move && paths is { Count: > 0 } && paths.All(path => Same(Path.GetDirectoryName(path), target)))
            return DataPackageOperation.None;
        return wanted;
    }

    private void AcceptDrop(DragEventArgs e, string target)
    {
        var operation = DropOperation(e, target);
        e.AcceptedOperation = operation;
        if (operation == DataPackageOperation.None)
            return;
        e.DragUIOverride.Caption = $"{(operation == DataPackageOperation.Move ? "移动到" : "复制到")} {DisplayName(target)}";
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private void OnListDragOver(object sender, DragEventArgs e) => AcceptDrop(e, _folder);

    private void OnRowDragOver(object sender, DragEventArgs e)
    {
        // 拖到文件夹那一行上：放进这个文件夹。拖到文件行上按放到当前文件夹处理。
        if ((sender as FrameworkElement)?.DataContext is not Entry { IsFolder: true } folder)
            return;
        e.Handled = true;
        AcceptDrop(e, folder.Path);
    }

    private async void OnListDrop(object sender, DragEventArgs e) => await DropAsync(e, _folder);

    private async void OnRowDrop(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Entry { IsFolder: true } folder)
            return;
        e.Handled = true;
        await DropAsync(e, folder.Path);
    }

    private async Task DropAsync(DragEventArgs e, string target)
    {
        var operation = DropOperation(e, target);
        if (operation == DataPackageOperation.None)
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
            // 回报给来源程序的是“复制”：移动由归序自己经后台服务完成，来源程序不能再去删原文件。
            e.AcceptedOperation = DataPackageOperation.Copy;
            deferral.Complete();
        }
        _dragView = null;
        if (paths.Count == 0)
            return;
        var move = operation == DataPackageOperation.Move;
        var reply = await RunAsync(move ? OpMethods.Move : OpMethods.Copy, new OpRequest { Paths = paths, Destination = target },
            $"正在{(move ? "移动" : "复制")} {paths.Count} 个项目到“{DisplayName(target)}”…");
        if (reply is not null && Same(target, _folder))
            SelectPaths(Done(reply));
    }

    /// <summary>侧栏里的文件夹和磁盘也可以接收拖放。</summary>
    private void AttachDropTarget(FrameworkElement element, string target)
    {
        element.AllowDrop = true;
        element.DragEnter += async (_, e) => await CacheDragAsync(e);
        element.DragOver += (_, e) => AcceptDrop(e, target);
        element.Drop += async (_, e) => await DropAsync(e, target);
    }

    // ── 右键菜单 ─────────────────────────────────────────────

    private void OnListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var entry = (e.OriginalSource as FrameworkElement)?.DataContext as Entry;
        if (entry is null)
            FileList.SelectedItems.Clear();
        else if (!FileList.SelectedItems.Contains(entry))
            SelectPaths([entry.Path]);
        e.Handled = true;
        ContextMenu(entry is not null).ShowAt(FileList, e.GetPosition(FileList));
    }

    private MenuFlyout ContextMenu(bool onItems)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action, string? keys = null, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = keys ?? "", IsEnabled = enabled };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        void Separator() => menu.Items.Add(new MenuFlyoutSeparator());
        var selected = Selected();
        if (onItems)
        {
            var paths = selected.Select(entry => entry.Path).ToList();
            if (selected.Count == 1)
            {
                Add("打开", Glyph.Open, () => OpenEntryAsync(selected[0]), "Enter");
                Add("快速预览", Glyph.Search, () => OpenQuickPreviewAsync(selected[0]), "Space");
                if (selected[0].IsFolder)
                {
                    Add("在新标签页中打开", Glyph.Add, () => NewTabAsync(new Location(selected[0].Path, null)));
                    Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(new Location(selected[0].Path, null)));
                    if (IsFavorite(selected[0].Path))
                        Add("从收藏夹移除", Glyph.Cancel, () => UnpinFavoriteAsync(selected[0].Path));
                    else
                        Add("固定到收藏夹", Glyph.Pin, () => PinFavoriteAsync(selected[0].Path));
                    Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(selected[0].Path));
                }
            }
            Add("整理到…", Glyph.Wand, () => OpenOrganizeToTargetAsync(paths));
            Add("按分流规则自动分类", Glyph.Automation, () => HandleDropAutoClassifyAsync(paths));
            Add("编辑标签…", Glyph.Tag, () => EditTagsDialogAsync(paths));
            Add("在资源管理器中显示", Glyph.Folder, () =>
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selected[0].Path}\"") { UseShellExecute = true })?.Dispose();
                return Task.CompletedTask;
            });
            Separator();
            Add("剪切", Glyph.Cut, () => ToClipboardAsync(cut: true), "Ctrl+X");
            Add("复制", Glyph.Copy, () => ToClipboardAsync(cut: false), "Ctrl+C");
            Add("复制路径", Glyph.Link, () =>
            {
                var package = new DataPackage();
                package.SetText(string.Join(Environment.NewLine, selected.Select(entry => entry.Path)));
                Clipboard.SetContent(package);
                ShowToast(selected.Count == 1 ? "已复制路径" : $"已复制 {selected.Count} 个路径");
                return Task.CompletedTask;
            });
            Separator();
            Add("重命名", Glyph.Rename, () => BeginRenameAsync(), "F2", selected.Count == 1);
            Add("批量重命名…", Glyph.Edit, () => OpenBatchRenameDrawerAsync(paths), selected.Count > 1 ? "F2" : null, selected.Count >= 1);
            Add("删除", Glyph.Delete, DeleteSelectionAsync, "Delete");
            Add("彻底删除…", Glyph.Delete, PurgeSelectionAsync, "Shift+Delete");
        }
        else
        {
            var create = new MenuFlyoutSubItem { Text = "新建", Icon = new FontIcon { Glyph = Glyph.Add }, IsEnabled = _folder.Length > 0 };
            var source = NewMenu();
            var items = source.Items.ToList();
            source.Items.Clear();
            foreach (var item in items)
                create.Items.Add(item);
            menu.Items.Add(create);
            Add("粘贴", Glyph.Paste, PasteAsync, "Ctrl+V", _folder.Length > 0);
            Separator();
            Add("整理此文件夹…", Glyph.Wand, () => OpenOrganizeInPlaceAsync(_folder), enabled: _folder.Length > 0);
            if (_folder.Length > 0)
            {
                if (IsFavorite(_folder))
                    Add("从收藏夹移除", Glyph.Cancel, () => UnpinFavoriteAsync(_folder));
                else
                    Add("固定当前文件夹到收藏夹", Glyph.Pin, () => PinFavoriteAsync(_folder));
            }
            Separator();
            Add("刷新", Glyph.Refresh, RefreshAsync, "F5");
            Add("在新窗口中打开", Glyph.NewWindow, () => OpenNewWindowAsync(), "Ctrl+N", enabled: _folder.Length > 0);
            Add("在资源管理器中打开", Glyph.Folder, () =>
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_folder}\"") { UseShellExecute = true })?.Dispose();
                return Task.CompletedTask;
            }, enabled: _folder.Length > 0);
        }
        return menu;
    }

    // ── 反馈条 ───────────────────────────────────────────────

    /// <summary>列表底部的反馈条：结果说明，能撤销的带“撤销”。busy 时显示转圈且不自动消失。</summary>
    private void ShowToast(string message, string? undoTaskId = null, bool warning = false, bool busy = false)
    {
        var p = _ui.P;
        UIElement icon = busy
            ? new ProgressRing { IsActive = true, Width = 16, Height = 16 }
            : _ui.Icon(warning ? Glyph.Warning : Glyph.Accept, 16, warning ? p.Warning : p.Success);
        var text = _ui.Text(message, wrap: true);
        UIElement action = new Border();
        if (undoTaskId is not null)
        {
            var undo = new HyperlinkButton { Content = _ui.Text("撤销", FontBody, p.Accent, bold: true), Padding = new Thickness(Space2, 2, Space2, 2) };
            undo.Click += async (_, _) => await UndoAsync(undoTaskId);
            action = undo;
        }
        ToastSlot.Content = new Border
        {
            Child = Ui.Columns("auto,*,auto", Space3, icon, text, action),
            Background = Ui.Brush(p.SurfaceRaised),
            BorderBrush = Ui.Brush(p.Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = RadiusLarge,
            Padding = new Thickness(Space4, 10, Space3, 10),
            MinWidth = 360,
            MaxWidth = 640,
        };
        _toastTimer.Stop();
        if (!busy)
            _toastTimer.Start();
    }
}

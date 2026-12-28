using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>主窗口的外框：侧栏、导航按钮、工具条、列表表头，以及时间线和回收区两个功能页。都用组件库拼。</summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<string, Button> _tools = [];
    private Button? _backButton, _forwardButton, _upButton;
    /// <summary>当前打开的功能页：automation、timeline、recycle、settings；空表示在浏览文件。</summary>
    private string _page = "";
    private long _recycleBytes = -1;
    private string _recycleFilter = "";
    private string _timelineFilter = "all";
    private readonly HashSet<string> _expandedTimeline = [];

    private static readonly SolidColorBrush Transparent = new(Color.FromArgb(0, 0, 0, 0));

    // ── 导航与工具条 ─────────────────────────────────────────

    private void BuildNavigation()
    {
        Button Nav(string glyph, string tip, Func<Task> action)
        {
            var button = _ui.IconButton(glyph);
            ToolTipService.SetToolTip(button, tip);
            button.Click += async (_, _) => await action();
            return button;
        }
        BackSlot.Content = _backButton = Nav(Glyph.Back, "后退（Alt+←）", GoBackAsync);
        ForwardSlot.Content = _forwardButton = Nav(Glyph.Forward, "前进（Alt+→）", GoForwardAsync);
        UpSlot.Content = _upButton = Nav(Glyph.Up, "上一级（Alt+↑）", GoUpAsync);
        UpdateNavigationButtons();
    }

    private void UpdateNavigationButtons()
    {
        if (_backButton is null)
            return;
        _backButton.IsEnabled = _back.Count > 0;
        _forwardButton!.IsEnabled = _forward.Count > 0;
        _upButton!.IsEnabled = _folder.Length > 0 && Path.GetDirectoryName(_folder) is not null;
    }

    private void BuildToolbar()
    {
        _tools.Clear();
        Button Tool(string key, string text, string glyph, Func<Task> action, string tip)
        {
            var button = _ui.Subtle(text, glyph);
            ToolTipService.SetToolTip(button, tip);
            button.Click += async (_, _) => await action();
            _tools[key] = button;
            return button;
        }
        var create = _ui.Subtle("新建", Glyph.Add);
        create.Flyout = NewMenu();
        // 每次打开都重新读模板文件夹，放进去的新模板马上能用。
        create.Click += (_, _) => create.Flyout = NewMenu();
        _tools["new"] = create;
        var undo = _ui.IconButton(Glyph.Undo);
        ToolTipService.SetToolTip(undo, "撤销上一步（Ctrl+Z）");
        undo.Click += async (_, _) => await UndoAsync();
        var sort = _ui.IconButton(Glyph.Sort);
        ToolTipService.SetToolTip(sort, "排序与显示");
        sort.Click += (_, _) => sort.Flyout = SortMenu();
        sort.Flyout = SortMenu();
        var dual = _dualPaneOpen ? _ui.Secondary("关闭双栏", Glyph.Grid) : _ui.Subtle("双栏", Glyph.Grid);
        ToolTipService.SetToolTip(dual, "切换双栏文件视图（Ctrl+Shift+D），左右拖动即可移动");
        dual.Click += async (_, _) => await ToggleDualPaneAsync();
        _tools["dual"] = dual;
        var saveSmart = _ui.Subtle("存为智能文件夹", Glyph.Star);
        ToolTipService.SetToolTip(saveSmart, "将当前搜索条件保存为侧栏智能文件夹");
        saveSmart.Click += async (_, _) => await SaveCurrentSearchAsSmartFolderAsync();
        _tools["saveSmart"] = saveSmart;
        var organize = _ui.Primary("整理此文件夹", Glyph.Wand);
        ToolTipService.SetToolTip(organize, "预览并按类型或月份整理当前文件夹，可撤销");
        organize.Click += async (_, _) =>
        {
            if (_onboardingActive && _onboardingStep == 1)
                await FinishOnboardingTourAsync(skipped: false);
            await OpenOrganizeInPlaceAsync(_folder);
        };
        _tools["organize"] = organize;
        var row = Ui.Columns("auto,auto,auto,auto,auto,auto,auto,*,auto,auto,auto,auto,auto", Space1,
            create,
            Tool("cut", "剪切", Glyph.Cut, () => ToClipboardAsync(cut: true), "剪切（Ctrl+X）"),
            Tool("copy", "复制", Glyph.Copy, () => ToClipboardAsync(cut: false), "复制（Ctrl+C）"),
            Tool("paste", "粘贴", Glyph.Paste, PasteAsync, "粘贴（Ctrl+V）"),
            Tool("rename", "重命名", Glyph.Rename, () => Selected().Count > 1 ? OpenBatchRenameDrawerAsync(SelectedPaths()) : BeginRenameAsync(), "重命名 / 多选批量重命名（F2）"),
            Tool("delete", "删除", Glyph.Delete, DeleteSelectionAsync, "移入回收区（Delete）；彻底删除用 Shift+Delete"),
            saveSmart,
            new Border(), undo, sort, dual, organize);
        row.VerticalAlignment = VerticalAlignment.Center;
        ToolbarRow.Children.Clear();
        ToolbarRow.Children.Add(row);
        UpdateToolbarState();
    }

    private void UpdateToolbarState()
    {
        if (_tools.Count == 0)
            return;
        var selected = FileList.SelectedItems.Count;
        _tools["new"].IsEnabled = _tools["paste"].IsEnabled = _tools["organize"].IsEnabled = _folder.Length > 0;
        _tools["cut"].IsEnabled = _tools["copy"].IsEnabled = _tools["delete"].IsEnabled = selected > 0;
        _tools["rename"].IsEnabled = selected >= 1;
        _tools["saveSmart"].Visibility = _current?.Query is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    private MenuFlyout SortMenu()
    {
        var menu = new MenuFlyout();
        foreach (var (key, text) in new[] { ("name", "名称"), ("modified", "修改时间"), ("size", "大小"), ("type", "类型") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "sort", IsChecked = _sort == key };
            item.Click += (_, _) => SortBy(key);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var hidden = new ToggleMenuFlyoutItem { Text = "显示隐藏的项目", IsChecked = _showHidden };
        hidden.Click += async (_, _) =>
        {
            _showHidden = hidden.IsChecked;
            await RefreshAsync();
        };
        menu.Items.Add(hidden);
        return menu;
    }

    /// <summary>点同一列切换升降序；换列时名称和类型默认升序，时间和大小默认从新到旧、从大到小。</summary>
    private void SortBy(string key)
    {
        _descending = key == _sort ? !_descending : key is "modified" or "size";
        _sort = key;
        SyncActiveTab();
        BuildListHeader();
        var selected = SelectedPaths().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = _entries.ToList();
        rows.Sort(Comparer());
        SetEntries(rows);
        Reselect(selected);
    }

    private void BuildListHeader()
    {
        ListHeader.Children.Clear();
        void Add(int column, string text, string key, bool right)
        {
            var label = _ui.Caption(text + (_sort == key ? (_descending ? " ↓" : " ↑") : ""), _sort == key ? _ui.P.TextPrimary : (Color?)null);
            if (right)
                label.HorizontalAlignment = HorizontalAlignment.Right;
            var hit = new Border { Background = Transparent, Child = label };
            hit.Tapped += (_, _) => SortBy(key);
            Grid.SetColumn(hit, column);
            ListHeader.Children.Add(hit);
        }
        Add(1, "名称", "name", false);
        Add(2, "大小", "size", true);
        Add(3, "修改时间", "modified", true);
    }

    // ── 侧栏数据刷新（绘制在 MainWindow.Sidebar.cs） ─────────

    private async Task ReloadDrivesAsync()
    {
        var drives = await Task.Run(Places.Drives);
        if (drives.Select(drive => (drive.Path, drive.Name, drive.Free / (1 << 26))).SequenceEqual(_drives.Select(drive => (drive.Path, drive.Name, drive.Free / (1 << 26)))))
            return;
        _drives = drives;
        BuildSidebar();
    }

    private async Task UpdateRecycleSizeAsync()
    {
        var (reply, _) = await _agent.CallAsync(OpMethods.RecycleList, null, IpcJson.Default.RecycleReply);
        var bytes = reply?.TotalSize ?? -1;
        if (bytes == _recycleBytes)
            return;
        _recycleBytes = bytes;
        BuildSidebar();
    }

    // ── 功能页 ───────────────────────────────────────────────

    private async Task ShowPageAsync(string page)
    {
        EndRename();
        CloseQuickPreview();
        _page = page;
        BrowserView.Visibility = Visibility.Collapsed;
        PageHost.Visibility = Visibility.Visible;
        BuildSidebar();
        Title = page switch
        {
            "automation" => "自动化",
            "tools" => "工具与分析",
            "timeline" => "时间线",
            "recycle" => "回收区",
            "settings" => "设置",
            _ => "归序",
        } + " - 归序";
        UIElement content = page switch
        {
            "automation" => await AutomationPageAsync(),
            "tools" => await ToolsPageAsync(),
            "timeline" => await TimelineAsync(),
            "settings" => await SettingsPageAsync(),
            _ => await RecycleAsync(),
        };
        if (_page == page)
            PageHost.Content = content;
    }

    private void ClosePage()
    {
        if (_page.Length == 0)
            return;
        _page = "";
        PageHost.Content = null;
        PageHost.Visibility = Visibility.Collapsed;
        BrowserView.Visibility = Visibility.Visible;
        BuildSidebar();
        Title = _folder.Length > 0 ? $"{DisplayName(_folder)} - 归序" : "归序";
        FileList.Focus(FocusState.Programmatic);
    }

    private Grid PageLayout(string title, string description, UIElement body, params UIElement[] actions)
    {
        var right = Ui.H(Space2, actions);
        right.VerticalAlignment = VerticalAlignment.Center;
        var header = Ui.Columns("*,auto", Space4, Ui.V(Space1, _ui.Title(title), _ui.Caption(description)), right);
        var scroller = new ScrollViewer { Content = body, Margin = new Thickness(0, Space4, 0, 0), Padding = new Thickness(0, 0, Space3, 0) };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.Children.Add(header);
        Grid.SetRow(scroller, 1);
        grid.Children.Add(scroller);
        return grid;
    }

    private static string DayLabel(DateTime day) =>
        day == DateTime.Today ? "今天" : day == DateTime.Today.AddDays(-1) ? "昨天" : day.Year == DateTime.Today.Year ? $"{day:M月d日}" : $"{day:yyyy年M月d日}";

    /// <summary>时间线：按天分组的操作记录，区分手动与自动来源，可展开查看逐文件明细并支持单项撤销或整批撤销。</summary>
    private async Task<UIElement> TimelineAsync()
    {
        var p = _ui.P;
        var (entries, error) = await _agent.CallAsync(OpMethods.History, null, IpcJson.Default.ListOpHistoryEntry);
        var all = entries ?? [];
        var filters = Ui.H(Space2);
        foreach (var (key, label) in new[]
        {
            ("all", $"全部 {all.Count}"),
            ("manual", $"手动 {all.Count(e => string.IsNullOrEmpty(e.Origin))}"),
            ("auto", $"自动 {all.Count(e => !string.IsNullOrEmpty(e.Origin))}"),
            ("attention", $"需要核对 {all.Count(e => e.Status is "interrupted" or "needs_attention")}"),
        })
        {
            var target = key;
            var chip = _ui.Chip(label, _timelineFilter == key ? p.Accent : (Color?)null);
            chip.Tapped += async (_, _) => { _timelineFilter = target; await ShowPageAsync("timeline"); };
            filters.Children.Add(chip);
        }

        var filtered = _timelineFilter switch
        {
            "manual" => all.Where(e => string.IsNullOrEmpty(e.Origin)).ToList(),
            "auto" => all.Where(e => !string.IsNullOrEmpty(e.Origin)).ToList(),
            "attention" => all.Where(e => e.Status is "interrupted" or "needs_attention").ToList(),
            _ => all,
        };

        var list = Ui.V(Space2, filters);
        if (error is not null)
            list.Children.Add(_ui.Caption(error));
        else if (filtered.Count == 0)
            list.Children.Add(_ui.Caption("没有符合条件的操作记录。"));
        foreach (var day in filtered.GroupBy(entry => DateTime.TryParse(entry.Time, out var time) ? time.Date : DateTime.MinValue))
        {
            var heading = _ui.Caption(day.Key == DateTime.MinValue ? "时间不明" : DayLabel(day.Key), p.TextTertiary);
            heading.Margin = new Thickness(0, Space3, 0, 0);
            list.Children.Add(heading);
            foreach (var entry in day)
                list.Children.Add(TimelineRow(entry));
        }
        var refresh = _ui.Secondary("刷新", Glyph.Refresh);
        refresh.Click += async (_, _) => await ShowPageAsync("timeline");
        return PageLayout("时间线", "手动操作和自动整理分开标注；点开任意记录可查看逐文件去向，支持单文件撤销或整批撤销。", list, refresh);
    }

    private Border TimelineRow(OpHistoryEntry entry)
    {
        var p = _ui.P;
        var (glyph, color) = entry.Kind switch
        {
            OpKind.NewFolder or OpKind.NewFile => (Glyph.Add, p.Accent),
            OpKind.Rename => (Glyph.Rename, p.Accent),
            OpKind.Move => (Glyph.Forward, p.Accent),
            OpKind.Copy => (Glyph.Copy, p.Accent),
            OpKind.Delete => (Glyph.Delete, p.Warning),
            OpKind.Restore => (Glyph.Restore, p.Success),
            OpKind.Purge => (Glyph.Delete, p.Danger),
            OpKind.Organize => (Glyph.Wand, p.Accent),
            OpKind.Expire => (Glyph.Clock, p.TextSecondary),
            _ => (Glyph.History, p.TextSecondary),
        };
        var icon = new Border
        {
            Width = 32, Height = 32, CornerRadius = RadiusSmall, Background = Ui.Brush(Ui.Tint(color, 0x22)),
            Child = _ui.Icon(glyph, 16, color), VerticalAlignment = VerticalAlignment.Top,
        };
        var time = DateTime.TryParse(entry.Time, out var at) ? at.ToString("HH:mm") : "";
        var originChip = string.IsNullOrEmpty(entry.Origin)
            ? _ui.Chip("手动")
            : _ui.Chip($"自动 · {entry.Origin}", p.Accent, Glyph.Wand);
        var meta = Ui.H(Space2, _ui.Caption($"{time} · {OpKind.Label(entry.Kind)}"), originChip);
        var status = entry.Status switch
        {
            "undone" => ("已撤销", p.TextSecondary),
            "partial" => ("部分完成", p.Warning),
            "failed" => ("没有完成", p.Danger),
            "interrupted" or "needs_attention" => ("需要核对", p.Warning),
            "skipped" => ("没有执行", p.TextSecondary),
            _ => ((string, Color)?)null,
        };
        if (status is { } chip)
            meta.Children.Add(_ui.Chip(chip.Item1, chip.Item2));

        var expanded = _expandedTimeline.Contains(entry.TaskId);
        var right = Ui.H(Space1);
        right.VerticalAlignment = VerticalAlignment.Top;
        if (entry.Items.Count > 0)
        {
            var toggle = _ui.Subtle(expanded ? "收起明细" : $"明细 ({entry.Items.Count})");
            toggle.Click += async (_, _) =>
            {
                if (!_expandedTimeline.Remove(entry.TaskId))
                    _expandedTimeline.Add(entry.TaskId);
                await ShowPageAsync("timeline");
            };
            right.Children.Add(toggle);
        }
        if (entry.Undoable)
        {
            var undo = _ui.Secondary("撤销", Glyph.Undo);
            undo.Click += async (_, _) => await UndoAsync(entry.TaskId);
            right.Children.Add(undo);
        }

        var center = Ui.V(Space1, _ui.Text(entry.Message, wrap: true), meta);
        if (expanded && entry.Items.Count > 0)
        {
            var details = Ui.V(4);
            for (var i = 0; i < entry.Items.Count; i++)
            {
                var itemIndex = i;
                var item = entry.Items[i];
                var fromName = Path.GetFileName(item.Source.Length > 0 ? item.Source : item.Target);
                var toText = item.Target.Length > 0 ? $"→ {item.Target}" : item.Status;
                UIElement itemAction = item.Status == OpStatus.Done && entry.Undoable && entry.Items.Count > 1
                    ? MakeItemUndoButton(entry.TaskId, itemIndex)
                    : _ui.Caption(item.Status == ItemStatus.Undone ? "已撤销" : item.Error ?? "");
                details.Children.Add(Ui.Columns("*,auto", Space2, Ui.V(1, _ui.Text(fromName, FontCaption), _ui.Caption(toText)), itemAction));
            }
            var detailBox = _ui.Card(details, Space2);
            detailBox.Margin = new Thickness(0, Space1, 0, 0);
            center.Children.Add(detailBox);
        }
        return _ui.Card(Ui.Columns("auto,*,auto", Space3, icon, center, right), Space3);
    }

    private Button MakeItemUndoButton(string taskId, int itemIndex)
    {
        var btn = _ui.Subtle("撤销此项", Glyph.Undo);
        btn.Padding = new Thickness(Space2, 2, Space2, 2);
        btn.MinHeight = 24;
        btn.Click += async (_, _) => await UndoAsync(taskId, itemIndex);
        return btn;
    }

    /// <summary>回收区：在归序里删除的项目，按删除时间从新到旧；可以恢复到原位置或彻底删除。</summary>
    private async Task<UIElement> RecycleAsync()
    {
        var p = _ui.P;
        var filter = _recycleFilter.Length == 0 ? (System.Text.Json.JsonElement?)null : IpcJson.Element(new OpRequest { Text = _recycleFilter }, IpcJson.Default.OpRequest);
        var (reply, error) = await _agent.CallAsync(OpMethods.RecycleList, filter, IpcJson.Default.RecycleReply);
        var search = new TextBox { PlaceholderText = "按名称或原位置筛选，回车", Text = _recycleFilter, Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        search.KeyDown += async (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter)
                return;
            e.Handled = true;
            _recycleFilter = search.Text.Trim();
            await ShowPageAsync("recycle");
        };
        var list = Ui.V(Space2, search);
        if (error is not null)
            list.Children.Add(_ui.Caption(error));
        else if (reply is { Entries.Count: 0 })
            list.Children.Add(_ui.Caption(_recycleFilter.Length > 0 ? "没有符合筛选的项目。" : "回收区是空的。"));
        foreach (var entry in reply?.Entries ?? [])
            list.Children.Add(RecycleRow(entry));
        var empty = _ui.Danger("清空回收区", Glyph.Delete);
        empty.IsEnabled = reply is { Entries.Count: > 0 } && _recycleFilter.Length == 0;
        empty.Click += async (_, _) =>
        {
            if (!await ConfirmAsync("清空回收区？", $"回收区里的 {reply!.Entries.Count} 个项目将被彻底删除，不能撤销。", "清空"))
                return;
            await RecycleActionAsync(OpMethods.RecyclePurge, [], "正在清空回收区…");
        };
        var description = reply is null ? "" : $"在归序里删除的文件先放在这里，可以按原位置恢复。共 {reply.Entries.Count} 项，占用 {Format.Size(reply.TotalSize)}。";
        return PageLayout("回收区", description, list, empty);
    }

    private Border RecycleRow(RecycleEntryDto entry)
    {
        var p = _ui.P;
        var deletedUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(entry.Deleted * 1000));
        var deleted = deletedUtc.LocalDateTime;
        var remainDays = Math.Max(0, (int)Math.Ceiling((deletedUtc + RecycleArea.DefaultKeep - DateTimeOffset.UtcNow).TotalDays));
        var soon = remainDays <= 3;
        var remainChip = _ui.Chip($"剩余 {remainDays} 天", soon ? p.Warning : p.TextSecondary, soon ? Glyph.Clock : null);
        var restore = _ui.Secondary("恢复", Glyph.Restore);
        restore.Click += async (_, _) => await RecycleActionAsync(OpMethods.RecycleRestore, [entry.Id], $"正在恢复“{entry.Name}”…");
        var purge = _ui.Subtle("彻底删除");
        purge.Click += async (_, _) =>
        {
            if (await ConfirmAsync("彻底删除？", $"“{entry.Name}”将被彻底删除，不能撤销。", "彻底删除"))
                await RecycleActionAsync(OpMethods.RecyclePurge, [entry.Id], "正在彻底删除…");
        };
        var actions = Ui.H(Space2, purge, restore);
        actions.VerticalAlignment = VerticalAlignment.Center;
        var details = Ui.V(2, _ui.Text(entry.Name), _ui.Caption($"原位置 {Path.GetDirectoryName(entry.Original)}"));
        var when = _ui.Number($"{DayLabel(deleted.Date)} {deleted:HH:mm}");
        var size = _ui.Number(entry.Folder && entry.Size == 0 ? "" : Format.Size(entry.Size));
        return _ui.Card(Ui.Columns("auto,*,120,96,80,auto", Space3, _ui.KindIcon(FileKinds.Of(entry.Name, entry.Folder), 32), details, when, remainChip, size, actions), Space3);
    }

    private async Task RecycleActionAsync(string method, List<string> ids, string busy)
    {
        ShowToast(busy, busy: true);
        var (reply, error) = await _agent.OperateAsync(method, new OpRequest { Ids = ids.Count == 0 ? null : ids });
        if (reply is null)
            ShowToast(error ?? "后台服务没有回复。", warning: true);
        else
            ShowToast(reply.Message, reply.Undoable ? reply.TaskId : null, warning: reply.Status != "completed");
        await UpdateRecycleSizeAsync();
        await LoadTagSummaryAsync();
        await ShowPageAsync("recycle");
    }
}

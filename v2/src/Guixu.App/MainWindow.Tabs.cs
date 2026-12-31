using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 多标签页：每个标签页独立记住当前位置、后退/前进历史和排序方式。
/// 支持 Ctrl+T 新建、Ctrl+W 关闭、Ctrl+Tab 切换，以及关闭前把打开的标签页发给后台服务保存，重启后恢复。
/// </summary>
public sealed partial class MainWindow
{
    private sealed class TabStateItem
    {
        public Location Current { get; set; } = new("", null);
        public List<Location> Back { get; } = [];
        public List<Location> Forward { get; } = [];
        public string Sort { get; set; } = "name";
        public bool Descending { get; set; }
    }

    private readonly List<TabStateItem> _tabs = [];
    private int _activeTab = -1;
    private bool _tabsLoaded;

    private string TabTitle(Location location) =>
        location.Tag is { Length: > 0 } tag ? $"#{tag}"
        : location.Query is { Length: > 0 } query ? $"搜索“{query}”"
        : location.Folder is { Length: > 0 } folder ? DisplayName(folder)
        : "归序";

    private string TabGlyph(Location location) =>
        location.Tag is not null ? Glyph.Tag
        : location.Query is not null ? Glyph.Search
        : Glyph.Folder;

    private void SyncActiveTab()
    {
        if (_activeTab < 0 || _activeTab >= _tabs.Count || _current is null)
            return;
        var tab = _tabs[_activeTab];
        tab.Current = _current;
        tab.Sort = _sort;
        tab.Descending = _descending;
        tab.Back.Clear();
        tab.Back.AddRange(_back);
        tab.Forward.Clear();
        tab.Forward.AddRange(_forward);
    }

    private void BuildTabBar()
    {
        var p = _ui.P;
        TabStrip.Children.Clear();
        for (var i = 0; i < _tabs.Count; i++)
        {
            var index = i;
            var tab = _tabs[i];
            var active = i == _activeTab;
            var title = _ui.Text(TabTitle(tab.Current), FontCaption, active ? p.TextPrimary : p.TextSecondary, bold: active);
            title.MaxWidth = 150;
            var icon = _ui.Icon(TabGlyph(tab.Current), 13, active ? p.Accent : p.TextSecondary);
            UIElement close = new Border { Width = 4 };
            if (_tabs.Count > 1)
            {
                var button = new Button
                {
                    Content = _ui.Icon(Glyph.Cancel, 10, p.TextTertiary),
                    Background = Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(4),
                    MinWidth = 20,
                    MinHeight = 20,
                    CornerRadius = RadiusSmall,
                };
                ToolTipService.SetToolTip(button, "关闭标签页（Ctrl+W）");
                button.Click += async (_, _) => await CloseTabAsync(index);
                close = button;
            }
            var chip = new Border
            {
                Height = 32,
                MinWidth = 112,
                MaxWidth = 210,
                Padding = new Thickness(Space3, 0, Space2, 0),
                CornerRadius = new CornerRadius(8, 8, 0, 0),
                BorderThickness = active ? new Thickness(1, 1, 1, 0) : new Thickness(0),
                BorderBrush = Ui.Brush(p.Stroke),
                Background = active ? Ui.Brush(p.SurfaceContent) : Transparent,
                Child = Ui.Columns("auto,*,auto", Space2, icon, title, close),
            };
            if (!active)
            {
                chip.PointerEntered += (_, _) => chip.Background = Ui.Brush(p.Hover);
                chip.PointerExited += (_, _) => chip.Background = Transparent;
            }
            chip.Tapped += async (_, e) =>
            {
                if (e.OriginalSource is DependencyObject source && HasAncestor<Button>(source, chip))
                    return;
                await SwitchTabAsync(index);
            };
            chip.PointerPressed += async (_, e) =>
            {
                if (e.GetCurrentPoint(chip).Properties.IsMiddleButtonPressed && _tabs.Count > 1)
                {
                    e.Handled = true;
                    await CloseTabAsync(index);
                }
            };
            chip.RightTapped += (_, e) =>
            {
                e.Handled = true;
                TabContextMenu(index).ShowAt(chip, e.GetPosition(chip));
            };
            TabStrip.Children.Add(chip);
        }
        var add = _ui.IconButton(Glyph.Add);
        add.MinHeight = 28;
        add.Padding = new Thickness(6);
        ToolTipService.SetToolTip(add, "新建标签页（Ctrl+T）");
        add.Click += async (_, _) => await NewTabAsync();
        NewTabSlot.Content = add;

        var newWin = _ui.Subtle("新建窗口", Glyph.NewWindow);
        newWin.MinHeight = 28;
        newWin.Padding = new Thickness(Space2, 3, Space2, 3);
        ToolTipService.SetToolTip(newWin, "新建独立窗口（Ctrl+N）");
        newWin.Click += async (_, _) => await OpenNewWindowAsync();
        NewWindowSlot.Content = newWin;
    }

    private MenuFlyout TabContextMenu(int index)
    {
        var menu = new MenuFlyout();
        if (index < 0 || index >= _tabs.Count)
            return menu;
        SyncActiveTab();
        var target = _tabs[index].Current;
        var openNew = new MenuFlyoutItem { Text = "在新窗口中打开", Icon = new FontIcon { Glyph = Glyph.NewWindow } };
        openNew.Click += async (_, _) => await OpenNewWindowAsync(target);
        menu.Items.Add(openNew);
        if (_tabs.Count > 1)
        {
            var moveNew = new MenuFlyoutItem { Text = "移到新窗口", Icon = new FontIcon { Glyph = Glyph.Forward } };
            moveNew.Click += async (_, _) =>
            {
                await OpenNewWindowAsync(target);
                await CloseTabAsync(index);
            };
            menu.Items.Add(moveNew);
            menu.Items.Add(new MenuFlyoutSeparator());
            var closeItem = new MenuFlyoutItem
            {
                Text = "关闭标签页",
                Icon = new FontIcon { Glyph = Glyph.Cancel },
                KeyboardAcceleratorTextOverride = "Ctrl+W",
            };
            closeItem.Click += async (_, _) => await CloseTabAsync(index);
            menu.Items.Add(closeItem);
        }
        return menu;
    }

    private static bool HasAncestor<T>(DependencyObject node, DependencyObject stop) where T : DependencyObject
    {
        for (var current = node; current is not null && current != stop; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T)
                return true;
        }
        return false;
    }

    private Location DefaultLocation()
    {
        var path = _favorites.FirstOrDefault(item => !item.Missing && DisplayName(item.Path) == "下载")?.Path
            ?? _favorites.FirstOrDefault(item => !item.Missing)?.Path
            ?? Places.Common().FirstOrDefault(place => place.Name == "下载")?.Path
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new Location(path, null);
    }

    private async Task OpenInitialTabsAsync()
    {
        // 新开辅助窗口、命令行指定了打开位置/搜索或自检时，直接开单个标签页，不恢复上次会话。
        if (!_launch.RestoreSavedTabs || _options.Open is not null || _options.Search is not null || _options.SelfTest is not null)
        {
            var initial = _launch.Tag is { Length: > 0 } launchTag
                ? new Location(null, null, launchTag)
                : _launch.Query is { Length: > 0 } launchQuery
                    ? new Location(null, launchQuery, SearchScope: _launch.SearchScope)
                    : _launch.Folder is { Length: > 0 } launchFolder
                        ? new Location(launchFolder, null)
                        : _options.Search is { } query
                            ? new Location(null, query)
                            : new Location(_options.Open ?? DefaultLocation().Folder!, null);
            _tabs.Clear();
            _tabs.Add(new TabStateItem { Current = initial });
            _activeTab = 0;
            await LoadIntoActiveTabAsync(initial);
            _tabsLoaded = true;
            return;
        }
        var (saved, _) = await _agent.CallAsync(SessionMethods.TabsGet, null, IpcJson.Default.TabStateDto);
        _tabs.Clear();
        if (saved is { Tabs.Count: > 0 })
        {
            foreach (var entry in saved.Tabs)
            {
                if (!string.IsNullOrWhiteSpace(entry.Tag))
                    _tabs.Add(new TabStateItem { Current = new Location(null, null, entry.Tag) });
                else if (!string.IsNullOrWhiteSpace(entry.Query))
                    _tabs.Add(new TabStateItem { Current = new Location(null, entry.Query) });
                else if (!string.IsNullOrWhiteSpace(entry.Folder) && Directory.Exists(entry.Folder))
                    _tabs.Add(new TabStateItem { Current = new Location(entry.Folder, null) });
            }
        }
        if (_tabs.Count == 0)
            _tabs.Add(new TabStateItem { Current = DefaultLocation() });
        _activeTab = saved is null ? 0 : Math.Clamp(saved.Active, 0, _tabs.Count - 1);
        await LoadIntoActiveTabAsync(_tabs[_activeTab].Current);
        _tabsLoaded = true;
    }

    private async Task LoadIntoActiveTabAsync(Location target)
    {
        if (!await LoadAsync(target))
        {
            var fallback = DefaultLocation();
            if (target != fallback && await LoadAsync(fallback))
                target = fallback;
            else
                return;
        }
        _current = target;
        SyncActiveTab();
        AfterNavigate();
    }

    private async Task NewTabAsync(Location? target = null)
    {
        if (_tabs.Count >= 20)
        {
            ShowToast("最多同时打开 20 个标签页。", warning: true);
            return;
        }
        SyncActiveTab();
        var next = target ?? (_folder.Length > 0 ? new Location(_folder, null) : DefaultLocation());
        var tab = new TabStateItem { Current = next };
        _tabs.Add(tab);
        _activeTab = _tabs.Count - 1;
        _back.Clear();
        _forward.Clear();
        _sort = tab.Sort;
        _descending = tab.Descending;
        BuildListHeader();
        await LoadIntoActiveTabAsync(next);
        await SaveTabsAsync();
    }

    private async Task SwitchTabAsync(int index)
    {
        if (index < 0 || index >= _tabs.Count)
            return;
        if (index == _activeTab && _page.Length == 0)
            return;
        SyncActiveTab();
        _activeTab = index;
        var tab = _tabs[index];
        _back.Clear();
        _back.AddRange(tab.Back);
        _forward.Clear();
        _forward.AddRange(tab.Forward);
        _sort = tab.Sort;
        _descending = tab.Descending;
        BuildListHeader();
        await LoadIntoActiveTabAsync(tab.Current);
        await SaveTabsAsync();
    }

    private async Task CloseTabAsync(int index)
    {
        if (_tabs.Count <= 1 || index < 0 || index >= _tabs.Count)
            return;
        SyncActiveTab();
        _tabs.RemoveAt(index);
        if (index < _activeTab)
        {
            _activeTab--;
            BuildTabBar();
            await SaveTabsAsync();
            return;
        }
        if (index == _activeTab)
        {
            var next = Math.Min(index, _tabs.Count - 1);
            _activeTab = -1;
            await SwitchTabAsync(next);
            return;
        }
        BuildTabBar();
        await SaveTabsAsync();
    }

    private Task StepTabAsync(int delta)
    {
        if (_tabs.Count <= 1 || _activeTab < 0)
            return Task.CompletedTask;
        var next = (_activeTab + delta + _tabs.Count) % _tabs.Count;
        return SwitchTabAsync(next);
    }

    internal void PersistTabsSnapshot() => _ = SaveTabsAsync(force: true);

    private async Task SaveTabsAsync(bool force = false)
    {
        if (!_tabsLoaded || _tabs.Count == 0)
            return;
        if (!force && !App.Current.ShouldPersistTabs(this))
            return;
        SyncActiveTab();
        var payload = new TabStateDto
        {
            Active = Math.Clamp(_activeTab, 0, _tabs.Count - 1),
            Tabs = [.. _tabs.Select(tab => new TabEntryDto { Folder = tab.Current.Folder, Query = tab.Current.Query, Tag = tab.Current.Tag })],
        };
        await _agent.SendAsync(SessionMethods.TabsSave, IpcJson.Element(payload, IpcJson.Default.TabStateDto));
    }
}

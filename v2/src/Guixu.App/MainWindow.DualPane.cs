using System.Collections.ObjectModel;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Guixu.Ipc;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 双栏视图：左右并排显示两个文件夹，支持在两栏之间拖动或一键移动文件（全经统一操作引擎执行，可按 Ctrl+Z 撤销）。
/// </summary>
public sealed partial class MainWindow
{
    private bool _dualPaneOpen;
    private string _dualFolder = "";
    private ObservableCollection<Entry> _dualEntries = [];
    private ListView? _dualListView;
    private TextBox? _dualPathBox;
    private TextBlock? _dualStatusText;

    internal bool DualPaneOpen => _dualPaneOpen;
    internal string DualPaneFolder => _dualFolder;

    internal async Task ToggleDualPaneAsync(string? targetFolder = null)
    {
        _dualPaneOpen = !_dualPaneOpen;
        if (_dualPaneOpen)
        {
            if (!string.IsNullOrWhiteSpace(targetFolder) && Directory.Exists(targetFolder))
                _dualFolder = targetFolder;
            else if (string.IsNullOrWhiteSpace(_dualFolder) || !Directory.Exists(_dualFolder))
                _dualFolder = _folder.Length > 0 ? _folder : (Places.Common().FirstOrDefault()?.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            BrowserView.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            RenderDualPaneHost();
            await LoadDualFolderAsync(_dualFolder);
        }
        else
        {
            BrowserView.ColumnDefinitions[1].Width = new GridLength(300);
            _dualListView = null;
            _dualPathBox = null;
            _dualStatusText = null;
            UpdatePreview();
        }
        BuildToolbar();
    }

    private void RenderDualPaneHost()
    {
        var p = _ui.P;
        var upBtn = _ui.IconButton(Glyph.Up);
        ToolTipService.SetToolTip(upBtn, "右栏上一级");
        upBtn.Click += async (_, _) =>
        {
            if (_dualFolder.Length > 0 && Path.GetDirectoryName(_dualFolder) is { } parent)
                await LoadDualFolderAsync(parent);
        };

        _dualPathBox = new TextBox { Text = _dualFolder, Height = 30, FontSize = 12, Padding = new Thickness(8, 4, 8, 0) };
        _dualPathBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                var raw = Environment.ExpandEnvironmentVariables(_dualPathBox.Text.Trim().Trim('"'));
                if (TerminalSpecs.TryParseAddressCommand(raw, out var termKind))
                {
                    if (_dualFolder.Length > 0 && Directory.Exists(_dualFolder))
                        await OpenTerminalInFolderAsync(_dualFolder, termKind);
                    _dualPathBox.Text = _dualFolder;
                    return;
                }
                if (Directory.Exists(raw))
                    await LoadDualFolderAsync(raw);
                else
                    ShowToast($"找不到文件夹：{raw}", warning: true);
            }
        };

        var moveRightToLeft = _ui.Subtle("← 移到左栏");
        ToolTipService.SetToolTip(moveRightToLeft, "将右栏选中项移动到当前左栏文件夹");
        moveRightToLeft.Click += async (_, _) => await TransferDualSelectionAsync(toLeft: true);

        var moveLeftToRight = _ui.Subtle("移到右栏 →");
        ToolTipService.SetToolTip(moveLeftToRight, "将左栏选中项移动到右栏文件夹");
        moveLeftToRight.Click += async (_, _) => await TransferDualSelectionAsync(toLeft: false);

        var closeDual = _ui.IconButton(Glyph.Cancel);
        ToolTipService.SetToolTip(closeDual, "关闭双栏，恢复预览面板");
        closeDual.Click += async (_, _) => await ToggleDualPaneAsync();

        var topBar = Ui.Columns("auto,*,auto", Space1, upBtn, _dualPathBox, closeDual);
        var actionBar = Ui.H(Space2, moveLeftToRight, moveRightToLeft);

        _dualListView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Extended,
            CanDragItems = true,
            AllowDrop = true,
            ItemsSource = _dualEntries,
            ItemTemplate = BuildDualRowTemplate(),
        };
        Tokens.StyleList(_dualListView.Resources);
        _dualListView.DoubleTapped += async (_, _) =>
        {
            if (_dualListView.SelectedItem is Entry entry)
            {
                if (entry.IsFolder)
                    await LoadDualFolderAsync(entry.Path);
                else
                    await OpenEntryAsync(entry);
            }
        };
        _dualListView.RightTapped += OnDualListRightTapped;
        _dualListView.KeyDown += OnDualListKeyDown;
        _dualListView.DragItemsStarting += (_, e) =>
        {
            var paths = e.Items.OfType<Entry>().Select(entry => entry.Path).ToList();
            e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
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
        };
        _dualListView.DragOver += (_, e) =>
        {
            if (_dualFolder.Length > 0 && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Move;
                e.DragUIOverride.Caption = $"移动到 {DisplayName(_dualFolder)}";
                e.DragUIOverride.IsCaptionVisible = true;
            }
        };
        _dualListView.Drop += async (_, e) =>
        {
            if (_dualFolder.Length == 0 || !e.DataView.Contains(StandardDataFormats.StorageItems))
                return;
            var deferral = e.GetDeferral();
            List<string> paths = [];
            try
            {
                paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0)];
            }
            catch { }
            finally
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                deferral.Complete();
            }
            if (paths.Count > 0)
            {
                await RunAsync(OpMethods.Move, new OpRequest { Paths = paths, Destination = _dualFolder }, "正在移动到右栏…");
                await LoadDualFolderAsync(_dualFolder);
            }
        };

        _dualStatusText = _ui.Caption("双栏视图 · 拖动即可在两栏间移动");

        var grid = new Grid { RowSpacing = Space2 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(topBar);
        Grid.SetRow(actionBar, 1);
        grid.Children.Add(actionBar);
        Grid.SetRow(_dualListView, 2);
        grid.Children.Add(_dualListView);
        Grid.SetRow(_dualStatusText, 3);
        grid.Children.Add(_dualStatusText);

        PreviewSlot.Content = grid;
    }

    private DataTemplate BuildDualRowTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <Grid Height="32" ColumnSpacing="8">
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="24" />
                    <ColumnDefinition Width="*" />
                    <ColumnDefinition Width="72" />
                </Grid.ColumnDefinitions>
                <FontIcon Glyph="{Binding Glyph}" FontSize="14" Foreground="{Binding KindBrush}" FontFamily="Segoe Fluent Icons,Segoe MDL2 Assets" />
                <TextBlock Grid.Column="1" Text="{Binding Name}" FontSize="12.5" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" />
                <TextBlock Grid.Column="2" Text="{Binding SizeText}" FontSize="11.5" VerticalAlignment="Center" HorizontalAlignment="Right" Opacity="0.7" />
            </Grid>
        </DataTemplate>
        """);

    internal async Task LoadDualFolderAsync(string folder)
    {
        List<Entry> rows;
        try
        {
            rows = await Task.Run(() => ReadFolder(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"右栏打不开“{folder}”：{ex.Message}", warning: true);
            return;
        }
        _dualFolder = folder;
        _dualEntries = new ObservableCollection<Entry>(rows);
        if (_dualListView is not null)
            _dualListView.ItemsSource = _dualEntries;
        if (_dualPathBox is not null)
            _dualPathBox.Text = folder;
        if (_dualStatusText is not null)
            _dualStatusText.Text = $"{DisplayName(folder)} · {rows.Count:N0} 个项目";
    }

    internal async Task TransferDualSelectionAsync(bool toLeft)
    {
        if (!_dualPaneOpen || _dualFolder.Length == 0 || _folder.Length == 0)
            return;
        var paths = toLeft
            ? (_dualListView?.SelectedItems.OfType<Entry>().Select(e => e.Path).ToList() ?? [])
            : SelectedPaths();
        if (paths.Count == 0)
        {
            ShowToast(toLeft ? "请先在右栏选择要移动的项目。" : "请先在左栏选择要移动的项目。", warning: true);
            return;
        }
        var dest = toLeft ? _folder : _dualFolder;
        await RunAsync(OpMethods.Move, new OpRequest { Paths = paths, Destination = dest }, "正在双栏移动…");
        await LoadDualFolderAsync(_dualFolder);
    }

    private IReadOnlyList<Entry> DualSelected() =>
        _dualListView?.SelectedItems.OfType<Entry>().ToList() ?? [];

    private async void OnDualListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_dualListView is null)
            return;
        var entry = (e.OriginalSource as FrameworkElement)?.DataContext as Entry;
        if (entry is null)
        {
            _dualListView.SelectedItems.Clear();
        }
        else if (!_dualListView.SelectedItems.Contains(entry))
        {
            _dualListView.SelectedItems.Clear();
            _dualListView.SelectedItems.Add(entry);
        }
        e.Handled = true;

        var selected = DualSelected();
        if (Down(VirtualKey.Shift))
        {
            await ShowNativeContextMenuAsync(
                selected.Count > 0 ? [.. selected.Select(i => i.Path)] : null,
                selected.Count == 0 ? _dualFolder : null,
                refreshDual: true);
            return;
        }
        var menu = selected.Count > 0
            ? BuildItemContextMenu(selected, _dualFolder, isDualPane: true, isSearchOrTagView: false)
            : BuildBackgroundContextMenu(_dualFolder, isDualPane: true);
        menu.ShowAt(_dualListView, e.GetPosition(_dualListView));
    }

    private async void OnDualListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dualListView is null)
            return;
        var ctrl = Down(VirtualKey.Control);
        var shift = Down(VirtualKey.Shift);
        var alt = e.KeyStatus.IsMenuKeyDown;
        var selected = DualSelected();
        var paths = selected.Select(i => i.Path).ToList();

        Func<Task>? action = (e.Key, ctrl, alt) switch
        {
            (VirtualKey.Space, false, false) when selected.Count > 0 => () => OpenQuickPreviewAsync(selected[0]),
            (VirtualKey.Enter, false, true) => () => ShowPropertiesAsync(paths.Count > 0 ? paths : (_dualFolder.Length > 0 ? [_dualFolder] : [])),
            (VirtualKey.Enter, false, false) when selected.Count == 1 => () => OpenItemFromPaneAsync(selected[0], isDualPane: true),
            (VirtualKey.Enter, false, false) when selected.Count > 1 => () => OpenMultipleFilesAsync(selected),
            (VirtualKey.Delete, _, false) when paths.Count > 0 => shift ? () => PurgePathsAsync(paths, isDualPane: true) : () => DeletePathsAsync(paths, isDualPane: true),
            (VirtualKey.F2, false, false) when selected.Count == 1 => () => BeginDualRenameAsync(selected[0]),
            (VirtualKey.F2, false, false) when selected.Count > 1 => () => OpenBatchRenameDrawerAsync(paths),
            (VirtualKey.C, true, false) when shift => () => CopyPathsToClipboardAsync(paths.Count > 0 ? paths : (_dualFolder.Length > 0 ? [_dualFolder] : [])),
            (VirtualKey.C, true, false) when selected.Count > 0 => () => ToClipboardAsync(cut: false, selected),
            (VirtualKey.X, true, false) when selected.Count > 0 => () => ToClipboardAsync(cut: true, selected),
            (VirtualKey.V, true, false) => () => PasteIntoFolderAsync(_dualFolder, isDualPane: true),
            (VirtualKey.A, true, false) => () => { _dualListView.SelectAll(); return Task.CompletedTask; },
            (VirtualKey.F10, false, false) when shift => () => { ShowKeyboardContextMenu(isDualPane: true); return Task.CompletedTask; },
            (VirtualKey.Application, false, false) => () => { ShowKeyboardContextMenu(isDualPane: true); return Task.CompletedTask; },
            (VirtualKey.Back, false, false) when _dualFolder.Length > 0 && Path.GetDirectoryName(_dualFolder) is { } parent => () => LoadDualFolderAsync(parent),
            _ => null,
        };
        if (action is null)
            return;
        e.Handled = true;
        await action();
    }

    private async Task BeginDualRenameAsync(Entry entry)
    {
        var box = new TextBox { Text = entry.Name, Width = 340 };
        var stem = entry.IsFolder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length;
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.Select(0, stem == 0 ? entry.Name.Length : stem);
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "重命名",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        var next = box.Text.Trim();
        if (next.Length == 0 || next == entry.Name)
            return;
        try
        {
            Names.Check(next);
        }
        catch (GuixuException ex)
        {
            ShowToast(ex.Message, warning: true);
            return;
        }
        await RunAsync(OpMethods.Rename, new OpRequest { Path = entry.Path, Name = next }, "正在重命名…");
        if (_dualPaneOpen && _dualFolder.Length > 0)
            await LoadDualFolderAsync(_dualFolder);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 空格键快速预览：图片（缩放与旋转）、文本/代码/Markdown/CSV、PDF（内嵌翻页与缩放）、文件夹统计、其他格式属性。
/// 全程只读且把文件读进内存流再解码，不锁定磁盘上的原文件；按空格或 Esc 立刻关闭。
/// </summary>
public sealed partial class MainWindow
{
    private Entry? _quickEntry;
    private int _quickVersion;
    private double _quickZoom = 1.0;
    private int _quickRotation;
    private bool _quickRaw;
    private PdfDocument? _quickPdf;
    private int _quickPdfPage;
    private string _quickKind = "";

    private bool QuickPreviewOpen => QuickPreviewHost.Visibility == Visibility.Visible;

    private bool QuickPreviewScrollable => _quickKind is "text" or "pdf" or "folder";

    private async Task ToggleQuickPreviewAsync()
    {
        if (QuickPreviewOpen)
        {
            CloseQuickPreview();
            return;
        }
        var entry = Selected().FirstOrDefault();
        if (entry is null)
            return;
        await OpenQuickPreviewAsync(entry);
    }

    private void CloseQuickPreview()
    {
        if (!QuickPreviewOpen)
            return;
        _quickVersion++;
        _quickEntry = null;
        _quickPdf = null;
        _quickKind = "";
        QuickPreviewSlot.Content = null;
        QuickPreviewHost.Visibility = Visibility.Collapsed;
        FileList.Focus(FocusState.Programmatic);
    }

    private void OnQuickPreviewScrimTapped(object sender, TappedRoutedEventArgs e) => CloseQuickPreview();

    private async Task StepQuickPreviewAsync(int delta)
    {
        if (!QuickPreviewOpen || _quickEntry is null || _entries.Count == 0)
            return;
        var index = _entries.IndexOf(_quickEntry);
        if (index < 0)
            return;
        var next = Math.Clamp(index + delta, 0, _entries.Count - 1);
        if (next == index)
            return;
        var entry = _entries[next];
        SelectPaths([entry.Path]);
        await OpenQuickPreviewAsync(entry);
    }

    private async Task OpenQuickPreviewAsync(Entry entry)
    {
        var version = ++_quickVersion;
        _quickEntry = entry;
        _quickZoom = 1.0;
        _quickRotation = 0;
        _quickRaw = false;
        _quickPdf = null;
        _quickPdfPage = 0;
        _quickKind = "";
        QuickPreviewHost.Visibility = Visibility.Visible;
        RenderQuickShell(entry, "正在加载预览…", new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });

        PreviewResult result;
        try
        {
            result = await Task.Run(() => FilePreview.Read(entry.Path));
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (version != _quickVersion)
                return;
            _quickKind = "properties";
            RenderQuickShell(entry, exception.Message, QuickPropertiesView(entry, exception.Message));
            return;
        }
        if (version != _quickVersion)
            return;
        _quickKind = result.Kind;
        switch (result.Kind)
        {
            case "image":
                await RenderQuickImageAsync(entry, result, version);
                break;
            case "text":
                RenderQuickText(entry, result);
                break;
            case "pdf":
                await RenderQuickPdfAsync(entry, version);
                break;
            case "folder":
                await RenderQuickFolderAsync(entry, version);
                break;
            default:
                RenderQuickShell(entry, result.Note, QuickPropertiesView(entry, result.Note));
                break;
        }
    }

    private void RenderQuickShell(Entry entry, string subtitle, UIElement body, params UIElement[] controls)
    {
        var p = _ui.P;
        var index = _entries.IndexOf(entry);
        var prev = _ui.IconButton(Glyph.Back);
        prev.IsEnabled = index > 0;
        ToolTipService.SetToolTip(prev, QuickPreviewScrollable ? "上一个文件（Alt+←）" : "上一个文件（←）");
        prev.Click += async (_, _) => await StepQuickPreviewAsync(-1);
        var next = _ui.IconButton(Glyph.Forward);
        next.IsEnabled = index >= 0 && index < _entries.Count - 1;
        ToolTipService.SetToolTip(next, QuickPreviewScrollable ? "下一个文件（Alt+→）" : "下一个文件（→）");
        next.Click += async (_, _) => await StepQuickPreviewAsync(1);

        var open = _ui.Secondary("用默认程序打开", Glyph.Open);
        ToolTipService.SetToolTip(open, "Enter");
        open.Click += async (_, _) =>
        {
            CloseQuickPreview();
            await OpenEntryAsync(entry);
        };
        var close = _ui.IconButton(Glyph.Cancel);
        ToolTipService.SetToolTip(close, "关闭预览（空格 / Esc）");
        close.Click += (_, _) => CloseQuickPreview();

        var right = Ui.H(Space1, [.. controls, prev, next, open, close]);
        right.VerticalAlignment = VerticalAlignment.Center;
        var title = Ui.V(2, _ui.Text(entry.Name, FontSubtitle, bold: true), _ui.Caption(subtitle));
        var header = new Border
        {
            Padding = new Thickness(Space4, Space3, Space3, Space3),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Ui.Brush(p.Stroke),
            Child = Ui.Columns("auto,*,auto", Space3, _ui.KindIcon(entry.Kind, 32), title, right),
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(header);
        Grid.SetRow((FrameworkElement)body, 1);
        layout.Children.Add(body);
        QuickPreviewSlot.Content = layout;
    }

    private async Task RenderQuickImageAsync(Entry entry, PreviewResult result, int version)
    {
        byte[] bytes;
        try
        {
            bytes = await Task.Run(() => File.ReadAllBytes(entry.Path));
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (version == _quickVersion)
                RenderQuickShell(entry, exception.Message, QuickPropertiesView(entry, exception.Message));
            return;
        }
        if (version != _quickVersion)
            return;
        var bitmap = new BitmapImage();
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
        }
        catch (Exception)
        {
            if (version == _quickVersion)
                RenderQuickShell(entry, "无法解码这张图片，请用默认程序查看。", QuickPropertiesView(entry, "无法解码这张图片。"));
            return;
        }
        if (version != _quickVersion)
            return;

        var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var transform = new CompositeTransform();
        image.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        image.RenderTransform = transform;
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(_ui.P.SurfaceSunken),
            Padding = new Thickness(Space4),
            Content = image,
        };
        var zoomLabel = _ui.Caption("100%");
        zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        void ApplyTransform()
        {
            transform.ScaleX = transform.ScaleY = _quickZoom;
            transform.Rotation = _quickRotation;
            zoomLabel.Text = $"{(int)Math.Round(_quickZoom * 100)}%";
        }

        var zoomOut = _ui.Subtle("−");
        zoomOut.Click += (_, _) => { _quickZoom = Math.Max(0.25, Math.Round(_quickZoom - 0.25, 2)); ApplyTransform(); };
        var zoomIn = _ui.Subtle("+");
        zoomIn.Click += (_, _) => { _quickZoom = Math.Min(4.0, Math.Round(_quickZoom + 0.25, 2)); ApplyTransform(); };
        var reset = _ui.Subtle("重置");
        reset.Click += (_, _) => { _quickZoom = 1.0; _quickRotation = 0; ApplyTransform(); };
        var rotate = _ui.Subtle("旋转 90°", Glyph.Refresh);
        rotate.Click += (_, _) => { _quickRotation = (_quickRotation + 90) % 360; ApplyTransform(); };

        var info = (result.Note.Length > 0 ? result.Note + " · " : "") + Format.Size(entry.Size);
        RenderQuickShell(entry, info, scroller, zoomOut, zoomLabel, zoomIn, rotate, reset);
    }

    private void RenderQuickText(Entry entry, PreviewResult result)
    {
        var ext = Files.Extension(entry.Name);
        var isMarkdown = ext is "md" or "markdown";
        var isCsv = ext is "csv" or "tsv";
        var text = result.Text ?? "";
        var controls = new List<UIElement>();
        if (isMarkdown || isCsv)
        {
            var toggle = _ui.Subtle(_quickRaw ? "排版视图" : "纯文本");
            toggle.Click += (_, _) =>
            {
                _quickRaw = !_quickRaw;
                RenderQuickText(entry, result);
            };
            controls.Add(toggle);
        }
        UIElement content = !_quickRaw && isCsv ? BuildCsvView(text, ext == "tsv" ? '\t' : ',')
            : !_quickRaw && isMarkdown ? BuildMarkdownView(text)
            : new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Cascadia Mono,Consolas,Microsoft YaHei UI"),
                FontSize = 13,
                Foreground = Ui.Brush(_ui.P.TextPrimary),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(_ui.P.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = content,
        };
        var note = $"{Format.Size(entry.Size)} · {result.Note}";
        RenderQuickShell(entry, note, body, [.. controls]);
    }

    private UIElement BuildMarkdownView(string text)
    {
        var p = _ui.P;
        var panel = Ui.V(Space2);
        var inCode = false;
        var codeLines = new List<string>();
        void FlushCode()
        {
            if (codeLines.Count == 0)
                return;
            panel.Children.Add(new Border
            {
                Background = Ui.Brush(p.SurfaceSunken),
                BorderBrush = Ui.Brush(p.Stroke),
                BorderThickness = new Thickness(1),
                CornerRadius = RadiusMedium,
                Padding = new Thickness(Space3),
                Child = new TextBlock
                {
                    Text = string.Join("\n", codeLines),
                    FontFamily = new FontFamily("Cascadia Mono,Consolas,Microsoft YaHei UI"),
                    FontSize = 12,
                    Foreground = Ui.Brush(p.TextPrimary),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
            });
            codeLines.Clear();
        }
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n').Take(400))
        {
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode)
                    FlushCode();
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                codeLines.Add(raw);
                continue;
            }
            if (trimmed.Length == 0)
                continue;
            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                var h = _ui.Text(trimmed[4..], FontSubtitle, bold: true, wrap: true);
                h.Margin = new Thickness(0, Space2, 0, 0);
                panel.Children.Add(h);
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                var h = _ui.Text(trimmed[3..], 17, bold: true, wrap: true);
                h.Margin = new Thickness(0, Space3, 0, 0);
                panel.Children.Add(h);
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                var h = _ui.Title(trimmed[2..]);
                h.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(h);
            }
            else if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                panel.Children.Add(new Border
                {
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    BorderBrush = Ui.Brush(p.Accent),
                    Padding = new Thickness(Space3, Space1, Space2, Space1),
                    Child = _ui.Text(trimmed[2..], FontBody, p.TextSecondary, wrap: true),
                });
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var bullet = _ui.Text("•  " + trimmed[2..], FontBody, wrap: true);
                bullet.Margin = new Thickness(Space2, 0, 0, 0);
                panel.Children.Add(bullet);
            }
            else
            {
                var para = _ui.Text(raw, FontBody, wrap: true);
                para.IsTextSelectionEnabled = true;
                panel.Children.Add(para);
            }
        }
        FlushCode();
        return panel;
    }

    private UIElement BuildCsvView(string text, char separator)
    {
        var p = _ui.P;
        var rows = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Take(200).Select(line => SplitCsvLine(line, separator)).ToList();
        var columns = Math.Clamp(rows.Count == 0 ? 1 : rows.Max(r => r.Count), 1, 20);
        var grid = new Grid { RowSpacing = 0, ColumnSpacing = 0 };
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++)
            {
                var value = c < rows[r].Count ? rows[r][c] : "";
                var cell = new Border
                {
                    Padding = new Thickness(Space3, 6, Space3, 6),
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    BorderBrush = Ui.Brush(p.Stroke),
                    Background = r == 0 ? Ui.Brush(p.SurfaceSunken) : Transparent,
                    Child = _ui.Text(value, FontCaption, r == 0 ? p.TextPrimary : p.TextSecondary, bold: r == 0),
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            BorderThickness = new Thickness(1, 1, 0, 0),
            BorderBrush = Ui.Brush(p.Stroke),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = grid,
        };
    }

    private static List<string> SplitCsvLine(string line, char separator)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (ch == separator && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        fields.Add(current.ToString());
        return fields;
    }

    private async Task RenderQuickPdfAsync(Entry entry, int version)
    {
        try
        {
            var bytes = await Task.Run(() => File.ReadAllBytes(entry.Path));
            if (version != _quickVersion)
                return;
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var pdf = await PdfDocument.LoadFromStreamAsync(stream);
            if (version != _quickVersion)
                return;
            _quickPdf = pdf;
            _quickPdfPage = 0;
            await ShowQuickPdfPageAsync(entry, version);
        }
        catch (Exception exception)
        {
            if (version == _quickVersion)
                RenderQuickShell(entry, "无法渲染此 PDF，请用默认程序打开。", QuickPropertiesView(entry, exception.Message));
        }
    }

    private async Task ShowQuickPdfPageAsync(Entry entry, int version)
    {
        if (_quickPdf is null || _quickPdf.PageCount == 0 || version != _quickVersion)
            return;
        var index = Math.Clamp(_quickPdfPage, 0, (int)_quickPdf.PageCount - 1);
        _quickPdfPage = index;
        using var page = _quickPdf.GetPage((uint)index);
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Clamp(page.Size.Width * 1.6 * _quickZoom, 300, 3200),
        });
        if (version != _quickVersion)
            return;
        output.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(output);
        if (version != _quickVersion)
            return;

        var prevPage = _ui.Subtle("上一页");
        prevPage.IsEnabled = index > 0;
        prevPage.Click += async (_, _) => { _quickPdfPage--; await ShowQuickPdfPageAsync(entry, version); };
        var nextPage = _ui.Subtle("下一页");
        nextPage.IsEnabled = index < (int)_quickPdf.PageCount - 1;
        nextPage.Click += async (_, _) => { _quickPdfPage++; await ShowQuickPdfPageAsync(entry, version); };
        var zoomOut = _ui.Subtle("−");
        zoomOut.Click += async (_, _) => { _quickZoom = Math.Max(0.5, Math.Round(_quickZoom - 0.25, 2)); await ShowQuickPdfPageAsync(entry, version); };
        var zoomIn = _ui.Subtle("+");
        zoomIn.Click += async (_, _) => { _quickZoom = Math.Min(2.5, Math.Round(_quickZoom + 0.25, 2)); await ShowQuickPdfPageAsync(entry, version); };

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(_ui.P.SurfaceSunken),
            Padding = new Thickness(Space4),
            Content = new Image { Source = bitmap, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center },
        };
        RenderQuickShell(entry, $"第 {index + 1} 页，共 {_quickPdf.PageCount} 页 · {Format.Size(entry.Size)}", scroller, prevPage, nextPage, zoomOut, zoomIn);
    }

    private async Task RenderQuickFolderAsync(Entry entry, int version)
    {
        var summary = await Task.Run(() => SummarizeFolder(entry.Path));
        if (version != _quickVersion)
            return;
        var p = _ui.P;
        var stats = Ui.H(Space4,
            _ui.Card(Ui.V(2, _ui.Caption("文件夹"), _ui.Text(summary.Folders.ToString("N0"), FontTitle, bold: true)), Space3),
            _ui.Card(Ui.V(2, _ui.Caption("文件"), _ui.Text(summary.Files.ToString("N0"), FontTitle, bold: true)), Space3),
            _ui.Card(Ui.V(2, _ui.Caption(summary.Capped ? "已统计大小（前 5,000 项）" : "总大小"), _ui.Text(Format.Size(summary.Bytes), FontTitle, bold: true)), Space3));
        var recent = Ui.V(Space1, _ui.Subtitle("最近修改的文件"));
        if (summary.Recent.Count == 0)
            recent.Children.Add(_ui.Caption("这个文件夹里还没有文件。"));
        foreach (var file in summary.Recent)
        {
            var row = _ui.Card(Ui.Columns("auto,*,auto,auto", Space3,
                _ui.KindIcon(FileKinds.Of(file.Name, false), 24),
                Ui.V(2, _ui.Text(file.Name), _ui.Caption(Path.GetRelativePath(entry.Path, Path.GetDirectoryName(file.FullName) ?? entry.Path))),
                _ui.Number(Format.Size(file.Length)),
                _ui.Number(file.LastWriteTime.ToString("yyyy-MM-dd HH:mm"))), Space2);
            var target = file.FullName;
            row.Tapped += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); } catch { }
            };
            recent.Children.Add(row);
        }
        var openFolder = _ui.Primary("进入此文件夹", Glyph.Folder);
        openFolder.Click += async (_, _) =>
        {
            CloseQuickPreview();
            await NavigateAsync(new Location(entry.Path, null));
        };
        var body = new ScrollViewer
        {
            Background = Ui.Brush(p.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = Ui.V(Space4, stats, recent, openFolder),
        };
        RenderQuickShell(entry, $"{summary.Folders} 个文件夹，{summary.Files} 个文件 · {Format.Size(summary.Bytes)}", body);
    }

    private sealed record FolderSummary(int Folders, int Files, long Bytes, bool Capped, List<FileInfo> Recent);

    private static FolderSummary SummarizeFolder(string folder)
    {
        var folders = 0;
        var files = 0;
        long bytes = 0;
        var capped = false;
        var recent = new List<FileInfo>();
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
            {
                if (info.Name.StartsWith(".guixu-", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (folders + files >= 5000)
                {
                    capped = true;
                    break;
                }
                if ((info.Attributes & FileAttributes.Directory) != 0)
                {
                    folders++;
                }
                else if (info is FileInfo file)
                {
                    files++;
                    bytes += file.Length;
                    recent.Add(file);
                }
            }
        }
        catch (Exception)
        {
        }
        return new FolderSummary(folders, files, bytes, capped, [.. recent.OrderByDescending(f => f.LastWriteTimeUtc).Take(10)]);
    }

    private UIElement QuickPropertiesView(Entry entry, string note)
    {
        var p = _ui.P;
        Grid Property(string label, string value) => Ui.Columns("84,*", Space2, _ui.Caption(label), _ui.Text(value, wrap: true));
        var props = Ui.V(Space2,
            Property("类型", Places.TypeName(entry.Name, entry.IsFolder)),
            Property("修改时间", entry.ModifiedText),
            Property("位置", Path.GetDirectoryName(entry.Path) ?? entry.Path));
        if (!entry.IsFolder)
            props.Children.Insert(1, Property("大小", $"{Format.Size(entry.Size)}（{entry.Size:N0} 字节）"));
        var open = _ui.Primary("用默认程序打开", Glyph.Open);
        open.HorizontalAlignment = HorizontalAlignment.Center;
        open.Click += async (_, _) =>
        {
            CloseQuickPreview();
            await OpenEntryAsync(entry);
        };
        var box = Ui.V(Space4,
            new Border { Child = _ui.KindIcon(entry.Kind, 72), HorizontalAlignment = HorizontalAlignment.Center },
            new TextBlock { Text = note, FontSize = FontBody, Foreground = Ui.Brush(p.TextSecondary), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap },
            _ui.Card(props, Space4),
            open);
        box.MaxWidth = 480;
        box.VerticalAlignment = VerticalAlignment.Center;
        box.HorizontalAlignment = HorizontalAlignment.Center;
        return new Grid { Background = Ui.Brush(p.SurfaceContent), Padding = new Thickness(Space6), Children = { box } };
    }
}

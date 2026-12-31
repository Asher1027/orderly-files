using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.Json.Serialization;
using Guixu.App.Design;
using Guixu.App.Explorer;
using Guixu.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

internal sealed class IsolatedPreviewMeta
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("hasImage")] public bool HasImage { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("handlerName")] public string? HandlerName { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

internal sealed record IsolatedPreviewOutcome(bool Ok, IsolatedPreviewMeta? Meta, byte[]? ImageBytes, string FallbackNote);

/// <summary>
/// 可复用的空格键快速预览控制器：供主窗口、全局快速搜索条和悬浮球最近文件列表共用。
/// 全程只读且把文件读进内存流再解码，不锁定原文件；支持固定在最前对照，按空格或 Esc 立刻关闭。
/// </summary>
internal sealed class QuickPreviewPresenter(
    Window ownerWindow,
    FrameworkElement hostOverlay,
    ContentPresenter slot,
    Func<Ui> getUi,
    Func<IReadOnlyList<Entry>> getSiblings,
    Action<Entry>? onSelectSibling,
    Func<Entry, Task> onOpenDefault,
    Func<string, Task>? onEnterFolder = null,
    Action? onClosed = null)
{
    private static readonly SolidColorBrush TransparentBrush = new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    private Entry? _entry;
    private int _version;
    private double _zoom = 1.0;
    private int _rotation;
    private bool _raw;
    private PdfDocument? _pdf;
    private int _pdfPage;
    private MediaPlayer? _mediaPlayer;
    private string _kind = "";
    private bool _pinnedTopmost;
    private bool _wasTopmostBeforePin;

    public Entry? CurrentEntry => _entry;
    public bool IsOpen => hostOverlay.Visibility == Visibility.Visible;
    public bool IsScrollable => _kind is "text" or "pdf" or "folder" or "archive" or "office";

    public void Close()
    {
        if (!IsOpen)
            return;
        _version++;
        _entry = null;
        _pdf = null;
        ReleaseMedia();
        _kind = "";
        if (_pinnedTopmost && ownerWindow.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = _wasTopmostBeforePin;
            _pinnedTopmost = false;
        }
        slot.Content = null;
        hostOverlay.Visibility = Visibility.Collapsed;
        onClosed?.Invoke();
    }

    /// <summary>窗口销毁阶段的安全清理：只释放媒体与状态，不触碰已失效的 AppWindow 或焦点。</summary>
    public void DisposeForWindowClose()
    {
        _version++;
        _entry = null;
        _pdf = null;
        ReleaseMedia();
        _kind = "";
        _pinnedTopmost = false;
    }

    private void ReleaseMedia()
    {
        if (_mediaPlayer is null)
            return;
        try
        {
            _mediaPlayer.Pause();
            _mediaPlayer.Source = null;
            _mediaPlayer.Dispose();
        }
        catch { }
        _mediaPlayer = null;
    }

    public async Task StepAsync(int delta)
    {
        var list = getSiblings();
        if (!IsOpen || _entry is null || list.Count == 0)
            return;
        var index = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Path, _entry.Path, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }
        if (index < 0)
            return;
        var next = Math.Clamp(index + delta, 0, list.Count - 1);
        if (next == index)
            return;
        var target = list[next];
        onSelectSibling?.Invoke(target);
        await OpenAsync(target);
    }

    public async Task OpenAsync(Entry entry)
    {
        var version = ++_version;
        _entry = entry;
        _zoom = 1.0;
        _rotation = 0;
        _raw = false;
        _pdf = null;
        _pdfPage = 0;
        ReleaseMedia();
        _kind = "";
        hostOverlay.Visibility = Visibility.Visible;
        RenderShell(entry, "正在加载预览…", new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });

        PreviewResult result;
        try
        {
            result = await Task.Run(() => FilePreview.Read(entry.Path));
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (version != _version)
                return;
            _kind = "properties";
            RenderShell(entry, exception.Message, PropertiesView(entry, exception.Message));
            return;
        }
        if (version != _version)
            return;
        _kind = result.Kind;
        switch (result.Kind)
        {
            case "image":
                await RenderImageAsync(entry, result, version);
                break;
            case "text":
                RenderText(entry, result);
                break;
            case "pdf":
                await RenderPdfAsync(entry, version);
                break;
            case "archive":
                RenderArchive(entry, result);
                break;
            case "audio" or "video":
                RenderMedia(entry, isVideo: result.Kind == "video");
                break;
            case "office":
                await RenderOfficeIsolatedAsync(entry, version);
                break;
            case "folder":
                await RenderFolderAsync(entry, version);
                break;
            default:
                RenderShell(entry, result.Note, PropertiesView(entry, result.Note));
                break;
        }
    }

    private void RenderShell(Entry entry, string subtitle, UIElement body, params UIElement[] controls)
    {
        var ui = getUi();
        var p = ui.P;
        var siblings = getSiblings();
        var index = -1;
        for (var i = 0; i < siblings.Count; i++)
        {
            if (string.Equals(siblings[i].Path, entry.Path, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        var prev = ui.IconButton(Glyph.Back);
        prev.IsEnabled = index > 0;
        ToolTipService.SetToolTip(prev, IsScrollable ? "上一个文件（Alt+←）" : "上一个文件（←）");
        prev.Click += async (_, _) => await StepAsync(-1);

        var next = ui.IconButton(Glyph.Forward);
        next.IsEnabled = index >= 0 && index < siblings.Count - 1;
        ToolTipService.SetToolTip(next, IsScrollable ? "下一个文件（Alt+→）" : "下一个文件（→）");
        next.Click += async (_, _) => await StepAsync(1);

        var pin = _pinnedTopmost ? ui.Primary("已置顶", Glyph.Pin) : ui.Subtle("置顶对照", Glyph.Pin);
        pin.Click += (_, _) =>
        {
            if (ownerWindow.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                if (!_pinnedTopmost)
                {
                    _wasTopmostBeforePin = presenter.IsAlwaysOnTop;
                    presenter.IsAlwaysOnTop = true;
                    _pinnedTopmost = true;
                }
                else
                {
                    presenter.IsAlwaysOnTop = _wasTopmostBeforePin;
                    _pinnedTopmost = false;
                }
                RenderShell(entry, subtitle, body, controls);
            }
        };

        var open = ui.Secondary("用默认程序打开", Glyph.Open);
        ToolTipService.SetToolTip(open, "Enter");
        open.Click += async (_, _) =>
        {
            Close();
            await onOpenDefault(entry);
        };
        var close = ui.IconButton(Glyph.Cancel);
        ToolTipService.SetToolTip(close, "关闭预览（空格 / Esc）");
        close.Click += (_, _) => Close();

        var right = Ui.H(Space1, [.. controls, pin, prev, next, open, close]);
        right.VerticalAlignment = VerticalAlignment.Center;
        var title = Ui.V(2, ui.Text(entry.Name, FontSubtitle, bold: true), ui.Caption(subtitle));
        var header = new Border
        {
            Padding = new Thickness(Space4, Space3, Space3, Space3),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Ui.Brush(p.Stroke),
            Child = Ui.Columns("auto,*,auto", Space3, ui.KindIcon(entry.Kind, 32), title, right),
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(header);
        Grid.SetRow((FrameworkElement)body, 1);
        layout.Children.Add(body);
        slot.Content = layout;
    }

    private async Task RenderImageAsync(Entry entry, PreviewResult result, int version)
    {
        var ui = getUi();
        byte[] bytes;
        try
        {
            bytes = await Task.Run(() => File.ReadAllBytes(entry.Path));
        }
        catch (Exception exception) when (Errors.IsExpected(exception))
        {
            if (version == _version)
                RenderShell(entry, exception.Message, PropertiesView(entry, exception.Message));
            return;
        }
        if (version != _version)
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
            if (version == _version)
                RenderShell(entry, "无法解码这张图片，请用默认程序查看。", PropertiesView(entry, "无法解码这张图片。"));
            return;
        }
        if (version != _version)
            return;

        var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var transform = new CompositeTransform();
        image.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        image.RenderTransform = transform;
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(ui.P.SurfaceSunken),
            Padding = new Thickness(Space4),
            Content = image,
        };
        var zoomLabel = ui.Caption("100%");
        zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        void ApplyTransform()
        {
            transform.ScaleX = transform.ScaleY = _zoom;
            transform.Rotation = _rotation;
            zoomLabel.Text = $"{(int)Math.Round(_zoom * 100)}%";
        }

        var zoomOut = ui.Subtle("−");
        zoomOut.Click += (_, _) => { _zoom = Math.Max(0.25, Math.Round(_zoom - 0.25, 2)); ApplyTransform(); };
        var zoomIn = ui.Subtle("+");
        zoomIn.Click += (_, _) => { _zoom = Math.Min(4.0, Math.Round(_zoom + 0.25, 2)); ApplyTransform(); };
        var reset = ui.Subtle("重置");
        reset.Click += (_, _) => { _zoom = 1.0; _rotation = 0; ApplyTransform(); };
        var rotate = ui.Subtle("旋转 90°", Glyph.Refresh);
        rotate.Click += (_, _) => { _rotation = (_rotation + 90) % 360; ApplyTransform(); };

        var info = (result.Note.Length > 0 ? result.Note + " · " : "") + Format.Size(entry.Size);
        RenderShell(entry, info, scroller, zoomOut, zoomLabel, zoomIn, rotate, reset);
    }

    private void RenderText(Entry entry, PreviewResult result)
    {
        var ui = getUi();
        var ext = Files.Extension(entry.Name);
        var isMarkdown = ext is "md" or "markdown";
        var isCsv = ext is "csv" or "tsv";
        var text = result.Text ?? "";
        var controls = new List<UIElement>();
        if (isMarkdown || isCsv)
        {
            var toggle = ui.Subtle(_raw ? "排版视图" : "纯文本");
            toggle.Click += (_, _) =>
            {
                _raw = !_raw;
                RenderText(entry, result);
            };
            controls.Add(toggle);
        }
        UIElement content = !_raw && isCsv ? BuildCsvView(ui, text, ext == "tsv" ? '\t' : ',')
            : !_raw && isMarkdown ? BuildMarkdownView(ui, text)
            : new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Cascadia Mono,Consolas,Microsoft YaHei UI"),
                FontSize = 13,
                Foreground = Ui.Brush(ui.P.TextPrimary),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(ui.P.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = content,
        };
        var note = $"{Format.Size(entry.Size)} · {result.Note}";
        RenderShell(entry, note, body, [.. controls]);
    }

    private static UIElement BuildMarkdownView(Ui ui, string text)
    {
        var p = ui.P;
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
                var h = ui.Text(trimmed[4..], FontSubtitle, bold: true, wrap: true);
                h.Margin = new Thickness(0, Space2, 0, 0);
                panel.Children.Add(h);
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                var h = ui.Text(trimmed[3..], 17, bold: true, wrap: true);
                h.Margin = new Thickness(0, Space3, 0, 0);
                panel.Children.Add(h);
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                var h = ui.Title(trimmed[2..]);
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
                    Child = ui.Text(trimmed[2..], FontBody, p.TextSecondary, wrap: true),
                });
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var bullet = ui.Text("•  " + trimmed[2..], FontBody, wrap: true);
                bullet.Margin = new Thickness(Space2, 0, 0, 0);
                panel.Children.Add(bullet);
            }
            else
            {
                var para = ui.Text(raw, FontBody, wrap: true);
                para.IsTextSelectionEnabled = true;
                panel.Children.Add(para);
            }
        }
        FlushCode();
        return panel;
    }

    private static UIElement BuildCsvView(Ui ui, string text, char separator)
    {
        var p = ui.P;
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
                    Background = r == 0 ? Ui.Brush(p.SurfaceSunken) : TransparentBrush,
                    Child = ui.Text(value, FontCaption, r == 0 ? p.TextPrimary : p.TextSecondary, bold: r == 0),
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

    private async Task RenderPdfAsync(Entry entry, int version)
    {
        try
        {
            var bytes = await Task.Run(() => File.ReadAllBytes(entry.Path));
            if (version != _version)
                return;
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var pdf = await PdfDocument.LoadFromStreamAsync(stream);
            if (version != _version)
                return;
            _pdf = pdf;
            _pdfPage = 0;
            await ShowPdfPageAsync(entry, version);
        }
        catch (Exception exception)
        {
            if (version == _version)
                RenderShell(entry, "无法渲染此 PDF，请用默认程序打开。", PropertiesView(entry, exception.Message));
        }
    }

    private async Task ShowPdfPageAsync(Entry entry, int version)
    {
        if (_pdf is null || _pdf.PageCount == 0 || version != _version)
            return;
        var ui = getUi();
        var index = Math.Clamp(_pdfPage, 0, (int)_pdf.PageCount - 1);
        _pdfPage = index;
        using var page = _pdf.GetPage((uint)index);
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Clamp(page.Size.Width * 1.6 * _zoom, 300, 3200),
        });
        if (version != _version)
            return;
        output.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(output);
        if (version != _version)
            return;

        var prevPage = ui.Subtle("上一页");
        prevPage.IsEnabled = index > 0;
        prevPage.Click += async (_, _) => { _pdfPage--; await ShowPdfPageAsync(entry, version); };
        var nextPage = ui.Subtle("下一页");
        nextPage.IsEnabled = index < (int)_pdf.PageCount - 1;
        nextPage.Click += async (_, _) => { _pdfPage++; await ShowPdfPageAsync(entry, version); };
        var zoomOut = ui.Subtle("−");
        zoomOut.Click += async (_, _) => { _zoom = Math.Max(0.5, Math.Round(_zoom - 0.25, 2)); await ShowPdfPageAsync(entry, version); };
        var zoomIn = ui.Subtle("+");
        zoomIn.Click += async (_, _) => { _zoom = Math.Min(2.5, Math.Round(_zoom + 0.25, 2)); await ShowPdfPageAsync(entry, version); };

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Ui.Brush(ui.P.SurfaceSunken),
            Padding = new Thickness(Space4),
            Content = new Image { Source = bitmap, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center },
        };
        RenderShell(entry, $"第 {index + 1} 页，共 {_pdf.PageCount} 页 · {Format.Size(entry.Size)}", scroller, prevPage, nextPage, zoomOut, zoomIn);
    }

    private void RenderArchive(Entry entry, PreviewResult result)
    {
        var ui = getUi();
        var p = ui.P;
        var entries = result.ArchiveEntries ?? [];
        if (entries.Count == 0)
        {
            RenderShell(entry, result.Note, PropertiesView(entry, result.Note));
            return;
        }

        var list = Ui.V(2);
        var header = new Border
        {
            Padding = new Thickness(Space3, Space2, Space3, Space2),
            Background = Ui.Brush(p.SurfaceSunken),
            CornerRadius = RadiusSmall,
            Child = Ui.Columns("*,96,96", Space3, ui.Caption("内部路径（不解压）"), ui.Number("原大小"), ui.Number("压缩后")),
        };
        list.Children.Add(header);

        foreach (var item in entries)
        {
            var kind = item.IsDirectory ? "folder" : FileKinds.Of(Path.GetFileName(item.Path.TrimEnd('/', '\\')), false);
            var row = new Border
            {
                Padding = new Thickness(Space3, 5, Space3, 5),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = Ui.Brush(Ui.Tint(p.Stroke, 0x80)),
                Child = Ui.Columns("*,96,96", Space3,
                    Ui.H(Space2, ui.KindIcon(kind, 20), ui.Text(item.Path, FontCaption)),
                    ui.Number(item.IsDirectory ? "文件夹" : Format.Size(item.Size)),
                    ui.Number(item.IsDirectory ? "" : Format.Size(item.CompressedSize))),
            };
            list.Children.Add(row);
        }

        var scroller = new ScrollViewer
        {
            Background = Ui.Brush(p.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = list,
        };
        RenderShell(entry, $"{Format.Size(entry.Size)} · {result.Note}", scroller);
    }

    private void RenderMedia(Entry entry, bool isVideo)
    {
        var ui = getUi();
        var p = ui.P;
        ReleaseMedia();

        var subtitleText = ui.Caption($"{(isVideo ? "视频" : "音频")} · {Format.Size(entry.Size)}");
        var player = new MediaPlayer { AutoPlay = false };
        _mediaPlayer = player;
        var element = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinHeight = isVideo ? 360 : 120,
        };
        element.SetMediaPlayer(player);

        player.MediaOpened += (sender, _) =>
        {
            var dur = sender.PlaybackSession.NaturalDuration;
            var w = sender.PlaybackSession.NaturalVideoWidth;
            var h = sender.PlaybackSession.NaturalVideoHeight;
            ownerWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (_mediaPlayer != sender)
                    return;
                var durText = dur.TotalHours >= 1 ? dur.ToString(@"hh\:mm\:ss") : dur.ToString(@"mm\:ss");
                subtitleText.Text = isVideo && w > 0
                    ? $"视频 · {w} × {h} · 时长 {durText} · {Format.Size(entry.Size)}"
                    : $"{(isVideo ? "视频" : "音频")} · 时长 {durText} · {Format.Size(entry.Size)}";
            });
        };

        try
        {
            player.Source = MediaSource.CreateFromUri(new Uri(entry.Path));
        }
        catch (Exception ex)
        {
            ReleaseMedia();
            RenderShell(entry, "无法内嵌播放此媒体文件。", PropertiesView(entry, ex.Message));
            return;
        }

        var body = new Grid
        {
            Background = Ui.Brush(p.SurfaceSunken),
            Padding = new Thickness(Space4),
            RowDefinitions =
            {
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
            },
        };
        subtitleText.Margin = new Thickness(0, 0, 0, Space2);
        body.Children.Add(subtitleText);
        Grid.SetRow(element, 1);
        body.Children.Add(element);

        RenderShell(entry, $"{(isVideo ? "视频内嵌播放" : "音频内嵌播放")} · {Format.Size(entry.Size)}", body);
    }

    private async Task RenderOfficeIsolatedAsync(Entry entry, int version)
    {
        var outcome = await RunIsolatedHostAsync(entry.Path);
        if (version != _version)
            return;
        if (!outcome.Ok || outcome.Meta is null)
        {
            RenderShell(entry, outcome.FallbackNote, PropertiesView(entry, outcome.FallbackNote));
            return;
        }

        var ui = getUi();
        var p = ui.P;
        var stack = Ui.V(Space4);

        if (outcome.Meta.HandlerName is { Length: > 0 } handler)
            stack.Children.Add(ui.Chip($"系统预览组件：{handler}", p.Accent, Glyph.Info));

        if (outcome.ImageBytes is { Length: > 0 } bmpBytes)
        {
            try
            {
                var bitmap = new BitmapImage();
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bmpBytes.AsBuffer());
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
                if (version != _version)
                    return;
                stack.Children.Add(ui.Card(new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    MaxHeight = 360,
                    HorizontalAlignment = HorizontalAlignment.Center,
                }, Space2));
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(outcome.Meta.Text))
        {
            stack.Children.Add(ui.Card(new TextBlock
            {
                Text = outcome.Meta.Text,
                FontSize = 13,
                Foreground = Ui.Brush(p.TextPrimary),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            }, Space4));
        }

        var scroller = new ScrollViewer
        {
            Background = Ui.Brush(p.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = stack,
        };
        var subtitle = string.IsNullOrWhiteSpace(outcome.Meta.Summary)
            ? $"独立预览宿主 · {Format.Size(entry.Size)}"
            : $"{outcome.Meta.Summary} · {Format.Size(entry.Size)}";
        RenderShell(entry, subtitle, scroller);
    }

    /// <summary>
    /// 在独立子进程 Guixu.PreviewHost 中渲染 Office 预览与系统缩略图；超时或崩溃时自动终止子进程并退回属性视图。
    /// </summary>
    internal static async Task<IsolatedPreviewOutcome> RunIsolatedHostAsync(string filePath, string? extraArgs = null, int timeoutMs = 4500)
    {
        var hostExe = FindPreviewHostExecutable();
        if (hostExe is null)
            return new IsolatedPreviewOutcome(false, null, null, "未找到独立预览宿主程序，已退回属性视图。");

        var tempDir = Path.Combine(Path.GetTempPath(), "guixu-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var metaFile = Path.Combine(tempDir, "meta.json");
        var imgFile = Path.Combine(tempDir, "thumb.bmp");
        try
        {
            var args = $"--file \"{filePath}\" --meta \"{metaFile}\" --image \"{imgFile}\"" + (string.IsNullOrWhiteSpace(extraArgs) ? "" : " " + extraArgs);
            using var proc = Process.Start(new ProcessStartInfo(hostExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null)
                return new IsolatedPreviewOutcome(false, null, null, "无法启动独立预览宿主，已退回属性视图。");

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new IsolatedPreviewOutcome(false, null, null, "预览组件响应超时，已安全终止并退回属性视图。");
            }

            if (proc.ExitCode != 0 || !File.Exists(metaFile))
                return new IsolatedPreviewOutcome(false, null, null, "第三方预览宿主异常退出，主程序不受影响，已退回属性视图。");

            var meta = JsonSerializer.Deserialize<IsolatedPreviewMeta>(await File.ReadAllTextAsync(metaFile));
            byte[]? imageBytes = meta?.HasImage == true && File.Exists(imgFile) ? await File.ReadAllBytesAsync(imgFile) : null;
            if (meta is null || !meta.Ok)
                return new IsolatedPreviewOutcome(false, meta, null, meta?.Error ?? "此文档暂无可用预览，请用默认程序打开。");

            return new IsolatedPreviewOutcome(true, meta, imageBytes, "");
        }
        catch (Exception ex)
        {
            return new IsolatedPreviewOutcome(false, null, null, "预览读取失败，已退回属性视图：" + ex.Message);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    internal static string? FindPreviewHostExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var beside = Path.Combine(baseDir, "Guixu.PreviewHost.exe");
        if (File.Exists(beside))
            return beside;
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var art = Path.Combine(dir.FullName, "artifacts", "preview-host", "Guixu.PreviewHost.exe");
            if (File.Exists(art))
                return art;
            var rel = Path.Combine(dir.FullName, "src", "Guixu.PreviewHost", "bin", "Release", "net10.0-windows", "win-x64", "Guixu.PreviewHost.exe");
            if (File.Exists(rel))
                return rel;
            var dbg = Path.Combine(dir.FullName, "src", "Guixu.PreviewHost", "bin", "Debug", "net10.0-windows", "win-x64", "Guixu.PreviewHost.exe");
            if (File.Exists(dbg))
                return dbg;
        }
        return null;
    }

    private async Task RenderFolderAsync(Entry entry, int version)
    {
        var summary = await Task.Run(() => SummarizeFolder(entry.Path));
        if (version != _version)
            return;
        var ui = getUi();
        var p = ui.P;
        var stats = Ui.H(Space4,
            ui.Card(Ui.V(2, ui.Caption("文件夹"), ui.Text(summary.Folders.ToString("N0"), FontTitle, bold: true)), Space3),
            ui.Card(Ui.V(2, ui.Caption("文件"), ui.Text(summary.Files.ToString("N0"), FontTitle, bold: true)), Space3),
            ui.Card(Ui.V(2, ui.Caption(summary.Capped ? "已统计大小（前 5,000 项）" : "总大小"), ui.Text(Format.Size(summary.Bytes), FontTitle, bold: true)), Space3));
        var recent = Ui.V(Space1, ui.Subtitle("最近修改的文件"));
        if (summary.Recent.Count == 0)
            recent.Children.Add(ui.Caption("这个文件夹里还没有文件。"));
        foreach (var file in summary.Recent)
        {
            var row = ui.Card(Ui.Columns("auto,*,auto,auto", Space3,
                ui.KindIcon(FileKinds.Of(file.Name, false), 24),
                Ui.V(2, ui.Text(file.Name), ui.Caption(Path.GetRelativePath(entry.Path, Path.GetDirectoryName(file.FullName) ?? entry.Path))),
                ui.Number(Format.Size(file.Length)),
                ui.Number(file.LastWriteTime.ToString("yyyy-MM-dd HH:mm"))), Space2);
            var target = file.FullName;
            row.Tapped += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); } catch { }
            };
            recent.Children.Add(row);
        }
        var content = Ui.V(Space4, stats, recent);
        if (onEnterFolder is not null)
        {
            var openFolder = ui.Primary("进入此文件夹", Glyph.Folder);
            openFolder.Click += async (_, _) =>
            {
                Close();
                await onEnterFolder(entry.Path);
            };
            content.Children.Add(openFolder);
        }
        var body = new ScrollViewer
        {
            Background = Ui.Brush(p.SurfaceContent),
            Padding = new Thickness(Space6, Space4, Space6, Space4),
            Content = content,
        };
        RenderShell(entry, $"{summary.Folders} 个文件夹，{summary.Files} 个文件 · {Format.Size(summary.Bytes)}", body);
    }

    private sealed record FolderSummary(int Folders, int Files, long Bytes, bool Capped, List<FileInfo> Recent);

    private static FolderSummary SummarizeFolder(string folder)
    {
        int folders = 0, files = 0;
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

    private UIElement PropertiesView(Entry entry, string note)
    {
        var ui = getUi();
        var p = ui.P;
        Grid Property(string label, string value) => Ui.Columns("84,*", Space2, ui.Caption(label), ui.Text(value, wrap: true));
        var props = Ui.V(Space2,
            Property("类型", Places.TypeName(entry.Name, entry.IsFolder)),
            Property("修改时间", entry.ModifiedText),
            Property("位置", Path.GetDirectoryName(entry.Path) ?? entry.Path));
        if (!entry.IsFolder)
            props.Children.Insert(1, Property("大小", $"{Format.Size(entry.Size)}（{entry.Size:N0} 字节）"));
        var open = ui.Primary("用默认程序打开", Glyph.Open);
        open.HorizontalAlignment = HorizontalAlignment.Center;
        open.Click += async (_, _) =>
        {
            Close();
            await onOpenDefault(entry);
        };
        var box = Ui.V(Space4,
            new Border { Child = ui.KindIcon(entry.Kind, 72), HorizontalAlignment = HorizontalAlignment.Center },
            new TextBlock { Text = note, FontSize = FontBody, Foreground = Ui.Brush(p.TextSecondary), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap },
            ui.Card(props, Space4),
            open);
        box.MaxWidth = 480;
        box.VerticalAlignment = VerticalAlignment.Center;
        box.HorizontalAlignment = HorizontalAlignment.Center;
        return new Grid { Background = Ui.Brush(p.SurfaceContent), Padding = new Thickness(Space6), Children = { box } };
    }
}

public sealed partial class MainWindow
{
    private QuickPreviewPresenter? _quickPresenter;

    private QuickPreviewPresenter QuickPresenter => _quickPresenter ??= new QuickPreviewPresenter(
        this,
        QuickPreviewHost,
        QuickPreviewSlot,
        () => _ui,
        () => _entries,
        target => SelectPaths([target.Path]),
        OpenEntryAsync,
        folder => NavigateAsync(new Location(folder, null)),
        () => FileList.Focus(FocusState.Programmatic));

    private Entry? _quickEntry => QuickPresenter.CurrentEntry;
    private bool QuickPreviewOpen => QuickPresenter.IsOpen;
    private bool QuickPreviewScrollable => QuickPresenter.IsScrollable;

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

    private void CloseQuickPreview() => QuickPresenter.Close();

    private void DisposeQuickPreviewOnClose() => _quickPresenter?.DisposeForWindowClose();

    private void OnQuickPreviewScrimTapped(object sender, TappedRoutedEventArgs e) => CloseQuickPreview();

    private Task StepQuickPreviewAsync(int delta) => QuickPresenter.StepAsync(delta);

    private Task OpenQuickPreviewAsync(Entry entry) => QuickPresenter.OpenAsync(entry);
}

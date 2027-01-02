using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App.Design;

/// <summary>常用图标（Segoe Fluent Icons）。界面只引用名字，不直接写字符码。</summary>
public static class Glyph
{
    public const string Folder = "", Document = "", Image = "", Sheet = "", Slides = "",
        Video = "", Audio = "", Archive = "", Code = "", App = "",
        Back = "", Forward = "", Up = "", Refresh = "", Search = "", More = "",
        Add = "", Copy = "", Paste = "", Rename = "", Delete = "", Undo = "",
        Star = "", StarFilled = "", Tag = "", Download = "", Desktop = "", Drive = "",
        Library = "", Automation = "", History = "", Recycle = "", Settings = "",
        Accept = "", Cancel = "", Info = "", Warning = "", List = "", Grid = "",
        Pin = "", Open = "", Clock = "", Sort = "", Edit = "", ChevronRight = "",
        ChevronDown = "", Close = "", Pause = "", Wand = "", Restore = "",
        Cut = "\uE8C6", NewFolder = "\uE8F4", Link = "\uE71B", NewWindow = "\uE8A7",
        Terminal = "\uE756", Shield = "\uE72E", Share = "\uE72D", OpenWith = "\uE7AC",
        Wallpaper = "\uE91B", Play = "\uE768", Locate = "\uE81D", Shortcut = "\uE8A7";
}

/// <summary>
/// 组件库：按钮、输入框、标签、列表行、侧栏项、卡片、通知条等。
/// 所有界面都用这里的组件拼出来，颜色、字号、圆角、间距只来自 <see cref="Tokens"/>。
/// </summary>
public sealed class Ui(Palette palette)
{
    public Palette P { get; } = palette;

    public static SolidColorBrush Brush(Color color) => new(color);

    public static Color Tint(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    public static Color Mix(Color from, Color to, double ratio)
    {
        var t = Math.Clamp(ratio, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * t),
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    // ── 文字与图标 ───────────────────────────────────────────

    public TextBlock Text(string text, double size = FontBody, Color? color = null, bool bold = false, bool wrap = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Brush(color ?? P.TextPrimary),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
    };

    public TextBlock Caption(string text, Color? color = null) => Text(text, FontCaption, color ?? P.TextSecondary);

    public TextBlock Title(string text) => Text(text, FontTitle, bold: true);

    public TextBlock Subtitle(string text) => Text(text, FontSubtitle, bold: true);

    /// <summary>大小、日期等数字：等宽数字，靠右。</summary>
    public TextBlock Number(string text, Color? color = null)
    {
        var block = Text(text, FontCaption, color ?? P.TextSecondary);
        block.FontFamily = new FontFamily(NumericFont);
        block.HorizontalAlignment = HorizontalAlignment.Right;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        return block;
    }

    public FontIcon Icon(string glyph, double size = 16, Color? color = null) => new()
    {
        Glyph = glyph,
        FontSize = size,
        FontFamily = new FontFamily(IconFont),
        Foreground = Brush(color ?? P.TextSecondary),
        VerticalAlignment = VerticalAlignment.Center,
    };

    // ── 布局 ─────────────────────────────────────────────────

    public static StackPanel H(double spacing, params UIElement[] children) => Stack(Orientation.Horizontal, spacing, children);

    public static StackPanel V(double spacing, params UIElement[] children) => Stack(Orientation.Vertical, spacing, children);

    private static StackPanel Stack(Orientation orientation, double spacing, UIElement[] children)
    {
        var panel = new StackPanel { Orientation = orientation, Spacing = spacing };
        foreach (var child in children)
            panel.Children.Add(child);
        return panel;
    }

    /// <summary>按列排一行。宽度写法："*"、"2*"、"auto" 或像素数。</summary>
    public static Grid Columns(string widths, double spacing, params UIElement[] children)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        foreach (var width in widths.Split(','))
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = width == "auto" ? GridLength.Auto
                    : width.EndsWith('*') ? new GridLength(width.Length > 1 ? double.Parse(width[..^1]) : 1, GridUnitType.Star)
                    : new GridLength(double.Parse(width)),
            });
        }
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn((FrameworkElement)children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    public Border Divider() => new() { Height = 1, Background = Brush(P.Stroke) };

    // ── 容器 ─────────────────────────────────────────────────

    /// <summary>卡片：用明度差和细描边分层，不加阴影。</summary>
    public Border Card(UIElement child, double padding = Space4) => new()
    {
        Child = child,
        Background = Brush(P.SurfaceRaised),
        BorderBrush = Brush(P.Stroke),
        BorderThickness = new Thickness(1),
        CornerRadius = RadiusLarge,
        Padding = new Thickness(padding),
    };

    public Border Panel(UIElement child, Color? background = null, double padding = 0) => new()
    {
        Child = child,
        Background = Brush(background ?? P.SurfaceContent),
        Padding = new Thickness(padding),
    };

    // ── 按钮与输入 ───────────────────────────────────────────

    private Button MakeButton(
        string text,
        string? glyph,
        Color background,
        Color foreground,
        Color? border,
        Color? hoverBackground = null,
        Color? pressedBackground = null,
        Color? hoverBorder = null,
        Color? pressedBorder = null)
    {
        var content = H(Space2);
        if (glyph is not null)
            content.Children.Add(Icon(glyph, 14, foreground));
        if (text.Length > 0)
            content.Children.Add(Text(text, FontBody, foreground));
        var restingBorder = border ?? Color.FromArgb(0, 0, 0, 0);
        var button = new Button
        {
            Content = content,
            Background = Brush(background),
            Foreground = Brush(foreground),
            BorderBrush = Brush(restingBorder),
            BorderThickness = new Thickness(border is null ? 0 : 1),
            CornerRadius = RadiusMedium,
            Padding = text.Length > 0 ? new Thickness(Space3, 6, Space3, 6) : new Thickness(Space2),
            MinHeight = 32,
        };
        var hoverBg = hoverBackground ?? P.Hover;
        var pressedBg = pressedBackground ?? hoverBg;
        var disabledBg = background.A == 0 ? background : Tint(background, 0x7A);
        var hoverBd = hoverBorder ?? restingBorder;
        var pressedBd = pressedBorder ?? hoverBd;
        var disabledBd = restingBorder.A == 0 ? restingBorder : Tint(restingBorder, 0x66);
        var disabledFg = Tint(foreground, 0x88);

        button.Resources["ButtonBackgroundPointerOver"] = Brush(hoverBg);
        button.Resources["ButtonBackgroundPressed"] = Brush(pressedBg);
        button.Resources["ButtonBackgroundDisabled"] = Brush(disabledBg);
        button.Resources["ButtonBorderBrushPointerOver"] = Brush(hoverBd);
        button.Resources["ButtonBorderBrushPressed"] = Brush(pressedBd);
        button.Resources["ButtonBorderBrushDisabled"] = Brush(disabledBd);
        button.Resources["ButtonForegroundPointerOver"] = Brush(foreground);
        button.Resources["ButtonForegroundPressed"] = Brush(foreground);
        button.Resources["ButtonForegroundDisabled"] = Brush(disabledFg);
        return button;
    }

    /// <summary>主按钮：一个界面里只应该有一个。悬停时略微淡化但保持高对比度清晰可见。</summary>
    public Button Primary(string text, string? glyph = null) => MakeButton(
        text, glyph, P.Accent, P.OnAccent, null,
        hoverBackground: Mix(P.Accent, P.SurfaceContent, 0.14),
        pressedBackground: P.AccentHover);

    public Button Secondary(string text, string? glyph = null) => MakeButton(
        text, glyph, P.SurfaceRaised, P.TextPrimary, P.Stroke,
        hoverBackground: Mix(P.SurfaceRaised, P.TextPrimary, 0.05),
        pressedBackground: Mix(P.SurfaceRaised, P.TextPrimary, 0.10),
        hoverBorder: P.Stroke,
        pressedBorder: P.Stroke);

    /// <summary>次要操作和工具条按钮：没有底色。</summary>
    public Button Subtle(string text, string? glyph = null) => MakeButton(
        text, glyph, Color.FromArgb(0, 0, 0, 0), P.TextPrimary, null,
        hoverBackground: P.Hover,
        pressedBackground: Tint(P.TextPrimary, 0x1A));

    public Button Danger(string text, string? glyph = null) => MakeButton(
        text, glyph, P.SurfaceRaised, P.Danger, Tint(P.Danger, 0x66),
        hoverBackground: Mix(P.SurfaceRaised, P.Danger, 0.09),
        pressedBackground: Mix(P.SurfaceRaised, P.Danger, 0.16),
        hoverBorder: P.Danger,
        pressedBorder: P.Danger);

    public Button IconButton(string glyph) => MakeButton(
        "", glyph, Color.FromArgb(0, 0, 0, 0), P.TextSecondary, null,
        hoverBackground: P.Hover,
        pressedBackground: Tint(P.TextPrimary, 0x1A));

    /// <summary>输入框外观（静态）：凹陷底色、8 圆角。</summary>
    public Border Input(string placeholder, string? glyph = null, double width = double.NaN, bool focused = false)
    {
        var content = H(Space2);
        if (glyph is not null)
            content.Children.Add(Icon(glyph, 14, P.TextTertiary));
        content.Children.Add(Text(placeholder, FontBody, focused ? P.TextPrimary : P.TextTertiary));
        return new Border
        {
            Child = content,
            Width = width,
            Height = 32,
            Background = Brush(focused ? P.SurfaceContent : P.SurfaceSunken),
            BorderBrush = Brush(focused ? P.Accent : P.Stroke),
            BorderThickness = new Thickness(focused ? 2 : 1),
            CornerRadius = RadiusMedium,
            Padding = new Thickness(Space3, 0, Space3, 0),
        };
    }

    // ── 标签、角标、通知 ─────────────────────────────────────

    /// <summary>标签：浅色底加同色文字。</summary>
    public Border Chip(string text, Color? color = null, string? glyph = null)
    {
        var tone = color ?? P.TextSecondary;
        var content = H(Space1);
        if (glyph is not null)
            content.Children.Add(Icon(glyph, 12, tone));
        content.Children.Add(Text(text, FontCaption, tone));
        return new Border
        {
            Child = content,
            Background = Brush(Tint(tone, 0x24)),
            CornerRadius = RadiusSmall,
            Padding = new Thickness(Space2, 2, Space2, 2),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
    }

    public Border Badge(string text, Color? color = null) => new()
    {
        Child = Text(text, 11, P.OnAccent, bold: true),
        Background = Brush(color ?? P.Accent),
        CornerRadius = new CornerRadius(9),
        MinWidth = 18,
        Height = 18,
        Padding = new Thickness(5, 0, 5, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>操作后的反馈条：说明加一个撤销入口。</summary>
    public Border Toast(string text, string action = "撤销", string glyph = Glyph.Accept, Color? tone = null)
    {
        var row = Columns("auto,*,auto", Space3,
            Icon(glyph, 16, tone ?? P.Success), Text(text), Text(action, FontBody, P.Accent, bold: true));
        return new Border
        {
            Child = row,
            Background = Brush(P.SurfaceRaised),
            BorderBrush = Brush(P.Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = RadiusLarge,
            Padding = new Thickness(Space4, Space3, Space4, Space3),
        };
    }

    // ── 文件与列表 ───────────────────────────────────────────

    /// <summary>按类别给出图标和颜色。</summary>
    public (string Glyph, Color Color) Kind(string kind) => kind switch
    {
        "folder" => (Glyph.Folder, P.Warning),
        "image" => (Glyph.Image, P.Image),
        "sheet" => (Glyph.Sheet, P.Sheet),
        "slides" => (Glyph.Slides, P.Slides),
        "video" => (Glyph.Video, P.Video),
        "audio" => (Glyph.Audio, P.Audio),
        "archive" => (Glyph.Archive, P.Archive),
        "code" => (Glyph.Code, P.Code),
        "app" => (Glyph.App, P.TextSecondary),
        _ => (Glyph.Document, P.Document),
    };

    /// <summary>类别图标：浅色圆角底加同色图标。</summary>
    public Border KindIcon(string kind, double box = 24)
    {
        var (glyph, color) = Kind(kind);
        return new Border
        {
            Child = Icon(glyph, box * 0.58, color),
            Width = box,
            Height = box,
            Background = Brush(Tint(color, 0x22)),
            CornerRadius = box > 32 ? RadiusMedium : RadiusSmall,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>详情列表的一行。</summary>
    public Border FileRow(string kind, string name, string size, string modified, bool selected = false, bool compact = false, UIElement? extra = null)
    {
        var nameCell = H(Space2, Text(name));
        if (extra is not null)
            nameCell.Children.Add(extra);
        var row = Columns("32,*,90,140", Space2, KindIcon(kind, compact ? 20 : 24), nameCell, Number(size), Number(modified));
        return new Border
        {
            Child = row,
            Height = compact ? RowCompact : RowComfortable,
            Background = Brush(selected ? P.AccentSubtle : Color.FromArgb(0, 0, 0, 0)),
            CornerRadius = RadiusSmall,
            Padding = new Thickness(Space3, 0, Space3, 0),
        };
    }

    public Border ListHeader()
    {
        var header = Columns("32,*,90,140", Space2, new Border(), Caption("名称"), Number("大小"), Number("修改时间"));
        return new Border { Child = header, Height = 28, Padding = new Thickness(Space3, 0, Space3, 0) };
    }

    /// <summary>侧栏项。</summary>
    public Border SidebarItem(string glyph, string text, bool selected = false, string? badge = null, Color? iconColor = null, UIElement? trailing = null)
    {
        var row = Columns("20,*,auto", Space2,
            Icon(glyph, 15, iconColor ?? (selected ? P.Accent : P.TextSecondary)),
            Text(text, FontBody, selected ? P.TextPrimary : P.TextPrimary, bold: selected),
            trailing ?? (badge is null ? new Border() : Badge(badge)));
        return new Border
        {
            Child = row,
            Height = 32,
            Background = Brush(selected ? P.AccentSubtle : Color.FromArgb(0, 0, 0, 0)),
            CornerRadius = RadiusSmall,
            Padding = new Thickness(Space2, 0, Space2, 0),
        };
    }

    public TextBlock SidebarHeading(string text)
    {
        var block = Caption(text, P.TextTertiary);
        block.Margin = new Thickness(Space2, Space3, 0, Space1);
        return block;
    }

    /// <summary>容量条：磁盘剩余空间、回收区占用。</summary>
    public Grid Meter(double fraction, Color? color = null, double height = 4)
    {
        var grid = new Grid { Height = height };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fraction, GridUnitType.Star) });
        var track = new Border { Background = Brush(P.Stroke), CornerRadius = new CornerRadius(height / 2) };
        Grid.SetColumnSpan(track, 2);
        grid.Children.Add(track);
        grid.Children.Add(new Border { Background = Brush(color ?? P.Accent), CornerRadius = new CornerRadius(height / 2) });
        return grid;
    }

    /// <summary>悬浮球的样子（与后台服务画出来的一致：圆面加内环，完成时是对勾）。</summary>
    public Grid Ball(double size, string state = "idle")
    {
        var color = state == "done" ? P.Success : P.Accent;
        var grid = new Grid { Width = size, Height = size };
        var scale = state == "hover" ? 0.94 : state == "done" ? 0.8 : 0.66;
        grid.Children.Add(new Ellipse { Width = size * scale, Height = size * scale, Fill = Brush(color), Opacity = state == "idle" ? 0.82 : 1 });
        if (state == "done")
            grid.Children.Add(Icon(Glyph.Accept, size * 0.34, Color.FromArgb(255, 255, 255, 255)));
        else
            grid.Children.Add(new Ellipse { Width = size * scale * 0.52, Height = size * scale * 0.52, Stroke = Brush(Color.FromArgb(255, 255, 255, 255)), StrokeThickness = Math.Max(2, size / 24) });
        return grid;
    }
}

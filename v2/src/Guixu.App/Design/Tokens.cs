using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Guixu.App.Design;

/// <summary>一套主题的颜色。浅色和深色成对定义，界面只引用这里的名字，不直接写色值。</summary>
public sealed record Palette(
    string Name,
    Color SurfaceBase,      // 窗口和侧栏的底色（有云母材质时侧栏透出材质）
    Color SurfaceContent,   // 内容区
    Color SurfaceRaised,    // 卡片、面板
    Color SurfaceSunken,    // 输入框、凹陷区域
    Color Stroke,           // 分隔线、描边
    Color Hover,            // 悬停底色
    Color TextPrimary,
    Color TextSecondary,
    Color TextTertiary,
    Color Accent,           // 品牌靛蓝：只用于主操作、选中和焦点
    Color AccentHover,
    Color AccentSubtle,     // 选中行的底色
    Color OnAccent,
    Color Success,
    Color Warning,
    Color Danger,
    Color Document,         // 以下八种是文件类别色，用于图标、标签和空间分析
    Color Image,
    Color Sheet,
    Color Slides,
    Color Video,
    Color Audio,
    Color Archive,
    Color Code)
{
    public IEnumerable<(string Key, string Label, Color Color)> Categories =>
    [
        ("Document", "文档", Document), ("Image", "图片", Image), ("Sheet", "表格", Sheet), ("Slides", "演示", Slides),
        ("Video", "视频", Video), ("Audio", "音频", Audio), ("Archive", "压缩包", Archive), ("Code", "代码", Code),
    ];

    public IEnumerable<(string Key, string Label, Color Color)> Named =>
    [
        ("SurfaceBase", "底色", SurfaceBase), ("SurfaceContent", "内容区", SurfaceContent), ("SurfaceRaised", "卡片", SurfaceRaised),
        ("SurfaceSunken", "凹陷", SurfaceSunken), ("Stroke", "描边", Stroke), ("Hover", "悬停", Hover),
        ("TextPrimary", "正文", TextPrimary), ("TextSecondary", "次要文字", TextSecondary), ("TextTertiary", "辅助文字", TextTertiary),
        ("Accent", "强调色", Accent), ("AccentHover", "强调色悬停", AccentHover), ("AccentSubtle", "选中底色", AccentSubtle), ("OnAccent", "强调色上的文字", OnAccent),
        ("Success", "成功", Success), ("Warning", "提醒", Warning), ("Danger", "危险", Danger),
    ];
}

/// <summary>
/// 设计变量：颜色、字号、间距、圆角、行高、动效时长的唯一出处。
/// 规范见规划的“界面与美术风格升级”：中性底色、单一强调色、圆角只有 4/8/12 三档、间距以 4 为基数。
/// </summary>
public static class Tokens
{
    private static Color Hex(string value)
    {
        var number = Convert.ToUInt32(value.TrimStart('#'), 16);
        return value.Length > 7
            ? Color.FromArgb((byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number)
            : Color.FromArgb(255, (byte)(number >> 16), (byte)(number >> 8), (byte)number);
    }

    public static readonly Palette Light = new("Light",
        Hex("#F3F3F5"), Hex("#FFFFFF"), Hex("#FFFFFF"), Hex("#ECECEF"), Hex("#E2E2E7"), Hex("#0D000000"),
        Hex("#1B1B1F"), Hex("#5A5A64"), Hex("#8A8A94"),
        Hex("#5969CC"), Hex("#4A5ABD"), Hex("#E7EAFA"), Hex("#FFFFFF"),
        Hex("#2A8F52"), Hex("#B56D0C"), Hex("#C2403A"),
        Hex("#3F74D8"), Hex("#BE4F9A"), Hex("#2A9558"), Hex("#D26A23"), Hex("#CC4848"), Hex("#8558CE"), Hex("#9C7118"), Hex("#1C8A9E"));

    public static readonly Palette Dark = new("Dark",
        Hex("#1C1C1F"), Hex("#232327"), Hex("#2B2B30"), Hex("#17171A"), Hex("#3A3A42"), Hex("#14FFFFFF"),
        Hex("#F2F2F5"), Hex("#B6B6C0"), Hex("#8A8A95"),
        Hex("#8E9BE8"), Hex("#A3AEF0"), Hex("#2E3352"), Hex("#14162A"),
        Hex("#5CC489"), Hex("#E3A247"), Hex("#EC7A73"),
        Hex("#7EA2F0"), Hex("#E08CC4"), Hex("#6CCB8E"), Hex("#F09A5E"), Hex("#EE8080"), Hex("#B294EC"), Hex("#D4AC55"), Hex("#5FC1D3"));

    public static Palette For(ElementTheme theme) => theme == ElementTheme.Dark ? Dark : Light;

    // 间距：以 4 为基数。
    public const double Space1 = 4, Space2 = 8, Space3 = 12, Space4 = 16, Space6 = 24, Space8 = 32;

    // 圆角：只有三档。
    public static readonly CornerRadius RadiusSmall = new(4), RadiusMedium = new(8), RadiusLarge = new(12);

    // 字号：正文 13、次要信息 12、小标题 15、标题 20。
    public const double FontCaption = 12, FontBody = 13, FontSubtitle = 15, FontTitle = 20;

    // 列表行高：舒适与紧凑。
    public const double RowComfortable = 36, RowCompact = 28;

    // 动效时长（毫秒）：位移与淡入。
    public const int MotionFast = 120, MotionNormal = 200;

    public const string IconFont = "Segoe Fluent Icons,Segoe MDL2 Assets";

    /// <summary>大小、日期等数字列用等宽数字，纵向对齐。</summary>
    public const string NumericFont = "Segoe UI Variable Text,Segoe UI,Microsoft YaHei UI";

    /// <summary>
    /// 列表的选中与悬停：选中行用浅靛蓝底，左侧指示条用品牌色，和设计稿一致。
    /// 放在应用资源里对列表不生效（实测仍是系统的灰底蓝条），所以直接装到列表控件自己的资源里。
    /// </summary>
    public static void StyleList(ResourceDictionary resources)
    {
        foreach (var palette in new[] { Light, Dark })
        {
            var theme = new ResourceDictionary();
            foreach (var (key, color) in new[]
            {
                ("ListViewItemBackgroundSelected", palette.AccentSubtle), ("ListViewItemBackgroundSelectedPointerOver", palette.AccentSubtle),
                ("ListViewItemBackgroundSelectedPressed", palette.AccentSubtle), ("ListViewItemBackgroundPointerOver", palette.Hover),
                ("ListViewItemSelectionIndicatorBrush", palette.Accent), ("ListViewItemSelectionIndicatorPointerOverBrush", palette.Accent),
                ("ListViewItemSelectionIndicatorPressedBrush", palette.Accent),
            })
            {
                theme[key] = new SolidColorBrush(color);
            }
            resources.ThemeDictionaries[palette.Name] = theme;
        }
    }

    /// <summary>
    /// 把变量装进应用资源：XAML 里可以写 {ThemeResource GxAccentBrush}，
    /// 同时把系统控件的强调色（主按钮等）换成品牌色。必须在创建窗口之前调用。
    /// </summary>
    public static void Install(ResourceDictionary resources)
    {
        foreach (var palette in new[] { Light, Dark })
        {
            var theme = new ResourceDictionary();
            foreach (var (key, _, color) in palette.Named.Concat(palette.Categories))
            {
                theme[$"Gx{key}Color"] = color;
                theme[$"Gx{key}Brush"] = new SolidColorBrush(color);
            }
            foreach (var (key, color) in new[]
            {
                ("AccentButtonBackground", palette.Accent), ("AccentButtonBackgroundPointerOver", palette.AccentHover),
                ("AccentButtonBackgroundPressed", palette.AccentHover), ("AccentButtonForeground", palette.OnAccent),
                ("AccentButtonForegroundPointerOver", palette.OnAccent), ("AccentButtonForegroundPressed", palette.OnAccent),
            })
            {
                theme[key] = new SolidColorBrush(color);
            }
            resources.ThemeDictionaries[palette.Name] = theme;
        }
        resources["GxRadiusSmall"] = RadiusSmall;
        resources["GxRadiusMedium"] = RadiusMedium;
        resources["GxRadiusLarge"] = RadiusLarge;
        resources["GxFontCaption"] = FontCaption;
        resources["GxFontBody"] = FontBody;
        resources["GxFontSubtitle"] = FontSubtitle;
        resources["GxFontTitle"] = FontTitle;
        resources["GxRowComfortable"] = RowComfortable;
        resources["GxRowCompact"] = RowCompact;
    }
}

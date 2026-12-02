using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;
using static Guixu.App.Design.Tokens;
using static Guixu.App.Design.Ui;

namespace Guixu.App.Design;

/// <summary>
/// 关键界面的设计稿。它们是用组件库搭出来的静态页面（数据是示例，按钮不接功能），
/// 用来在写功能之前先把布局、层次和深浅主题定下来。
/// 运行：Guixu.App.exe --design &lt;页面&gt; [--theme dark]，页面见 <see cref="Names"/>。
/// </summary>
public static class DesignPages
{
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["components"] = "组件库",
        ["main"] = "主窗口",
        ["suggestions"] = "建议中心",
        ["timeline"] = "操作时间线",
        ["recycle"] = "回收区",
        ["search"] = "全局搜索条",
    };

    public static UIElement Build(string page, Ui ui) => page switch
    {
        "main" => MainWindowMock(ui),
        "suggestions" => Shell(ui, "自动化", Suggestions(ui)),
        "timeline" => Shell(ui, "时间线", Timeline(ui)),
        "recycle" => Shell(ui, "回收区", Recycle(ui)),
        "search" => Search(ui),
        _ => Components(ui),
    };

    private static Thickness Pad(double horizontal, double vertical) => new(horizontal, vertical, horizontal, vertical);

    private static T At<T>(T element, int row = 0, int column = 0, int rowSpan = 1, int columnSpan = 1) where T : FrameworkElement
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetRowSpan(element, rowSpan);
        Grid.SetColumnSpan(element, columnSpan);
        return element;
    }

    private static Grid Rows(string heights, params FrameworkElement[] children)
    {
        var grid = new Grid();
        foreach (var height in heights.Split(','))
        {
            grid.RowDefinitions.Add(new RowDefinition
            {
                Height = height == "auto" ? GridLength.Auto : height == "*" ? new GridLength(1, GridUnitType.Star) : new GridLength(double.Parse(height)),
            });
        }
        for (var i = 0; i < children.Length; i++)
            grid.Children.Add(At(children[i], i));
        return grid;
    }

    // ── 侧栏与外框（主窗口和各功能页共用）────────────────────

    private static FrameworkElement Sidebar(Ui ui, string selected)
    {
        var p = ui.P;
        Border Drive(string name, string free, double used) => new()
        {
            Padding = new Thickness(Space2, Space1, Space2, Space2),
            Child = V(Space1, Columns("20,*,auto", Space2, ui.Icon(Glyph.Drive, 15), ui.Text(name), ui.Caption(free)), ui.Meter(used, used > 0.85 ? p.Danger : p.Accent)),
        };
        var items = V(2,
            ui.SidebarHeading("收藏夹"),
            ui.SidebarItem(Glyph.Desktop, "桌面", selected == "桌面"),
            ui.SidebarItem(Glyph.Download, "下载", selected == "下载", trailing: ui.Chip("整理", p.Accent, Glyph.Wand)),
            ui.SidebarItem(Glyph.Document, "文档", selected == "文档"),
            ui.SidebarItem(Glyph.Pin, "2026 年度预算", selected == "预算"),
            ui.SidebarHeading("此电脑"),
            Drive("系统 (C:)", "剩余 86 GB", 0.64),
            Drive("资料 (D:)", "剩余 412 GB", 0.31),
            ui.SidebarHeading("托管库"),
            ui.SidebarItem(Glyph.Library, "工作资料", selected == "工作资料", iconColor: p.Document),
            ui.SidebarItem(Glyph.Library, "学习资料", selected == "学习资料", iconColor: p.Sheet),
            ui.SidebarItem(Glyph.Library, "图片", selected == "图片", iconColor: p.Image));
        var footer = V(2,
            ui.SidebarItem(Glyph.Automation, "自动化", selected == "自动化", badge: "3"),
            ui.SidebarItem(Glyph.History, "时间线", selected == "时间线"),
            ui.SidebarItem(Glyph.Recycle, "回收区", selected == "回收区", trailing: ui.Caption("1.2 GB")),
            ui.SidebarItem(Glyph.Settings, "设置", selected == "设置"));
        var layout = Rows("*,auto", items, footer);
        return new Border { Child = layout, Padding = Pad(Space2, Space2), Background = Brush(p.SurfaceBase) };
    }

    /// <summary>侧栏加一个内容区：建议中心、时间线、回收区都用它。</summary>
    private static UIElement Shell(Ui ui, string selected, FrameworkElement content)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(Sidebar(ui, selected));
        grid.Children.Add(At(new Border
        {
            Child = content, Background = Brush(ui.P.SurfaceContent), CornerRadius = new CornerRadius(12, 0, 0, 0),
            BorderBrush = Brush(ui.P.Stroke), BorderThickness = new Thickness(1, 1, 0, 0), Padding = Pad(Space8, Space6),
        }, column: 1));
        return grid;
    }

    private static FrameworkElement PageHeader(Ui ui, string title, string description, params UIElement[] actions)
    {
        var right = H(Space2, actions);
        right.VerticalAlignment = VerticalAlignment.Center;
        return Columns("*,auto", Space4, V(Space1, ui.Title(title), ui.Caption(description)), right);
    }

    // ── 主窗口 ───────────────────────────────────────────────

    private static UIElement MainWindowMock(Ui ui)
    {
        var p = ui.P;

        Border Tab(string text, bool active) => new()
        {
            Child = Columns("auto,*,auto", Space2, ui.Icon(Glyph.Folder, 14, active ? p.Warning : p.TextTertiary), ui.Text(text, FontBody, active ? p.TextPrimary : p.TextSecondary), ui.Icon(Glyph.Cancel, 10, p.TextTertiary)),
            Width = 172, Height = 32, Padding = Pad(Space3, 0), CornerRadius = new CornerRadius(8, 8, 0, 0),
            Background = Brush(active ? p.SurfaceContent : Color.FromArgb(0, 0, 0, 0)), VerticalAlignment = VerticalAlignment.Bottom,
        };
        var tabs = H(Space1, Tab("下载", true), Tab("工作资料", false), ui.IconButton(Glyph.Add));
        tabs.Margin = new Thickness(Space2, Space2, 0, 0);

        var crumbs = H(Space1, ui.Text("此电脑", FontBody, p.TextSecondary), ui.Icon(Glyph.ChevronRight, 10, p.TextTertiary),
            ui.Text("资料 (D:)", FontBody, p.TextSecondary), ui.Icon(Glyph.ChevronRight, 10, p.TextTertiary), ui.Text("下载", bold: true));
        var address = new Border
        {
            Child = crumbs, Height = 32, Background = Brush(p.SurfaceSunken), CornerRadius = RadiusMedium, Padding = Pad(Space3, 0),
            BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(1),
        };
        var navigation = Columns("auto,auto,auto,*,260", Space1,
            ui.IconButton(Glyph.Back), ui.IconButton(Glyph.Forward), ui.IconButton(Glyph.Up), address, ui.Input("搜索 下载", Glyph.Search));
        navigation.Padding = Pad(Space3, Space2);

        var toolbar = Columns("auto,auto,auto,auto,auto,*,auto,auto,auto", Space1,
            ui.Subtle("新建", Glyph.Add), ui.Subtle("复制", Glyph.Copy), ui.Subtle("粘贴", Glyph.Paste), ui.Subtle("重命名", Glyph.Rename), ui.Subtle("删除", Glyph.Delete),
            new Border(), ui.IconButton(Glyph.Sort), ui.IconButton(Glyph.List), ui.Primary("整理此文件夹", Glyph.Wand));
        toolbar.Padding = Pad(Space3, 0);

        var list = V(2,
            ui.ListHeader(),
            ui.FileRow("folder", "安装包", "", "2026-11-12 09:14"),
            ui.FileRow("folder", "待处理", "", "2026-11-10 17:02"),
            ui.FileRow("doc", "采购合同（终稿）.pdf", "1.8 MB", "2026-11-13 10:21", selected: true, extra: ui.Chip("重要", p.Danger)),
            ui.FileRow("sheet", "2026 年度预算.xlsx", "412 KB", "2026-11-13 09:48", extra: ui.Chip("建议归入 工作资料", p.Accent, Glyph.Wand)),
            ui.FileRow("image", "IMG_20261112_184530.jpg", "4.2 MB", "2026-11-12 18:45"),
            ui.FileRow("slides", "季度汇报.pptx", "9.6 MB", "2026-11-12 16:30"),
            ui.FileRow("archive", "设计素材.zip", "128 MB", "2026-11-11 21:07"),
            ui.FileRow("video", "产品演示.mp4", "356 MB", "2026-11-11 15:52"),
            ui.FileRow("code", "export_data.py", "6 KB", "2026-11-10 11:39"),
            ui.FileRow("audio", "会议录音 11-09.m4a", "48 MB", "2026-11-09 14:03"),
            ui.FileRow("app", "setup-3.2.1.exe", "86 MB", "2026-11-08 20:16", extra: ui.Chip("30 分钟后整理", p.TextSecondary, Glyph.Clock)),
            ui.FileRow("doc", "会议纪要.docx", "64 KB", "2026-11-07 10:00"));
        var toast = ui.Toast("已把 3 个新下载的文件归入“工作资料”和“图片”");
        toast.HorizontalAlignment = HorizontalAlignment.Center;
        toast.VerticalAlignment = VerticalAlignment.Bottom;
        toast.Margin = new Thickness(0, 0, 0, Space4);
        toast.MinWidth = 440;
        var listArea = new Grid { Padding = Pad(Space2, 0) };
        listArea.Children.Add(list);
        listArea.Children.Add(toast);

        var properties = V(Space2,
            Columns("72,*", Space2, ui.Caption("类型"), ui.Text("PDF 文档")),
            Columns("72,*", Space2, ui.Caption("大小"), ui.Text("1.8 MB")),
            Columns("72,*", Space2, ui.Caption("修改时间"), ui.Text("2026-11-13 10:21")),
            Columns("72,*", Space2, ui.Caption("位置"), ui.Text("D:\\下载")),
            Columns("72,*", Space2, ui.Caption("来源"), ui.Text("mail.example.com")));
        var preview = V(Space4,
            new Border
            {
                Height = 190, Background = Brush(p.SurfaceSunken), CornerRadius = RadiusMedium,
                Child = V(Space2, ui.KindIcon("doc", 56), ui.Caption("第 1 页，共 12 页")),
            },
            V(Space1, ui.Subtitle("采购合同（终稿）.pdf"), ui.Caption("按空格键快速预览")),
            H(Space2, ui.Chip("重要", p.Danger), ui.Chip("合同", p.Document), ui.Chip("添加标签", glyph: Glyph.Add)),
            ui.Divider(),
            properties,
            ui.Divider(),
            V(Space2, ui.Primary("整理到…", Glyph.Wand), ui.Secondary("打开", Glyph.Open)));
        ((StackPanel)((Border)preview.Children[0]).Child).VerticalAlignment = VerticalAlignment.Center;
        ((StackPanel)((Border)preview.Children[0]).Child).HorizontalAlignment = HorizontalAlignment.Center;
        var previewPane = new Border { Child = preview, Padding = Pad(Space4, Space4), BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(1, 0, 0, 0) };

        var status = Columns("*,auto", Space4,
            ui.Caption("128 个项目 · 已选 1 个 · 1.8 MB"),
            H(Space3, ui.Chip("自动整理已开启", p.Success, Glyph.Accept), ui.Caption("索引于 10:20 更新")));
        var statusBar = new Border { Child = status, Padding = Pad(Space4, 0), BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(0, 1, 0, 0) };

        var center = new Grid { Background = Brush(p.SurfaceContent) };
        center.ColumnDefinitions.Add(new ColumnDefinition());
        center.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        foreach (var height in new[] { 48.0, 40, -1, 30 })
            center.RowDefinitions.Add(new RowDefinition { Height = height < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(height) });
        center.Children.Add(At(navigation, 0, 0, 1, 2));
        center.Children.Add(At(toolbar, 1, 0, 1, 2));
        center.Children.Add(At(listArea, 2, 0));
        center.Children.Add(At(previewPane, 2, 1));
        center.Children.Add(At(statusBar, 3, 0, 1, 2));

        var right = Rows("40,*", tabs, new Border { Child = center, CornerRadius = new CornerRadius(12, 0, 0, 0), BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(1, 1, 0, 0) });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(Sidebar(ui, "下载"));
        grid.Children.Add(At(right, column: 1));
        return grid;
    }

    // ── 建议中心 ─────────────────────────────────────────────

    private static FrameworkElement Suggestions(Ui ui)
    {
        var p = ui.P;
        Border Suggestion(string kind, string name, string from, string to, string reason, string source)
        {
            var route = H(Space2, ui.Caption(from), ui.Icon(Glyph.ChevronRight, 10, p.TextTertiary), ui.Text(to, FontCaption, p.Accent, bold: true));
            var left = Columns("auto,*", Space3, ui.KindIcon(kind, 36),
                V(Space1, H(Space2, ui.Text(name, bold: true), ui.Chip(source)), route, ui.Caption("原因：" + reason, p.TextTertiary)));
            var actions = H(Space2, ui.Subtle("忽略"), ui.Secondary("改目标"), ui.Primary("接受", Glyph.Accept));
            actions.VerticalAlignment = VerticalAlignment.Center;
            return ui.Card(Columns("*,auto", Space4, left, actions), Space3);
        }
        var rule = ui.Card(Columns("auto,*,auto", Space3, ui.Icon(Glyph.Info, 18, p.Accent),
            V(2, ui.Text("你已经 4 次把“发票”归入 工作资料 › 发票", bold: true), ui.Caption("可以生成一条规则，以后同类文件直接整理，每次仍然可以撤销。")),
            ui.Secondary("以后都这样处理", Glyph.Wand)), Space3);
        rule.Background = Brush(p.AccentSubtle);
        rule.BorderBrush = Brush(Tint(p.Accent, 0x55));
        var tabs = H(Space2, ui.Chip("全部 3", p.Accent), ui.Chip("下载 2"), ui.Chip("桌面 1"), ui.Chip("悬浮球 0"));
        return Rows("auto,16,auto,16,*",
            PageHeader(ui, "建议中心", "归序不确定的文件不会自己动。这里列出它的建议，由你决定。", ui.Secondary("规则试运行"), ui.Primary("全部接受", Glyph.Accept)),
            new Border(), tabs, new Border(),
            V(Space3,
                rule,
                Suggestion("doc", "增值税发票_20261112.pdf", "下载", "工作资料 › 发票", "文件名含“发票”", "下载监测"),
                Suggestion("image", "Screenshot 2026-11-12 213045.png", "桌面", "图片 › 截图", "类型为图片，名称以 Screenshot 开头", "桌面监测"),
                Suggestion("app", "setup-3.2.1.exe", "下载", "软件安装包", "扩展名为 exe；已下载 5 天", "下载监测"),
                ui.Caption("没有规则命中的文件留在原处，不会出现在这里。", p.TextTertiary)));
    }

    // ── 操作时间线 ───────────────────────────────────────────

    private static FrameworkElement Timeline(Ui ui)
    {
        var p = ui.P;
        Border Entry(string time, string glyph, Color tone, string title, string detail, string? source, bool undone = false, UIElement? expanded = null, bool review = false)
        {
            var heading = H(Space2, ui.Text(title, bold: true));
            heading.Children.Add(source is null ? ui.Chip("手动") : ui.Chip("自动 · " + source, p.Accent, Glyph.Wand));
            if (undone)
                heading.Children.Add(ui.Chip("已撤销", p.TextTertiary));
            var body = V(Space1, heading, ui.Caption(detail));
            if (expanded is not null)
                body.Children.Add(expanded);
            var action = undone ? ui.Subtle("重做") : review ? ui.Primary("核对", Glyph.Warning) : ui.Secondary("撤销", Glyph.Undo);
            var row = Columns("48,28,*,auto", Space3, ui.Number(time),
                new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Brush(Tint(tone, 0x24)), Child = ui.Icon(glyph, 13, tone), VerticalAlignment = VerticalAlignment.Top },
                body, action);
            ((FrameworkElement)row.Children[0]).VerticalAlignment = VerticalAlignment.Top;
            ((FrameworkElement)row.Children[3]).VerticalAlignment = VerticalAlignment.Top;
            return new Border { Child = row, Padding = Pad(0, Space2) };
        }
        var files = ui.Card(V(2,
            ui.FileRow("doc", "增值税发票_20261112.pdf", "→ 发票", "工作资料", compact: true),
            ui.FileRow("doc", "采购合同（终稿）.pdf", "→ 合同", "工作资料", compact: true),
            ui.FileRow("image", "IMG_20261112_184530.jpg", "→ 2026-11", "图片", compact: true)), Space2);
        files.Margin = new Thickness(0, Space2, 0, 0);
        return Rows("auto,16,auto,*",
            PageHeader(ui, "时间线", "在归序里做的每一步都记在这里。除了彻底删除，都可以撤销。", ui.Input("搜索记录", Glyph.Search, 220), ui.Secondary("筛选", Glyph.Sort)),
            new Border(),
            H(Space2, ui.Chip("全部", p.Accent), ui.Chip("手动"), ui.Chip("自动"), ui.Chip("需要核对 1", p.Warning, Glyph.Warning)),
            V(0,
                ui.SidebarHeading("今天 · 11 月 13 日"),
                Entry("10:21", Glyph.Wand, p.Accent, "整理了 3 个文件", "下载 → 工作资料、图片", "下载监测", expanded: files),
                ui.Divider(),
                Entry("09:52", Glyph.Rename, p.TextSecondary, "重命名了 12 个文件", "D:\\照片\\2026 团建 · 按拍摄日期加序号", null),
                ui.Divider(),
                Entry("09:30", Glyph.Delete, p.Danger, "删除了 2 个文件", "已移入回收区，保留到 12 月 13 日", null),
                ui.SidebarHeading("昨天 · 11 月 12 日"),
                Entry("18:46", Glyph.Wand, p.Accent, "整理了 1 个文件", "桌面 → 图片 › 截图", "悬浮球", undone: true),
                ui.Divider(),
                Entry("16:05", Glyph.Warning, p.Warning, "移动 8 个文件时中断", "资料 (E:) 被拔出。7 个已完成，1 个需要核对，现有文件都已保留。", null, review: true),
                ui.Divider(),
                Entry("11:12", Glyph.Add, p.Success, "新建了文件夹“2026 年度预算”", "D:\\工作资料", null)));
    }

    // ── 回收区 ───────────────────────────────────────────────

    private static FrameworkElement Recycle(Ui ui)
    {
        var p = ui.P;
        Border Row(string kind, string name, string origin, string deleted, string remaining, bool soon = false, bool selected = false)
        {
            var row = Columns("32,2*,2*,120,110,auto", Space3, ui.KindIcon(kind), ui.Text(name), ui.Caption(origin), ui.Number(deleted),
                ui.Chip(remaining, soon ? p.Warning : p.TextSecondary, soon ? Glyph.Clock : null), ui.Subtle("恢复", Glyph.Restore));
            return new Border
            {
                Child = row, Height = RowComfortable, Padding = Pad(Space3, 0), CornerRadius = RadiusSmall,
                Background = Brush(selected ? p.AccentSubtle : Color.FromArgb(0, 0, 0, 0)),
            };
        }
        var usage = ui.Card(Columns("*,auto", Space6,
            V(Space2, Columns("*,auto", Space2, ui.Text("回收区占用 1.2 GB，上限 10 GB", bold: true), ui.Caption("资料 (D:) 0.9 GB · 系统 (C:) 0.3 GB")), ui.Meter(0.12)),
            H(Space2, ui.Caption("保留"), ui.Chip("30 天", p.Accent), ui.Caption("到期后转入系统回收站"))), Space3);
        var header = Columns("32,2*,2*,120,110,auto", Space3, new Border(), ui.Caption("名称"), ui.Caption("原位置"), ui.Number("删除时间"), ui.Caption("剩余"), new Border { Width = 76 });
        return Rows("auto,16,auto,16,auto,*",
            PageHeader(ui, "回收区", "在归序里删除的文件先放在这里，可以按原位置找回，标签和收藏都还在。", ui.Input("搜索已删除的文件", Glyph.Search, 240), ui.Danger("清空", Glyph.Delete)),
            new Border(), usage, new Border(),
            new Border { Child = header, Padding = Pad(Space3, 0), Height = 28 },
            V(2,
                Row("doc", "旧版合同.docx", "D:\\工作资料\\合同", "今天 09:30", "30 天", selected: true),
                Row("image", "IMG_20261101_0932.jpg", "D:\\图片\\2026-11", "今天 09:30", "30 天"),
                Row("folder", "临时导出", "D:\\下载", "11-10 17:02", "27 天"),
                Row("archive", "设计素材_old.zip", "D:\\下载", "11-02 21:07", "19 天"),
                Row("video", "录屏 10-20.mp4", "C:\\Users\\Asher\\Videos", "10-20 15:52", "6 天"),
                Row("sheet", "报销明细（副本）.xlsx", "D:\\工作资料\\报销", "10-16 11:39", "2 天", soon: true),
                new Border { Height = Space3 },
                ui.Toast("已恢复“会议纪要.docx”到 D:\\工作资料", "打开位置")));
    }

    // ── 全局搜索条 ───────────────────────────────────────────

    private static UIElement Search(Ui ui)
    {
        var p = ui.P;
        Border Result(string kind, string name, string place, string when, bool selected = false, UIElement? extra = null)
        {
            var title = H(Space2, ui.Text(name, bold: selected));
            if (extra is not null)
                title.Children.Add(extra);
            var text = V(2, title, ui.Caption(place));
            text.VerticalAlignment = VerticalAlignment.Center;
            var row = Columns("auto,*,auto", Space3, ui.KindIcon(kind, 32), text, ui.Number(when));
            return new Border
            {
                Child = row, Height = 52, Padding = Pad(Space3, 0), CornerRadius = RadiusMedium,
                Background = Brush(selected ? p.AccentSubtle : Color.FromArgb(0, 0, 0, 0)),
            };
        }
        var input = Columns("auto,*,auto", Space3, ui.Icon(Glyph.Search, 20, p.Accent), ui.Text("hetong .pdf 本月", 18),
            H(Space2, ui.Chip(".pdf", p.Document), ui.Chip("本月", p.Accent, Glyph.Clock)));
        var hints = Columns("*,auto", Space4, ui.Caption("共 6 个结果 · 后台服务 3 毫秒"),
            H(Space4, ui.Caption("回车 打开"), ui.Caption("Ctrl+回车 在归序中定位"), ui.Caption("空格 预览"), ui.Caption("Ctrl+C 复制路径")));
        var bar = V(Space3,
            new Border { Child = input, Height = 52, Padding = Pad(Space4, 0) },
            ui.Divider(),
            V(2,
                Result("doc", "采购合同（终稿）.pdf", "D:\\工作资料\\合同", "今天 10:21", selected: true, extra: ui.Chip("最近打开", p.Accent)),
                Result("doc", "租赁合同 2026.pdf", "D:\\工作资料\\合同", "11-08"),
                Result("doc", "劳动合同_模板.pdf", "D:\\学习资料\\法务", "11-05"),
                Result("folder", "合同", "D:\\工作资料", "11-13"),
                Result("doc", "hetong-notes.pdf", "D:\\下载", "11-03"),
                Result("doc", "框架合同（扫描件）.pdf", "D:\\下载\\待处理", "11-02")),
            ui.Divider(),
            new Border { Child = hints, Padding = Pad(Space4, 0), Height = 24 });
        var card = new Border
        {
            Child = bar, Width = 720, Background = Brush(p.SurfaceRaised), BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(1),
            CornerRadius = RadiusLarge, Padding = Pad(Space2, Space2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 96, 0, 0),
        };
        var balls = H(Space6, V(Space2, ui.Ball(72), ui.Caption("悬浮球 · 待机")), V(Space2, ui.Ball(72, "hover"), ui.Caption("文件悬停")), V(Space2, ui.Ball(72, "done"), ui.Caption("完成")));
        balls.HorizontalAlignment = HorizontalAlignment.Center;
        balls.VerticalAlignment = VerticalAlignment.Bottom;
        balls.Margin = new Thickness(0, 0, 0, Space8);
        foreach (var caption in balls.Children.OfType<StackPanel>().SelectMany(child => child.Children.OfType<TextBlock>()))
            caption.HorizontalAlignment = HorizontalAlignment.Center;
        var grid = new Grid { Background = Brush(p.SurfaceSunken) };
        grid.Children.Add(card);
        grid.Children.Add(balls);
        return grid;
    }

    // ── 组件库样张 ───────────────────────────────────────────

    private static UIElement Components(Ui ui)
    {
        var p = ui.P;
        Border Swatch(string label, Color color)
        {
            var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}" + (color.A == 255 ? "" : $" · {color.A * 100 / 255}%");
            return new Border
            {
                Width = 108,
                Child = V(Space1,
                    new Border { Height = 40, Background = Brush(color), CornerRadius = RadiusMedium, BorderBrush = Brush(p.Stroke), BorderThickness = new Thickness(1) },
                    ui.Caption(label, p.TextPrimary), ui.Caption(hex, p.TextTertiary)),
            };
        }
        StackPanel Wrap(IEnumerable<UIElement> items) => H(Space3, [.. items]);
        FrameworkElement Section(string title, UIElement body) => V(Space2, ui.Caption(title, p.TextTertiary), body);

        var colors = V(Space3,
            Wrap(p.Named.Take(9).Select(item => (UIElement)Swatch(item.Label, item.Color))),
            Wrap(p.Named.Skip(9).Select(item => (UIElement)Swatch(item.Label, item.Color))),
            Wrap(p.Categories.Select(item => (UIElement)Swatch(item.Label, item.Color))));
        var type = H(Space6, ui.Title("标题 20"), ui.Subtitle("小标题 15"), ui.Text("正文 13"), ui.Caption("次要信息 12"), ui.Number("1,024 KB  2026-11-13"));
        var buttons = H(Space3, ui.Primary("整理此文件夹", Glyph.Wand), ui.Secondary("改目标"), ui.Subtle("忽略"), ui.Danger("彻底删除", Glyph.Delete), ui.IconButton(Glyph.More),
            ui.Input("搜索", Glyph.Search, 180), ui.Input("采购合同", null, 180, focused: true));
        var chips = H(Space2, ui.Chip("重要", p.Danger), ui.Chip("合同", p.Document), ui.Chip("自动 · 下载监测", p.Accent, Glyph.Wand), ui.Chip("需要核对", p.Warning, Glyph.Warning),
            ui.Chip("已撤销"), ui.Badge("3"), ui.Badge("12", p.Warning));
        var kinds = H(Space3, [.. new[] { "folder", "doc", "image", "sheet", "slides", "video", "audio", "archive", "code" }.Select(kind => (UIElement)ui.KindIcon(kind, 32))]);
        var rows = Columns("*,*", Space6,
            ui.Card(V(2, ui.Caption("列表 · 舒适 36"), ui.ListHeader(), ui.FileRow("doc", "采购合同（终稿）.pdf", "1.8 MB", "2026-11-13 10:21", selected: true),
                ui.FileRow("sheet", "2026 年度预算.xlsx", "412 KB", "2026-11-13 09:48"), ui.FileRow("folder", "安装包", "", "2026-11-12 09:14")), Space2),
            ui.Card(V(2, ui.Caption("列表 · 紧凑 28"), ui.FileRow("image", "IMG_20261112_184530.jpg", "4.2 MB", "2026-11-12 18:45", compact: true),
                ui.FileRow("video", "产品演示.mp4", "356 MB", "2026-11-11 15:52", compact: true), ui.FileRow("code", "export_data.py", "6 KB", "2026-11-10 11:39", compact: true),
                ui.FileRow("archive", "设计素材.zip", "128 MB", "2026-11-11 21:07", selected: true, compact: true)), Space2));
        var misc = Columns("240,*,auto", Space6,
            ui.Card(V(2, ui.SidebarItem(Glyph.Download, "下载", true), ui.SidebarItem(Glyph.Automation, "自动化", badge: "3"), ui.SidebarItem(Glyph.Recycle, "回收区", trailing: ui.Caption("1.2 GB"))), Space2),
            V(Space3, ui.Toast("已整理 3 个文件"), ui.Toast("有 1 个文件需要核对，现有文件都已保留", "查看", Glyph.Warning, p.Warning), ui.Meter(0.64)),
            H(Space3, ui.Ball(64), ui.Ball(64, "hover"), ui.Ball(64, "done")));
        var content = V(Space4,
            Columns("*,auto", Space4, ui.Title("归序 2.0 · 设计变量与组件"), ui.Caption($"{(p.Name == "Dark" ? "深色" : "浅色")}主题 · 圆角 4 / 8 / 12 · 间距以 4 为基数")),
            Section("颜色", colors), Section("字号", type), Section("按钮与输入", buttons), Section("标签与角标", chips), Section("文件类别", kinds),
            Section("列表行", rows), Section("侧栏项 · 反馈条 · 容量条 · 悬浮球", misc));
        return new Border { Child = content, Padding = Pad(Space8, Space6), Background = Brush(p.SurfaceContent) };
    }
}

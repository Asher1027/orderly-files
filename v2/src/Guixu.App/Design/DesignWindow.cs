using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guixu.App.Design;

/// <summary>显示一张设计稿的窗口。内容区固定为 1280×800（按显示缩放换算），便于截图比对。</summary>
public sealed partial class DesignWindow : Window
{
    public DesignWindow(string page, ElementTheme theme)
    {
        if (!DesignPages.Names.TryGetValue(page, out var name))
            (page, name) = ("components", DesignPages.Names["components"]);
        Title = $"归序 2.0 设计稿 · {name} · {(theme == ElementTheme.Dark ? "深色" : "浅色")}";
        var ui = new Ui(Tokens.For(theme));
        var root = new Grid { RequestedTheme = theme, Background = Ui.Brush(ui.P.SurfaceBase) };
        root.Children.Add(DesignPages.Build(page, ui));
        Content = root;
        AppWindow.TitleBar.PreferredTheme = theme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        // 组件库样张内容多，给它更高的窗口；其余页面都是 1280×800。
        var height = page == "components" ? 1240 : 800;
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(1280 * scale), (int)(height * scale)));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}

using Guixu.App.Design;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using static Guixu.App.Design.Tokens;

namespace Guixu.App;

/// <summary>
/// 聚光灯式新手引导：首次启动时灰色化锁定整个窗口，仅通过四片遮罩挖孔开放当前指导的控件，
/// 配上高亮描边、指向箭头、分步文字说明与“跳过引导”按钮；也可随时在「设置」中重新打开。
/// </summary>
public sealed partial class MainWindow
{
    private sealed record OnboardingStepSpec(
        string Title,
        string Body,
        string Hint,
        Func<Task> PrepareAsync,
        Func<FrameworkElement?> ResolveTarget,
        double MaxHeight = double.MaxValue);

    private bool _onboardingActive;
    private int _onboardingStep;
    private int _onboardingRenderSeq;
    private bool _onboardingPersist = true;
    private bool _onboardingSizeHooked;
    private bool _onboardingNavigating;
    private Rect _onboardingHole;
    private Border? _obMaskTop, _obMaskBottom, _obMaskLeft, _obMaskRight;
    private Border? _obHalo, _obRing, _obCard;
    private Button? _autoAiTabBtn, _autoAddTargetBtn, _obNextBtn;
    private Line? _obArrowShaft;
    private Polygon? _obArrowHead;
    private TextBlock? _obHintText;

    private IReadOnlyList<OnboardingStepSpec> OnboardingSteps() =>
    [
        new(
            "常用位置与目录导航",
            "左侧固定了桌面、下载、文档与托管库。点击即可快速浏览，右键任意文件夹可固定到收藏夹或直接整理。",
            "高亮区域已开放点击，也可点右侧「下一步」继续",
            () => { ClosePage(); return Task.CompletedTask; },
            () => SidebarTop,
            MaxHeight: 420),
        new(
            "一键整理当前文件夹",
            "点这个按钮会先展示整理预览，确认后才执行移动；任何整理操作随时按 Ctrl+Z 都能完整撤销。",
            "点击高亮按钮可立即体验整理预览，或点「下一步」继续引导",
            () => { ClosePage(); return Task.CompletedTask; },
            () => _tools.GetValueOrDefault("organize")),
        new(
            "进入「自动化」工作台",
            "归序的核心入口：在这里配置目标文件夹、下载/微信监控目录与 AI 智能分类。可直接点击左侧高亮的「自动化」进入，或点「下一步」。",
            "点击左侧「自动化」将自动进入下一步指引",
            () => { ClosePage(); return Task.CompletedTask; },
            () => _sidebarAutoItem),
        new(
            "添加目标文件夹（结构扫描 + 自然语言）",
            "添加托管目标文件夹时会自动扫描你已有的子目录结构，并可填写自然语言整理说明——自动分类时优先沿用你的目录与描述。",
            "点击高亮按钮可立即添加，或点「下一步」查看 AI 配置",
            async () =>
            {
                _autoTab = "overview";
                await ShowPageAsync("automation");
            },
            () => _autoAddTargetBtn),
        new(
            "配置 AI 模型与图片视觉分类",
            "在顶层「AI 配置」接入 OpenAI Chat / Responses 与多模态模型，自动预读文档与看图分类；拿不准的文件会进入「建议中心」交由你决定。",
            "引导结束后，随时可在左下角「设置」中重新查看",
            async () =>
            {
                _autoTab = "ai";
                await ShowPageAsync("automation");
            },
            () => _autoAiTabBtn),
    ];

    internal async Task StartOnboardingTourAsync(bool persistOnFinish = true)
    {
        if (!_onboardingSizeHooked)
        {
            _onboardingSizeHooked = true;
            Root.SizeChanged += (_, _) =>
            {
                if (_onboardingActive)
                    PositionOnboardingSpotlight();
            };
        }
        CloseOrganize();
        CloseQuickPreview();
        _onboardingPersist = persistOnFinish;
        _onboardingActive = true;
        _onboardingStep = 0;
        OnboardingHost.Visibility = Visibility.Visible;
        await RenderOnboardingStepAsync();
    }

    internal async Task AdvanceOnboardingStepAsync(int delta)
    {
        if (!_onboardingActive)
            return;
        var steps = OnboardingSteps();
        var next = _onboardingStep + delta;
        if (next < 0)
            return;
        if (next >= steps.Count)
        {
            await FinishOnboardingTourAsync(skipped: false);
            return;
        }
        _onboardingStep = next;
        await RenderOnboardingStepAsync();
    }

    internal async Task FinishOnboardingTourAsync(bool skipped)
    {
        if (!_onboardingActive)
            return;
        _onboardingActive = false;
        _onboardingRenderSeq++;
        _onboardingHole = default;
        OnboardingHost.Visibility = Visibility.Collapsed;
        OnboardingHost.Children.Clear();
        _obMaskTop = _obMaskBottom = _obMaskLeft = _obMaskRight = null;
        _obHalo = _obRing = _obCard = null;
        _obNextBtn = null;
        _obArrowShaft = null;
        _obArrowHead = null;
        _obHintText = null;

        if (_onboardingPersist && _autoStatus?.Settings is { } settings && !settings.OnboardingShown)
        {
            settings.OnboardingShown = true;
            await SaveAutomationSettingsAsync(settings);
        }
        if (_options.SelfTest is null)
            ShowToast(skipped ? "已跳过新手引导，随时可在「设置」中重新查看" : "新手引导已完成，开始使用归序吧");
    }

    private void OnOnboardingAutomationOpened()
    {
        if (!_onboardingActive || _onboardingNavigating || _onboardingStep != 2)
            return;
        _onboardingStep = 3;
        _ = RenderOnboardingStepAsync();
    }

    private async Task RenderOnboardingStepAsync()
    {
        if (!_onboardingActive)
            return;
        var seq = ++_onboardingRenderSeq;
        var steps = OnboardingSteps();
        var idx = Math.Clamp(_onboardingStep, 0, steps.Count - 1);
        var step = steps[idx];

        CloseOrganize();
        CloseQuickPreview();

        _onboardingNavigating = true;
        try
        {
            await step.PrepareAsync();
        }
        finally
        {
            if (seq == _onboardingRenderSeq)
                _onboardingNavigating = false;
        }
        if (!_onboardingActive || seq != _onboardingRenderSeq)
            return;

        Root.UpdateLayout();
        await Task.Delay(35);
        if (!_onboardingActive || seq != _onboardingRenderSeq)
            return;

        // 锚点若位于滚动容器内，先滚入可视区再取坐标，避免小窗口或高 DPI 下被裁剪到边界
        if (step.ResolveTarget() is { IsLoaded: true } targetToReveal)
        {
            targetToReveal.StartBringIntoView();
            Root.UpdateLayout();
            await Task.Delay(35);
            if (!_onboardingActive || seq != _onboardingRenderSeq)
                return;
        }

        BuildOnboardingOverlayVisuals(step, idx, steps.Count);
        PositionOnboardingSpotlight();
        _obNextBtn?.Focus(FocusState.Programmatic);
    }

    private void BuildOnboardingOverlayVisuals(OnboardingStepSpec step, int index, int total)
    {
        var p = _ui.P;
        OnboardingHost.Children.Clear();

        var scrimBrush = Ui.Brush(Color.FromArgb(0xB4, 0x0E, 0x10, 0x18));
        Border MakeMask()
        {
            var m = new Border { Background = scrimBrush, IsHitTestVisible = true };
            m.Tapped += (_, e) =>
            {
                e.Handled = true;
                if (_obHintText is not null)
                {
                    _obHintText.Text = "仅高亮区域可点击：请操作高亮按钮，或点卡片上的「下一步」/「跳过引导」";
                    _obHintText.Foreground = Ui.Brush(p.Warning);
                }
            };
            return m;
        }

        _obMaskTop = MakeMask();
        _obMaskBottom = MakeMask();
        _obMaskLeft = MakeMask();
        _obMaskRight = MakeMask();

        _obHalo = new Border
        {
            BorderBrush = Ui.Brush(Ui.Tint(p.Accent, 0x55)),
            BorderThickness = new Thickness(4),
            CornerRadius = new CornerRadius(12),
            IsHitTestVisible = false,
        };
        _obRing = new Border
        {
            BorderBrush = Ui.Brush(p.Accent),
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false,
        };

        _obArrowShaft = new Line
        {
            Stroke = Ui.Brush(p.Accent),
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
        };
        _obArrowHead = new Polygon
        {
            Fill = Ui.Brush(p.Accent),
            IsHitTestVisible = false,
        };

        var skipBtn = _ui.Subtle("跳过引导");
        skipBtn.MinHeight = 28;
        skipBtn.Padding = new Thickness(Space2, 4, Space2, 4);
        skipBtn.Click += async (_, _) => await FinishOnboardingTourAsync(skipped: true);

        var headerRow = Ui.Columns("*,auto", Space2,
            _ui.Chip($"新手引导 · 第 {index + 1} / {total} 步", p.Accent, Glyph.Wand),
            skipBtn);

        var titleText = _ui.Subtitle(step.Title);
        titleText.TextWrapping = TextWrapping.Wrap;
        var bodyText = _ui.Text(step.Body, FontBody, p.TextSecondary, wrap: true);
        _obHintText = _ui.Caption(step.Hint, p.Accent);
        _obHintText.TextWrapping = TextWrapping.Wrap;

        var dots = Ui.H(6);
        dots.VerticalAlignment = VerticalAlignment.Center;
        for (var i = 0; i < total; i++)
        {
            dots.Children.Add(new Border
            {
                Width = i == index ? 18 : 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = Ui.Brush(i == index ? p.Accent : p.Stroke),
            });
        }

        var actions = Ui.H(Space2);
        if (index > 0)
        {
            var prevBtn = _ui.Secondary("上一步");
            prevBtn.Click += async (_, _) => await AdvanceOnboardingStepAsync(-1);
            actions.Children.Add(prevBtn);
        }
        var isLast = index == total - 1;
        var nextBtn = _ui.Primary(isLast ? "完成并开始使用" : "下一步", isLast ? Glyph.Accept : Glyph.ChevronRight);
        nextBtn.Click += async (_, _) => await AdvanceOnboardingStepAsync(+1);
        _obNextBtn = nextBtn;
        actions.Children.Add(nextBtn);

        var footer = Ui.Columns("*,auto", Space2, dots, actions);
        var cardContent = Ui.V(Space3, headerRow, titleText, bodyText, _obHintText, _ui.Divider(), footer);
        _obCard = new Border
        {
            Width = 360,
            Background = Ui.Brush(p.SurfaceRaised),
            BorderBrush = Ui.Brush(p.Accent),
            BorderThickness = new Thickness(1.5),
            CornerRadius = RadiusLarge,
            Padding = new Thickness(Space4),
            Child = cardContent,
        };

        OnboardingHost.Children.Add(_obMaskTop);
        OnboardingHost.Children.Add(_obMaskBottom);
        OnboardingHost.Children.Add(_obMaskLeft);
        OnboardingHost.Children.Add(_obMaskRight);
        OnboardingHost.Children.Add(_obHalo);
        OnboardingHost.Children.Add(_obRing);
        OnboardingHost.Children.Add(_obArrowShaft);
        OnboardingHost.Children.Add(_obArrowHead);
        OnboardingHost.Children.Add(_obCard);
    }

    private void PositionOnboardingSpotlight()
    {
        if (!_onboardingActive || _obCard is null || _obMaskTop is null || _obMaskBottom is null || _obMaskLeft is null || _obMaskRight is null)
            return;
        var rootW = Root.ActualWidth;
        var rootH = Root.ActualHeight;
        if (rootW <= 20 || rootH <= 20)
            return;

        OnboardingHost.Width = rootW;
        OnboardingHost.Height = rootH;

        var steps = OnboardingSteps();
        var step = steps[Math.Clamp(_onboardingStep, 0, steps.Count - 1)];
        var target = step.ResolveTarget();

        Rect hole = default;
        var hasHole = false;
        if (target is not null && target.IsLoaded && target.ActualWidth > 1 && target.ActualHeight > 1)
        {
            try
            {
                var raw = target.TransformToVisual(Root).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
                // 仅当目标确实与窗口可视区相交时挖孔；若完全滚出可视区则安全回退居中说明
                if (raw.Right > 8 && raw.Left < rootW - 8 && raw.Bottom > 8 && raw.Top < rootH - 8)
                {
                    const double pad = 6;
                    var left = Math.Clamp(raw.Left - pad, 4, rootW - 8);
                    var top = Math.Clamp(raw.Top - pad, 4, rootH - 8);
                    var right = Math.Clamp(raw.Right + pad, left + 16, rootW - 4);
                    var bottomLimit = Math.Min(rootH - 4, top + step.MaxHeight);
                    var bottom = Math.Clamp(raw.Bottom + pad, top + 16, Math.Max(top + 16, bottomLimit));
                    hole = new Rect(left, top, right - left, bottom - top);
                    hasHole = true;
                }
            }
            catch (Exception)
            {
                hasHole = false;
            }
        }
        _onboardingHole = hole;

        static void SetBox(FrameworkElement el, double x, double y, double w, double h)
        {
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            el.Width = Math.Max(0, w);
            el.Height = Math.Max(0, h);
        }

        if (hasHole)
        {
            SetBox(_obMaskTop, 0, 0, rootW, hole.Y);
            SetBox(_obMaskBottom, 0, hole.Bottom, rootW, rootH - hole.Bottom);
            SetBox(_obMaskLeft, 0, hole.Y, hole.X, hole.Height);
            SetBox(_obMaskRight, hole.Right, hole.Y, rootW - hole.Right, hole.Height);

            _obRing!.Visibility = Visibility.Visible;
            _obHalo!.Visibility = Visibility.Visible;
            SetBox(_obRing, hole.X - 2, hole.Y - 2, hole.Width + 4, hole.Height + 4);
            SetBox(_obHalo, hole.X - 6, hole.Y - 6, hole.Width + 12, hole.Height + 12);
        }
        else
        {
            SetBox(_obMaskTop, 0, 0, rootW, rootH);
            SetBox(_obMaskBottom, 0, 0, 0, 0);
            SetBox(_obMaskLeft, 0, 0, 0, 0);
            SetBox(_obMaskRight, 0, 0, 0, 0);
            _obRing!.Visibility = Visibility.Collapsed;
            _obHalo!.Visibility = Visibility.Collapsed;
        }

        _obCard.Measure(new Size(360, Math.Max(200, rootH - 32)));
        var cardW = _obCard.DesiredSize.Width > 0 ? _obCard.DesiredSize.Width : 360;
        var cardH = _obCard.DesiredSize.Height > 0 ? _obCard.DesiredSize.Height : 220;

        const double margin = 16;
        const double arrowGap = 32;
        double cardX, cardY;
        string placement = "center";

        if (hasHole)
        {
            var canRight = hole.Right + arrowGap + cardW <= rootW - margin;
            var canLeft = hole.X - arrowGap - cardW >= margin;
            var canBottom = hole.Bottom + arrowGap + cardH <= rootH - margin;
            var canTop = hole.Y - arrowGap - cardH >= margin;

            if (canRight)
            {
                placement = "right";
                cardX = hole.Right + arrowGap;
                cardY = Math.Clamp(hole.Y + hole.Height / 2 - cardH / 2, margin, rootH - cardH - margin);
            }
            else if (canBottom)
            {
                placement = "bottom";
                cardX = Math.Clamp(hole.X + hole.Width / 2 - cardW / 2, margin, rootW - cardW - margin);
                cardY = hole.Bottom + arrowGap;
            }
            else if (canLeft)
            {
                placement = "left";
                cardX = hole.X - arrowGap - cardW;
                cardY = Math.Clamp(hole.Y + hole.Height / 2 - cardH / 2, margin, rootH - cardH - margin);
            }
            else if (canTop)
            {
                placement = "top";
                cardX = Math.Clamp(hole.X + hole.Width / 2 - cardW / 2, margin, rootW - cardW - margin);
                cardY = hole.Y - arrowGap - cardH;
            }
            else
            {
                cardX = Math.Clamp((rootW - cardW) / 2, margin, rootW - cardW - margin);
                cardY = Math.Clamp((rootH - cardH) / 2, margin, rootH - cardH - margin);
            }
        }
        else
        {
            cardX = Math.Clamp((rootW - cardW) / 2, margin, rootW - cardW - margin);
            cardY = Math.Clamp((rootH - cardH) / 2, margin, rootH - cardH - margin);
        }

        Canvas.SetLeft(_obCard, cardX);
        Canvas.SetTop(_obCard, cardY);

        if (hasHole && placement != "center" && _obArrowShaft is not null && _obArrowHead is not null)
        {
            _obArrowShaft.Visibility = Visibility.Visible;
            _obArrowHead.Visibility = Visibility.Visible;
            var pts = new PointCollection();
            const double headLen = 11;
            const double headHalf = 7;
            switch (placement)
            {
                case "right":
                {
                    var y = Math.Clamp(hole.Y + hole.Height / 2, cardY + 24, cardY + cardH - 24);
                    var tipX = hole.Right + 6;
                    var startX = cardX - 2;
                    _obArrowShaft.X1 = startX; _obArrowShaft.Y1 = y;
                    _obArrowShaft.X2 = tipX + headLen - 2; _obArrowShaft.Y2 = y;
                    pts.Add(new Point(tipX, y));
                    pts.Add(new Point(tipX + headLen, y - headHalf));
                    pts.Add(new Point(tipX + headLen, y + headHalf));
                    break;
                }
                case "left":
                {
                    var y = Math.Clamp(hole.Y + hole.Height / 2, cardY + 24, cardY + cardH - 24);
                    var tipX = hole.X - 6;
                    var startX = cardX + cardW + 2;
                    _obArrowShaft.X1 = startX; _obArrowShaft.Y1 = y;
                    _obArrowShaft.X2 = tipX - headLen + 2; _obArrowShaft.Y2 = y;
                    pts.Add(new Point(tipX, y));
                    pts.Add(new Point(tipX - headLen, y - headHalf));
                    pts.Add(new Point(tipX - headLen, y + headHalf));
                    break;
                }
                case "bottom":
                {
                    var x = Math.Clamp(hole.X + hole.Width / 2, cardX + 24, cardX + cardW - 24);
                    var tipY = hole.Bottom + 6;
                    var startY = cardY - 2;
                    _obArrowShaft.X1 = x; _obArrowShaft.Y1 = startY;
                    _obArrowShaft.X2 = x; _obArrowShaft.Y2 = tipY + headLen - 2;
                    pts.Add(new Point(x, tipY));
                    pts.Add(new Point(x - headHalf, tipY + headLen));
                    pts.Add(new Point(x + headHalf, tipY + headLen));
                    break;
                }
                case "top":
                {
                    var x = Math.Clamp(hole.X + hole.Width / 2, cardX + 24, cardX + cardW - 24);
                    var tipY = hole.Y - 6;
                    var startY = cardY + cardH + 2;
                    _obArrowShaft.X1 = x; _obArrowShaft.Y1 = startY;
                    _obArrowShaft.X2 = x; _obArrowShaft.Y2 = tipY - headLen + 2;
                    pts.Add(new Point(x, tipY));
                    pts.Add(new Point(x - headHalf, tipY - headLen));
                    pts.Add(new Point(x + headHalf, tipY - headLen));
                    break;
                }
            }
            _obArrowHead.Points = pts;
        }
        else if (_obArrowShaft is not null && _obArrowHead is not null)
        {
            _obArrowShaft.Visibility = Visibility.Collapsed;
            _obArrowHead.Visibility = Visibility.Collapsed;
        }
    }
}

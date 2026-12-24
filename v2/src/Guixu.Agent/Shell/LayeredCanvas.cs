using static Guixu.Agent.Shell.Win32;

namespace Guixu.Agent.Shell;

/// <summary>
/// 预乘 ARGB 像素画布与抗锯齿文字合成器，供原生分层窗口（悬浮球、投放区、气泡与快捷面板）直接绘制，
/// 不依赖任何界面框架，完美兼容 Native AOT 与多显示器高分屏缩放。
/// </summary>
internal static unsafe class LayeredCanvas
{
    public const uint DtLeft = 0x0000, DtCenter = 0x0001, DtRight = 0x0002, DtVCenter = 0x0004, DtSingleLine = 0x0020, DtNoPrefix = 0x0800, DtEndEllipsis = 0x8000;

    public static void BlendPixel(ref uint dst, byte r, byte g, byte b, double alpha)
    {
        if (alpha <= 0.002)
            return;
        alpha = Math.Clamp(alpha, 0, 1);
        var srcA = alpha * 255.0;
        var srcR = r * alpha;
        var srcG = g * alpha;
        var srcB = b * alpha;

        var inv = 1.0 - alpha;
        var dstA = (dst >> 24) & 0xFF;
        var dstR = (dst >> 16) & 0xFF;
        var dstG = (dst >> 8) & 0xFF;
        var dstB = dst & 0xFF;

        var outA = (uint)Math.Clamp(Math.Round(srcA + dstA * inv), 0, 255);
        var outR = (uint)Math.Clamp(Math.Round(srcR + dstR * inv), 0, 255);
        var outG = (uint)Math.Clamp(Math.Round(srcG + dstG * inv), 0, 255);
        var outB = (uint)Math.Clamp(Math.Round(srcB + dstB * inv), 0, 255);
        dst = (outA << 24) | (outR << 16) | (outG << 8) | outB;
    }

    public static void FillRoundedRect(Span<uint> pixels, int stride, double x, double y, double w, double h, double radius, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(x - 1)), y0 = Math.Max(0, (int)Math.Floor(y - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(x + w + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(y + h + 1));
        double cx = x + w * 0.5, cy = y + h * 0.5;
        double hx = Math.Max(0, w * 0.5 - radius), hy = Math.Max(0, h * 0.5 - radius);
        for (var py = y0; py <= y1; py++)
        {
            var dy = Math.Max(0, Math.Abs(py + 0.5 - cy) - hy);
            for (var px = x0; px <= x1; px++)
            {
                var dx = Math.Max(0, Math.Abs(px + 0.5 - cx) - hx);
                var dist = Math.Sqrt(dx * dx + dy * dy) - radius;
                var cov = Math.Clamp(0.5 - dist, 0, 1) * alpha;
                if (cov > 0)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, cov);
            }
        }
    }

    public static void StrokeRoundedRect(Span<uint> pixels, int stride, double x, double y, double w, double h, double radius, double stroke, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(x - stroke - 1)), y0 = Math.Max(0, (int)Math.Floor(y - stroke - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(x + w + stroke + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(y + h + stroke + 1));
        double cx = x + w * 0.5, cy = y + h * 0.5;
        double hx = Math.Max(0, w * 0.5 - radius), hy = Math.Max(0, h * 0.5 - radius);
        double halfStroke = stroke * 0.5;
        for (var py = y0; py <= y1; py++)
        {
            var dy = Math.Max(0, Math.Abs(py + 0.5 - cy) - hy);
            for (var px = x0; px <= x1; px++)
            {
                var dx = Math.Max(0, Math.Abs(px + 0.5 - cx) - hx);
                var dist = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius);
                var cov = Math.Clamp(halfStroke + 0.5 - dist, 0, 1) * alpha;
                if (cov > 0)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, cov);
            }
        }
    }

    public static void FillCircle(Span<uint> pixels, int stride, double cx, double cy, double radius, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius - 1)), y0 = Math.Max(0, (int)Math.Floor(cy - radius - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(cx + radius + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(cy + radius + 1));
        for (var py = y0; py <= y1; py++)
        {
            var dy = py + 0.5 - cy;
            for (var px = x0; px <= x1; px++)
            {
                var dx = px + 0.5 - cx;
                var cov = Math.Clamp(radius - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1) * alpha;
                if (cov > 0)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, cov);
            }
        }
    }

    public static void StrokeCircle(Span<uint> pixels, int stride, double cx, double cy, double radius, double stroke, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius - stroke - 1)), y0 = Math.Max(0, (int)Math.Floor(cy - radius - stroke - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(cx + radius + stroke + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(cy + radius + stroke + 1));
        double half = stroke * 0.5;
        for (var py = y0; py <= y1; py++)
        {
            var dy = py + 0.5 - cy;
            for (var px = x0; px <= x1; px++)
            {
                var dx = px + 0.5 - cx;
                var cov = Math.Clamp(half + 0.5 - Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius), 0, 1) * alpha;
                if (cov > 0)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, cov);
            }
        }
    }

    public static void StrokeArc(Span<uint> pixels, int stride, double cx, double cy, double radius, double stroke, double startRad, double sweepRad, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius - stroke - 1)), y0 = Math.Max(0, (int)Math.Floor(cy - radius - stroke - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(cx + radius + stroke + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(cy + radius + stroke + 1));
        double half = stroke * 0.5;
        for (var py = y0; py <= y1; py++)
        {
            var dy = py + 0.5 - cy;
            for (var px = x0; px <= x1; px++)
            {
                var dx = px + 0.5 - cx;
                var radial = Math.Clamp(half + 0.5 - Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius), 0, 1);
                if (radial <= 0)
                    continue;
                var angle = Math.Atan2(dy, dx) - startRad;
                while (angle < 0) angle += Math.PI * 2;
                while (angle >= Math.PI * 2) angle -= Math.PI * 2;
                if (angle <= sweepRad)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, radial * alpha);
            }
        }
    }

    public static void DrawSegment(Span<uint> pixels, int stride, double ax, double ay, double bx, double by, double stroke, byte r, byte g, byte b, double alpha = 1.0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, bx) - stroke - 1)), y0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, by) - stroke - 1));
        int height = pixels.Length / stride;
        int x1 = Math.Min(stride - 1, (int)Math.Ceiling(Math.Max(ax, bx) + stroke + 1)), y1 = Math.Min(height - 1, (int)Math.Ceiling(Math.Max(ay, by) + stroke + 1));
        double vx = bx - ax, vy = by - ay, lenSq = Math.Max(0.001, vx * vx + vy * vy), half = stroke * 0.5;
        for (var py = y0; py <= y1; py++)
        {
            for (var px = x0; px <= x1; px++)
            {
                var t = Math.Clamp(((px + 0.5 - ax) * vx + (py + 0.5 - ay) * vy) / lenSq, 0, 1);
                double dx = px + 0.5 - (ax + vx * t), dy = py + 0.5 - (ay + vy * t);
                var cov = Math.Clamp(half + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1) * alpha;
                if (cov > 0)
                    BlendPixel(ref pixels[py * stride + px], r, g, b, cov);
            }
        }
    }

    /// <summary>在黑底离屏位图上用 GDI 画出白色抗锯齿字形，再按字形亮度合成到预乘 ARGB 画布上。</summary>
    public static void DrawText(Span<uint> pixels, int stride, string text, int x, int y, int width, int height, int fontPx, bool bold,
        byte r, byte g, byte b, double alpha = 1.0, uint align = DtLeft)
    {
        if (string.IsNullOrEmpty(text) || width <= 0 || height <= 0)
            return;
        int canvasHeight = pixels.Length / stride;
        int clipX0 = Math.Max(0, x), clipY0 = Math.Max(0, y);
        int clipX1 = Math.Min(stride, x + width), clipY1 = Math.Min(canvasHeight, y + height);
        int w = clipX1 - clipX0, h = clipY1 - clipY0;
        if (w <= 0 || h <= 0)
            return;

        var screen = GetDC(0);
        var dc = CreateCompatibleDC(screen);
        var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(dc, header, 0, out var bits, 0, 0);
        var prevBmp = SelectObject(dc, dib);
        var font = CreateFontW(-fontPx, 0, 0, 0, bold ? 600 : 400, 0, 0, 0, 1, 0, 0, 4 /* ANTIALIASED_QUALITY */, 0, "Microsoft YaHei UI");
        var prevFont = SelectObject(dc, font);
        SetBkMode(dc, 1);
        SetTextColor(dc, 0x00FFFFFF);
        var rect = new Rect { Left = 0, Top = 0, Right = w, Bottom = h };
        fixed (char* ptr = text)
            DrawTextW(dc, ptr, text.Length, ref rect, align | DtVCenter | DtSingleLine | DtNoPrefix | DtEndEllipsis);

        var glyph = new ReadOnlySpan<uint>((void*)bits, w * h);
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                var sample = glyph[row * w + col];
                var lum = ((sample & 0xFF) + ((sample >> 8) & 0xFF) + ((sample >> 16) & 0xFF)) / (3.0 * 255.0);
                if (lum > 0.01)
                    BlendPixel(ref pixels[(clipY0 + row) * stride + (clipX0 + col)], r, g, b, lum * alpha);
            }
        }

        SelectObject(dc, prevFont);
        DeleteObject(font);
        SelectObject(dc, prevBmp);
        DeleteObject(dib);
        DeleteDC(dc);
        _ = ReleaseDC(0, screen);
    }
}

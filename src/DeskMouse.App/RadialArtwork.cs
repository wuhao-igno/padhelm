using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DeskMouse.App.DaemonBridge;

namespace DeskMouse.App;

/// <summary>按逻辑像素绘制悬浮按钮。中心为坐标原点，给边缘阴影留出透明空间。</summary>
internal static class RadialArtwork
{
    public const int Size = 360;
    private const int Orbit = 111;
    private static readonly Color Purple = Color.FromArgb(105, 69, 231);
    private static readonly Color Panel = Color.FromArgb(242, 27, 25, 45);
    private static readonly Color Lavender = Color.FromArgb(210, 199, 255);

    private static void Prepare(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.TranslateTransform(Size / 2, Size / 2);
    }

    public static void Wheel(Graphics g, List<DaemonRadialMenuItem> items, int active, double rotation, bool preview)
    {
        Prepare(g);
        bool Bound(int i) => i >= 0 && i < 8 && i < items.Count && items[i].Action != "None";
        float Degrees(int i) => (float)(i * 45 + rotation);
        // 只连接相隔一格或两格的按钮，保留未绑定方向的透明区域。
        using var trail = new Pen(Color.FromArgb(153, Color.White), 1.4f) { DashPattern = [1.4f, 4.3f] };
        for (var i = 0; i < 8; i++)
        {
            if (!Bound(i)) continue;
            var span = Bound((i + 1) % 8) ? 45 : Bound((i + 2) % 8) ? 90 : 0;
            if (span > 0) g.DrawArc(trail, -Orbit, -Orbit, Orbit * 2, Orbit * 2, Degrees(i) - 90, span);
        }
        for (var i = 0; i < 8; i++)
        {
            if (!Bound(i)) continue;
            var angle = Degrees(i) * Math.PI / 180;
            var state = g.Save();
            g.TranslateTransform((float)Math.Sin(angle) * Orbit, -(float)Math.Cos(angle) * Orbit);
            var hot = i == active;
            var radius = hot ? 33 : 28;
            Shadow(g, radius);
            if (hot) Disk(g, 38, Color.FromArgb(82, 237, 234, 255), 255, 1.5f);
            Disk(g, radius, hot ? Purple : Color.FromArgb(245, Color.White), 153, 1);
            Icon(g, items[i], hot);
            g.Restore(state);
        }

        Shadow(g, 60);
        Disk(g, 60, Panel, 119, 1.3f);
        var valid = Bound(active);
        var title = active < 0 ? "选择方向" : "未绑定";
        if (valid)
        {
            var state = g.Save();
            g.RotateTransform(Degrees(active));
            using var pointer = new SolidBrush(Lavender);
            g.FillPolygon(pointer, new Point[] { new(-8, -54), new(0, -62), new(8, -54) });
            g.Restore(state);
            var item = items[active];
            title = string.IsNullOrWhiteSpace(item.Label) ? item.Action : item.Label;
        }
        using var badge = Rounded(-16, -41, 32, 18, 6);
        using var tint = new SolidBrush(Color.FromArgb(32, Color.White));
        g.FillPath(tint, badge);
        Text(g, preview ? "预览" : "RT", -32, 32, 11, Color.FromArgb(229, 221, 255), true);
        Text(g, title, -2, 108, title.Length > 5 ? 14 : 17, Color.White, true);
        Text(g, valid ? "松开执行" : "松开取消", 23, 92, 12, Color.FromArgb(198, 194, 219));
    }

    public static void Notification(Graphics g, bool ok, string message, string? title = null)
    {
        Prepare(g);
        using var panel = Rounded(-153, -45, 306, 90, 22);
        using var fill = new SolidBrush(Panel);
        g.FillPath(fill, panel);
        Text(g, title ?? (ok ? "当前麦克风" : "未切换"), -19, 260, 13, ok ? Lavender : Color.PeachPuff, true);
        Text(g, message, 10, 276, 16, Color.White, true, 46);
    }

    private static void Text(Graphics g, string text, float y, float width, float size, Color color,
        bool bold = false, float height = 26)
    {
        using var font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = height > 26 ? StringFormatFlags.LineLimit : StringFormatFlags.NoWrap
        };
        g.DrawString(text, font, brush, new RectangleF(-width / 2, y - height / 2, width, height), format);
    }

    private static void Shadow(Graphics g, int radius)
    {
        // 渐变从路径边界向圆心采样，保持阴影过渡宽度与按钮大小无关。
        var r = radius + 22;
        using var path = new GraphicsPath();
        path.AddEllipse(-r, 8 - r, r * 2, r * 2);
        static Color Ink(int alpha) => Color.FromArgb(alpha, 11, 21, 34);
        using var shadow = new PathGradientBrush(path)
        {
            InterpolationColors = new ColorBlend
            {
                Colors = [Ink(0), Ink(5), Ink(24), Ink(54), Ink(66), Ink(66)],
                Positions = [0, 7f / r, 15f / r, 23f / r, 32f / r, 1]
            }
        };
        g.FillPath(shadow, path);
    }

    private static void Disk(Graphics g, int r, Color color, int alpha, float width)
    {
        using var fill = new SolidBrush(color);
        using var edge = new Pen(Color.FromArgb(alpha, Color.White), width);
        g.FillEllipse(fill, -r, -r, r * 2, r * 2);
        g.DrawEllipse(edge, -r, -r, r * 2, r * 2);
    }

    private static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void Icon(Graphics g, DaemonRadialMenuItem item, bool hot)
    {
        var color = hot ? Color.White : Color.FromArgb(53, 51, 73);
        var scale = (hot ? 30f : 25f) / 24;
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(-12, -12);
        using var pen = new Pen(color, 1.8f)
        {
            LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round
        };
        void Line(params PointF[] points) => g.DrawLines(pen, points);
        void Box(float x, float y, float w, float h, float r = 2)
        {
            using var path = Rounded(x, y, w, h, r);
            g.DrawPath(pen, path);
        }
        switch (item.Id)
        {
            case "mic":
                Box(8.5f, 2, 7, 13, 3.5f);
                g.DrawArc(pen, 5, 5, 14, 14, 0, 180);
                g.DrawLine(pen, 5, 10, 5, 12);
                g.DrawLine(pen, 19, 10, 19, 12);
                g.DrawLine(pen, 12, 19, 12, 22);
                g.DrawLine(pen, 9, 22, 15, 22);
                break;
            case "screenshot":
                g.DrawEllipse(pen, 8, 8, 8, 8);
                for (var i = 0; i < 4; i++)
                {
                    g.DrawLine(pen, 3, 9, 3, 5);
                    g.DrawArc(pen, 3, 3, 4, 4, 180, 90);
                    g.DrawLine(pen, 5, 3, 9, 3);
                    g.TranslateTransform(24, 0);
                    g.RotateTransform(90);
                }
                break;
            case "switch":
                Box(3, 11, 12, 10);
                Line(new(8, 8), new(8, 4), new(21, 4), new(21, 16), new(18, 16));
                Line(new(5, 4), new(2, 7), new(5, 10));
                g.DrawLine(pen, 2, 7, 8, 7);
                break;
            case "copy":
                Box(8, 8, 13, 13);
                Line(new(5, 15), new(3, 15), new(3, 3), new(15, 3), new(15, 5));
                break;
            case "paste":
                Box(8, 2, 8, 5);
                Line(new(8, 4), new(4, 4), new(4, 21), new(20, 21), new(20, 4), new(16, 4));
                g.DrawLine(pen, 9, 12, 15, 12);
                g.DrawLine(pen, 9, 16, 13, 16);
                break;
            case "enter": Line(new(4, 12), new(9, 17), new(20, 6)); break;
            case "escape":
                Line(new(20, 6), new(20, 15), new(4, 15));
                Line(new(9, 10), new(4, 15), new(9, 20));
                break;
            case "space": Line(new(3, 10), new(3, 16), new(21, 16), new(21, 10)); break;
            case "launcher":
                g.DrawEllipse(pen, 4, 4, 12, 12);
                g.DrawLine(pen, 14.5f, 14.5f, 20, 20);
                break;
            case "keyboard":
                Box(2, 5, 20, 14);
                for (var x = 6; x <= 18; x += 4) g.DrawLine(pen, x, 9, x, 10);
                g.DrawLine(pen, 8, 15, 16, 15);
                break;
            case "keyboard-mode":
                Box(2, 5, 20, 14);
                g.DrawLine(pen, 12, 5, 12, 19);
                g.DrawLine(pen, 6, 12, 8, 12);
                g.DrawLine(pen, 16, 12, 18, 12);
                break;
            default:
                g.TranslateTransform(12, 12);
                var label = string.IsNullOrWhiteSpace(item.Label) ? item.Action : item.Label;
                Text(g, label, 0, 38, 11, color, true);
                break;
        }
    }
}

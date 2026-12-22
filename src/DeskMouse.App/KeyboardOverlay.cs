using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DeskMouse.App.DaemonBridge;
using Forms = System.Windows.Forms;

namespace DeskMouse.App;

/// <summary>退格在按下时立即输入，普通键只在原处松开时输入。</summary>
internal sealed class KeyboardPress
{
    public int Held { get; private set; } = -1;
    public long Target { get; private set; }
    public bool Repeating { get; private set; }

    public void Begin(int id, long target, bool backspace)
    {
        Held = id;
        Target = target;
        Repeating = backspace && target != 0;
    }

    public bool CanRepeat(int hit, long foreground) =>
        Repeating && Held == hit && Target == foreground;

    public int End()
    {
        int release = Repeating ? -1 : Held;
        Repeating = false;
        Held = -1;
        return release;
    }
}

/// <summary>键盘复用桌面消息循环。物理鼠标与右板鼠标走同一条点击路径。</summary>
internal sealed class KeyboardOverlay : Forms.Form
{
    private readonly Action<KeyboardFrame, object, long> _send;
    private KeyboardFrame? _state;
    private KeyboardCap[] _caps = [];
    private Rectangle _work;
    private bool _light;
    private int _hover = -1;
    private readonly KeyboardPress _press = new();
    private readonly Forms.Timer _repeat = new();
    private const int RepeatDelay = 400, RepeatInterval = 60;
    private const int MoveKey = 100, SystemKey = 101, CloseKey = 102;

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    public KeyboardOverlay(Action<KeyboardFrame, object, long> send)
    {
        _send = send;
        _repeat.Tick += RepeatBackspace;
        Text = "Padhelm · 浮动键盘";
        FormBorderStyle = Forms.FormBorderStyle.None;
        AutoScaleMode = Forms.AutoScaleMode.None;
        ShowInTaskbar = false;
        StartPosition = Forms.FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Opacity = 0.85;
    }

    private void RefreshTheme()
    {
        try
        {
            _light = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            _light = SystemColors.Window.GetBrightness() > .5f;
        }
        BackColor = Background(_light);
        Invalidate();
    }

    protected override bool ShowWithoutActivation => true;
    protected override Forms.CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return p;
        }
    }

    public void Display(KeyboardFrame state)
    {
        bool opening = !Visible || _state?.Session != state.Session;
        bool moved = _state?.DockBottom != state.DockBottom;
        if (opening || state.Revision != _state?.Revision)
        {
            _caps = state.Keys ?? throw new InvalidOperationException("未收到键帽布局");
            CancelPress();
        }
        if (state.Blocked && _press.Repeating) CancelPress();
        _state = state;
        if (opening)
        {
            RefreshTheme();
            _work = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        }
        if (opening || moved)
        {
            LocateBoard(state.DockBottom);
            _hover = -1;
        }
        if (opening)
        {
            Show();
            _hover = Hit(PointToClient(Forms.Cursor.Position));
            Refresh();
            _send(state, "ready", 0);
        }
        else Invalidate();
    }

    private void LocateBoard(bool dockBottom)
    {
        int w = Math.Min((int)(_work.Width * .94), Math.Min(
            Math.Max(760, (int)(_work.Width * .55)), (int)(_work.Height * 1.32)));
        int h = (int)(w * .407);
        Bounds = new Rectangle(_work.X + (_work.Width - w) / 2,
            dockBottom ? _work.Bottom - h - 8 : _work.Top + 8, w, h);
        using var path = Rounded(ClientRectangle, w * .022f);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    internal static RectangleF KeyBox(KeyboardCap key, float width)
    {
        var unit = width / 1000f;
        return new RectangleF((13 + key.X * 9.74f + 4) * unit, (58 + key.Row * 67) * unit,
            (key.Width * 9.74f - 8) * unit, 59 * unit);
    }

    private RectangleF HeaderBox(int id) =>
        new((667 + (id - MoveKey) * 105) * Width / 1000f, Width * .009f, Width * .099f, Width * .036f);

    private int Hit(Point p)
    {
        for (int id = MoveKey; id <= CloseKey; id++)
            if (HeaderBox(id).Contains(p)) return id;
        for (int id = 0; id < _caps.Length; id++)
            if (KeyBox(_caps[id], Width).Contains(p)) return id;
        return -1;
    }

    private void CancelPress()
    {
        _repeat.Stop();
        _press.End();
        if (Capture) Capture = false;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible) CancelPress();
        base.OnVisibleChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _repeat.Dispose();
        base.Dispose(disposing);
    }

    private void RepeatBackspace(object? sender, EventArgs e)
    {
        // 每次只发一个完整的按下/抬起。窗口切换、按键移出或失去捕获时不补发。
        if (_state is not { Blocked: false } state || !Visible || !Capture ||
            (Forms.Control.MouseButtons & Forms.MouseButtons.Left) == 0 ||
            !_press.CanRepeat(Hit(PointToClient(Forms.Cursor.Position)), GetForegroundWindow()))
        {
            CancelPress();
            Invalidate();
            return;
        }
        _repeat.Interval = RepeatInterval;
        _send(state, new { key = _press.Held }, _press.Target);
    }

    protected override void WndProc(ref Forms.Message m)
    {
        // 截住按下和抬起，避免控件默认处理把焦点从正在编辑的应用移走。
        switch (m.Msg)
        {
            case 0x1A: case 0x31A: // WM_SETTINGCHANGE / WM_THEMECHANGED
                if (Visible) RefreshTheme();
                break;
            case 0x21: m.Result = 3; return; // WM_MOUSEACTIVATE / MA_NOACTIVATE
            case 0x201: case 0x203:
                int hit = Hit(PointToClient(Forms.Cursor.Position));
                bool backspace = hit >= 0 && hit < _caps.Length && _caps[hit].Label == "退格";
                _repeat.Stop();
                _press.Begin(hit, GetForegroundWindow(), backspace);
                Capture = true;
                if (_press.Repeating && _state is { Blocked: false } state)
                {
                    _send(state, new { key = hit }, _press.Target);
                    _repeat.Interval = RepeatDelay;
                    _repeat.Start();
                }
                Invalidate();
                return;
            case 0x202:
                _repeat.Stop();
                int id = _press.End();
                Capture = false;
                Invalidate();
                if (_state == null || id < 0 || id != Hit(PointToClient(Forms.Cursor.Position))) return;
                if (id == MoveKey) _send(_state, "toggleDock", 0);
                else if (id == CloseKey) _send(_state, "dismiss", 0);
                else if (id == SystemKey) _send(_state, "fallback", 0);
                else if (_press.Target != 0 && _press.Target == GetForegroundWindow() && !_state.Blocked)
                    _send(_state, new { key = id }, _press.Target);
                return;
            case 0x215: _repeat.Stop(); _press.End(); Invalidate(); break; // 失去捕获，取消旧点击
            case 0x10: // 只隐藏并通知守护进程，等待下次 View
                CancelPress();
                if (_state != null) _send(_state, "dismiss", 0);
                return;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseMove(Forms.MouseEventArgs e)
    {
        int hit = Hit(e.Location);
        if (_press.Repeating && hit != _press.Held) CancelPress();
        if (_hover == hit) return;
        _hover = hit;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (_press.Repeating) CancelPress();
        _hover = -1;
        Invalidate();
    }

    private static GraphicsPath Rounded(RectangleF b, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(b.Left, b.Top, d, d, 180, 90);
        path.AddArc(b.Right - d, b.Top, d, d, 270, 90);
        path.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        path.AddArc(b.Left, b.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(Forms.PaintEventArgs e)
    {
        if (_state is { } state) Draw(e.Graphics, Width, state, _caps, _hover, _press.Held, _light);
    }

    private static Color Background(bool light) =>
        light ? Color.FromArgb(224, 232, 241) : Color.FromArgb(24, 32, 44);

    internal static void Draw(Graphics g, int width, KeyboardFrame state, KeyboardCap[] caps,
        int hover, int held, bool light)
    {
        g.Clear(Background(light));
        var scale = width / 1000f;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var letter = new Font("Segoe UI", 29 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fn = new Font("Microsoft YaHei UI", 20 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var small = new Font("Microsoft YaHei UI", 16 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = new StringFormat { Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
            HotkeyPrefix = System.Drawing.Text.HotkeyPrefix.None };
        Color Theme(int pale, int deep) => Color.FromArgb((light ? pale : deep) | unchecked((int)0xFF000000));
        using var ink = new SolidBrush(Theme(0x142336, 0xF4F8FF));
        using var normal = new SolidBrush(Theme(0xFFFFFF, 0x36465C));
        using var specialKey = new SolidBrush(Theme(0xC9D7E7, 0x29374A));
        using var selected = new SolidBrush(Theme(0x087466, 0x7DE7CF));
        using var pressed = new SolidBrush(Theme(0x05483F, 0xCAFFF2));
        using var rightSelected = new SolidBrush(Theme(0x3C51C6, 0x94ACFF));
        using var rightPressed = new SolidBrush(Theme(0x26358F, 0xD1DFFF));
        using var onAccent = new SolidBrush(Theme(0xFFFFFF, 0x102E30));
        using var outline = new Pen(Theme(0x005BCC, 0x90C6FF), 3 * scale);
        using var rightBadge = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Near };
        void Tile(int id, RectangleF rect, string label, Font font, bool special)
        {
            bool left = state.Selected == id;
            bool right = state.RightSelected == id;
            bool leftDown = left && state.Pressed;
            bool rightDown = right && state.RightPressed;
            bool down = held == id || leftDown || rightDown;
            bool active = label == "Shift" && state.Shift || label == "ABC" && state.Symbols;
            using var path = Rounded(rect, 9 * scale);
            var fill = rightDown && !leftDown && held != id
                ? rightPressed
                : down ? pressed : left || active ? selected : right ? rightSelected : special ? specialKey : normal;
            g.FillPath(fill, path);
            if (hover == id) g.DrawPath(outline, path);
            g.DrawString(label, font, left || right || down || active ? onAccent : ink, rect, format);
            if (left) g.DrawString("L", small, onAccent, rect.Left + 3 * scale, rect.Top);
            if (right) g.DrawString("R", small, onAccent, new RectangleF(rect.Left, rect.Top, rect.Width - 3 * scale, rect.Height), rightBadge);
        }

        if (state.Blocked)
            g.DrawString("松开 LT 继续输入", fn, ink, 20 * scale, 13 * scale);
        else if (state.DualPad)
        {
            g.DrawString("双板打字 · 轻按输入", fn, selected, 20 * scale, 13 * scale);
            g.DrawString("左板(L)左侧 · 右板(R)右侧 · RT 轮盘可切回鼠标", small, ink, 240 * scale, 17 * scale);
        }
        else
        {
            g.DrawString("左板选键 · 轻按输入", fn, selected, 20 * scale, 13 * scale);
            g.DrawString("右板移鼠 · 轻按或 RB 点击 · 长按退格连删", small, ink, 240 * scale, 17 * scale);
        }
        string[] tools = [state.DockBottom ? "移到顶部" : "移到底部", "系统键盘", "收起"];
        for (int i = 0; i < tools.Length; i++)
            Tile(MoveKey + i, new RectangleF((667 + i * 105) * scale, 9 * scale, 99 * scale, 36 * scale), tools[i], small, true);
        for (int i = 0; i < caps.Length; i++)
        {
            var key = caps[i];
            bool special = key.Label.Length > 1 || key.Row == 4;
            Tile(i, KeyBox(key, width), key.Label, special ? fn : letter, special);
        }
    }
}

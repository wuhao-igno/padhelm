using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using DeskMouse.App.DaemonBridge;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace DeskMouse.App;

/// <summary>独立的逐像素透明窗口，鼠标穿透，不激活，不打断前台应用的组合键。</summary>
internal sealed class RadialOverlay
{
    private readonly DispatcherTimer _timer = new();
    private nint _hwnd;
    private ulong? _session;
    private Point _origin;
    private int _size;

    public RadialOverlay()
    {
        // WS_EX_NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST，WS_POPUP。
        _hwnd = CreateWindowExW(0x080800A8, "STATIC", "", 0x80000000,
            0, 0, 0, 0, 0, 0, 0, 0);
        if (_hwnd == 0) throw new Win32Exception();
        // 禁用 DWM 的非客户区、圆角和矩形描边。旧版系统会忽略不支持的属性。
        SetDwmOption(2, 1);
        SetDwmOption(33, 1);
        SetDwmOption(34, 0xfffffffe);
        _timer.Tick += (_, _) => Dismiss();
    }

    public void Update(DaemonRadialEvent evt, double rotation)
    {
        if (evt.Action == DaemonRadialEventAction.Open)
        {
            _timer.Stop();
            _session = evt.SessionId;
            Locate();
        }
        if (_session != evt.SessionId) return;
        if (evt.Action is DaemonRadialEventAction.Commit or DaemonRadialEventAction.Cancel)
        {
            Dismiss();
            return;
        }
        Render(g => RadialArtwork.Wheel(g, evt.Items, evt.ActiveIndex, rotation, false));
    }

    public void Dismiss()
    {
        _timer.Stop();
        _session = null;
        ShowWindow(_hwnd, 0);
    }

    public void Close()
    {
        Dismiss();
        if (_hwnd != 0) DestroyWindow(_hwnd);
        _hwnd = 0;
    }

    public void Preview(DaemonRadialMenuOptions menu)
    {
        if (_session != null) return;
        Locate();
        var first = menu.Items.FindIndex(i => i.Action != "None");
        Render(g => RadialArtwork.Wheel(g, menu.Items, first, menu.RotationOffsetDegrees, true), 2.5);
    }

    public void Notify(bool ok, string message, string? title = null)
    {
        if (_session != null) return;
        Locate();
        Render(g => RadialArtwork.Notification(g, ok, message, title), 1.6);
    }

    // 同一次按住期间固定显示屏与缩放，防止换方向时浮层跳动。
    private void Locate()
    {
        GetCursorPos(out var pointer);
        var area = DisplayArea.GetFromPoint(pointer, DisplayAreaFallback.Primary).WorkArea;
        var monitor = MonitorFromPoint(pointer, 2);
        if (GetDpiForMonitor(monitor, 0, out var dpi, out _) != 0) dpi = 96;
        _size = Math.Min((int)(RadialArtwork.Size * dpi / 96), Math.Min(area.Width, area.Height));
        _origin = new Point(area.X + (area.Width - _size) / 2, area.Y + (area.Height - _size) / 2);
    }

    private void Render(Action<Graphics> draw, double seconds = 0)
    {
        _timer.Stop();
        // 以自上而下的预乘 BGRA 直接写入 DIB，避免透明边缘在浅色桌面上出现黑边。
        var header = new BitmapHeader { Size = 40, Width = _size, Height = -_size, Planes = 1, Bits = 32 };
        var dc = CreateCompatibleDC(0);
        if (dc == 0) throw new Win32Exception();
        nint surface = 0, previous = 0;
        try
        {
            surface = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
            if (surface == 0) throw new Win32Exception();
            using (var image = new Bitmap(_size, _size, _size * 4, PixelFormat.Format32bppPArgb, pixels))
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.Transparent);
                var scale = (float)_size / RadialArtwork.Size;
                g.ScaleTransform(scale, scale);
                draw(g);
            }
            previous = SelectObject(dc, surface);
            if (previous == 0) throw new Win32Exception();
            var size = new Size(_size, _size);
            var source = Point.Empty;
            var blend = new Blend { Opacity = 255, AlphaFormat = 1 };
            if (!UpdateLayeredWindow(_hwnd, 0, ref _origin, ref size, dc, ref source, 0, ref blend, 2))
                throw new Win32Exception();
            ShowWindow(_hwnd, 4); // SW_SHOWNOACTIVATE
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (surface != 0) DeleteObject(surface);
            DeleteDC(dc);
        }
        if (seconds <= 0) return;
        _timer.Interval = TimeSpan.FromSeconds(seconds);
        _timer.Start();
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend
    {
        public byte Operation, Flags, Opacity, AlphaFormat;
    }

    private void SetDwmOption(uint attribute, uint value) =>
        _ = DwmSetWindowAttribute(_hwnd, attribute, ref value, sizeof(uint));

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref uint value, int size);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(PointInt32 point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint screen, ref Point destination, ref Size size,
        nint source, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint dc,
        ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}

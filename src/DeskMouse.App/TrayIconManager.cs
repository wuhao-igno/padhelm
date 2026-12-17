using System.IO;
using System.Runtime.InteropServices;

namespace DeskMouse.App;

/// <summary>
/// 纯 Win32 系统托盘与窗口消息钩子。
/// <para>使用 Shell_NotifyIconW 放置托盘图标，再用 SetWindowSubclass 挂到 WinUI 主窗口的 HWND 上，监听：</para>
/// <list type="bullet">
/// <item>托盘点击（左键 / 双击显示主窗口，右键弹出原生菜单）；</item>
/// <item>WM_POWERBROADCAST（休眠 / 唤醒）；</item>
/// <item>WM_QUERYENDSESSION / WM_ENDSESSION（系统关机时真正退出并释放输入）；</item>
/// <item>自定义广播消息 SteamControllerDesk_ShowWindow（单实例唤起）；</item>
/// <item>TaskbarCreated（Explorer 重启后自动补回托盘图标）。</item>
/// </list>
/// 不引入 WinForms 的 NotifyIcon，避免额外的界面框架依赖。
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    // ---- 托盘回调消息 ----
    private const uint WM_APP = 0x8000;
    private const uint TrayCallbackMessage = WM_APP + 0x51;
    private const uint TrayIconId = 1;

    // ---- 原生鼠标 / 窗口消息 ----
    private const uint WM_NULL = 0x0000;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_POWERBROADCAST = 0x0218;

    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

    private const uint NIN_SELECT = 0x0400;
    private const uint NIN_KEYSELECT = 0x0401;

    // ---- Shell_NotifyIcon ----
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    // ---- 菜单 ----
    private const uint MF_STRING = 0x00000000;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;

    private const uint CmdOpen = 1;
    private const uint CmdTogglePause = 2;
    private const uint CmdSync = 3;
    private const uint CmdExit = 4;
    private const uint CmdToggleNaturalScroll = 5;
    private const uint CmdToggleTrackpadHaptics = 6;
    private const uint CmdToggleAudioHaptics = 7;

    // ---- 图标加载 ----
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int IDI_APPLICATION = 32512;

    private const int TipMaxLength = 127;
    private const int IconSubclassIdValue = 0x4453; // “DS”，仅本窗口内用来标识这一条子类链。

    private static readonly object InstancesGate = new();
    private static readonly Dictionary<IntPtr, TrayIconManager> Instances = new();
    private static readonly nuint IconSubclassId = IconSubclassIdValue;

    private delegate IntPtr SubclassProcDelegate(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData);

    private readonly IntPtr _hwnd;
    private readonly SubclassProcDelegate _subclassProc;
    private readonly IntPtr _iconHandle;
    private readonly bool _ownsIcon;
    private readonly uint _showMessage;
    private readonly uint _taskbarCreatedMessage;

    private readonly Action? _showRequested;
    private readonly Action? _togglePauseRequested;
    private readonly Action? _toggleNaturalScrollRequested;
    private readonly Action? _toggleTrackpadHapticsRequested;
    private readonly Action? _toggleAudioHapticsRequested;
    private readonly Action? _syncRequested;
    private readonly Action? _exitRequested;
    private readonly Action? _powerSuspend;
    private readonly Action? _powerResume;
    private readonly Action? _systemShutdownRequested;
    private readonly Func<bool>? _isPaused;
    private readonly Func<bool>? _isNaturalScrollEnabled;
    private readonly Func<bool>? _isTrackpadHapticsEnabled;
    private readonly Func<bool>? _isAudioHapticsRunning;
    private readonly Action<string>? _log;

    private string _tip = "Steam Controller 桌面鼠 · 正在启动";
    private bool _iconAdded;
    private bool _subclassed;
    private bool _disposed;
    private bool _sessionEnding;

    /// <summary>托盘图标当前是否已成功添加到通知区域。</summary>
    public bool IsIconAdded => _iconAdded;

    /// <summary>是否已经收到 WM_QUERYENDSESSION（系统正在结束会话 / 关机）。</summary>
    public bool IsSessionEnding => _sessionEnding;

    /// <summary>创建托盘管理器并立即添加图标、安装窗口子类化钩子。</summary>
    public TrayIconManager(
        IntPtr windowHandle,
        string iconPath,
        Action? showRequested,
        Action? togglePauseRequested,
        Action? syncRequested,
        Action? exitRequested,
        Func<bool>? isPaused,
        Action? powerSuspend,
        Action? powerResume,
        Action? systemShutdownRequested,
        Action? toggleNaturalScrollRequested = null,
        Action? toggleTrackpadHapticsRequested = null,
        Func<bool>? isNaturalScrollEnabled = null,
        Func<bool>? isTrackpadHapticsEnabled = null,
        Action? toggleAudioHapticsRequested = null,
        Func<bool>? isAudioHapticsRunning = null,
        Action<string>? log = null)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("主窗口句柄不能为空。", nameof(windowHandle));
        }

        _hwnd = windowHandle;
        _showRequested = showRequested;
        _togglePauseRequested = togglePauseRequested;
        _toggleNaturalScrollRequested = toggleNaturalScrollRequested;
        _toggleTrackpadHapticsRequested = toggleTrackpadHapticsRequested;
        _toggleAudioHapticsRequested = toggleAudioHapticsRequested;
        _syncRequested = syncRequested;
        _exitRequested = exitRequested;
        _isPaused = isPaused;
        _isNaturalScrollEnabled = isNaturalScrollEnabled;
        _isTrackpadHapticsEnabled = isTrackpadHapticsEnabled;
        _isAudioHapticsRunning = isAudioHapticsRunning;
        _powerSuspend = powerSuspend;
        _powerResume = powerResume;
        _systemShutdownRequested = systemShutdownRequested;
        _log = log;

        _subclassProc = StaticSubclassProc;
        _showMessage = RegisterWindowMessageW(Program.ShowWindowMessageName);
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

        var (iconHandle, ownsIcon) = LoadTrayIcon(iconPath);
        _iconHandle = iconHandle;
        _ownsIcon = ownsIcon;

        lock (InstancesGate)
        {
            Instances[windowHandle] = this;
        }

        if (!SetWindowSubclass(windowHandle, _subclassProc, IconSubclassId, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            WriteLog($"窗口子类化失败（Win32 错误码 {error}），托盘图标未创建。");
            lock (InstancesGate)
            {
                Instances.Remove(windowHandle);
            }

            return;
        }

        _subclassed = true;
        AddIcon();
    }

    /// <summary>更新托盘图标提示文字（最长 127 个字符）。</summary>
    public void SetTooltip(string text)
    {
        if (_disposed)
        {
            return;
        }

        var tip = text ?? string.Empty;
        if (tip.Length > TipMaxLength)
        {
            tip = tip.Substring(0, TipMaxLength);
        }

        if (string.Equals(tip, _tip, StringComparison.Ordinal))
        {
            return;
        }

        _tip = tip;
        if (!_iconAdded)
        {
            return;
        }

        var data = NewData(NIF_TIP);
        data.szTip = _tip;
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
        {
            // 偶尔 Explorer 会丢失图标：顺便尝试补回一次。
            AddIcon();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_iconAdded)
        {
            var data = NewData(0);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _iconAdded = false;
        }

        if (_subclassed)
        {
            RemoveWindowSubclass(_hwnd, _subclassProc, IconSubclassId);
            _subclassed = false;
        }

        lock (InstancesGate)
        {
            if (Instances.TryGetValue(_hwnd, out var existing) && ReferenceEquals(existing, this))
            {
                Instances.Remove(_hwnd);
            }
        }

        if (_ownsIcon && _iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
        }
    }

    private bool AddIcon()
    {
        if (_disposed)
        {
            return false;
        }

        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.szTip = _tip;
        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        if (!_iconAdded)
        {
            WriteLog("添加系统托盘图标失败（Win32 错误码 " + Marshal.GetLastWin32Error() + "）。");
        }

        return _iconAdded;
    }

    private NOTIFYICONDATAW NewData(uint flags)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = flags,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _iconHandle,
            szTip = _tip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    private void WriteLog(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // 日志回调自身出错不影响托盘消息处理。
        }
    }

    private void InvokeSafe(Action? callback)
    {
        if (callback is null)
        {
            return;
        }

        try
        {
            callback();
        }
        catch (Exception ex)
        {
            WriteLog("托盘消息处理异常：" + ex.Message);
        }
    }

    private static IntPtr StaticSubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        TrayIconManager? manager;
        lock (InstancesGate)
        {
            Instances.TryGetValue(hWnd, out manager);
        }

        return manager is not null
            ? manager.HandleMessage(hWnd, uMsg, wParam, lParam)
            : DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
    {
        if (uMsg == TrayCallbackMessage)
        {
            // 传统 NOTIFYICONDATA 回调：lParam 的低字是鼠标 / 选择事件。
            var trayEvent = unchecked((uint)lParam.ToInt64()) & 0xFFFFu;
            if (trayEvent == WM_LBUTTONUP || trayEvent == WM_LBUTTONDBLCLK ||
                trayEvent == NIN_SELECT || trayEvent == NIN_KEYSELECT)
            {
                InvokeSafe(_showRequested);
                return IntPtr.Zero;
            }

            if (trayEvent == WM_RBUTTONUP || trayEvent == WM_CONTEXTMENU)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }

        if (_showMessage != 0 && uMsg == _showMessage)
        {
            // 第二个实例通过 HWND_BROADCAST 发来的“显示主窗口”请求。
            InvokeSafe(_showRequested);
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && uMsg == _taskbarCreatedMessage)
        {
            // Explorer 重启后通知区域被重建，重新添加图标。
            _iconAdded = false;
            AddIcon();
            return IntPtr.Zero;
        }

        switch (uMsg)
        {
            case WM_POWERBROADCAST:
            {
                var powerEvent = unchecked((uint)wParam.ToInt64()) & 0xFFFFu;
                if (powerEvent == PBT_APMSUSPEND)
                {
                    InvokeSafe(_powerSuspend);
                    return new IntPtr(1);
                }

                if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
                {
                    InvokeSafe(_powerResume);
                    return new IntPtr(1);
                }

                break;
            }

            case WM_QUERYENDSESSION:
                // 系统正在询问能否注销 / 关机：记住会话结束状态，允许关机。
                _sessionEnding = true;
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);

            case WM_ENDSESSION:
            {
                if (wParam != IntPtr.Zero)
                {
                    _sessionEnding = true;
                    // 同步通知主窗口：必须立即释放全部按键与手柄句柄。
                    InvokeSafe(_systemShutdownRequested);
                }
                else
                {
                    // 有人取消了关机。
                    _sessionEnding = false;
                }

                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        int command;
        try
        {
            AppendMenuW(menu, MF_STRING, CmdOpen, "打开设置窗口");

            var paused = false;
            try
            {
                paused = _isPaused?.Invoke() ?? false;
            }
            catch
            {
                // 状态查询失败时仍按“暂停接管”显示。
            }

            AppendMenuW(menu, MF_STRING, CmdTogglePause, paused ? "恢复接管" : "暂停接管");

            var naturalScroll = false;
            try
            {
                naturalScroll = _isNaturalScrollEnabled?.Invoke() ?? false;
            }
            catch
            {
                // 状态查询失败时按未勾选显示。
            }

            AppendMenuW(
                menu,
                MF_STRING | (naturalScroll ? MF_CHECKED : 0u),
                CmdToggleNaturalScroll,
                "左触控板自然滚动（反转垂直）");

            var haptics = false;
            try
            {
                haptics = _isTrackpadHapticsEnabled?.Invoke() ?? false;
            }
            catch
            {
                // 状态查询失败时按未勾选显示。
            }

            AppendMenuW(
                menu,
                MF_STRING | (haptics ? MF_CHECKED : 0u),
                CmdToggleTrackpadHaptics,
                "触控板震动反馈");

            var audioHapticsRunning = false;
            try
            {
                audioHapticsRunning = _isAudioHapticsRunning?.Invoke() ?? false;
            }
            catch
            {
                // 状态查询失败时按未勾选显示。
            }

            AppendMenuW(
                menu,
                MF_STRING | (audioHapticsRunning ? MF_CHECKED : 0u),
                CmdToggleAudioHaptics,
                "音频转震动");

            AppendMenuW(menu, MF_STRING, CmdSync, "同步配置到 Steam 模板");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CmdExit, "退出程序");
            SetMenuDefaultItem(menu, CmdOpen, 0);

            GetCursorPos(out var cursor);
            // 必须先置前台，否则点击菜单外的区域时菜单不会正常消失。
            SetForegroundWindow(_hwnd);
            command = TrackPopupMenuEx(
                menu,
                TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN,
                cursor.X,
                cursor.Y,
                _hwnd,
                IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(menu);
        }

        switch (unchecked((uint)command))
        {
            case CmdOpen:
                InvokeSafe(_showRequested);
                break;
            case CmdTogglePause:
                InvokeSafe(_togglePauseRequested);
                break;
            case CmdToggleNaturalScroll:
                InvokeSafe(_toggleNaturalScrollRequested);
                break;
            case CmdToggleTrackpadHaptics:
                InvokeSafe(_toggleTrackpadHapticsRequested);
                break;
            case CmdToggleAudioHaptics:
                InvokeSafe(_toggleAudioHapticsRequested);
                break;
            case CmdSync:
                InvokeSafe(_syncRequested);
                break;
            case CmdExit:
                InvokeSafe(_exitRequested);
                break;
        }
    }

    private static (IntPtr Handle, bool Owned) LoadTrayIcon(string iconPath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            var cx = GetSystemMetrics(SM_CXSMICON);
            var cy = GetSystemMetrics(SM_CYSMICON);
            var handle = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
            if (handle != IntPtr.Zero)
            {
                return (handle, true);
            }
        }

        // 图标文件丢失时退回系统默认图标，至少保证托盘仍可操作。
        return (LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION)), false);
    }

    // ------------------------------------------------------------------
    // Win32 互操作
    // ------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(
        IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst, string pszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

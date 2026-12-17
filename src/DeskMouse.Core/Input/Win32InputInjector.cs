using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>
/// 基于 Win32 <c>SendInput</c> 的真实输入注入器。
/// <para>关键点一：RightControl (VK_RCONTROL = 0xA3)、方向键、Insert/Delete/Home/End/PageUp/PageDown
/// 等扩展键必须带 <c>KEYEVENTF_EXTENDEDKEY (0x0001)</c>。</para>
/// <para>关键点二（v1.1.0 真机反馈修复）：有硬件 Set-1 扫描码的标准键改走
/// <c>wVk = 0 + wScan = 硬件扫描码 + KEYEVENTF_SCANCODE</c>。这样 Windows 内核会像物理键盘一样，
/// 把右 Ctrl 的 <c>WM_KEYDOWN.wParam</c> 派发为 <c>VK_CONTROL (0x11)</c> 并附带 E0 扩展位，
/// TSF 输入法（如豆包输入法）的 <c>ITfKeyEventSink</c> 才能识别“单按右 Ctrl 开关语音”。
/// 旧版直接填 <c>wVk = 0xA3</c> 会被派发成 <c>wParam = 0xA3</c>，输入法认不出。
/// 没有硬件 Set-1 扫描码的特殊媒体/浏览器键继续使用 <c>wVk</c> 模式。</para>
/// <para>内部记录当前按下的鼠标键与键盘键集合，<see cref="ReleaseAll"/> 可一键安全释放。</para>
/// </summary>
public sealed class Win32InputInjector : IInputInjector, IInputBackendInfo, IDisposable
{
    /// <summary>CLSID_UIHostNoLaunch：TabTip.exe 暴露 ITipInvocation 的 COM 类。</summary>
    private const string TipInvocationClassId = "4CE576FA-83DC-4F88-951C-9D0782B4E376";

    /// <summary>IID_ITipInvocation。</summary>
    private const string TipInvocationInterfaceId = "37C994E7-432B-4834-A2F7-DCE1F13B834B";

    /// <summary>KEYEVENTF_EXTENDEDKEY：该键的扫描码前有 E0 前缀（右 Ctrl、方向键等）。</summary>
    public const uint KeyEventExtendedKey = 0x0001;

    /// <summary>KEYEVENTF_KEYUP：抬起按键。</summary>
    public const uint KeyEventKeyUp = 0x0002;

    /// <summary>KEYEVENTF_SCANCODE：用 wScan 的硬件扫描码注入（wVk 必须为 0）。</summary>
    public const uint KeyEventScanCode = 0x0008;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventHorizontalWheel = 0x1000;

    /// <summary>一个滚轮格对应的 mouseData 数值（WHEEL_DELTA）。</summary>
    public const int WheelDelta = 120;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;

    private static readonly int InputStructSize = Marshal.SizeOf<Win32Input>();

    private static readonly Lazy<int> CurrentIntegrityLevel = new(ComputeCurrentProcessIntegrityLevel);

    private readonly object _gate = new();
    private readonly HashSet<VirtualKeyCode> _pressedKeys = new();
    private readonly HashSet<MouseButtonKind> _pressedMouseButtons = new();
    private bool _disposed;
    private volatile string? _lastSystemActionError;

    /// <inheritdoc />
    public InputBackendKind BackendKind => InputBackendKind.Win32SendInput;

    /// <inheritdoc />
    public string BackendName => "Win32 SendInput";

    /// <inheritdoc />
    public string BackendDescription => "Win32 SendInput 桌面输入注入（降级通道或独立模式）。";

    /// <inheritdoc />
    public bool VirtualHidReady => false;

    /// <inheritdoc />
    public string? VirtualHidVersion => null;

    /// <inheritdoc />
    public string? FallbackReason => null;

    /// <summary>最近一次系统动作（触摸键盘切换）失败的中文原因；成功时为 null。</summary>
    public string? LastSystemActionError => _lastSystemActionError;

    /// <summary>一次键盘注入事件实际写入 <c>INPUT</c> 的三个字段（供离线测试断言）。</summary>
    public readonly record struct KeyboardInputPayload(ushort VirtualKey, ushort ScanCode, uint Flags);

    /// <summary>
    /// 计算一次按键事件需要的 Win32 标志：扩展键加 <see cref="KeyEventExtendedKey"/>，
    /// 走扫描码注入的标准键再加 <see cref="KeyEventScanCode"/>，抬起再加 <see cref="KeyEventKeyUp"/>。
    /// </summary>
    public static uint GetKeyEventFlags(VirtualKeyCode key, bool down)
    {
        var flags = 0u;
        if (KeyNameCatalog.IsExtendedKey(key))
        {
            flags |= KeyEventExtendedKey;
        }

        if (UsesScanCodeInjection(key))
        {
            flags |= KeyEventScanCode;
        }

        if (!down)
        {
            flags |= KeyEventKeyUp;
        }

        return flags;
    }

    /// <summary>取 MapVirtualKeyW(VK_TO_VSC) 得到的扫描码；不受键盘布局影响的外设键返回 0 时也原样返回。</summary>
    public static ushort GetScanCode(VirtualKeyCode key)
    {
        return (ushort)(Native.MapVirtualKeyW((uint)key, 0) & 0xFFFF);
    }

    /// <summary>该键是否属于需要扩展键标志的键（转发到 <see cref="KeyNameCatalog.IsExtendedKey"/>）。</summary>
    public static bool IsExtendedKey(VirtualKeyCode key) => KeyNameCatalog.IsExtendedKey(key);

    /// <summary>
    /// 该键是否应使用 <c>wVk = 0 + wScan + KEYEVENTF_SCANCODE</c> 的硬件扫描码注入。
    /// <para>只对有真实 Set-1 硬件扫描码的标准键返回 true：左右修饰键、字母、数字、F1~F12、
    /// 方向键、Enter/Escape/Backspace/Space/Tab/Delete/Insert/Home/End/PageUp/PageDown 与常见标点键。</para>
    /// <para>Windows 会按当前键盘布局把扫描码翻译成正确的虚拟键。媒体/浏览器键、F13~F24、Apps、
    /// 左右 Windows、Pause、PrintScreen、NumLock、小键盘等“非标准/特殊”键返回 false，继续用 wVk 模式：
    /// MapVirtualKeyW 对这些键也会返回非 0 的伪扫描码，所以必须用显式白名单而不是只看 MapVirtualKeyW。</para>
    /// </summary>
    public static bool UsesScanCodeInjection(VirtualKeyCode key)
    {
        switch (key)
        {
            case VirtualKeyCode.Backspace:
            case VirtualKeyCode.Tab:
            case VirtualKeyCode.Return:
            case VirtualKeyCode.Escape:
            case VirtualKeyCode.Space:
            case VirtualKeyCode.PageUp:
            case VirtualKeyCode.PageDown:
            case VirtualKeyCode.End:
            case VirtualKeyCode.Home:
            case VirtualKeyCode.Left:
            case VirtualKeyCode.Up:
            case VirtualKeyCode.Right:
            case VirtualKeyCode.Down:
            case VirtualKeyCode.Insert:
            case VirtualKeyCode.Delete:
            case VirtualKeyCode.LeftShift:
            case VirtualKeyCode.RightShift:
            case VirtualKeyCode.LeftControl:
            case VirtualKeyCode.RightControl:
            case VirtualKeyCode.LeftAlt:
            case VirtualKeyCode.RightAlt:
            case VirtualKeyCode.Semicolon:
            case VirtualKeyCode.Equals:
            case VirtualKeyCode.Comma:
            case VirtualKeyCode.Minus:
            case VirtualKeyCode.Period:
            case VirtualKeyCode.Slash:
            case VirtualKeyCode.Backquote:
            case VirtualKeyCode.LeftBracket:
            case VirtualKeyCode.Backslash:
            case VirtualKeyCode.RightBracket:
            case VirtualKeyCode.Quote:
                return true;
        }

        var code = (int)key;
        if (code >= 0x30 && code <= 0x39)
        {
            return true; // 数字键 0~9
        }

        if (code >= 0x41 && code <= 0x5A)
        {
            return true; // 字母键 A~Z
        }

        if (code >= 0x70 && code <= 0x7B)
        {
            return true; // F1~F12
        }

        return false;
    }

    /// <summary>
    /// 生成一次键盘事件实际写入 <c>INPUT</c> 的 <c>wVk</c> / <c>wScan</c> / <c>dwFlags</c>：
    /// 标准键 → <c>wVk = 0</c> 的扫描码注入；特殊键 → 原有 <c>wVk</c> 模式。
    /// <c>CreateKeyboardInput</c> 与离线测试共用同一份计算结果，避免测试与实现漂移。
    /// </summary>
    public static KeyboardInputPayload CreateKeyboardInputPayload(VirtualKeyCode key, bool down)
    {
        var useScanCode = UsesScanCodeInjection(key);
        return new KeyboardInputPayload(
            useScanCode ? (ushort)0 : (ushort)key,
            GetScanCode(key),
            GetKeyEventFlags(key, down));
    }

    /// <inheritdoc />
    public void MoveMouse(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            SendOne(CreateMouseInput(dx, dy, 0, MouseEventMove));
        }
    }

    /// <inheritdoc />
    public void MouseButton(MouseButtonKind btn, bool down)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (down && _pressedMouseButtons.Contains(btn))
            {
                // 已经按下，避免自动重复的 down 造成状态混乱。
                return;
            }

            var flags = GetMouseButtonFlags(btn, down);
            SendOne(CreateMouseInput(0, 0, 0, flags));
            if (down)
            {
                _pressedMouseButtons.Add(btn);
            }
            else
            {
                _pressedMouseButtons.Remove(btn);
            }
        }
    }

    /// <inheritdoc />
    public void MouseWheel(int verticalDelta, int horizontalDelta)
    {
        if (verticalDelta == 0 && horizontalDelta == 0)
        {
            return;
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (verticalDelta != 0)
            {
                SendOne(CreateMouseInput(0, 0, unchecked(verticalDelta * WheelDelta), MouseEventWheel));
            }

            if (horizontalDelta != 0)
            {
                SendOne(CreateMouseInput(0, 0, unchecked(horizontalDelta * WheelDelta), MouseEventHorizontalWheel));
            }
        }
    }

    /// <inheritdoc />
    public void Key(VirtualKeyCode key, bool down)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (down && _pressedKeys.Contains(key))
            {
                // 已处于按下状态：不要重复发送 down。
                return;
            }

            SendOne(CreateKeyboardInput(key, down));
            if (down)
            {
                _pressedKeys.Add(key);
            }
            else
            {
                _pressedKeys.Remove(key);
            }
        }
    }

    /// <inheritdoc />
    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Exception? firstError = null;

            if (_pressedMouseButtons.Count > 0)
            {
                foreach (var button in _pressedMouseButtons.ToArray())
                {
                    try
                    {
                        SendOne(CreateMouseInput(0, 0, 0, GetMouseButtonFlags(button, down: false)));
                    }
                    catch (Exception ex)
                    {
                        firstError ??= ex;
                    }
                }
            }

            if (_pressedKeys.Count > 0)
            {
                foreach (var key in _pressedKeys.ToArray())
                {
                    try
                    {
                        SendOne(CreateKeyboardInput(key, down: false));
                    }
                    catch (Exception ex)
                    {
                        firstError ??= ex;
                    }
                }
            }

            _pressedMouseButtons.Clear();
            _pressedKeys.Clear();

            if (firstError is not null)
            {
                throw new InvalidOperationException("释放全部按键时有部分 SendInput 调用失败。", firstError);
            }
        }
    }

    /// <inheritdoc />
    public void SystemAction(SystemActionType action)
    {
        if (action != SystemActionType.ToggleTouchKeyboard)
        {
            return;
        }

        // 输入轮询线程只有 8ms 预算：把 COM 调起 / 进程启动全部丢到独立 STA 后台线程，
        // 本方法立即返回，异常在后台线程里吞掉并记录到 LastSystemActionError。
        try
        {
            var worker = new Thread(ToggleTouchKeyboardSafe)
            {
                IsBackground = true,
                Name = "DeskMouse 触摸键盘切换",
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        catch (Exception ex)
        {
            _lastSystemActionError = "启动触摸键盘切换线程失败：" + ex.Message;
        }
    }

    /// <summary>系统触摸键盘 TabTip.exe 的固定回退路径（CommonProgramFiles\microsoft shared\ink\TabTip.exe）。</summary>
    public static string? ResolveTabTipPath()
    {
        try
        {
            var commonProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            if (string.IsNullOrWhiteSpace(commonProgramFiles))
            {
                return null;
            }

            var path = Path.Combine(commonProgramFiles, "microsoft shared", "ink", "TabTip.exe");
            return File.Exists(path) ? path : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void ToggleTouchKeyboardSafe()
    {
        try
        {
            if (TryToggleTouchKeyboardViaCom())
            {
                _lastSystemActionError = null;
                return;
            }
        }
        catch (Exception ex)
        {
            _lastSystemActionError = "COM ITipInvocation.Toggle 失败：" + ex.Message;
        }

        try
        {
            var path = ResolveTabTipPath();
            if (path is null)
            {
                _lastSystemActionError = "找不到系统触摸键盘 TabTip.exe（已尝试 COM 与 CommonProgramFiles 回退路径）。";
                return;
            }

            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            _lastSystemActionError = null;
        }
        catch (Exception ex)
        {
            _lastSystemActionError = "启动 TabTip.exe 失败：" + ex.Message;
        }
    }

    private static bool TryToggleTouchKeyboardViaCom()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var coclassType = Type.GetTypeFromCLSID(new Guid(TipInvocationClassId));
        if (coclassType is null)
        {
            return false;
        }

        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(coclassType);
            if (instance is not ITipInvocation invocation)
            {
                return false;
            }

            var hr = invocation.Toggle(Native.GetDesktopWindow());
            return hr >= 0;
        }
        finally
        {
            if (instance is not null && Marshal.IsComObject(instance))
            {
                Marshal.ReleaseComObject(instance);
            }
        }
    }

    [ComImport]
    [Guid(TipInvocationInterfaceId)]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITipInvocation
    {
        [PreserveSig]
        int Toggle(IntPtr hwnd);
    }

    /// <inheritdoc />
    public bool IsForegroundElevated()
    {
        try
        {
            var hwnd = Native.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            _ = Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                return false;
            }

            var process = Native.OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var foregroundLevel = GetProcessIntegrityLevel(process);
                if (foregroundLevel < 0)
                {
                    return false;
                }

                var currentLevel = CurrentIntegrityLevel.Value;
                return currentLevel >= 0 && foregroundLevel > currentLevel;
            }
            finally
            {
                Native.CloseHandle(process);
            }
        }
        catch (Exception)
        {
            // 权限不足、进程已退出、窗口切换竞争等都按“无法确认 → 不提示”处理。
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_pressedMouseButtons.Count > 0 || _pressedKeys.Count > 0)
                {
                    // 复用 ReleaseAll 的逻辑，但这里 _disposed 还未置位。
                    ReleaseAll();
                }
            }
            catch (Exception)
            {
                // 退出阶段的尽力释放，不阻断面 Dispose。
            }
            finally
            {
                _pressedMouseButtons.Clear();
                _pressedKeys.Clear();
                _disposed = true;
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(Win32InputInjector));
        }
    }

    private static uint GetMouseButtonFlags(MouseButtonKind button, bool down)
    {
        switch (button)
        {
            case MouseButtonKind.Left:
                return down ? MouseEventLeftDown : MouseEventLeftUp;
            case MouseButtonKind.Right:
                return down ? MouseEventRightDown : MouseEventRightUp;
            case MouseButtonKind.Middle:
                return down ? MouseEventMiddleDown : MouseEventMiddleUp;
            default:
                throw new ArgumentOutOfRangeException(nameof(button), button, "不支持的鼠标按键。");
        }
    }

    private static Win32Input CreateMouseInput(int dx, int dy, int mouseData, uint flags)
    {
        return new Win32Input
        {
            type = InputMouse,
            union = new Win32InputUnion
            {
                mouse = new Win32MouseInput
                {
                    dx = dx,
                    dy = dy,
                    mouseData = mouseData,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    private static Win32Input CreateKeyboardInput(VirtualKeyCode key, bool down)
    {
        var payload = CreateKeyboardInputPayload(key, down);
        return new Win32Input
        {
            type = InputKeyboard,
            union = new Win32InputUnion
            {
                keyboard = new Win32KeyboardInput
                {
                    wVk = payload.VirtualKey,
                    wScan = payload.ScanCode,
                    dwFlags = payload.Flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
    }

    private static void SendOne(Win32Input input)
    {
        var batch = new[] { input };
        var sent = Native.SendInput(1, batch, InputStructSize);
        if (sent != 1)
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"SendInput 失败（Win32 错误 {error}）。");
        }
    }

    private static int GetProcessIntegrityLevel(IntPtr process)
    {
        if (!Native.OpenProcessToken(process, TokenQuery, out var token))
        {
            return -1;
        }

        try
        {
            Native.GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out var size);
            if (size <= 0)
            {
                return -1;
            }

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!Native.GetTokenInformation(token, TokenIntegrityLevelClass, buffer, size, out _))
                {
                    return -1;
                }

                // TOKEN_MANDATORY_LABEL 的第一个字段是指向 SID 的指针。
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero)
                {
                    return -1;
                }

                var countPtr = Native.GetSidSubAuthorityCount(sid);
                if (countPtr == IntPtr.Zero)
                {
                    return -1;
                }

                var count = Marshal.ReadByte(countPtr);
                if (count == 0)
                {
                    return -1;
                }

                var ridPtr = Native.GetSidSubAuthority(sid, (uint)(count - 1));
                if (ridPtr == IntPtr.Zero)
                {
                    return -1;
                }

                return Marshal.ReadInt32(ridPtr);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    private static int ComputeCurrentProcessIntegrityLevel()
    {
        return GetProcessIntegrityLevel(Native.GetCurrentProcess());
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32Input
    {
        public uint type;
        public Win32InputUnion union;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct Win32InputUnion
    {
        [FieldOffset(0)]
        public Win32MouseInput mouse;

        [FieldOffset(0)]
        public Win32KeyboardInput keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32MouseInput
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32KeyboardInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private static class Native
    {
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, [In] Win32Input[] pInputs, int cbSize);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            IntPtr tokenInformation,
            int tokenInformationLength,
            out int returnLength);

        [DllImport("advapi32.dll")]
        internal static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

        [DllImport("advapi32.dll")]
        internal static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);
    }
}

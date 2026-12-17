using System.Runtime.InteropServices;

namespace DeskMouse.Core.Input;

/// <summary>
/// 基于 SDL3 HIDAPI 的 Steam Controller 后端。
/// <list type="bullet">
/// <item>初始化前设置 <c>SDL_JOYSTICK_HIDAPI_STEAM=1</c>，只调用 <c>SDL_Init(SDL_INIT_GAMEPAD)</c>。</item>
/// <item>自动枚举并打开 Valve 的 Steam Controller（含 2026 款 Triton，Puck VID 28DE / PID 1304）。</item>
/// <item>触控板：SDL 触控板 0 = 左触控板（2D 滚轮），1 = 右触控板（相对鼠标）。</item>
/// <item>按键：A/B/X/Y、L1/R1、D-Pad、四个背键、View/Menu/Steam 通过 <c>SDL_GetGamepadButton</c> 读取。</item>
/// <item>支持热插拔：断开后下一次 Poll 会重新枚举；<see cref="Release"/> 干净地 CloseGamepad + SDL_Quit。</item>
/// </list>
/// </summary>
public sealed class Sdl3ControllerBackend : IControllerBackend
{
    private const int EnumerateIntervalMs = 250;
    private const int InitRetryIntervalMs = 3000;

    private static readonly (int SdlButton, ControllerButton Button)[] ButtonMap =
    {
        (Sdl3Native.ButtonSouth, ControllerButton.South),
        (Sdl3Native.ButtonEast, ControllerButton.East),
        (Sdl3Native.ButtonWest, ControllerButton.West),
        (Sdl3Native.ButtonNorth, ControllerButton.North),
        (Sdl3Native.ButtonLeftShoulder, ControllerButton.LeftShoulder),
        (Sdl3Native.ButtonRightShoulder, ControllerButton.RightShoulder),
        (Sdl3Native.ButtonDpadUp, ControllerButton.DPadUp),
        (Sdl3Native.ButtonDpadDown, ControllerButton.DPadDown),
        (Sdl3Native.ButtonDpadLeft, ControllerButton.DPadLeft),
        (Sdl3Native.ButtonDpadRight, ControllerButton.DPadRight),
        // Triton 的 SDL 自动映射：paddle1→RIGHT_PADDLE1=R4，paddle2→LEFT_PADDLE1=L4，
        // paddle3→RIGHT_PADDLE2=R5，paddle4→LEFT_PADDLE2=L5。
        (Sdl3Native.ButtonRightPaddle1, ControllerButton.R4),
        (Sdl3Native.ButtonLeftPaddle1, ControllerButton.L4),
        (Sdl3Native.ButtonRightPaddle2, ControllerButton.R5),
        (Sdl3Native.ButtonLeftPaddle2, ControllerButton.L5),
        // SDL 约定：BACK = View，START = Menu，GUIDE = Steam。
        (Sdl3Native.ButtonBack, ControllerButton.View),
        (Sdl3Native.ButtonStart, ControllerButton.Menu),
        (Sdl3Native.ButtonGuide, ControllerButton.Steam),
        // 2026 款 Triton：左触摸板按压走 SDL_GAMEPAD_BUTTON_TOUCHPAD，右触摸板按压走 SDL_GAMEPAD_BUTTON_MISC2。
        (Sdl3Native.ButtonTouchpad, ControllerButton.LeftTrackpadClick),
        (Sdl3Native.ButtonMisc2, ControllerButton.RightTrackpadClick),
        // 说明：SDL 3.4.22 的 Triton HIDAPI 驱动尚未把 L2/R2 扳机点击（TRITON_*_TRIGGER_CLICK）上报为
        // 游戏手柄按键，也没有对应的 SDL_GamepadButton 值，因此 L2Click / R2Click 目前保持未按下；
        // 它们的绑定与注入逻辑已在枚举、配置和映射器中就绪，等 SDL 后续版本上报后即可直接接通。
    };

    private readonly object _gate = new();
    private readonly TritonHidHapticFeedback _hapticFeedback = new();
    private IntPtr _gamepad = IntPtr.Zero;
    private bool _initialized;
    private bool _disposed;
    private long _nextInitializeAttemptAt;
    private long _nextEnumerateAt;
    private int _touchpadCount;
    private string _deviceName = string.Empty;
    private string? _lastError;
    private int _lizardModeRestoreAttempts;
    private int _lizardModeRestoreFramesSent;

    /// <summary>物理 Valve Steam Controller 的 PID 白名单（不含 0x11FF 虚拟手柄）。</summary>
    private static readonly ushort[] PhysicalSteamControllerProductIds =
    {
        0x1102, 0x1142, // 2015 初代 Steam Controller：有线 / 无线接收器
        0x1302, 0x1303, 0x1304, 0x1305, // 2026 Triton：USB / BLE / Puck / Steam Machine
    };

    /// <summary>Steam 虚拟手柄（Steam Virtual Gamepad）的 PID，必须显式排除。</summary>
    public const ushort SteamVirtualGamepadProductId = 0x11FF;

    /// <summary>创建 SDL3 后端；<paramref name="sdlDirectory"/> 可显式指定 SDL3.dll 所在目录。</summary>
    public Sdl3ControllerBackend(string? sdlDirectory = null)
    {
        // 必须在第一次调用任何 SDL3 导出函数之前装好解析器。
        Sdl3Native.EnsureResolver(sdlDirectory);
    }

    /// <inheritdoc />
    public string? LastError => _lastError;

    /// <summary>当前打开的手柄名称（未连接时为空字符串）。</summary>
    public string DeviceName => _deviceName;

    /// <summary>当前是否已成功打开手柄（诊断用）。</summary>
    public bool IsOpen => _gamepad != IntPtr.Zero;

    /// <summary>Lizard Mode 恢复尝试次数（诊断用）。</summary>
    public int LizardModeRestoreAttempts => _lizardModeRestoreAttempts;

    /// <summary>Lizard Mode 恢复帧成功发送的条数（0~2×尝试次数，诊断用）。</summary>
    public int LizardModeRestoreFramesSent => _lizardModeRestoreFramesSent;

    /// <summary>
    /// 与当前手柄生命周期绑定的触控板触觉反馈：手柄打开时 Attach SDL 精确 HID 路径，
    /// 断开 / Release（礼让 Steam）/ Dispose 时 Detach 并关闭 HID 句柄。
    /// </summary>
    public IHapticFeedback HapticFeedback => _hapticFeedback;

    /// <inheritdoc />
    public ControllerState Poll()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ControllerState.Disconnected;
            }

            try
            {
                if (!_initialized)
                {
                    var now = Environment.TickCount64;
                    if (now < _nextInitializeAttemptAt)
                    {
                        return ControllerState.Disconnected;
                    }

                    if (!TryInitialize())
                    {
                        _nextInitializeAttemptAt = Environment.TickCount64 + InitRetryIntervalMs;
                        return ControllerState.Disconnected;
                    }
                }

                // 手动泵帧：SDL 的 HIDAPI 热插拔与触控板/按键状态都在这里刷新。
                Sdl3Native.SDL_UpdateGamepads();

                if (_gamepad != IntPtr.Zero && !Sdl3Native.SDL_GamepadConnected(_gamepad))
                {
                    CloseGamepadOnly();
                }

                if (_gamepad == IntPtr.Zero)
                {
                    var now = Environment.TickCount64;
                    if (now >= _nextEnumerateAt)
                    {
                        _nextEnumerateAt = now + EnumerateIntervalMs;
                        TryDiscoverAndOpen();
                    }

                    if (_gamepad == IntPtr.Zero)
                    {
                        return ControllerState.Disconnected;
                    }
                }

                var rawMask = ReadRawSdlButtonMask();
                var buttons = MapButtons(rawMask);
                var left = ReadTouchpad(0);
                var right = ReadTouchpad(1);
                return new ControllerState(true, _deviceName, buttons, left, right)
                {
                    LeftTrigger = NormalizeTrigger(Sdl3Native.SDL_GetGamepadAxis(_gamepad, Sdl3Native.AxisLeftTrigger)),
                    RightTrigger = NormalizeTrigger(Sdl3Native.SDL_GetGamepadAxis(_gamepad, Sdl3Native.AxisRightTrigger)),
                    RightStickX = NormalizeStick(Sdl3Native.SDL_GetGamepadAxis(_gamepad, Sdl3Native.AxisRightX)),
                    RightStickY = NormalizeStick(Sdl3Native.SDL_GetGamepadAxis(_gamepad, Sdl3Native.AxisRightY)),
                    RawSdlButtonMask = rawMask,
                };
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _lastError = "无法加载 SDL3.dll（请先运行 scripts/ensure-sdl3.ps1）：" + ex.Message;
                ResetSdlAfterFailure();
                return ControllerState.Disconnected;
            }
            catch (Exception ex)
            {
                _lastError = "读取 SDL3 手柄状态失败：" + ex.Message;
                return ControllerState.Disconnected;
            }
        }
    }

    /// <summary>
    /// 释放手柄并退出 SDL 子系统，把控制权干净地让给 Steam。
    /// 重复调用是安全的；之后继续 <see cref="Poll"/> 会重新初始化并自动重连。
    /// </summary>
    public void Release()
    {
        Release(ControllerReleaseReason.YieldToSteam, restoreLizardMode: false);
    }

    /// <inheritdoc />
    public void Release(ControllerReleaseReason reason, bool restoreLizardMode)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (TritonLizardModeRestore.ShouldRestore(reason, restoreLizardMode))
            {
                TryRestoreLizardModeLocked();
            }

            CloseGamepadOnly();
            if (_initialized)
            {
                try
                {
                    Sdl3Native.SDL_Quit();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    // DLL 已不可用时没有可清理的 SDL 状态。
                }

                _initialized = false;
            }

            _lastError = null;
            _nextInitializeAttemptAt = 0;
            _nextEnumerateAt = 0;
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

            CloseGamepadOnly();
            if (_initialized)
            {
                try
                {
                    Sdl3Native.SDL_Quit();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    // 忽略卸载阶段的 DLL 缺失。
                }

                _initialized = false;
            }

            _lastError = null;
            _disposed = true;
        }

        // 在锁外释放触觉反馈对象（工作线程与 HID 句柄；后台线程为 IsBackground，不会挂住退出）。
        _hapticFeedback.Dispose();
    }

    private bool TryInitialize()
    {
        try
        {
            // 需求要求的 hint：必须显式开启 Steam Controller 的 HIDAPI 驱动。
            // SDL 3.4.22 中宏 SDL_HINT_JOYSTICK_HIDAPI_STEAM 的值是 "SDL_JOYSTICK_HIDAPI_STEAM"；
            // 需求文本里的 "SDL_HINT_JOYSTICK_HIDAPI_STEAM" 也一并设置，两个名字对 SDL 都无副作用。
            Sdl3Native.SDL_SetHint(Sdl3Native.HintJoystickHidapiSteam, "1");
            Sdl3Native.SDL_SetHint(Sdl3Native.HintJoystickHidapiSteamLiteral, "1");
            Sdl3Native.SDL_SetHint(Sdl3Native.HintJoystickHidapi, "1");
            Sdl3Native.SDL_SetHint(Sdl3Native.HintJoystickAllowBackgroundEvents, "1");

            if (!Sdl3Native.SDL_Init(Sdl3Native.InitGamepad))
            {
                _lastError = "SDL 初始化失败：" + Sdl3Native.GetErrorText();
                return false;
            }

            _initialized = true;
            _lastError = null;
            _nextEnumerateAt = 0;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _lastError = "无法加载 SDL3.dll（请先运行 scripts/ensure-sdl3.ps1）：" + ex.Message;
            _initialized = false;
            return false;
        }
    }

    private void TryDiscoverAndOpen()
    {
        var list = Sdl3Native.SDL_GetGamepads(out var count);
        if (list == IntPtr.Zero || count <= 0)
        {
            if (list != IntPtr.Zero)
            {
                Sdl3Native.SDL_free(list);
            }

            _lastError = null;
            return;
        }

        string? openError = null;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var instanceId = unchecked((uint)Marshal.ReadInt32(list, i * sizeof(uint)));
                if (!IsSteamController(instanceId))
                {
                    continue;
                }

                var pad = Sdl3Native.SDL_OpenGamepad(instanceId);
                if (pad == IntPtr.Zero)
                {
                    openError = "打开 Steam Controller 失败：" + Sdl3Native.GetErrorText();
                    continue;
                }

                var namePtr = Sdl3Native.SDL_GetGamepadName(pad);
                var name = namePtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(namePtr);
                _deviceName = string.IsNullOrWhiteSpace(name) ? "Steam Controller" : name!;
                var touchpadCount = Sdl3Native.SDL_GetNumGamepadTouchpads(pad);
                _touchpadCount = touchpadCount > 0 ? touchpadCount : 0;

                // 只用 SDL 正在使用的精确路径（Puck 的 MI_02..MI_05 四个槽位里只有这一条是当前手柄），
                // 把路径交给触觉线程后由它共享打开 HID 句柄并写 0x82 报告；打不开就静默降级。
                var pathPtr = Sdl3Native.SDL_GetGamepadPath(pad);
                var path = pathPtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pathPtr);
                _hapticFeedback.Attach(path);

                _gamepad = pad;
                _lastError = null;
                return;
            }
        }
        finally
        {
            Sdl3Native.SDL_free(list);
        }

        // 没有匹配的 Steam 手柄：LastError 为 null，让引擎报告 NoController。
        // 匹配到了但 SDL_OpenGamepad 失败：保留错误信息，让引擎报告 Error。
        _lastError = openError;
    }

    private static bool IsSteamController(uint instanceId)
    {
        var vendor = Sdl3Native.SDL_GetGamepadVendorForID(instanceId);
        var product = Sdl3Native.SDL_GetGamepadProductForID(instanceId);
        var namePtr = Sdl3Native.SDL_GetGamepadNameForID(instanceId);
        var name = namePtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(namePtr);
        return IsPhysicalSteamController(vendor, product, name);
    }

    /// <summary>
    /// 判断一个手柄身份是否是应该由 DeskMouse 接管的物理 Steam Controller。
    /// <para>只接受 Valve 的物理 PID 白名单：0x1102 / 0x1142（2015 初代）与
    /// 0x1302 / 0x1303 / 0x1304 / 0x1305（2026 Triton 系列）。</para>
    /// <para>显式排除 0x11FF 与名称含 “Steam Virtual Gamepad” 的虚拟手柄——它们只是 Steam 把真实手柄
    /// 接管的产物，DeskMouse 打开它们会与 Steam 互相打架。</para>
    /// </summary>
    public static bool IsPhysicalSteamController(ushort vendorId, ushort productId, string? name)
    {
        if (productId == SteamVirtualGamepadProductId)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(name)
            && name.Contains("Steam Virtual Gamepad", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (vendorId != Sdl3Native.ValveVendorId)
        {
            return false;
        }

        foreach (var allowed in PhysicalSteamControllerProductIds)
        {
            if (productId == allowed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把 SDL 扳机轴原始值（0..32767）归一化到 0..1。</summary>
    public static double NormalizeTrigger(short raw)
    {
        return Math.Clamp(raw / 32767.0, 0.0, 1.0);
    }

    /// <summary>把 SDL 摇杆轴原始值（-32768..32767）归一化到 -1..1。</summary>
    public static double NormalizeStick(short raw)
    {
        return Math.Clamp(raw / 32767.0, -1.0, 1.0);
    }

    /// <summary>
    /// 关闭手柄前向 Triton 发送 Lizard Mode 恢复帧（0x85、0x8E）。
    /// 优先 SDL_SendGamepadEffect；失败或被旧版 SDL 拒绝时降级为同一路径的 HID 特征报告。
    /// 所有失败都静默吞掉（只记诊断计数），绝不阻塞暂停/退出流程。
    /// </summary>
    private void TryRestoreLizardModeLocked()
    {
        if (_gamepad == IntPtr.Zero)
        {
            return;
        }

        _lizardModeRestoreAttempts++;
        foreach (var frame in TritonLizardModeRestore.CreateFrames())
        {
            var sent = false;
            try
            {
                sent = Sdl3Native.SDL_SendGamepadEffect(_gamepad, frame, frame.Length);
            }
            catch (Exception)
            {
                // 旧版 SDL 没有该导出或调用失败：走下面的特征报告降级。
                sent = false;
            }

            if (!sent)
            {
                sent = TrySendHidFeatureReportLocked(frame);
            }

            if (sent)
            {
                _lizardModeRestoreFramesSent++;
            }
        }
    }

    private bool TrySendHidFeatureReportLocked(byte[] frame)
    {
        try
        {
            var pathPtr = Sdl3Native.SDL_GetGamepadPath(_gamepad);
            var path = pathPtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pathPtr);
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var device = Sdl3Native.SDL_hid_open_path(path);
            if (device == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return Sdl3Native.SDL_hid_send_feature_report(device, frame, (nuint)frame.Length) >= 0;
            }
            finally
            {
                Sdl3Native.SDL_hid_close(device);
            }
        }
        catch (Exception)
        {
            // 恢复是尽力而为：DLL 缺失/设备已拔出都不应影响释放流程。
            return false;
        }
    }

    private uint ReadRawSdlButtonMask()
    {
        uint mask = 0;
        for (var sdlButton = 0; sdlButton < Sdl3Native.GamepadButtonCount; sdlButton++)
        {
            if (Sdl3Native.SDL_GetGamepadButton(_gamepad, sdlButton))
            {
                mask |= 1u << sdlButton;
            }
        }

        return mask;
    }

    private static ControllerButton MapButtons(uint rawMask)
    {
        var buttons = ControllerButton.None;
        foreach (var pair in ButtonMap)
        {
            if ((rawMask & (1u << pair.SdlButton)) != 0)
            {
                buttons |= pair.Button;
            }
        }

        return buttons;
    }

    private TouchpadState ReadTouchpad(int index)
    {
        if (_gamepad == IntPtr.Zero || index < 0 || index >= _touchpadCount)
        {
            return default;
        }

        if (!Sdl3Native.SDL_GetGamepadTouchpadFinger(
                _gamepad,
                index,
                finger: 0,
                out var down,
                out var x,
                out var y,
                out var pressure))
        {
            return default;
        }

        return new TouchpadState(down != 0, x, y, pressure);
    }

    private void CloseGamepadOnly()
    {
        // 先断开触觉：关闭 HID 输出句柄（有限等待），绝不让它在下一次手柄或 Steam 接管时残留。
        _hapticFeedback.Detach();

        if (_gamepad != IntPtr.Zero)
        {
            Sdl3Native.SDL_CloseGamepad(_gamepad);
            _gamepad = IntPtr.Zero;
        }

        _deviceName = string.Empty;
        _touchpadCount = 0;
    }

    private void ResetSdlAfterFailure()
    {
        try
        {
            CloseGamepadOnly();
            if (_initialized)
            {
                Sdl3Native.SDL_Quit();
            }
        }
        catch (Exception)
        {
            // 已经处于错误路径，尽力而为。
        }

        _initialized = false;
        _nextInitializeAttemptAt = Environment.TickCount64 + InitRetryIntervalMs;
        _nextEnumerateAt = 0;
    }
}

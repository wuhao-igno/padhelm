using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input.Vhf;

/// <summary>
/// 复合输入注入器：优先使用 <see cref="IVhfHidTransport"/>（UMDF2 + VHF 复合虚拟 HID 驱动），
/// 在驱动未安装或发生传输故障时，**仅在零按键与鼠键按住时**无缝降级到 <see cref="Win32InputInjector"/>，
/// 杜绝跨后端半途断链造成的粘键或幽灵按键。
/// <para>内置系统动作（如 <see cref="SystemActionType.ToggleTouchKeyboard"/>）与前台提权检测始终委托给底层 Win32 注入器；
/// 处于降级模式且零按住输入时，会按固定节流周期尝试热恢复回 VHF 虚拟 HID 后端。</para>
/// </summary>
public sealed class CompositeInputInjector : IInputInjector, IInputBackendInfo, IDisposable
{
    /// <summary>降级状态下自动探测并热恢复 VHF 驱动的默认最小间隔。</summary>
    public static readonly TimeSpan DefaultReconnectInterval = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly IVhfHidTransport _vhfTransport;
    private readonly IInputInjector _fallbackInjector;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _reconnectInterval;
    private readonly bool _ownsVhfTransport;
    private readonly bool _ownsFallbackInjector;

    private readonly KeyboardStateTracker _keyboardTracker = new();
    private readonly HashSet<VirtualKeyCode> _vhfPressedKeys = new();
    private readonly HashSet<MouseButtonKind> _vhfPressedMouseButtons = new();
    private readonly HashSet<VirtualKeyCode> _win32PressedKeys = new();
    private readonly HashSet<MouseButtonKind> _win32PressedMouseButtons = new();

    private InputBackendKind _activeBackend = InputBackendKind.Win32SendInput;
    private bool _pendingFallbackToWin32;
    private string? _fallbackReason;
    private VhfVersionInfo? _driverVersion;
    private long _lastProbeTimestamp;
    private bool _hasProbed;
    private bool _disposed;

    /// <summary>创建复合输入注入器，并在构造时立即探测一次 VHF 驱动状态。</summary>
    public CompositeInputInjector(
        IVhfHidTransport? vhfTransport = null,
        IInputInjector? fallbackInjector = null,
        TimeProvider? timeProvider = null,
        TimeSpan? reconnectInterval = null,
        bool ownsVhfTransport = true,
        bool ownsFallbackInjector = true)
    {
        _vhfTransport = vhfTransport ?? new VhfHidClient();
        _fallbackInjector = fallbackInjector ?? new Win32InputInjector();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reconnectInterval = reconnectInterval ?? DefaultReconnectInterval;
        _ownsVhfTransport = vhfTransport is null || ownsVhfTransport;
        _ownsFallbackInjector = fallbackInjector is null || ownsFallbackInjector;

        if (_reconnectInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(reconnectInterval), "重连间隔不能为负。");
        }

        _vhfTransport.Faulted += OnTransportFaulted;

        lock (_gate)
        {
            ProbeAndSwitchLocked(force: true);
        }
    }

    /// <inheritdoc />
    public InputBackendKind BackendKind
    {
        get
        {
            lock (_gate)
            {
                return _activeBackend;
            }
        }
    }

    /// <inheritdoc />
    public string BackendName
    {
        get
        {
            lock (_gate)
            {
                return _activeBackend == InputBackendKind.VhfVirtualHid
                    ? "VHF 虚拟 HID（穿透豆包 & UAC）"
                    : "Win32 SendInput（降级）";
            }
        }
    }

    /// <inheritdoc />
    public string BackendDescription
    {
        get
        {
            lock (_gate)
            {
                if (_activeBackend == InputBackendKind.VhfVirtualHid)
                {
                    var versionText = _driverVersion is { } version ? $" v{version.VersionText}" : string.Empty;
                    return $"VHF 复合虚拟 HID 驱动{versionText}（键盘 + 相对鼠标 + 2D 滚轮，绕过 LLKHF_INJECTED 与 UIPI）。";
                }

                return string.IsNullOrWhiteSpace(_fallbackReason)
                    ? "Win32 SendInput 降级通道。"
                    : $"Win32 SendInput 降级通道（{_fallbackReason}）。";
            }
        }
    }

    /// <inheritdoc />
    public bool VirtualHidReady
    {
        get
        {
            lock (_gate)
            {
                return !_disposed
                       && _activeBackend == InputBackendKind.VhfVirtualHid
                       && !_pendingFallbackToWin32
                       && _vhfTransport.IsConnected;
            }
        }
    }

    /// <inheritdoc />
    public string? VirtualHidVersion
    {
        get
        {
            lock (_gate)
            {
                return VirtualHidReady ? _driverVersion?.VersionText : null;
            }
        }
    }

    /// <inheritdoc />
    public string? FallbackReason
    {
        get
        {
            lock (_gate)
            {
                return _activeBackend == InputBackendKind.VhfVirtualHid && !_pendingFallbackToWin32
                    ? null
                    : _fallbackReason;
            }
        }
    }

    /// <summary>是否处于“等待旧 VHF 按住键全部松开后再完成降级”的过渡期。</summary>
    public bool IsPendingFallback
    {
        get
        {
            lock (_gate)
            {
                return _pendingFallbackToWin32;
            }
        }
    }

    /// <summary>在零按住输入时主动探测一次后端恢复（供引擎空闲周期或测试调用）。</summary>
    public void RefreshBackendIfIdle(bool force = false)
    {
        lock (_gate)
        {
            if (_disposed || HasAnyHeldInputsLocked())
            {
                return;
            }

            if (_activeBackend == InputBackendKind.Win32SendInput)
            {
                ProbeAndSwitchLocked(force);
            }
            else if (!_vhfTransport.IsConnected)
            {
                HandleVhfFaultLocked(_vhfTransport.LastError ?? "VHF 驱动连接已断开");
            }
        }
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
            MaybeHotRecoverBeforeNewActionLocked();

            if (_activeBackend == InputBackendKind.VhfVirtualHid && !_pendingFallbackToWin32)
            {
                Span<byte> report = stackalloc byte[VhfProtocol.MouseReportSize];
                VhfProtocol.BuildMouseReport(GetVhfMouseButtonsMaskLocked(), dx, dy, 0, 0, report);
                if (_vhfTransport.SubmitMouseReport(report))
                {
                    return;
                }

                HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 鼠标移动报告失败");
                if (_activeBackend != InputBackendKind.Win32SendInput)
                {
                    // 仍有 VHF 按键/鼠键按住，等待归零后再切换，不跨后端混发。
                    return;
                }
            }

            if (_activeBackend == InputBackendKind.Win32SendInput)
            {
                _fallbackInjector.MoveMouse(dx, dy);
            }
        }
    }

    /// <inheritdoc />
    public void MouseButton(MouseButtonKind btn, bool down)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (down)
            {
                MaybeHotRecoverBeforeNewActionLocked();
            }

            if (_activeBackend == InputBackendKind.VhfVirtualHid)
            {
                if (!down && _win32PressedMouseButtons.Remove(btn))
                {
                    _fallbackInjector.MouseButton(btn, down: false);
                    return;
                }

                if (_pendingFallbackToWin32)
                {
                    if (!down)
                    {
                        _vhfPressedMouseButtons.Remove(btn);
                        TryFinalizePendingFallbackLocked();
                    }

                    return;
                }

                if (down)
                {
                    if (!_vhfPressedMouseButtons.Add(btn))
                    {
                        return;
                    }

                    if (!SubmitCurrentMouseStateLocked(0, 0, 0, 0))
                    {
                        // 保留在 _vhfPressedMouseButtons 中，等调用方松开后才降级，绝不把未配对的 up 发给 Win32。
                        HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 鼠标按下报告失败");
                    }

                    return;
                }

                if (!_vhfPressedMouseButtons.Remove(btn))
                {
                    return;
                }

                if (!SubmitCurrentMouseStateLocked(0, 0, 0, 0))
                {
                    HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 鼠标抬起报告失败");
                }

                return;
            }

            // Win32SendInput 模式
            if (!down && _vhfPressedMouseButtons.Remove(btn))
            {
                // 清理历史 VHF 残留记账，绝不向 Win32 发送未配对的抬起事件。
                return;
            }

            if (down)
            {
                if (!_win32PressedMouseButtons.Add(btn))
                {
                    return;
                }
            }
            else if (!_win32PressedMouseButtons.Remove(btn))
            {
                return;
            }

            _fallbackInjector.MouseButton(btn, down);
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
            MaybeHotRecoverBeforeNewActionLocked();

            if (_activeBackend == InputBackendKind.VhfVirtualHid && !_pendingFallbackToWin32)
            {
                Span<byte> report = stackalloc byte[VhfProtocol.MouseReportSize];
                VhfProtocol.BuildMouseReport(
                    GetVhfMouseButtonsMaskLocked(),
                    0,
                    0,
                    verticalDelta,
                    horizontalDelta,
                    report);
                if (_vhfTransport.SubmitMouseReport(report))
                {
                    return;
                }

                HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 滚轮报告失败");
                if (_activeBackend != InputBackendKind.Win32SendInput)
                {
                    return;
                }
            }

            if (_activeBackend == InputBackendKind.Win32SendInput)
            {
                _fallbackInjector.MouseWheel(verticalDelta, horizontalDelta);
            }
        }
    }

    /// <inheritdoc />
    public void Key(VirtualKeyCode key, bool down)
    {
        lock (_gate)
        {
            ThrowIfDisposed();

            // 仅支持 Consumer Page (0x0C) 的浏览器/媒体键不经过 Boot 键盘报告，始终走 Win32 并独立记账。
            if (!HidUsageMap.TryMap(key, out _))
            {
                HandleWin32KeyLocked(key, down);
                return;
            }

            if (down)
            {
                MaybeHotRecoverBeforeNewActionLocked();
            }

            if (_activeBackend == InputBackendKind.VhfVirtualHid)
            {
                if (!down && _win32PressedKeys.Remove(key))
                {
                    _fallbackInjector.Key(key, down: false);
                    return;
                }

                if (_pendingFallbackToWin32)
                {
                    if (!down)
                    {
                        _vhfPressedKeys.Remove(key);
                        _keyboardTracker.KeyUp(key);
                        TryFinalizePendingFallbackLocked();
                    }

                    return;
                }

                if (down)
                {
                    if (!_vhfPressedKeys.Add(key))
                    {
                        return;
                    }

                    _keyboardTracker.KeyDown(key);
                    if (!SubmitCurrentKeyboardStateLocked())
                    {
                        // 保持逻辑按住记账直到调用方抬起，避免之后把孤立的 up 注入到 Win32。
                        HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 键盘按下报告失败");
                    }

                    return;
                }

                if (!_vhfPressedKeys.Remove(key))
                {
                    return;
                }

                _keyboardTracker.KeyUp(key);
                if (!SubmitCurrentKeyboardStateLocked())
                {
                    HandleVhfFaultLocked(_vhfTransport.LastError ?? "提交 VHF 键盘抬起报告失败");
                }

                return;
            }

            // Win32SendInput 模式
            if (!down && _vhfPressedKeys.Remove(key))
            {
                _keyboardTracker.KeyUp(key);
                return;
            }

            HandleWin32KeyLocked(key, down);
        }
    }

    /// <inheritdoc />
    public void SystemAction(SystemActionType action)
    {
        // 系统动作（例如 ToggleTouchKeyboard）始终走 Win32InputInjector。
        _fallbackInjector.SystemAction(action);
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

            if (_vhfTransport.IsConnected)
            {
                _vhfTransport.ReleaseAll();
            }

            _keyboardTracker.ReleaseAll();
            _vhfPressedKeys.Clear();
            _vhfPressedMouseButtons.Clear();

            try
            {
                _fallbackInjector.ReleaseAll();
            }
            finally
            {
                _win32PressedKeys.Clear();
                _win32PressedMouseButtons.Clear();
            }

            if (_pendingFallbackToWin32)
            {
                CompleteFallbackToWin32Locked();
            }
        }
    }

    /// <inheritdoc />
    public bool IsForegroundElevated()
    {
        return _fallbackInjector.IsForegroundElevated();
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
                ReleaseAll();
            }
            catch
            {
                // 退出阶段尽力释放。
            }

            _vhfTransport.Faulted -= OnTransportFaulted;

            if (_ownsVhfTransport)
            {
                try
                {
                    _vhfTransport.Dispose();
                }
                catch
                {
                    // 忽略释放异常。
                }
            }

            if (_ownsFallbackInjector && _fallbackInjector is IDisposable disposableFallback)
            {
                try
                {
                    disposableFallback.Dispose();
                }
                catch
                {
                    // 忽略释放异常。
                }
            }

            _disposed = true;
        }
    }

    private void OnTransportFaulted(string reason)
    {
        lock (_gate)
        {
            if (_disposed || _activeBackend != InputBackendKind.VhfVirtualHid)
            {
                return;
            }

            HandleVhfFaultLocked(reason);
        }
    }

    private void HandleWin32KeyLocked(VirtualKeyCode key, bool down)
    {
        if (down)
        {
            if (!_win32PressedKeys.Add(key))
            {
                return;
            }
        }
        else if (!_win32PressedKeys.Remove(key))
        {
            return;
        }

        _fallbackInjector.Key(key, down);
    }

    private bool SubmitCurrentKeyboardStateLocked()
    {
        Span<byte> report = stackalloc byte[VhfProtocol.KeyboardReportSize];
        _keyboardTracker.BuildReport(report);
        return _vhfTransport.SubmitKeyboardReport(report);
    }

    private bool SubmitCurrentMouseStateLocked(int dx, int dy, int vWheel, int hWheel)
    {
        Span<byte> report = stackalloc byte[VhfProtocol.MouseReportSize];
        VhfProtocol.BuildMouseReport(GetVhfMouseButtonsMaskLocked(), dx, dy, vWheel, hWheel, report);
        return _vhfTransport.SubmitMouseReport(report);
    }

    private byte GetVhfMouseButtonsMaskLocked()
    {
        byte mask = 0;
        foreach (var button in _vhfPressedMouseButtons)
        {
            mask |= VhfProtocol.GetMouseButtonMask(button);
        }

        return mask;
    }

    private void MaybeHotRecoverBeforeNewActionLocked()
    {
        if (_activeBackend != InputBackendKind.Win32SendInput || HasAnyHeldInputsLocked())
        {
            return;
        }

        ProbeAndSwitchLocked(force: false);
    }

    private void ProbeAndSwitchLocked(bool force)
    {
        var now = _timeProvider.GetTimestamp();
        if (!force && _hasProbed && _timeProvider.GetElapsedTime(_lastProbeTimestamp, now) < _reconnectInterval)
        {
            return;
        }

        _lastProbeTimestamp = now;
        _hasProbed = true;

        if (_vhfTransport.TryEnsureConnected())
        {
            _activeBackend = InputBackendKind.VhfVirtualHid;
            _pendingFallbackToWin32 = false;
            _driverVersion = _vhfTransport.DriverVersion;
            _fallbackReason = null;
        }
        else
        {
            _activeBackend = InputBackendKind.Win32SendInput;
            _pendingFallbackToWin32 = false;
            _driverVersion = null;
            _fallbackReason = _vhfTransport.LastError ?? "未检测到 DeskMouse VHF 虚拟 HID 驱动";
        }
    }

    private void HandleVhfFaultLocked(string reason)
    {
        _fallbackReason = string.IsNullOrWhiteSpace(reason) ? "VHF 虚拟 HID 传输故障" : reason;
        _driverVersion = null;

        if (_vhfTransport.IsConnected)
        {
            _vhfTransport.ReleaseAll();
            _vhfTransport.Disconnect();
        }

        _keyboardTracker.ReleaseAll();

        if (HasHeldVhfInputsLocked())
        {
            // 仍有 VHF 按键/鼠键处于逻辑按下状态：等待调用方把它们全部松开后再切到 Win32SendInput。
            _pendingFallbackToWin32 = true;
            return;
        }

        CompleteFallbackToWin32Locked();
    }

    private void TryFinalizePendingFallbackLocked()
    {
        if (_pendingFallbackToWin32 && !HasHeldVhfInputsLocked())
        {
            CompleteFallbackToWin32Locked();
        }
    }

    private void CompleteFallbackToWin32Locked()
    {
        _pendingFallbackToWin32 = false;
        _activeBackend = InputBackendKind.Win32SendInput;
        _driverVersion = null;
        _lastProbeTimestamp = _timeProvider.GetTimestamp();
        _hasProbed = true;
    }

    private bool HasHeldVhfInputsLocked() => _vhfPressedKeys.Count > 0 || _vhfPressedMouseButtons.Count > 0;

    private bool HasAnyHeldInputsLocked() =>
        _vhfPressedKeys.Count > 0
        || _vhfPressedMouseButtons.Count > 0
        || _win32PressedKeys.Count > 0
        || _win32PressedMouseButtons.Count > 0;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

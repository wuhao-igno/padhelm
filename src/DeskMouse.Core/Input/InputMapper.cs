using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>
/// 纯逻辑输入映射状态机（不依赖 OS / SDL，可完全离线单测）。
/// 负责：按键边沿与引用计数（支持多键映射到同一动作、长按保持）、
/// 右触控板相对鼠标（首帧基准防跳 + 亚像素累积）、左触控板 2D 滚轮（防跳 + 双轴累积）、
/// 双触摸板按压（左板右键 + 右板左键 + 左板滚轮防误按门控）、
/// 左扳机迟滞修饰层、右扳机 8 扇区轮盘状态机口子，以及配置切换/断开/礼让时的全键释放。
/// <para>本类非线程安全，应由单一工作线程（如 DeskMouseEngine 的轮询线程）驱动。</para>
/// </summary>
public sealed class InputMapper
{
    /// <summary>右触控板每滑过约 0.045 的归一化欧氏距离，发一次触觉 tick。</summary>
    private const double RightHapticDistanceThreshold = 0.045;

    /// <summary>右触控板两次触觉之间的最小间隔（毫秒）。</summary>
    private const double RightHapticMinIntervalMs = 18.0;

    /// <summary>左触控板两次触觉之间的最小间隔（毫秒）。</summary>
    private const double LeftHapticMinIntervalMs = 25.0;

    /// <summary>
    /// 鼠标按键按下后的点击防抖（Click Dampening）阈值（像素）：
    /// 拇指停在右触控板定位同时食指按 R1/L1 时，按压动作常引起 4~12px 微小抖动；
    /// 累积位移小于该阈值时不发射 MoveMouse，避免把单击误判成拖拽；超过阈值后立刻解锁并平滑进入真实拖拽。
    /// </summary>
    public const double ClickDampeningThresholdPixels = 18.0;

    /// <summary>左触控板主轴锁定比例：某轴位移达到另一轴的 1.5 倍及以上时抑制副轴微漂移，避免垂直滚动夹杂横向滚轮导致 WinUI 3 抽搐。</summary>
    private const double ScrollDominantAxisRatio = 1.5;

    /// <summary>
    /// 激活左板 120ms 防误按保护窗的归一化位移阈值：
    /// 拇指落板按压 Force Touch 时常有 1%~3%（0.01~0.03）的接触中心偏移，不应激活保护窗；
    /// 只有实际产出滚轮刻度或相对起点的位移达到该阈值（0.06）时才判定为真实滚动活动。
    /// </summary>
    public const double LeftScrollActivityThreshold = 0.06;

    private readonly Dictionary<ControllerButton, ActionBinding> _bindings = new();
    private readonly Dictionary<ControllerButton, ActionBinding> _leftLayerBindings = new();
    private readonly Dictionary<ActionBinding, int> _actionRefs = new();
    private readonly IHapticFeedback _hapticFeedback;
    private readonly TimeProvider _timeProvider;
    private readonly LeftPadClickGate _leftPadClickGate;
    private readonly IRadialMenuHost _radialMenuHost;
    private RadialMenuStateMachine _radialMenu;

    private AppConfig _config;
    private ControllerButton _lastButtons;
    private ControllerButton _suppressedUntilRelease;
    private bool _leftLayerActive;

    private bool _rightTouchActive;
    private double _rightLastX;
    private double _rightLastY;
    private double _rightRemainderX;
    private double _rightRemainderY;

    private bool _leftTouchActive;
    private double _leftLastX;
    private double _leftLastY;
    private double _leftScrollOriginX;
    private double _leftScrollOriginY;
    private double _leftRemainderVertical;
    private double _leftRemainderHorizontal;

    // 触觉反馈状态：右触控板按归一化欧氏位移累积，左触控板按实际滚轮刻度触发。
    private double _rightHapticDistance;
    private long? _lastRightHapticTimestamp;
    private long? _lastLeftHapticTimestamp;

    // 点击防抖状态：鼠标键按下瞬间锁定微抖动，超过 ClickDampeningThresholdPixels 后自动解锁拖拽。
    private bool _clickDampeningActive;
    private double _clickDampAccumX;
    private double _clickDampAccumY;

    /// <summary>用给定配置创建映射器（会保存一份独立副本）。</summary>
    /// <param name="config">初始配置（内部会 Clone）。</param>
    /// <param name="hapticFeedback">触觉反馈实现；省略时用 <see cref="NullHapticFeedback.Instance"/>，保持既有测试兼容。</param>
    /// <param name="timeProvider">触觉节流使用的单调时钟；省略时用 <see cref="TimeProvider.System"/>，单测可注入手动时钟。</param>
    /// <param name="radialMenuHost">右扳机轮盘的主机口子；省略时用 <see cref="NullRadialMenuHost.Instance"/>。</param>
    public InputMapper(
        AppConfig config,
        IHapticFeedback? hapticFeedback = null,
        TimeProvider? timeProvider = null,
        IRadialMenuHost? radialMenuHost = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config.Clone();
        _hapticFeedback = hapticFeedback ?? NullHapticFeedback.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _leftPadClickGate = new LeftPadClickGate(_timeProvider);
        _radialMenuHost = radialMenuHost ?? NullRadialMenuHost.Instance;
        _radialMenu = new RadialMenuStateMachine(
            _config.RightTriggerHold?.RadialMenu ?? new RadialMenuOptions(),
            _hapticFeedback,
            _config.RightTriggerHold?.EnterThreshold ?? 0.65,
            _config.RightTriggerHold?.ExitThreshold ?? 0.45);
        RebuildBindings();
    }

    /// <summary>当前生效配置的独立副本。</summary>
    public AppConfig Config => _config.Clone();

    /// <summary>是否还有被按住的映射动作或处于按下状态的触控板（用于诊断与安全释放）。</summary>
    public bool HasActiveState => _actionRefs.Count > 0 || _rightTouchActive || _leftTouchActive;

    /// <summary>左扳机修饰层当前是否生效（诊断/单测用）。</summary>
    public bool IsLeftTriggerLayerActive => _leftLayerActive;

    /// <summary>右扳机轮盘状态机（诊断/单测用）。</summary>
    public RadialMenuStateMachine RadialMenu => _radialMenu;

    /// <summary>左触摸板按压门控（诊断/单测用）。</summary>
    public LeftPadClickGate LeftPadClickGate => _leftPadClickGate;

    /// <summary>当前处于按下状态的键盘键（只读快照，按规范键名排序）。</summary>
    public IReadOnlyCollection<VirtualKeyCode> PressedKeys
    {
        get
        {
            var keys = new List<VirtualKeyCode>();
            foreach (var pair in _actionRefs)
            {
                if (pair.Value > 0 && pair.Key.TryGetKey(out var key))
                {
                    keys.Add(key);
                }
            }

            return keys;
        }
    }

    /// <summary>当前处于按下状态的鼠标键（只读快照）。</summary>
    public IReadOnlyCollection<MouseButtonKind> PressedMouseButtons
    {
        get
        {
            var buttons = new List<MouseButtonKind>();
            foreach (var pair in _actionRefs)
            {
                if (pair.Value > 0 && pair.Key.TryGetMouseButton(out var button))
                {
                    buttons.Add(button);
                }
            }

            return buttons;
        }
    }

    /// <summary>
    /// 切换配置：先 <see cref="ResetAndRelease"/> 释放旧配置下仍按住的全部按键并清空触控板状态，
    /// 再应用新配置。这样热重载时绝不会因为旧键位残留而粘键。
    /// </summary>
    public void ApplyConfig(AppConfig config, IInputInjector injector)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(injector);
        ResetAndRelease(injector);
        _config = config.Clone();
        RebuildBindings();
    }

    /// <summary>
    /// 处理一帧手柄快照。
    /// <paramref name="state"/> 的 <see cref="ControllerState.Connected"/> 为 false 时会自动释放所有已按下按键；
    /// 引擎在 Steam 礼让 / 暂停 / 休眠时还应显式调用 <see cref="ResetAndRelease"/>。
    /// </summary>
    public void Process(ControllerState state, IInputInjector injector)
    {
        ArgumentNullException.ThrowIfNull(injector);

        if (!state.Connected)
        {
            if (HasActiveState || _lastButtons != ControllerButton.None)
            {
                ResetAndRelease(injector);
            }
            else
            {
                ResetTouchpads();
            }

            return;
        }

        ProcessLayers(state, injector);
        ProcessButtons(state.Buttons, injector);
        ProcessRightTouchpad(state.RightTouchpad, injector);
        ProcessLeftTouchpad(state.LeftTouchpad, injector);
    }

    /// <summary>
    /// 安全释放：对所有仍按住的键盘键和鼠标键各发一次 up，清空引用计数与触控板状态，
    /// 最后调用 <see cref="IInputInjector.ReleaseAll"/> 作为兜底。
    /// </summary>
    public void ResetAndRelease(IInputInjector injector)
    {
        ArgumentNullException.ThrowIfNull(injector);

        try
        {
            foreach (var pair in _actionRefs.ToArray())
            {
                if (pair.Value <= 0)
                {
                    continue;
                }

                if (pair.Key.TryGetKey(out var key))
                {
                    injector.Key(key, down: false);
                }
                else if (pair.Key.TryGetMouseButton(out var button))
                {
                    injector.MouseButton(button, down: false);
                }
            }
        }
        finally
        {
            _actionRefs.Clear();
            _lastButtons = ControllerButton.None;
            _suppressedUntilRelease = ControllerButton.None;
            _leftLayerActive = false;
            _leftPadClickGate.Reset();
            CloseRadialMenuIfOpen();
            ResetTouchpads();
            injector.ReleaseAll();
        }
    }

    private void RebuildBindings()
    {
        _bindings.Clear();
        _leftLayerBindings.Clear();

        var leftLayer = _config.LeftTriggerHold;
        if (leftLayer?.Bindings is not null)
        {
            foreach (var pair in leftLayer.Bindings)
            {
                if (!ControllerButtonCatalog.TryParseName(pair.Key, out var button))
                {
                    continue;
                }

                if (!pair.Value.IsValid)
                {
                    continue;
                }

                _leftLayerBindings[button] = pair.Value;
            }
        }

        _radialMenu = new RadialMenuStateMachine(
            _config.RightTriggerHold?.RadialMenu ?? new RadialMenuOptions(),
            _config.TrackpadHapticsEnabled ? _hapticFeedback : NullHapticFeedback.Instance,
            _config.RightTriggerHold?.EnterThreshold ?? 0.65,
            _config.RightTriggerHold?.ExitThreshold ?? 0.45);

        if (_config.Bindings is null)
        {
            return;
        }

        foreach (var pair in _config.Bindings)
        {
            if (!ControllerButtonCatalog.TryParseName(pair.Key, out var button))
            {
                continue;
            }

            if (pair.Value.IsNone || !pair.Value.IsValid)
            {
                continue;
            }

            _bindings[button] = pair.Value;
        }
    }

    /// <summary>
    /// 推进右扳机轮盘与左扳机修饰层。两者的优先级：轮盘打开时压过左扳机层，
    /// 且任何一次切层/打开轮盘都会 flush 旧层已按住的全部动作并重播种按键状态。
    /// </summary>
    private void ProcessLayers(ControllerState state, IInputInjector injector)
    {
        var radialConfig = _config.RightTriggerHold;
        if (radialConfig?.Enabled == true)
        {
            var update = _radialMenu.Update(
                state.RightTrigger, state.RightStickX, state.RightStickY, _config.TrackpadHapticsStrength);

            if (update.SessionOpened)
            {
                // 轮盘打开优先于 LeftTriggerHold：旧层按住的动作必须先全部抬起并重播种。
                _leftLayerActive = false;
                FlushForLayerSwitch(state.Buttons, injector);
                NotifyRadialHost(() => _radialMenuHost.Open(update.SessionId, _radialMenu.ItemCount));
            }

            if (update.SelectionChanged)
            {
                var sessionId = update.SessionId;
                var selected = update.SelectedIndex;
                NotifyRadialHost(() => _radialMenuHost.UpdateSelection(sessionId, selected));
            }

            if (update.SessionClosed)
            {
                var sessionId = update.SessionId;
                NotifyRadialHost(() => _radialMenuHost.Close(sessionId, null));
            }
        }
        else if (_radialMenu.IsOpen)
        {
            CloseRadialMenuIfOpen();
        }

        var layer = _config.LeftTriggerHold;
        bool desiredLayer;
        if (layer?.Enabled != true || _radialMenu.IsOpen)
        {
            desiredLayer = false;
        }
        else if (_leftLayerActive)
        {
            desiredLayer = state.LeftTrigger >= layer.ExitThreshold;
        }
        else
        {
            desiredLayer = state.LeftTrigger >= layer.EnterThreshold;
        }

        if (desiredLayer != _leftLayerActive)
        {
            _leftLayerActive = desiredLayer;
            FlushForLayerSwitch(state.Buttons, injector);
        }
    }

    private void CloseRadialMenuIfOpen()
    {
        if (!_radialMenu.Cancel())
        {
            return;
        }

        var sessionId = _radialMenu.SessionId;
        NotifyRadialHost(() => _radialMenuHost.Close(sessionId, null));
    }

    private static void NotifyRadialHost(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // 轮盘主机属于 UI 侧：它抛异常绝不能拖垮 125Hz 输入线程。
        }
    }

    /// <summary>
    /// 切层/重播种：先只抬起当前仍按住的全部映射动作（不调用 ReleaseAll，不碰触控板余量之外的别的东西），
    /// 再把 <c>_lastButtons</c> 与 <c>_suppressedUntilRelease</c> 都重播种为当前物理按键集合——
    /// 按住键切层时旧层动作立刻松开，新层也不会把仍在按住的键误当成新的按下沿触发。
    /// </summary>
    private void FlushForLayerSwitch(ControllerButton currentButtons, IInputInjector injector)
    {
        ReleaseHeldActionsOnly(injector);
        _lastButtons = currentButtons;
        _suppressedUntilRelease = currentButtons;
    }

    /// <summary>只抬起当前映射器仍按住的键盘键/鼠标键并清空引用计数，不调用 ReleaseAll。</summary>
    private void ReleaseHeldActionsOnly(IInputInjector injector)
    {
        try
        {
            foreach (var pair in _actionRefs.ToArray())
            {
                if (pair.Value <= 0)
                {
                    continue;
                }

                if (pair.Key.TryGetKey(out var key))
                {
                    injector.Key(key, down: false);
                }
                else if (pair.Key.TryGetMouseButton(out var button))
                {
                    injector.MouseButton(button, down: false);
                }
            }
        }
        finally
        {
            _actionRefs.Clear();
            ResetClickDampening();
        }
    }

    private void ProcessButtons(ControllerButton buttons, IInputInjector injector)
    {
        foreach (var button in ControllerButtonCatalog.All)
        {
            var wasDown = (_lastButtons & button) != 0;
            var isDown = (buttons & button) != 0;
            if (wasDown == isDown)
            {
                continue;
            }

            if (isDown)
            {
                if ((_suppressedUntilRelease & button) != 0)
                {
                    continue;
                }

                if (button == ControllerButton.LeftTrackpadClick)
                {
                    if (!_leftPadClickGate.OnPressDown())
                    {
                        // 滚动中误按/按压弹跳：静默抑制到物理抬起，不触发动作也不震动。
                        continue;
                    }

                    ClearLeftScrollRemainder();
                    HandleButtonDown(button, injector);
                    PulseTrackpadClickHaptic(TrackpadSide.Left);
                    continue;
                }

                if (button == ControllerButton.RightTrackpadClick)
                {
                    HandleButtonDown(button, injector);
                    PulseTrackpadClickHaptic(TrackpadSide.Right);
                    continue;
                }

                HandleButtonDown(button, injector);
            }
            else
            {
                var suppressed = (_suppressedUntilRelease & button) != 0;
                if (suppressed)
                {
                    _suppressedUntilRelease &= ~button;
                }

                if (button == ControllerButton.LeftTrackpadClick)
                {
                    var accepted = _leftPadClickGate.OnPressUp();
                    if (accepted)
                    {
                        ClearLeftScrollRemainder();
                    }

                    if (!suppressed && accepted)
                    {
                        HandleButtonUp(button, injector);
                    }

                    continue;
                }

                if (!suppressed)
                {
                    HandleButtonUp(button, injector);
                }
            }
        }

        _lastButtons = buttons;
    }

    private void HandleButtonDown(ControllerButton button, IInputInjector injector)
    {
        var binding = ResolveBinding(button);
        if (binding.IsNone)
        {
            return;
        }

        _actionRefs.TryGetValue(binding, out var count);
        if (count == 0)
        {
            EmitDown(binding, injector);
        }

        _actionRefs[binding] = count + 1;
    }

    private void HandleButtonUp(ControllerButton button, IInputInjector injector)
    {
        var binding = ResolveBinding(button);
        if (binding.IsNone)
        {
            return;
        }

        if (!_actionRefs.TryGetValue(binding, out var count) || count <= 0)
        {
            return;
        }

        count--;
        if (count > 0)
        {
            _actionRefs[binding] = count;
            return;
        }

        _actionRefs.Remove(binding);
        EmitUp(binding, injector);
    }

    /// <summary>
    /// 解析当前生效的绑定：左扳机修饰层激活时优先查层内绑定；
    /// 层内没有这个按键（或值为 None 且 fallthroughToBase）时按配置决定是否回退基础绑定。
    /// </summary>
    private ActionBinding ResolveBinding(ControllerButton button)
    {
        if (_leftLayerActive)
        {
            if (_leftLayerBindings.TryGetValue(button, out var layerBinding))
            {
                return layerBinding;
            }

            if (_config.LeftTriggerHold?.FallthroughToBase == false)
            {
                return ActionBinding.None;
            }
        }

        return _bindings.TryGetValue(button, out var binding) ? binding : ActionBinding.None;
    }

    private void EmitDown(ActionBinding binding, IInputInjector injector)
    {
        if (binding.TryGetKey(out var key))
        {
            injector.Key(key, down: true);
        }
        else if (binding.TryGetMouseButton(out var button))
        {
            injector.MouseButton(button, down: true);
            // 鼠标键按下瞬间开启点击防抖，吸收拇指未离板时产生的微小抖动。
            _clickDampeningActive = true;
            _clickDampAccumX = 0;
            _clickDampAccumY = 0;
        }
        else if (binding.TryGetSystemAction(out var action))
        {
            // 系统动作是一次性的：只在下按沿调用一次，不记录按住状态。
            injector.SystemAction(action);
        }
    }

    private void EmitUp(ActionBinding binding, IInputInjector injector)
    {
        if (binding.TryGetKey(out var key))
        {
            injector.Key(key, down: false);
        }
        else if (binding.TryGetMouseButton(out var button))
        {
            injector.MouseButton(button, down: false);
            if (!HasAnyPressedMouseButton())
            {
                ResetClickDampening();
            }
        }
        // 系统动作没有“抬起”语义，无需处理。
    }

    private void PulseTrackpadClickHaptic(TrackpadSide side)
    {
        if (!_config.TrackpadHapticsEnabled)
        {
            return;
        }

        _hapticFeedback.PulseTrackpadClick(side, _config.TrackpadHapticsStrength);
    }

    private void ClearLeftScrollRemainder()
    {
        _leftRemainderVertical = 0;
        _leftRemainderHorizontal = 0;
        if (_leftTouchActive)
        {
            _leftScrollOriginX = _leftLastX;
            _leftScrollOriginY = _leftLastY;
        }
    }

    private bool HasAnyPressedMouseButton()
    {
        foreach (var pair in _actionRefs)
        {
            if (pair.Value > 0 && pair.Key.TryGetMouseButton(out _))
            {
                return true;
            }
        }

        return false;
    }

    private void ResetClickDampening()
    {
        _clickDampeningActive = false;
        _clickDampAccumX = 0;
        _clickDampAccumY = 0;
    }

    private void ProcessRightTouchpad(TouchpadState pad, IInputInjector injector)
    {
        if (!pad.Down)
        {
            if (_rightTouchActive)
            {
                ResetRightTouchpad();
            }

            return;
        }

        if (!_rightTouchActive)
        {
            // 首次按下（false -> true）只记录基准点，不产生位移，避免从旧位置/边缘跳一下。
            _rightTouchActive = true;
            _rightLastX = pad.X;
            _rightLastY = pad.Y;
            _rightRemainderX = 0;
            _rightRemainderY = 0;
            return;
        }

        var dx = pad.X - _rightLastX;
        var dy = pad.Y - _rightLastY;

        // 两次采样间位移低于阈值时忽略本次（不推进基准），这样缓慢移动最终仍能越过阈值。
        if (Math.Abs(dx) < _config.MouseDeadzone && Math.Abs(dy) < _config.MouseDeadzone)
        {
            return;
        }

        _rightLastX = pad.X;
        _rightLastY = pad.Y;

        var deltaPxX = dx * _config.MouseSensitivity;
        var deltaPxY = dy * _config.MouseSensitivity;

        if (_clickDampeningActive)
        {
            if (!HasAnyPressedMouseButton())
            {
                ResetClickDampening();
            }
            else
            {
                _clickDampAccumX += deltaPxX;
                _clickDampAccumY += deltaPxY;
                var accumDist = Math.Sqrt(_clickDampAccumX * _clickDampAccumX + _clickDampAccumY * _clickDampAccumY);
                if (accumDist < ClickDampeningThresholdPixels)
                {
                    // 仍处于点击防抖阈值内：冻结光标不发射 MoveMouse，保证原地干脆单击。
                    return;
                }

                // 明显有意拖拽：解除锁定并平滑补发累积位移。
                deltaPxX = _clickDampAccumX;
                deltaPxY = _clickDampAccumY;
                ResetClickDampening();
            }
        }

        AccumulateRightHaptic(Math.Sqrt(dx * dx + dy * dy));

        var totalX = _rightRemainderX + deltaPxX;
        var totalY = _rightRemainderY + deltaPxY;
        var pixelsX = (int)Math.Truncate(totalX);
        var pixelsY = (int)Math.Truncate(totalY);
        _rightRemainderX = totalX - pixelsX;
        _rightRemainderY = totalY - pixelsY;

        if (pixelsX != 0 || pixelsY != 0)
        {
            injector.MoveMouse(pixelsX, pixelsY);
        }
    }

    private void ProcessLeftTouchpad(TouchpadState pad, IInputInjector injector)
    {
        if (!pad.Down)
        {
            if (_leftTouchActive)
            {
                ResetLeftTouchpad();
            }

            return;
        }

        if (!_leftTouchActive)
        {
            // 同样防首次跳跃：只记录基准，不滚动。
            _leftTouchActive = true;
            _leftLastX = pad.X;
            _leftLastY = pad.Y;
            _leftScrollOriginX = pad.X;
            _leftScrollOriginY = pad.Y;
            _leftRemainderVertical = 0;
            _leftRemainderHorizontal = 0;
            return;
        }

        var dx = pad.X - _leftLastX;
        var dy = pad.Y - _leftLastY;
        if (Math.Abs(dx) < _config.MouseDeadzone && Math.Abs(dy) < _config.MouseDeadzone)
        {
            return;
        }

        if (dx == 0 && dy == 0)
        {
            // 死区配置为 0 时，零位移的静止帧也不能算作“滚动活动”。
            return;
        }

        _leftLastX = pad.X;
        _leftLastY = pad.Y;

        if (_leftPadClickGate.IsScrollPaused)
        {
            // 已被接受的左板右键按住期间：暂停滚轮输出（基准点与防误触原点同步更新，余量不累计）。
            _leftScrollOriginX = pad.X;
            _leftScrollOriginY = pad.Y;
            return;
        }

        // 主轴锁定防串扰：大拇指上下滑动时天生带轻微水平弧度，过滤副轴漂移避免向 WinUI 3 等应用泄露杂散 HWHEEL。
        var absDx = Math.Abs(dx);
        var absDy = Math.Abs(dy);
        if (absDy >= absDx * ScrollDominantAxisRatio)
        {
            dx = 0;
        }
        else if (absDx >= absDy * ScrollDominantAxisRatio)
        {
            dy = 0;
        }

        // SDL 触控板坐标原点在左上角：dy > 0 表示手指向下。
        // 默认（不反转）：手指向下 = 内容向下滚动 → 垂直刻度为负（Win32 正值 = 向上）；手指向右 = 向右滚动（水平为正）。
        var vertical = -dy * _config.ScrollSensitivity;
        if (_config.InvertVerticalScroll)
        {
            vertical = -vertical;
        }

        var horizontal = dx * _config.ScrollSensitivity;
        if (_config.InvertHorizontalScroll)
        {
            horizontal = -horizontal;
        }

        var totalVertical = _leftRemainderVertical + vertical;
        var totalHorizontal = _leftRemainderHorizontal + horizontal;
        var verticalTicks = (int)Math.Truncate(totalVertical);
        var horizontalTicks = (int)Math.Truncate(totalHorizontal);
        _leftRemainderVertical = totalVertical - verticalTicks;
        _leftRemainderHorizontal = totalHorizontal - horizontalTicks;

        var originDx = pad.X - _leftScrollOriginX;
        var originDy = pad.Y - _leftScrollOriginY;
        var scrollDistFromOrigin = Math.Sqrt(originDx * originDx + originDy * originDy);

        // 仅在真正输出滚轮刻度，或相对当前防误触原点的位移明显超过点击微抖阈值时，才激活 120ms 保护窗。
        if (verticalTicks != 0 || horizontalTicks != 0 || scrollDistFromOrigin >= LeftScrollActivityThreshold)
        {
            _leftPadClickGate.RegisterScrollActivity();
            _leftScrollOriginX = pad.X;
            _leftScrollOriginY = pad.Y;
        }

        if (verticalTicks != 0 || horizontalTicks != 0)
        {
            injector.MouseWheel(verticalTicks, horizontalTicks);
            PulseLeftHaptic();
        }
    }

    /// <summary>
    /// 右触控板触觉：累积每次采样的归一化欧氏位移，跨过 0.045 且距上次脉冲 ≥ 18ms 时发一次 Right 侧 tick。
    /// 冷却期内只把累积量封顶在阈值，不排队连发；抬手时由 <see cref="ResetRightTouchpad"/> 清零。
    /// </summary>
    private void AccumulateRightHaptic(double distance)
    {
        if (!_config.TrackpadHapticsEnabled)
        {
            _rightHapticDistance = 0;
            return;
        }

        _rightHapticDistance += distance;
        if (_rightHapticDistance < RightHapticDistanceThreshold)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        if (_lastRightHapticTimestamp is long last &&
            _timeProvider.GetElapsedTime(last, now).TotalMilliseconds < RightHapticMinIntervalMs)
        {
            _rightHapticDistance = RightHapticDistanceThreshold;
            return;
        }

        _rightHapticDistance -= RightHapticDistanceThreshold;
        if (_rightHapticDistance > RightHapticDistanceThreshold)
        {
            _rightHapticDistance = RightHapticDistanceThreshold;
        }

        _lastRightHapticTimestamp = now;
        _hapticFeedback.PulseTrackpadTick(TrackpadSide.Right, _config.TrackpadHapticsStrength);
    }

    /// <summary>
    /// 左触控板触觉：只有真正发出滚轮刻度（verticalTicks 或 horizontalTicks 非 0）才触发；
    /// 距上次左板脉冲 ≥ 25ms 才发一次 Left 侧 tick；关闭触觉开关时完全静默。
    /// </summary>
    private void PulseLeftHaptic()
    {
        if (!_config.TrackpadHapticsEnabled)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        if (_lastLeftHapticTimestamp is long last &&
            _timeProvider.GetElapsedTime(last, now).TotalMilliseconds < LeftHapticMinIntervalMs)
        {
            return;
        }

        _lastLeftHapticTimestamp = now;
        _hapticFeedback.PulseTrackpadTick(TrackpadSide.Left, _config.TrackpadHapticsStrength);
    }

    private void ResetRightTouchpad()
    {
        _rightTouchActive = false;
        _rightLastX = 0;
        _rightLastY = 0;
        _rightRemainderX = 0;
        _rightRemainderY = 0;
        _rightHapticDistance = 0;
    }

    private void ResetLeftTouchpad()
    {
        _leftTouchActive = false;
        _leftLastX = 0;
        _leftLastY = 0;
        _leftScrollOriginX = 0;
        _leftScrollOriginY = 0;
        _leftRemainderVertical = 0;
        _leftRemainderHorizontal = 0;
    }

    private void ResetTouchpads()
    {
        ResetRightTouchpad();
        ResetLeftTouchpad();
        ResetClickDampening();
        _lastRightHapticTimestamp = null;
        _lastLeftHapticTimestamp = null;
    }
}

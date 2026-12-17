using DeskMouse.Core.Input;

namespace DeskMouse.Core.Config;

/// <summary>
/// 一期默认配置：精确对应用户诉求。
/// <list type="bullet">
/// <item>R1（RightShoulder）→ 鼠标左键；L1（LeftShoulder）→ 鼠标右键；Y（North）→ 鼠标中键。</item>
/// <item>A（South）→ Return；B（East）→ Escape；X（West）→ RightControl（唤醒 Windows 语音输入，直通按住/松开）。</item>
/// <item>十字键 → 方向键 Up / Down / Left / Right。</item>
/// <item>右触控板 = 相对鼠标移动；左触控板 = 2D 滚轮（垂直 + 水平），由 <see cref="InputMapper"/> 固定处理。</item>
/// <item>右触控板按压 → 鼠标左键；左触控板专注纯净 2D 滚轮（按压默认未绑定，右键走左肩键 L1）；View（双框视图键）→ 切换 Win11 触摸键盘。</item>
/// <item>左扳机（LT）组合键层默认启用：LT + B（East）→ Backspace（删除），LT + A（South）→ Space（空格）；右扳机轮盘默认关闭。</item>
/// </list>
/// </summary>
public static class DefaultConfig
{
    /// <summary>创建一个全新的默认配置实例（每次返回独立字典）。</summary>
    public static AppConfig Create()
    {
        return new AppConfig
        {
            SchemaVersion = AppConfig.CurrentSchemaVersion,
            AutoStart = false,
            SteamCoexistenceMode = SteamCoexistenceMode.OffWhileSteam,
            MouseSensitivity = 1200.0,
            MouseDeadzone = 0.0005,
            ScrollSensitivity = 32.0,
            InvertVerticalScroll = false,
            InvertHorizontalScroll = false,
            TrackpadHapticsEnabled = true,
            TrackpadHapticsStrength = TrackpadHapticStrength.Medium,
            Bindings = CreateBindings(),
            LeftTriggerHold = CreateLeftTriggerHold(),
            RightTriggerHold = new RightTriggerHoldConfig(),
            AudioHaptics = new AudioHapticsConfig(),
        };
    }

    /// <summary>创建默认键位字典（基础 10 条 + 右触摸板按压 1 条 + View 触摸键盘 1 条，共 12 条）。</summary>
    public static Dictionary<string, ActionBinding> CreateBindings()
    {
        return new Dictionary<string, ActionBinding>(StringComparer.Ordinal)
        {
            [nameof(ControllerButton.RightShoulder)] = ActionBinding.Mouse(MouseButtonKind.Left),
            [nameof(ControllerButton.LeftShoulder)] = ActionBinding.Mouse(MouseButtonKind.Right),
            [nameof(ControllerButton.South)] = ActionBinding.Key(VirtualKeyCode.Return),
            [nameof(ControllerButton.East)] = ActionBinding.Key(VirtualKeyCode.Escape),
            [nameof(ControllerButton.West)] = ActionBinding.Key(VirtualKeyCode.RightControl),
            [nameof(ControllerButton.North)] = ActionBinding.Mouse(MouseButtonKind.Middle),
            [nameof(ControllerButton.DPadUp)] = ActionBinding.Key(VirtualKeyCode.Up),
            [nameof(ControllerButton.DPadDown)] = ActionBinding.Key(VirtualKeyCode.Down),
            [nameof(ControllerButton.DPadLeft)] = ActionBinding.Key(VirtualKeyCode.Left),
            [nameof(ControllerButton.DPadRight)] = ActionBinding.Key(VirtualKeyCode.Right),
            [nameof(ControllerButton.RightTrackpadClick)] = ActionBinding.Mouse(MouseButtonKind.Left),
            [nameof(ControllerButton.View)] = ActionBinding.System(SystemActionType.ToggleTouchKeyboard),
        };
    }

    /// <summary>创建默认的左扳机（LT）组合键修饰层配置（默认启用，含 LT+B=Backspace、LT+A=Space）。</summary>
    public static TriggerHoldLayerConfig CreateLeftTriggerHold()
    {
        return new TriggerHoldLayerConfig
        {
            Enabled = true,
            EnterThreshold = 0.65,
            ExitThreshold = 0.45,
            FallthroughToBase = true,
            Bindings = new Dictionary<string, ActionBinding>(StringComparer.Ordinal)
            {
                [nameof(ControllerButton.East)] = ActionBinding.Key(VirtualKeyCode.Backspace),
                [nameof(ControllerButton.South)] = ActionBinding.Key(VirtualKeyCode.Space),
            },
        };
    }
}

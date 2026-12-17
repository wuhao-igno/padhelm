namespace DeskMouse.Core.Input;

/// <summary>
/// 手柄按键的强类型位标志。规范名沿用 SDL 的方位命名（South/East/West/North、LeftShoulder/RightShoulder），
/// 同时提供 A/B/X/Y、L1/R1、L2Click/R2Click 等别名，配置里两种写法都接受。
/// </summary>
[Flags]
public enum ControllerButton : uint
{
    None = 0,

    /// <summary>A 键（手柄下方面键）。</summary>
    South = 1u << 0,

    /// <summary>B 键（右方面键）。</summary>
    East = 1u << 1,

    /// <summary>X 键（左方面键）。</summary>
    West = 1u << 2,

    /// <summary>Y 键（上方面键）。</summary>
    North = 1u << 3,

    /// <summary>L1 / 左肩键。</summary>
    LeftShoulder = 1u << 4,

    /// <summary>R1 / 右肩键。</summary>
    RightShoulder = 1u << 5,

    /// <summary>L2 扳机按下（点击）。</summary>
    LeftTriggerClick = 1u << 6,

    /// <summary>R2 扳机按下（点击）。</summary>
    RightTriggerClick = 1u << 7,

    /// <summary>十字键上。</summary>
    DPadUp = 1u << 8,

    /// <summary>十字键下。</summary>
    DPadDown = 1u << 9,

    /// <summary>十字键左。</summary>
    DPadLeft = 1u << 10,

    /// <summary>十字键右。</summary>
    DPadRight = 1u << 11,

    /// <summary>左手背键上（L4）。</summary>
    L4 = 1u << 12,

    /// <summary>左手背键下（L5）。</summary>
    L5 = 1u << 13,

    /// <summary>右手背键上（R4）。</summary>
    R4 = 1u << 14,

    /// <summary>右手背键下（R5）。</summary>
    R5 = 1u << 15,

    /// <summary>View / 视图键（SDL Back）。</summary>
    View = 1u << 16,

    /// <summary>Menu / 菜单键（SDL Start）。</summary>
    Menu = 1u << 17,

    /// <summary>Steam 键（SDL Guide）。</summary>
    Steam = 1u << 18,

    /// <summary>左触摸板按压（SDL_GAMEPAD_BUTTON_TOUCHPAD = 20），默认映射为鼠标右键。</summary>
    LeftTrackpadClick = 1u << 19,

    /// <summary>右触摸板按压（SDL_GAMEPAD_BUTTON_MISC2 = 21），默认映射为鼠标左键。</summary>
    RightTrackpadClick = 1u << 20,

    // ---- 常用别名（与上面的值相同）----

    /// <summary>South 的别名。</summary>
    A = South,

    /// <summary>East 的别名。</summary>
    B = East,

    /// <summary>West 的别名。</summary>
    X = West,

    /// <summary>North 的别名。</summary>
    Y = North,

    /// <summary>LeftShoulder 的别名。</summary>
    L1 = LeftShoulder,

    /// <summary>RightShoulder 的别名。</summary>
    R1 = RightShoulder,

    /// <summary>LeftTriggerClick 的别名。</summary>
    L2Click = LeftTriggerClick,

    /// <summary>RightTriggerClick 的别名。</summary>
    R2Click = RightTriggerClick,
}

/// <summary>手柄按键名称目录：为配置与 UI 提供规范名/别名的解析与规范化。</summary>
public static class ControllerButtonCatalog
{
    private static readonly ControllerButton[] Buttons =
    {
        ControllerButton.South,
        ControllerButton.East,
        ControllerButton.West,
        ControllerButton.North,
        ControllerButton.LeftShoulder,
        ControllerButton.RightShoulder,
        ControllerButton.LeftTriggerClick,
        ControllerButton.RightTriggerClick,
        ControllerButton.DPadUp,
        ControllerButton.DPadDown,
        ControllerButton.DPadLeft,
        ControllerButton.DPadRight,
        ControllerButton.L4,
        ControllerButton.L5,
        ControllerButton.R4,
        ControllerButton.R5,
        ControllerButton.View,
        ControllerButton.Menu,
        ControllerButton.Steam,
        ControllerButton.LeftTrackpadClick,
        ControllerButton.RightTrackpadClick,
    };

    private static readonly string[] Names =
    {
        nameof(ControllerButton.South),
        nameof(ControllerButton.East),
        nameof(ControllerButton.West),
        nameof(ControllerButton.North),
        nameof(ControllerButton.LeftShoulder),
        nameof(ControllerButton.RightShoulder),
        nameof(ControllerButton.LeftTriggerClick),
        nameof(ControllerButton.RightTriggerClick),
        nameof(ControllerButton.DPadUp),
        nameof(ControllerButton.DPadDown),
        nameof(ControllerButton.DPadLeft),
        nameof(ControllerButton.DPadRight),
        nameof(ControllerButton.L4),
        nameof(ControllerButton.L5),
        nameof(ControllerButton.R4),
        nameof(ControllerButton.R5),
        nameof(ControllerButton.View),
        nameof(ControllerButton.Menu),
        nameof(ControllerButton.Steam),
        nameof(ControllerButton.LeftTrackpadClick),
        nameof(ControllerButton.RightTrackpadClick),
    };

    private static readonly Dictionary<string, ControllerButton> ByName = BuildNameTable();
    private static readonly Dictionary<ControllerButton, string> ByButton = BuildButtonTable();

    private static Dictionary<string, ControllerButton> BuildNameTable()
    {
        var table = new Dictionary<string, ControllerButton>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Buttons.Length; i++)
        {
            table[Names[i]] = Buttons[i];
        }

        // 常用别名：R1/L1/A/B/X/Y/L2Click/R2Click 等，方便 UI 与用户手写配置。
        table[nameof(ControllerButton.A)] = ControllerButton.South;
        table[nameof(ControllerButton.B)] = ControllerButton.East;
        table[nameof(ControllerButton.X)] = ControllerButton.West;
        table[nameof(ControllerButton.Y)] = ControllerButton.North;
        table[nameof(ControllerButton.L1)] = ControllerButton.LeftShoulder;
        table[nameof(ControllerButton.R1)] = ControllerButton.RightShoulder;
        table[nameof(ControllerButton.L2Click)] = ControllerButton.LeftTriggerClick;
        table[nameof(ControllerButton.R2Click)] = ControllerButton.RightTriggerClick;
        return table;
    }

    private static Dictionary<ControllerButton, string> BuildButtonTable()
    {
        var table = new Dictionary<ControllerButton, string>();
        for (var i = 0; i < Buttons.Length; i++)
        {
            table[Buttons[i]] = Names[i];
        }

        return table;
    }

    /// <summary>全部 21 个规范按键（不含 None 与重复别名）。</summary>
    public static IReadOnlyList<ControllerButton> All => Buttons;

    /// <summary>全部 21 个规范按键名。</summary>
    public static IReadOnlyList<string> CanonicalNames => Names;

    /// <summary>按键的规范名；传入组合值或无意义值时回退到 <see cref="object.ToString"/>。</summary>
    public static string GetCanonicalName(ControllerButton button)
    {
        return ByButton.TryGetValue(button, out var name) ? name : button.ToString();
    }

    /// <summary>UI 上更亲切的短标签（R1、L1、A、B、X、Y、L2Click…）。</summary>
    public static string GetFriendlyName(ControllerButton button)
    {
        switch (button)
        {
            case ControllerButton.South: return "A";
            case ControllerButton.East: return "B";
            case ControllerButton.West: return "X";
            case ControllerButton.North: return "Y";
            case ControllerButton.LeftShoulder: return "L1";
            case ControllerButton.RightShoulder: return "R1";
            case ControllerButton.LeftTriggerClick: return "L2Click";
            case ControllerButton.RightTriggerClick: return "R2Click";
            case ControllerButton.LeftTrackpadClick: return "左板按压";
            case ControllerButton.RightTrackpadClick: return "右板按压";
            default: return GetCanonicalName(button);
        }
    }

    /// <summary>按规范名或别名解析单个按键（忽略大小写、首尾空白），不接受组合值与数字。</summary>
    public static bool TryParseName(string? name, out ControllerButton button)
    {
        button = ControllerButton.None;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return ByName.TryGetValue(name.Trim(), out button);
    }

    /// <summary>校验按键名是否合法。</summary>
    public static bool IsValidName(string? name) => TryParseName(name, out _);
}

/// <summary>一个触控板采样点的不可变快照。坐标为 SDL 的归一化 0~1（原点在左上角）。</summary>
public readonly record struct TouchpadState(bool Down, double X, double Y, double Pressure)
{
    /// <summary>未触摸/抬起状态。</summary>
    public static TouchpadState Up => default;
}

/// <summary>
/// 单次轮询得到的完全不可变手柄快照。断开连接时 <see cref="Connected"/> 为 false。
/// </summary>
public readonly record struct ControllerState(
    bool Connected,
    string DeviceName,
    ControllerButton Buttons,
    TouchpadState LeftTouchpad,
    TouchpadState RightTouchpad)
{
    /// <summary>未连接状态快照。</summary>
    public static ControllerState Disconnected => new(false, string.Empty, ControllerButton.None, default, default);

    /// <summary>SDL3 SDL_GamepadButton 枚举的按钮总数（0..25）。</summary>
    public const int RawSdlButtonCount = 26;

    /// <summary>判断某个按键当前是否按下。</summary>
    public bool IsPressed(ControllerButton button) => (Buttons & button) != 0;

    /// <summary>左扳机模拟量（0..1），未连接或旧构造调用时为 0。</summary>
    public double LeftTrigger { get; init; }

    /// <summary>右扳机模拟量（0..1），未连接或旧构造调用时为 0。</summary>
    public double RightTrigger { get; init; }

    /// <summary>右摇杆 X 轴（-1..1，向右为正），未连接或旧构造调用时为 0。</summary>
    public double RightStickX { get; init; }

    /// <summary>右摇杆 Y 轴（-1..1，向下为正），未连接或旧构造调用时为 0。</summary>
    public double RightStickY { get; init; }

    /// <summary>原始 SDL_GamepadButton（0..25）按位掩码，用于诊断探测。</summary>
    public uint RawSdlButtonMask { get; init; }
}

namespace DeskMouse.Core.Input;

/// <summary>
/// 桌面注入使用的 Windows 虚拟键码（数值与 Win32 的 VK_* 一致）。
/// 配置与 UI 里统一使用 <see cref="KeyNameCatalog"/> 中的规范键名，而不是数字。
/// </summary>
public enum VirtualKeyCode : ushort
{
    Backspace = 0x08,
    Tab = 0x09,
    Return = 0x0D,
    Pause = 0x13,
    CapsLock = 0x14,
    Escape = 0x1B,
    Space = 0x20,
    PageUp = 0x21,
    PageDown = 0x22,
    End = 0x23,
    Home = 0x24,
    Left = 0x25,
    Up = 0x26,
    Right = 0x27,
    Down = 0x28,
    PrintScreen = 0x2C,
    Insert = 0x2D,
    Delete = 0x2E,

    Number0 = 0x30,
    Number1 = 0x31,
    Number2 = 0x32,
    Number3 = 0x33,
    Number4 = 0x34,
    Number5 = 0x35,
    Number6 = 0x36,
    Number7 = 0x37,
    Number8 = 0x38,
    Number9 = 0x39,

    A = 0x41,
    B = 0x42,
    C = 0x43,
    D = 0x44,
    E = 0x45,
    F = 0x46,
    G = 0x47,
    H = 0x48,
    I = 0x49,
    J = 0x4A,
    K = 0x4B,
    L = 0x4C,
    M = 0x4D,
    N = 0x4E,
    O = 0x4F,
    P = 0x50,
    Q = 0x51,
    R = 0x52,
    S = 0x53,
    T = 0x54,
    U = 0x55,
    V = 0x56,
    W = 0x57,
    X = 0x58,
    Y = 0x59,
    Z = 0x5A,

    LeftWindows = 0x5B,
    RightWindows = 0x5C,
    Apps = 0x5D,

    Numpad0 = 0x60,
    Numpad1 = 0x61,
    Numpad2 = 0x62,
    Numpad3 = 0x63,
    Numpad4 = 0x64,
    Numpad5 = 0x65,
    Numpad6 = 0x66,
    Numpad7 = 0x67,
    Numpad8 = 0x68,
    Numpad9 = 0x69,
    NumpadMultiply = 0x6A,
    NumpadAdd = 0x6B,
    NumpadSeparator = 0x6C,
    NumpadSubtract = 0x6D,
    NumpadDecimal = 0x6E,
    NumpadDivide = 0x6F,

    F1 = 0x70,
    F2 = 0x71,
    F3 = 0x72,
    F4 = 0x73,
    F5 = 0x74,
    F6 = 0x75,
    F7 = 0x76,
    F8 = 0x77,
    F9 = 0x78,
    F10 = 0x79,
    F11 = 0x7A,
    F12 = 0x7B,
    F13 = 0x7C,
    F14 = 0x7D,
    F15 = 0x7E,
    F16 = 0x7F,
    F17 = 0x80,
    F18 = 0x81,
    F19 = 0x82,
    F20 = 0x83,
    F21 = 0x84,
    F22 = 0x85,
    F23 = 0x86,
    F24 = 0x87,
    NumLock = 0x90,
    ScrollLock = 0x91,

    LeftShift = 0xA0,
    RightShift = 0xA1,
    LeftControl = 0xA2,
    RightControl = 0xA3,
    LeftAlt = 0xA4,
    RightAlt = 0xA5,

    BrowserBack = 0xA6,
    BrowserForward = 0xA7,
    BrowserRefresh = 0xA8,
    BrowserStop = 0xA9,
    BrowserSearch = 0xAA,
    BrowserFavorites = 0xAB,
    BrowserHome = 0xAC,

    VolumeMute = 0xAD,
    VolumeDown = 0xAE,
    VolumeUp = 0xAF,
    MediaNextTrack = 0xB0,
    MediaPrevTrack = 0xB1,
    MediaStop = 0xB2,
    MediaPlayPause = 0xB3,

    Semicolon = 0xBA,
    Equals = 0xBB,
    Comma = 0xBC,
    Minus = 0xBD,
    Period = 0xBE,
    Slash = 0xBF,
    Backquote = 0xC0,
    LeftBracket = 0xDB,
    Backslash = 0xDC,
    RightBracket = 0xDD,
    Quote = 0xDE,
}

/// <summary>
/// 键名目录：配置、UI 与 Agent CLI 共用的合法键名和别名（大小写不敏感）。
/// 规范化输出始终是 <see cref="CanonicalNames"/> 里的名字，例如 RightControl、Return、Up。
/// </summary>
public static class KeyNameCatalog
{
    private static readonly Dictionary<string, VirtualKeyCode> ByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<VirtualKeyCode, string> ByKey = new();
    private static readonly List<string> CanonicalList = new();
    private static readonly HashSet<VirtualKeyCode> ExtendedKeys;

    static KeyNameCatalog()
    {
        // 字母与数字使用最常见的书写形式：A~Z 与 0~9。
        for (var i = 0; i < 26; i++)
        {
            Add((VirtualKeyCode)(0x41 + i), ((char)('A' + i)).ToString());
        }

        for (var i = 0; i < 10; i++)
        {
            Add((VirtualKeyCode)(0x30 + i), i.ToString());
        }

        for (var i = 1; i <= 24; i++)
        {
            Add((VirtualKeyCode)(0x70 + i - 1), "F" + i);
        }

        Add(VirtualKeyCode.Backspace, "Backspace", "Back", "BkSp");
        Add(VirtualKeyCode.Tab, "Tab");
        Add(VirtualKeyCode.Return, "Return", "Enter");
        Add(VirtualKeyCode.Pause, "Pause");
        Add(VirtualKeyCode.CapsLock, "CapsLock", "Caps");
        Add(VirtualKeyCode.Escape, "Escape", "Esc");
        Add(VirtualKeyCode.Space, "Space", "Spacebar");
        Add(VirtualKeyCode.PageUp, "PageUp", "PgUp", "Prior");
        Add(VirtualKeyCode.PageDown, "PageDown", "PgDn", "Next");
        Add(VirtualKeyCode.End, "End");
        Add(VirtualKeyCode.Home, "Home");
        Add(VirtualKeyCode.Left, "Left", "ArrowLeft", "LeftArrow");
        Add(VirtualKeyCode.Up, "Up", "ArrowUp", "UpArrow");
        Add(VirtualKeyCode.Right, "Right", "ArrowRight", "RightArrow");
        Add(VirtualKeyCode.Down, "Down", "ArrowDown", "DownArrow");
        Add(VirtualKeyCode.PrintScreen, "PrintScreen", "Print", "PrtSc");
        Add(VirtualKeyCode.Insert, "Insert", "Ins");
        Add(VirtualKeyCode.Delete, "Delete", "Del");

        Add(VirtualKeyCode.LeftWindows, "LeftWindows", "LWin", "LeftWin", "Win");
        Add(VirtualKeyCode.RightWindows, "RightWindows", "RWin", "RightWin");
        Add(VirtualKeyCode.Apps, "Apps", "AppsKey", "Application");

        for (var i = 0; i < 10; i++)
        {
            Add((VirtualKeyCode)(0x60 + i), "Numpad" + i, "Num" + i);
        }

        Add(VirtualKeyCode.NumpadMultiply, "NumpadMultiply", "NumMultiply");
        Add(VirtualKeyCode.NumpadAdd, "NumpadAdd", "NumPlus");
        Add(VirtualKeyCode.NumpadSeparator, "NumpadSeparator");
        Add(VirtualKeyCode.NumpadSubtract, "NumpadSubtract", "NumMinus");
        Add(VirtualKeyCode.NumpadDecimal, "NumpadDecimal", "NumDecimal");
        Add(VirtualKeyCode.NumpadDivide, "NumpadDivide", "NumDivide");
        Add(VirtualKeyCode.NumLock, "NumLock");
        Add(VirtualKeyCode.ScrollLock, "ScrollLock", "Scroll");

        Add(VirtualKeyCode.LeftShift, "LeftShift", "LShift");
        Add(VirtualKeyCode.RightShift, "RightShift", "RShift");
        Add(VirtualKeyCode.LeftControl, "LeftControl", "LCtrl", "LControl", "Ctrl");
        Add(VirtualKeyCode.RightControl, "RightControl", "RControl", "RCtrl");
        Add(VirtualKeyCode.LeftAlt, "LeftAlt", "LAlt", "Alt");
        Add(VirtualKeyCode.RightAlt, "RightAlt", "RAlt");

        Add(VirtualKeyCode.BrowserBack, "BrowserBack", "BackWeb");
        Add(VirtualKeyCode.BrowserForward, "BrowserForward", "ForwardWeb");
        Add(VirtualKeyCode.BrowserRefresh, "BrowserRefresh", "Refresh");
        Add(VirtualKeyCode.BrowserStop, "BrowserStop", "StopWeb");
        Add(VirtualKeyCode.BrowserSearch, "BrowserSearch", "SearchWeb");
        Add(VirtualKeyCode.BrowserFavorites, "BrowserFavorites", "Favorites");
        Add(VirtualKeyCode.BrowserHome, "BrowserHome", "HomeWeb");

        Add(VirtualKeyCode.VolumeMute, "VolumeMute", "VolMute", "Mute");
        Add(VirtualKeyCode.VolumeDown, "VolumeDown", "VolDown");
        Add(VirtualKeyCode.VolumeUp, "VolumeUp", "VolUp");
        Add(VirtualKeyCode.MediaNextTrack, "MediaNextTrack", "MediaNext", "NextTrack");
        Add(VirtualKeyCode.MediaPrevTrack, "MediaPrevTrack", "MediaPrev", "PrevTrack", "MediaPreviousTrack");
        Add(VirtualKeyCode.MediaStop, "MediaStop", "StopMedia");
        Add(VirtualKeyCode.MediaPlayPause, "MediaPlayPause", "PlayPause");

        Add(VirtualKeyCode.Semicolon, "Semicolon", ";");
        Add(VirtualKeyCode.Equals, "Equals", "=");
        Add(VirtualKeyCode.Comma, "Comma", ",");
        Add(VirtualKeyCode.Minus, "Minus", "-");
        Add(VirtualKeyCode.Period, "Period", ".");
        Add(VirtualKeyCode.Slash, "Slash", "/");
        Add(VirtualKeyCode.Backquote, "Backquote", "`");
        Add(VirtualKeyCode.LeftBracket, "LeftBracket", "[");
        Add(VirtualKeyCode.Backslash, "Backslash", "\\");
        Add(VirtualKeyCode.RightBracket, "RightBracket", "]");
        Add(VirtualKeyCode.Quote, "Quote", "'");

        ExtendedKeys = new HashSet<VirtualKeyCode>
        {
            VirtualKeyCode.PageUp,
            VirtualKeyCode.PageDown,
            VirtualKeyCode.End,
            VirtualKeyCode.Home,
            VirtualKeyCode.Left,
            VirtualKeyCode.Up,
            VirtualKeyCode.Right,
            VirtualKeyCode.Down,
            VirtualKeyCode.PrintScreen,
            VirtualKeyCode.Insert,
            VirtualKeyCode.Delete,
            VirtualKeyCode.LeftWindows,
            VirtualKeyCode.RightWindows,
            VirtualKeyCode.Apps,
            VirtualKeyCode.NumpadDivide,
            VirtualKeyCode.NumLock,
            VirtualKeyCode.RightControl,
            VirtualKeyCode.RightAlt,
            VirtualKeyCode.BrowserBack,
            VirtualKeyCode.BrowserForward,
            VirtualKeyCode.BrowserRefresh,
            VirtualKeyCode.BrowserStop,
            VirtualKeyCode.BrowserSearch,
            VirtualKeyCode.BrowserFavorites,
            VirtualKeyCode.BrowserHome,
            VirtualKeyCode.VolumeMute,
            VirtualKeyCode.VolumeDown,
            VirtualKeyCode.VolumeUp,
            VirtualKeyCode.MediaNextTrack,
            VirtualKeyCode.MediaPrevTrack,
            VirtualKeyCode.MediaStop,
            VirtualKeyCode.MediaPlayPause,
        };
    }

    private static void Add(VirtualKeyCode key, string canonical, params string[] aliases)
    {
        ByKey[key] = canonical;
        CanonicalList.Add(canonical);
        ByName[canonical] = key;
        foreach (var alias in aliases)
        {
            ByName[alias] = key;
        }
    }

    /// <summary>全部规范键名（用于 UI 下拉框与 CLI 提示）。</summary>
    public static IReadOnlyList<string> CanonicalNames => CanonicalList;

    /// <summary>该键是否属于需要 KEYEVENTF_EXTENDEDKEY 的扩展键。</summary>
    public static bool IsExtendedKey(VirtualKeyCode key) => ExtendedKeys.Contains(key);

    /// <summary>按规范名或别名查找键码，忽略大小写与首尾空白。</summary>
    public static bool TryGetKey(string? name, out VirtualKeyCode key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return ByName.TryGetValue(name.Trim(), out key);
    }

    /// <summary>取指定键码的规范名；未知键码抛出异常。</summary>
    public static string GetCanonicalName(VirtualKeyCode key)
    {
        if (ByKey.TryGetValue(key, out var name))
        {
            return name;
        }

        throw new ArgumentOutOfRangeException(nameof(key), key, "不是受支持的虚拟键码。");
    }

    /// <summary>校验配置/UI/CLI 传入的键名是否合法。</summary>
    public static bool IsValidKeyName(string? name) => TryGetKey(name, out _);

    /// <summary>把别名规范化为统一键名；非法输入返回 false。</summary>
    public static bool TryNormalize(string? name, out string canonical)
    {
        canonical = string.Empty;
        if (!TryGetKey(name, out var key))
        {
            return false;
        }

        canonical = ByKey[key];
        return true;
    }
}

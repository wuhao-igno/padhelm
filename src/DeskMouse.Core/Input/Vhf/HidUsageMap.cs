using System.Collections.ObjectModel;

namespace DeskMouse.Core.Input.Vhf;

/// <summary>单个虚拟键到 USB HID Usage Page 0x07（Keyboard/Keypad）的映射结果。</summary>
public readonly record struct HidKeyMapping(byte ModifierBit, byte UsageId)
{
    /// <summary>该键是否为修饰键（只占用 Report Byte 1 的位掩码）。</summary>
    public bool IsModifier => ModifierBit != 0;

    /// <summary>该键是否通过标准 Boot 键盘报告（Report ID = 0x01）发送。</summary>
    public bool IsBootKeyboardKey => ModifierBit != 0 || UsageId != 0;
}

/// <summary>
/// <see cref="VirtualKeyCode"/> 与 USB HID Usage Page 0x07（Keyboard/Keypad）的映射目录。
/// <para>覆盖 <see cref="VirtualKeyCode"/> 全部 108 个枚举值：
/// 97 个键通过 VHF 键盘报告（Report ID = 0x01）注入；
/// 11 个仅属于 Consumer Page (0x0C) 的浏览器/媒体键显式标记为 <see cref="IsConsumerOnlyKey"/>，
/// 由 <see cref="CompositeInputInjector"/> 按键单独走 Win32 通道。</para>
/// </summary>
public static class HidUsageMap
{
    private static readonly ReadOnlyDictionary<VirtualKeyCode, HidKeyMapping> BootKeyMap;
    private static readonly HashSet<VirtualKeyCode> ConsumerOnlyKeys;

    static HidUsageMap()
    {
        var map = new Dictionary<VirtualKeyCode, HidKeyMapping>();

        // 8 个修饰键：精准区分左右 Control/Shift/Alt/Win（RightControl = 0x10）。
        map[VirtualKeyCode.LeftControl] = new HidKeyMapping(0x01, 0);
        map[VirtualKeyCode.LeftShift] = new HidKeyMapping(0x02, 0);
        map[VirtualKeyCode.LeftAlt] = new HidKeyMapping(0x04, 0);
        map[VirtualKeyCode.LeftWindows] = new HidKeyMapping(0x08, 0);
        map[VirtualKeyCode.RightControl] = new HidKeyMapping(0x10, 0);
        map[VirtualKeyCode.RightShift] = new HidKeyMapping(0x20, 0);
        map[VirtualKeyCode.RightAlt] = new HidKeyMapping(0x40, 0);
        map[VirtualKeyCode.RightWindows] = new HidKeyMapping(0x80, 0);

        // 字母 A~Z -> HID 0x04..0x1D
        for (var i = 0; i < 26; i++)
        {
            map[(VirtualKeyCode)((int)VirtualKeyCode.A + i)] = new HidKeyMapping(0, (byte)(0x04 + i));
        }

        // 数字 1~9 -> HID 0x1E..0x26，数字 0 -> HID 0x27
        for (var i = 1; i <= 9; i++)
        {
            map[(VirtualKeyCode)((int)VirtualKeyCode.Number0 + i)] = new HidKeyMapping(0, (byte)(0x1D + i));
        }
        map[VirtualKeyCode.Number0] = new HidKeyMapping(0, 0x27);

        // 常用控制与导航键
        map[VirtualKeyCode.Return] = new HidKeyMapping(0, 0x28);
        map[VirtualKeyCode.Escape] = new HidKeyMapping(0, 0x29);
        map[VirtualKeyCode.Backspace] = new HidKeyMapping(0, 0x2A);
        map[VirtualKeyCode.Tab] = new HidKeyMapping(0, 0x2B);
        map[VirtualKeyCode.Space] = new HidKeyMapping(0, 0x2C);

        // 标点键（US ANSI 布局）
        map[VirtualKeyCode.Minus] = new HidKeyMapping(0, 0x2D);
        map[VirtualKeyCode.Equals] = new HidKeyMapping(0, 0x2E);
        map[VirtualKeyCode.LeftBracket] = new HidKeyMapping(0, 0x2F);
        map[VirtualKeyCode.RightBracket] = new HidKeyMapping(0, 0x30);
        map[VirtualKeyCode.Backslash] = new HidKeyMapping(0, 0x31);
        map[VirtualKeyCode.Semicolon] = new HidKeyMapping(0, 0x33);
        map[VirtualKeyCode.Quote] = new HidKeyMapping(0, 0x34);
        map[VirtualKeyCode.Backquote] = new HidKeyMapping(0, 0x35);
        map[VirtualKeyCode.Comma] = new HidKeyMapping(0, 0x36);
        map[VirtualKeyCode.Period] = new HidKeyMapping(0, 0x37);
        map[VirtualKeyCode.Slash] = new HidKeyMapping(0, 0x38);
        map[VirtualKeyCode.CapsLock] = new HidKeyMapping(0, 0x39);

        // F1~F12 -> HID 0x3A..0x45
        for (var i = 0; i < 12; i++)
        {
            map[(VirtualKeyCode)((int)VirtualKeyCode.F1 + i)] = new HidKeyMapping(0, (byte)(0x3A + i));
        }

        map[VirtualKeyCode.PrintScreen] = new HidKeyMapping(0, 0x46);
        map[VirtualKeyCode.ScrollLock] = new HidKeyMapping(0, 0x47);
        map[VirtualKeyCode.Pause] = new HidKeyMapping(0, 0x48);
        map[VirtualKeyCode.Insert] = new HidKeyMapping(0, 0x49);
        map[VirtualKeyCode.Home] = new HidKeyMapping(0, 0x4A);
        map[VirtualKeyCode.PageUp] = new HidKeyMapping(0, 0x4B);
        map[VirtualKeyCode.Delete] = new HidKeyMapping(0, 0x4C);
        map[VirtualKeyCode.End] = new HidKeyMapping(0, 0x4D);
        map[VirtualKeyCode.PageDown] = new HidKeyMapping(0, 0x4E);
        map[VirtualKeyCode.Right] = new HidKeyMapping(0, 0x4F);
        map[VirtualKeyCode.Left] = new HidKeyMapping(0, 0x50);
        map[VirtualKeyCode.Down] = new HidKeyMapping(0, 0x51);
        map[VirtualKeyCode.Up] = new HidKeyMapping(0, 0x52);

        // 小键盘区
        map[VirtualKeyCode.NumLock] = new HidKeyMapping(0, 0x53);
        map[VirtualKeyCode.NumpadDivide] = new HidKeyMapping(0, 0x54);
        map[VirtualKeyCode.NumpadMultiply] = new HidKeyMapping(0, 0x55);
        map[VirtualKeyCode.NumpadSubtract] = new HidKeyMapping(0, 0x56);
        map[VirtualKeyCode.NumpadAdd] = new HidKeyMapping(0, 0x57);
        for (var i = 1; i <= 9; i++)
        {
            map[(VirtualKeyCode)((int)VirtualKeyCode.Numpad0 + i)] = new HidKeyMapping(0, (byte)(0x58 + i));
        }
        map[VirtualKeyCode.Numpad0] = new HidKeyMapping(0, 0x62);
        map[VirtualKeyCode.NumpadDecimal] = new HidKeyMapping(0, 0x63);
        map[VirtualKeyCode.Apps] = new HidKeyMapping(0, 0x65);

        // F13~F24 -> HID 0x68..0x73
        for (var i = 0; i < 12; i++)
        {
            map[(VirtualKeyCode)((int)VirtualKeyCode.F13 + i)] = new HidKeyMapping(0, (byte)(0x68 + i));
        }

        // 键盘页音量键（USB HID Usage Page 0x07: Mute=0x7F, VolumeUp=0x80, VolumeDown=0x81）与小键盘分隔符
        map[VirtualKeyCode.VolumeMute] = new HidKeyMapping(0, 0x7F);
        map[VirtualKeyCode.VolumeUp] = new HidKeyMapping(0, 0x80);
        map[VirtualKeyCode.VolumeDown] = new HidKeyMapping(0, 0x81);
        map[VirtualKeyCode.NumpadSeparator] = new HidKeyMapping(0, 0x85);

        BootKeyMap = new ReadOnlyDictionary<VirtualKeyCode, HidKeyMapping>(map);

        ConsumerOnlyKeys = new HashSet<VirtualKeyCode>
        {
            VirtualKeyCode.BrowserBack,
            VirtualKeyCode.BrowserForward,
            VirtualKeyCode.BrowserRefresh,
            VirtualKeyCode.BrowserStop,
            VirtualKeyCode.BrowserSearch,
            VirtualKeyCode.BrowserFavorites,
            VirtualKeyCode.BrowserHome,
            VirtualKeyCode.MediaNextTrack,
            VirtualKeyCode.MediaPrevTrack,
            VirtualKeyCode.MediaStop,
            VirtualKeyCode.MediaPlayPause,
        };
    }

    /// <summary>全部支持通过 Boot 键盘报告（Report ID = 0x01）发送的映射表。</summary>
    public static IReadOnlyDictionary<VirtualKeyCode, HidKeyMapping> AllBootMappings => BootKeyMap;

    /// <summary>尝试把虚拟键映射为 HID 键盘修饰位或 Usage ID。</summary>
    public static bool TryMap(VirtualKeyCode key, out HidKeyMapping mapping)
    {
        return BootKeyMap.TryGetValue(key, out mapping);
    }

    /// <summary>该虚拟键是否属于必须走 Consumer Page / Win32 的浏览器与媒体控制键。</summary>
    public static bool IsConsumerOnlyKey(VirtualKeyCode key) => ConsumerOnlyKeys.Contains(key);

    /// <summary>该枚举值是否在已知覆盖范围内（Boot 键盘或 Consumer-only）。</summary>
    public static bool IsKnownKey(VirtualKeyCode key) => BootKeyMap.ContainsKey(key) || ConsumerOnlyKeys.Contains(key);
}

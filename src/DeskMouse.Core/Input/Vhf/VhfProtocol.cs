using System.Buffers.Binary;

namespace DeskMouse.Core.Input.Vhf;

/// <summary>
/// DeskMouse VHF 驱动版本握手响应（与 native/DeskMouse.VhfHid/DeskMouseVhfHid.h 中的
/// <c>DESKMOUSE_VHF_VERSION_INFO</c> 字节级一致，共 16 字节）。
/// </summary>
public readonly record struct VhfVersionInfo(
    uint StructSize,
    uint ProtocolVersion,
    ushort DriverMajor,
    ushort DriverMinor,
    ushort DriverPatch,
    ushort Reserved)
{
    /// <summary>格式化的驱动版本号（例如 1.3.0）。</summary>
    public string VersionText => $"{DriverMajor}.{DriverMinor}.{DriverPatch}";

    /// <summary>从 16 字节小端缓冲区解析版本响应。</summary>
    public static bool TryParse(ReadOnlySpan<byte> buffer, out VhfVersionInfo info)
    {
        if (buffer.Length < VhfProtocol.VersionInfoSize)
        {
            info = default;
            return false;
        }

        info = new VhfVersionInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..4]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..8]),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[8..10]),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[10..12]),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[12..14]),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer[14..16]));
        return info.StructSize >= VhfProtocol.VersionInfoSize;
    }
}

/// <summary>
/// DeskMouse.VhfHid 驱动的公开协议常数、IOCTL 码与 HID 报告帧打包器。
/// 必须与 <c>native/DeskMouse.VhfHid/DeskMouseVhfHid.h</c> 严格一致。
/// </summary>
public static class VhfProtocol
{
    /// <summary>设备接口 GUID（SetupAPI 按此 GUID 枚举控制句柄）。</summary>
    public static readonly Guid DeviceInterfaceGuid = new("7a4d8b92-3e1f-4c6a-9d52-8b1e4f7c2a10");

    /// <summary>Root-enumerated 虚拟设备的硬件 ID。</summary>
    public const string HardwareId = @"ROOT\DESKMOUSE_VHF_HID";

    /// <summary>严格 SDDL（仅 SYSTEM 与 Administrators 可打开控制接口）。</summary>
    public const string RequiredSddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)";

    /// <summary>协议版本号。</summary>
    public const uint ProtocolVersion = 1;

    /// <summary>版本握手结构体字节数。</summary>
    public const int VersionInfoSize = 16;

    /// <summary>TLC 1 键盘报告 ID。</summary>
    public const byte ReportIdKeyboard = 0x01;

    /// <summary>TLC 2 鼠标报告 ID。</summary>
    public const byte ReportIdMouse = 0x02;

    /// <summary>键盘报告固定字节数（1 字节 Report ID + 1 字节修饰位 + 1 字节保留 + 6 字节键码）。</summary>
    public const int KeyboardReportSize = 9;

    /// <summary>鼠标报告固定字节数（1 字节 Report ID + 1 字节按键 + 2 字节 X + 2 字节 Y + 1 字节 VWheel + 1 字节 HWheel）。</summary>
    public const int MouseReportSize = 8;

    /// <summary>最多同时按住的普通键数量（6KRO）。</summary>
    public const int MaxKeyboardKeys = 6;

    /// <summary>相对鼠标单帧位移上限（避免高速滑行溢出）。</summary>
    public const int MaxMouseDelta = 32767;

    /// <summary>滚轮单帧刻度上限（HID int8 范围）。</summary>
    public const int MaxWheelDelta = 127;

    /// <summary>IOCTL_DESKMOUSE_VHF_GET_VERSION = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS)。</summary>
    public const uint IoctlGetVersion = 0x00226004u;

    /// <summary>IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)。</summary>
    public const uint IoctlSubmitKeyboard = 0x0022A008u;

    /// <summary>IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)。</summary>
    public const uint IoctlSubmitMouse = 0x0022A00Cu;

    /// <summary>IOCTL_DESKMOUSE_VHF_RELEASE_ALL = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_WRITE_ACCESS)。</summary>
    public const uint IoctlReleaseAll = 0x0022A010u;

    /// <summary>把 <see cref="MouseButtonKind"/> 转换为 TLC 2 的按键位掩码。</summary>
    public static byte GetMouseButtonMask(MouseButtonKind button)
    {
        return button switch
        {
            MouseButtonKind.Left => 0x01,
            MouseButtonKind.Right => 0x02,
            MouseButtonKind.Middle => 0x04,
            _ => throw new ArgumentOutOfRangeException(nameof(button), button, "不支持的鼠标按键。"),
        };
    }

    /// <summary>构造 9 字节键盘输入报告（写入 <paramref name="destination"/>）。</summary>
    public static void BuildKeyboardReport(
        byte modifiers,
        ReadOnlySpan<byte> keyCodes,
        Span<byte> destination)
    {
        if (destination.Length < KeyboardReportSize)
        {
            throw new ArgumentException($"目标缓冲区长度至少需要 {KeyboardReportSize} 字节。", nameof(destination));
        }

        destination[0] = ReportIdKeyboard;
        destination[1] = modifiers;
        destination[2] = 0x00;
        destination.Slice(3, MaxKeyboardKeys).Clear();

        var copyCount = Math.Min(keyCodes.Length, MaxKeyboardKeys);
        keyCodes[..copyCount].CopyTo(destination.Slice(3, copyCount));
    }

    /// <summary>构造新的 9 字节键盘输入报告。</summary>
    public static byte[] BuildKeyboardReport(byte modifiers, ReadOnlySpan<byte> keyCodes)
    {
        var report = new byte[KeyboardReportSize];
        BuildKeyboardReport(modifiers, keyCodes, report);
        return report;
    }

    /// <summary>
    /// 构造 8 字节相对鼠标 + 2D 滚轮输入报告（写入 <paramref name="destination"/>）。
    /// X/Y 钳位到 [-32767, 32767] 小端 int16；滚轮钳位到 [-127, 127] int8。
    /// </summary>
    public static void BuildMouseReport(
        byte buttons,
        int deltaX,
        int deltaY,
        int verticalWheel,
        int horizontalWheel,
        Span<byte> destination)
    {
        if (destination.Length < MouseReportSize)
        {
            throw new ArgumentException($"目标缓冲区长度至少需要 {MouseReportSize} 字节。", nameof(destination));
        }

        var clampedX = (short)Math.Clamp(deltaX, -MaxMouseDelta, MaxMouseDelta);
        var clampedY = (short)Math.Clamp(deltaY, -MaxMouseDelta, MaxMouseDelta);
        var clampedVWheel = (sbyte)Math.Clamp(verticalWheel, -MaxWheelDelta, MaxWheelDelta);
        var clampedHWheel = (sbyte)Math.Clamp(horizontalWheel, -MaxWheelDelta, MaxWheelDelta);

        destination[0] = ReportIdMouse;
        destination[1] = (byte)(buttons & 0x1F);
        BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(2, 2), clampedX);
        BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(4, 2), clampedY);
        destination[6] = unchecked((byte)clampedVWheel);
        destination[7] = unchecked((byte)clampedHWheel);
    }

    /// <summary>构造新的 8 字节相对鼠标 + 2D 滚轮输入报告。</summary>
    public static byte[] BuildMouseReport(
        byte buttons,
        int deltaX,
        int deltaY,
        int verticalWheel,
        int horizontalWheel)
    {
        var report = new byte[MouseReportSize];
        BuildMouseReport(buttons, deltaX, deltaY, verticalWheel, horizontalWheel, report);
        return report;
    }
}

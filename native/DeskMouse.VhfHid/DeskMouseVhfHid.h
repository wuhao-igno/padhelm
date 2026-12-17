/*++

模块名称:
    DeskMouseVhfHid.h

摘要:
    DeskMouse 复合虚拟 HID 驱动（UMDF 2.x + VHF）公开协议头文件。
    定义设备接口 GUID、METHOD_BUFFERED 控制码（IOCTL）、版本结构以及
    键盘（Report ID = 0x01）与相对鼠标 + 2D 滚轮（Report ID = 0x02）的报告结构。

    注意：本头文件中的 GUID、IOCTL 编号、结构体大小与字段偏移必须与
    C# 侧 DeskMouse.Core/Input/Vhf/VhfProtocol.cs 保持字节级完全一致。

--*/

#pragma once

#include <initguid.h>

#ifdef __cplusplus
extern "C" {
#endif

//
// 驱动设备接口 GUID（SetupAPI 按此 GUID 枚举控制句柄）
// {7A4D8B92-3E1F-4C6A-9D52-8B1E4F7C2A10}
//
DEFINE_GUID(
    GUID_DEVINTERFACE_DESKMOUSE_VHFHID,
    0x7a4d8b92, 0x3e1f, 0x4c6a, 0x9d, 0x52, 0x8b, 0x1e, 0x4f, 0x7c, 0x2a, 0x10);

//
// Root-enumerated 硬件 ID 与设备安全描述符（仅 SYSTEM 与 Administrators 可打开）
//
#define DESKMOUSE_VHF_HARDWARE_ID           L"ROOT\\DESKMOUSE_VHF_HID"
#define DESKMOUSE_VHF_SDDL                  L"D:P(A;;GA;;;SY)(A;;GA;;;BA)"

//
// 虚拟 HID 设备标识（避开 Valve VID 0x28DE，避免 Steam 误认为物理手柄）
//
#define DESKMOUSE_VHF_VENDOR_ID             ((USHORT)0x1209)
#define DESKMOUSE_VHF_PRODUCT_ID            ((USHORT)0x444D)
#define DESKMOUSE_VHF_VERSION_NUMBER        ((USHORT)0x0103)

//
// 协议与驱动版本号
//
#define DESKMOUSE_VHF_PROTOCOL_VERSION      ((UINT32)1)
#define DESKMOUSE_VHF_DRIVER_MAJOR          ((UINT16)1)
#define DESKMOUSE_VHF_DRIVER_MINOR          ((UINT16)3)
#define DESKMOUSE_VHF_DRIVER_PATCH          ((UINT16)0)

//
// HID Report ID 与固定报告字节长度（均含 1 字节 Report ID）
//
#define DESKMOUSE_REPORT_ID_KEYBOARD        ((UINT8)0x01)
#define DESKMOUSE_REPORT_ID_MOUSE           ((UINT8)0x02)
#define DESKMOUSE_KEYBOARD_REPORT_SIZE      9u
#define DESKMOUSE_MOUSE_REPORT_SIZE         8u

//
// 键盘修饰键位掩码（与 HID Usage Page 0x07 0xE0..0xE7 一一对应）
//
#define DESKMOUSE_MOD_LEFT_CTRL             ((UINT8)0x01)
#define DESKMOUSE_MOD_LEFT_SHIFT            ((UINT8)0x02)
#define DESKMOUSE_MOD_LEFT_ALT              ((UINT8)0x04)
#define DESKMOUSE_MOD_LEFT_GUI              ((UINT8)0x08)
#define DESKMOUSE_MOD_RIGHT_CTRL            ((UINT8)0x10)
#define DESKMOUSE_MOD_RIGHT_SHIFT           ((UINT8)0x20)
#define DESKMOUSE_MOD_RIGHT_ALT             ((UINT8)0x40)
#define DESKMOUSE_MOD_RIGHT_GUI             ((UINT8)0x80)

//
// 鼠标按键位掩码（与 HID Usage Page 0x09 Button 1..5 对应）
//
#define DESKMOUSE_MOUSE_BTN_LEFT            ((UINT8)0x01)
#define DESKMOUSE_MOUSE_BTN_RIGHT           ((UINT8)0x02)
#define DESKMOUSE_MOUSE_BTN_MIDDLE          ((UINT8)0x04)
#define DESKMOUSE_MOUSE_BTN_X1              ((UINT8)0x08)
#define DESKMOUSE_MOUSE_BTN_X2              ((UINT8)0x10)

//
// METHOD_BUFFERED 控制码（IOCTL）
//
// IOCTL_DESKMOUSE_VHF_GET_VERSION     = 0x00226004 (FILE_READ_ACCESS)
// IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD = 0x0022A008 (FILE_WRITE_ACCESS)
// IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE    = 0x0022A00C (FILE_WRITE_ACCESS)
// IOCTL_DESKMOUSE_VHF_RELEASE_ALL     = 0x0022A010 (FILE_WRITE_ACCESS)
//
#define IOCTL_DESKMOUSE_VHF_GET_VERSION \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_READ_ACCESS)

#define IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)

#define IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)

#define IOCTL_DESKMOUSE_VHF_RELEASE_ALL \
    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_WRITE_ACCESS)

#pragma pack(push, 1)

//
// 版本握手响应结构（16 字节）
//
typedef struct _DESKMOUSE_VHF_VERSION_INFO {
    UINT32 StructSize;       // 固定为 sizeof(DESKMOUSE_VHF_VERSION_INFO) = 16
    UINT32 ProtocolVersion;  // 固定为 DESKMOUSE_VHF_PROTOCOL_VERSION (1)
    UINT16 DriverMajor;      // 主版本号 (1)
    UINT16 DriverMinor;      // 次版本号 (3)
    UINT16 DriverPatch;      // 修订号 (0)
    UINT16 Reserved;         // 保留填 0
} DESKMOUSE_VHF_VERSION_INFO, *PDESKMOUSE_VHF_VERSION_INFO;

//
// 键盘输入报告（共 9 字节：Report ID 0x01 + 8 字节 Boot 兼容载荷）
//
typedef struct _DESKMOUSE_VHF_KEYBOARD_REPORT {
    UINT8 ReportId;          // 必须为 0x01
    UINT8 Modifiers;         // 8 位修饰键位图（0x10 = RightControl）
    UINT8 Reserved;          // 保留字节，建议为 0x00
    UINT8 KeyCodes[6];       // 最多 6 键同时按下（Usage Page 0x07，0x00..0xE7）
} DESKMOUSE_VHF_KEYBOARD_REPORT, *PDESKMOUSE_VHF_KEYBOARD_REPORT;

//
// 相对鼠标 + 2D 滚轮输入报告（共 8 字节：Report ID 0x02 + 7 字节载荷）
//
typedef struct _DESKMOUSE_VHF_MOUSE_REPORT {
    UINT8 ReportId;          // 必须为 0x02
    UINT8 Buttons;           // 低 5 位按键（Left/Right/Middle/X1/X2），高 3 位填充 0
    INT16 DeltaX;            // 相对 X 位移（小端有符号，-32767..32767）
    INT16 DeltaY;            // 相对 Y 位移（小端有符号，-32767..32767）
    INT8  Wheel;             // 垂直滚轮（-127..127，正值向上）
    INT8  HWheel;            // 水平滚轮 / AC Pan（-127..127，正值向右）
} DESKMOUSE_VHF_MOUSE_REPORT, *PDESKMOUSE_VHF_MOUSE_REPORT;

#pragma pack(pop)

#ifdef C_ASSERT
C_ASSERT(sizeof(DESKMOUSE_VHF_VERSION_INFO) == 16);
C_ASSERT(sizeof(DESKMOUSE_VHF_KEYBOARD_REPORT) == DESKMOUSE_KEYBOARD_REPORT_SIZE);
C_ASSERT(sizeof(DESKMOUSE_VHF_MOUSE_REPORT) == DESKMOUSE_MOUSE_REPORT_SIZE);
#endif

#ifdef __cplusplus
}
#endif

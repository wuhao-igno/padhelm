/*++

模块名称:
    DeskMouseVhfHid.c

摘要:
    DeskMouse 复合虚拟 HID 驱动（UMDF 2.x + VHF）。
    向 Windows Virtual HID Framework (Vhf.sys) 注册一个包含两个 Top-Level Collection (TLC)
    的复合虚拟 HID 设备：
      - TLC 1 (Report ID = 0x01): 标准 Boot 兼容键盘（8 字节载荷 + 1 字节 Report ID = 9 字节）
      - TLC 2 (Report ID = 0x02): 相对鼠标 + 2D 滚轮（7 字节载荷 + 1 字节 Report ID = 8 字节）

    安全与防粘键保障：
      1. 设备接口启用严格 SDDL（D:P(A;;GA;;;SY)(A;;GA;;;BA)），仅 SYSTEM 与 Administrators 可打开；
      2. 所有 IOCTL 均为 METHOD_BUFFERED 并严格校验输入/输出长度及 Report ID；
      3. 在 EvtFileCleanup、EvtFileClose 与 EvtDeviceD0Exit 中自动发送全零键盘与全零鼠标按键报告，
         确保客户端被强杀或电源切换时 0ms 释放所有按住的按键，绝不粘键。

--*/

#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS

#pragma warning(push, 3)
#pragma warning(disable: 4324)
#include <wdf.h>
#include <vhf.h>
#pragma warning(pop)

#include "DeskMouseVhfHid.h"

//
// 复合虚拟 HID 报告描述符：
//   - TLC 1 (Report ID = 0x01): Boot 兼容键盘（Input 8B + Output LEDs 1B）
//   - TLC 2 (Report ID = 0x02): 相对鼠标 + 2D 滚轮（Input 7B: Buttons + X/Y int16 + VWheel int8 + HWheel int8）
//
static const UCHAR g_DeskMouseReportDescriptor[] = {
    // =========================================================================
    // TLC 1 (Report ID = 0x01): 标准键盘（Boot-compatible Keyboard）
    // =========================================================================
    0x05, 0x01,       // Usage Page (Generic Desktop)
    0x09, 0x06,       // Usage (Keyboard)
    0xA1, 0x01,       // Collection (Application)
    0x85, DESKMOUSE_REPORT_ID_KEYBOARD, // Report ID (1)

    // Byte 1: 8-bit 修饰键位图 (Usage Page 0x07, Usage 0xE0..0xE7, 其中 0x10 = RightControl)
    0x05, 0x07,       //   Usage Page (Keyboard/Keypad)
    0x19, 0xE0,       //   Usage Minimum (Keyboard LeftControl)
    0x29, 0xE7,       //   Usage Maximum (Keyboard Right GUI)
    0x15, 0x00,       //   Logical Minimum (0)
    0x25, 0x01,       //   Logical Maximum (1)
    0x75, 0x01,       //   Report Size (1)
    0x95, 0x08,       //   Report Count (8)
    0x81, 0x02,       //   Input (Data, Variable, Absolute)

    // Byte 2: 保留字节 (0x00)
    0x95, 0x01,       //   Report Count (1)
    0x75, 0x08,       //   Report Size (8)
    0x81, 0x01,       //   Input (Constant)

    // Output Report (Report ID = 0x01): 1 字节 LEDs (Num/Caps/Scroll/Compose/Kana + 3-bit 填充)
    0x95, 0x05,       //   Report Count (5)
    0x75, 0x01,       //   Report Size (1)
    0x05, 0x08,       //   Usage Page (LEDs)
    0x19, 0x01,       //   Usage Minimum (Num Lock)
    0x29, 0x05,       //   Usage Maximum (Kana)
    0x91, 0x02,       //   Output (Data, Variable, Absolute)
    0x95, 0x01,       //   Report Count (1)
    0x75, 0x03,       //   Report Size (3)
    0x91, 0x01,       //   Output (Constant)

    // Byte 3..8: 6 字节按键数组 (Usage Page 0x07, Usage 0x00..0xE7)
    // 注意：0xE7 必须用 2 字节无符号编码（0x26/0x2A），否则单字节 0xE7 会被解释为负数 -25。
    0x95, 0x06,       //   Report Count (6)
    0x75, 0x08,       //   Report Size (8)
    0x15, 0x00,       //   Logical Minimum (0)
    0x26, 0xE7, 0x00, //   Logical Maximum (231 / 0x00E7)
    0x05, 0x07,       //   Usage Page (Keyboard/Keypad)
    0x19, 0x00,       //   Usage Minimum (0x00)
    0x2A, 0xE7, 0x00, //   Usage Maximum (0x00E7)
    0x81, 0x00,       //   Input (Data, Array, Absolute)
    0xC0,             // End Collection (Keyboard Application)

    // =========================================================================
    // TLC 2 (Report ID = 0x02): 相对鼠标 + 2D 滚轮（支持穿透 UAC 安全桌面）
    // =========================================================================
    0x05, 0x01,       // Usage Page (Generic Desktop)
    0x09, 0x02,       // Usage (Mouse)
    0xA1, 0x01,       // Collection (Application)
    0x85, DESKMOUSE_REPORT_ID_MOUSE, // Report ID (2)
    0x09, 0x01,       //   Usage (Pointer)
    0xA1, 0x00,       //   Collection (Physical)

    // Byte 1: 5-bit 鼠标按键 (Left/Right/Middle/X1/X2) + 3-bit 常量填充
    0x05, 0x09,       //     Usage Page (Button)
    0x19, 0x01,       //     Usage Minimum (Button 1)
    0x29, 0x05,       //     Usage Maximum (Button 5)
    0x15, 0x00,       //     Logical Minimum (0)
    0x25, 0x01,       //     Logical Maximum (1)
    0x95, 0x05,       //     Report Count (5)
    0x75, 0x01,       //     Report Size (1)
    0x81, 0x02,       //     Input (Data, Variable, Absolute)
    0x95, 0x01,       //     Report Count (1)
    0x75, 0x03,       //     Report Size (3)
    0x81, 0x01,       //     Input (Constant)

    // Byte 2..5: 相对 X / Y（int16 小端，Logical Min -32767, Max 32767，防止高速移动截断）
    0x05, 0x01,       //     Usage Page (Generic Desktop)
    0x09, 0x30,       //     Usage (X)
    0x09, 0x31,       //     Usage (Y)
    0x16, 0x01, 0x80, //     Logical Minimum (-32767)
    0x26, 0xFF, 0x7F, //     Logical Maximum (32767)
    0x75, 0x10,       //     Report Size (16)
    0x95, 0x02,       //     Report Count (2)
    0x81, 0x06,       //     Input (Data, Variable, Relative)

    // Byte 6: 垂直滚轮 (Usage 0x38, int8, -127..127)
    0x09, 0x38,       //     Usage (Wheel)
    0x15, 0x81,       //     Logical Minimum (-127)
    0x25, 0x7F,       //     Logical Maximum (127)
    0x75, 0x08,       //     Report Size (8)
    0x95, 0x01,       //     Report Count (1)
    0x81, 0x06,       //     Input (Data, Variable, Relative)

    // Byte 7: 水平滚轮 / AC Pan (Usage Page 0x0C, Usage 0x0238, int8, -127..127)
    0x05, 0x0C,       //     Usage Page (Consumer)
    0x0A, 0x38, 0x02, //     Usage (AC Pan)
    0x15, 0x81,       //     Logical Minimum (-127)
    0x25, 0x7F,       //     Logical Maximum (127)
    0x75, 0x08,       //     Report Size (8)
    0x95, 0x01,       //     Report Count (1)
    0x81, 0x06,       //     Input (Data, Variable, Relative)

    0xC0,             //   End Collection (Physical)
    0xC0              // End Collection (Mouse Application)
};

//
// 设备上下文结构
//
typedef struct _DESKMOUSE_DEVICE_CONTEXT {
    WDFDEVICE    Device;
    WDFWAITLOCK  VhfLock;
    WDFIOTARGET  VhfIoTarget;
    VHFHANDLE    VhfHandle;
    BOOLEAN      VhfStarted;
} DESKMOUSE_DEVICE_CONTEXT, *PDESKMOUSE_DEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DESKMOUSE_DEVICE_CONTEXT, DeskMouseGetDeviceContext)

//
// 前向声明
//
DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD DeskMouseEvtDeviceAdd;
EVT_WDF_DEVICE_PREPARE_HARDWARE DeskMouseEvtPrepareHardware;
EVT_WDF_DEVICE_RELEASE_HARDWARE DeskMouseEvtReleaseHardware;
EVT_WDF_DEVICE_D0_ENTRY DeskMouseEvtD0Entry;
EVT_WDF_DEVICE_D0_EXIT DeskMouseEvtD0Exit;
EVT_WDF_FILE_CLEANUP DeskMouseEvtFileCleanup;
EVT_WDF_FILE_CLOSE DeskMouseEvtFileClose;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL DeskMouseEvtIoDeviceControl;
EVT_VHF_ASYNC_OPERATION DeskMouseEvtVhfWriteReport;

static NTSTATUS DeskMouseSubmitPacket(
    _In_ PDESKMOUSE_DEVICE_CONTEXT Context,
    _In_reads_bytes_(ReportLength) const UCHAR* ReportBuffer,
    _In_ ULONG ReportLength,
    _In_ UCHAR ReportId
    );

static NTSTATUS DeskMouseSubmitReleaseAll(
    _In_ PDESKMOUSE_DEVICE_CONTEXT Context
    );

//
// 驱动入口：创建 WDFDRIVER 对象并注册 EvtDriverDeviceAdd
//
NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath
    )
{
    WDF_DRIVER_CONFIG config;

    WDF_DRIVER_CONFIG_INIT(&config, DeskMouseEvtDeviceAdd);
    return WdfDriverCreate(
        DriverObject,
        RegistryPath,
        WDF_NO_OBJECT_ATTRIBUTES,
        &config,
        WDF_NO_HANDLE);
}

//
// 设备添加：配置缓冲 I/O、严格 SDDL、生命周期/文件防粘键回调、设备接口与顺序 I/O 队列
//
NTSTATUS
DeskMouseEvtDeviceAdd(
    _In_ WDFDRIVER Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit
    )
{
    NTSTATUS status;
    WDF_OBJECT_ATTRIBUTES deviceAttributes;
    WDF_OBJECT_ATTRIBUTES lockAttributes;
    WDF_PNPPOWER_EVENT_CALLBACKS pnpCallbacks;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDFDEVICE device = NULL;
    PDESKMOUSE_DEVICE_CONTEXT context = NULL;

    UNREFERENCED_PARAMETER(Driver);

    // 全部 IOCTL 使用 METHOD_BUFFERED；设备安全描述符与 FILE_DEVICE_SECURE_OPEN 由 INF HW.AddReg 强制下发
    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);

    // 注册 PnP / 电源回调
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnpCallbacks);
    pnpCallbacks.EvtDevicePrepareHardware = DeskMouseEvtPrepareHardware;
    pnpCallbacks.EvtDeviceReleaseHardware = DeskMouseEvtReleaseHardware;
    pnpCallbacks.EvtDeviceD0Entry = DeskMouseEvtD0Entry;
    pnpCallbacks.EvtDeviceD0Exit = DeskMouseEvtD0Exit;
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnpCallbacks);

    // 注册文件句柄清理/关闭回调作为防粘键看门狗（含进程被 taskkill /F 强杀的场景）
    WDF_FILEOBJECT_CONFIG_INIT(
        &fileConfig,
        WDF_NO_EVENT_CALLBACK,
        DeskMouseEvtFileClose,
        DeskMouseEvtFileCleanup);
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, WDF_NO_OBJECT_ATTRIBUTES);

    // 创建 WDFDEVICE 与设备上下文
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, DESKMOUSE_DEVICE_CONTEXT);
    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    context = DeskMouseGetDeviceContext(device);
    RtlZeroMemory(context, sizeof(*context));
    context->Device = device;

    // 创建用于保护 VHF 句柄与状态同步的等待锁
    WDF_OBJECT_ATTRIBUTES_INIT(&lockAttributes);
    lockAttributes.ParentObject = device;
    status = WdfWaitLockCreate(&lockAttributes, &context->VhfLock);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    // 暴露给 SetupAPI 发现的设备接口
    status = WdfDeviceCreateDeviceInterface(
        device,
        &GUID_DEVINTERFACE_DESKMOUSE_VHFHID,
        NULL);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    // 创建默认顺序队列，确保键盘/鼠标报告与释放请求按到达顺序严格保序下发
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.EvtIoDeviceControl = DeskMouseEvtIoDeviceControl;

    status = WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    return STATUS_SUCCESS;
}

//
// 准备硬件：打开本地底层 FileHandle（Vhf.sys 在下层过滤），创建并启动虚拟 HID 设备
//
NTSTATUS
DeskMouseEvtPrepareHardware(
    _In_ WDFDEVICE Device,
    _In_ WDFCMRESLIST ResourcesRaw,
    _In_ WDFCMRESLIST ResourcesTranslated
    )
{
    NTSTATUS status;
    PDESKMOUSE_DEVICE_CONTEXT context = DeskMouseGetDeviceContext(Device);
    WDF_IO_TARGET_OPEN_PARAMS openParams;
    HANDLE fileHandle = NULL;
    VHF_CONFIG vhfConfig;
    VHFHANDLE vhfHandle = NULL;
    WDFIOTARGET ioTarget = NULL;

    UNREFERENCED_PARAMETER(ResourcesRaw);
    UNREFERENCED_PARAMETER(ResourcesTranslated);

    // 1. 创建并按本地文件方式打开下层 I/O 目标以取得 UMDF 有效的 FileHandle
    status = WdfIoTargetCreate(Device, WDF_NO_OBJECT_ATTRIBUTES, &ioTarget);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WDF_IO_TARGET_OPEN_PARAMS_INIT_OPEN_BY_FILE(&openParams, NULL);
    status = WdfIoTargetOpen(ioTarget, &openParams);
    if (!NT_SUCCESS(status)) {
        WdfObjectDelete(ioTarget);
        return status;
    }

    fileHandle = WdfIoTargetWdmGetTargetFileHandle(ioTarget);
    if (fileHandle == NULL || fileHandle == INVALID_HANDLE_VALUE) {
        WdfIoTargetClose(ioTarget);
        WdfObjectDelete(ioTarget);
        return STATUS_INVALID_HANDLE;
    }

    // 2. 配置并创建 VHF 复合虚拟 HID 设备
    VHF_CONFIG_INIT(
        &vhfConfig,
        fileHandle,
        (USHORT)sizeof(g_DeskMouseReportDescriptor),
        (PUCHAR)g_DeskMouseReportDescriptor);

    vhfConfig.VhfClientContext = context;
    vhfConfig.VendorID = DESKMOUSE_VHF_VENDOR_ID;
    vhfConfig.ProductID = DESKMOUSE_VHF_PRODUCT_ID;
    vhfConfig.VersionNumber = DESKMOUSE_VHF_VERSION_NUMBER;
    vhfConfig.EvtVhfAsyncOperationWriteReport = DeskMouseEvtVhfWriteReport;

    status = VhfCreate(&vhfConfig, &vhfHandle);
    if (!NT_SUCCESS(status)) {
        WdfIoTargetClose(ioTarget);
        WdfObjectDelete(ioTarget);
        return status;
    }

    status = VhfStart(vhfHandle);
    if (!NT_SUCCESS(status)) {
        VhfDelete(vhfHandle, TRUE);
        WdfIoTargetClose(ioTarget);
        WdfObjectDelete(ioTarget);
        return status;
    }

    WdfWaitLockAcquire(context->VhfLock, NULL);
    context->VhfIoTarget = ioTarget;
    context->VhfHandle = vhfHandle;
    context->VhfStarted = TRUE;
    WdfWaitLockRelease(context->VhfLock);

    return STATUS_SUCCESS;
}

//
// 释放硬件：先归零所有按键，再同步删除 VHF 设备并关闭底层目标
//
NTSTATUS
DeskMouseEvtReleaseHardware(
    _In_ WDFDEVICE Device,
    _In_ WDFCMRESLIST ResourcesTranslated
    )
{
    PDESKMOUSE_DEVICE_CONTEXT context = DeskMouseGetDeviceContext(Device);
    VHFHANDLE vhfHandle = NULL;
    WDFIOTARGET ioTarget = NULL;

    UNREFERENCED_PARAMETER(ResourcesTranslated);

    // 尽力释放所有按住的键盘与鼠标键
    (void)DeskMouseSubmitReleaseAll(context);

    WdfWaitLockAcquire(context->VhfLock, NULL);
    vhfHandle = context->VhfHandle;
    ioTarget = context->VhfIoTarget;
    context->VhfHandle = NULL;
    context->VhfIoTarget = NULL;
    context->VhfStarted = FALSE;
    WdfWaitLockRelease(context->VhfLock);

    // Wait=TRUE 必须在锁外执行，避免与异步回调死锁
    if (vhfHandle != NULL) {
        VhfDelete(vhfHandle, TRUE);
    }

    if (ioTarget != NULL) {
        WdfIoTargetClose(ioTarget);
        WdfObjectDelete(ioTarget);
    }

    return STATUS_SUCCESS;
}

NTSTATUS
DeskMouseEvtD0Entry(
    _In_ WDFDEVICE Device,
    _In_ WDF_POWER_DEVICE_STATE PreviousState
    )
{
    UNREFERENCED_PARAMETER(PreviousState);

    // 从低功耗恢复时确保设备处于干净的零状态
    (void)DeskMouseSubmitReleaseAll(DeskMouseGetDeviceContext(Device));
    return STATUS_SUCCESS;
}

NTSTATUS
DeskMouseEvtD0Exit(
    _In_ WDFDEVICE Device,
    _In_ WDF_POWER_DEVICE_STATE TargetState
    )
{
    UNREFERENCED_PARAMETER(TargetState);

    // 休眠或停用前强制释放所有按住的键，防止电源状态切换卡键
    (void)DeskMouseSubmitReleaseAll(DeskMouseGetDeviceContext(Device));
    return STATUS_SUCCESS;
}

//
// 防粘键看门狗：客户端句柄清理（含进程强杀）时立即向 VHF 发送全零报告
//
VOID
DeskMouseEvtFileCleanup(
    _In_ WDFFILEOBJECT FileObject
    )
{
    WDFDEVICE device = WdfFileObjectGetDevice(FileObject);
    if (device != NULL) {
        (void)DeskMouseSubmitReleaseAll(DeskMouseGetDeviceContext(device));
    }
}

//
// 防粘键看门狗：文件句柄最终关闭时再次兜底发送全零报告
//
VOID
DeskMouseEvtFileClose(
    _In_ WDFFILEOBJECT FileObject
    )
{
    WDFDEVICE device = WdfFileObjectGetDevice(FileObject);
    if (device != NULL) {
        (void)DeskMouseSubmitReleaseAll(DeskMouseGetDeviceContext(device));
    }
}

//
// 处理 OS 写向虚拟键盘的输出报告（如 NumLock / CapsLock / ScrollLock LED 状态）
//
VOID
DeskMouseEvtVhfWriteReport(
    _In_ PVOID VhfClientContext,
    _In_ VHFOPERATIONHANDLE VhfOperationHandle,
    _In_opt_ PVOID VhfOperationContext,
    _In_ PHID_XFER_PACKET HidTransferPacket
    )
{
    UNREFERENCED_PARAMETER(VhfClientContext);
    UNREFERENCED_PARAMETER(VhfOperationContext);
    UNREFERENCED_PARAMETER(HidTransferPacket);

    // 虚拟键盘无物理 LED 灯，直接以成功完成，确保 kbdhid 请求不阻塞
    VhfAsyncOperationComplete(VhfOperationHandle, STATUS_SUCCESS);
}

//
// 向 VHF 提交单份输入报告（内部复制缓冲区以确保栈内存作用域安全）
//
static NTSTATUS
DeskMouseSubmitPacket(
    _In_ PDESKMOUSE_DEVICE_CONTEXT Context,
    _In_reads_bytes_(ReportLength) const UCHAR* ReportBuffer,
    _In_ ULONG ReportLength,
    _In_ UCHAR ReportId
    )
{
    UCHAR localBuffer[DESKMOUSE_KEYBOARD_REPORT_SIZE];
    HID_XFER_PACKET packet;
    NTSTATUS status;

    if (ReportBuffer == NULL || ReportLength == 0 || ReportLength > sizeof(localBuffer)) {
        return STATUS_INVALID_PARAMETER;
    }

    RtlCopyMemory(localBuffer, ReportBuffer, ReportLength);

    packet.reportBuffer = localBuffer;
    packet.reportBufferLen = ReportLength;
    packet.reportId = ReportId;

    WdfWaitLockAcquire(Context->VhfLock, NULL);
    if (Context->VhfHandle == NULL || !Context->VhfStarted) {
        WdfWaitLockRelease(Context->VhfLock);
        return STATUS_DEVICE_NOT_READY;
    }

    status = VhfReadReportSubmit(Context->VhfHandle, &packet);
    WdfWaitLockRelease(Context->VhfLock);

    return status;
}

//
// 向 VHF 提交全零键盘报告与全零鼠标报告（清空所有按住的按键与鼠键）
//
static NTSTATUS
DeskMouseSubmitReleaseAll(
    _In_ PDESKMOUSE_DEVICE_CONTEXT Context
    )
{
    DESKMOUSE_VHF_KEYBOARD_REPORT zeroKeyboard;
    DESKMOUSE_VHF_MOUSE_REPORT zeroMouse;
    NTSTATUS kbdStatus;
    NTSTATUS mouseStatus;

    RtlZeroMemory(&zeroKeyboard, sizeof(zeroKeyboard));
    zeroKeyboard.ReportId = DESKMOUSE_REPORT_ID_KEYBOARD;

    RtlZeroMemory(&zeroMouse, sizeof(zeroMouse));
    zeroMouse.ReportId = DESKMOUSE_REPORT_ID_MOUSE;

    kbdStatus = DeskMouseSubmitPacket(
        Context,
        (const UCHAR*)&zeroKeyboard,
        sizeof(zeroKeyboard),
        DESKMOUSE_REPORT_ID_KEYBOARD);

    mouseStatus = DeskMouseSubmitPacket(
        Context,
        (const UCHAR*)&zeroMouse,
        sizeof(zeroMouse),
        DESKMOUSE_REPORT_ID_MOUSE);

    if (!NT_SUCCESS(kbdStatus)) {
        return kbdStatus;
    }

    return mouseStatus;
}

//
// 4 个 METHOD_BUFFERED IOCTL 分发处理
//
VOID
DeskMouseEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode
    )
{
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    size_t bytesReturned = 0;
    WDFDEVICE device = WdfIoQueueGetDevice(Queue);
    PDESKMOUSE_DEVICE_CONTEXT context = DeskMouseGetDeviceContext(device);

    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);

    switch (IoControlCode) {
    case IOCTL_DESKMOUSE_VHF_GET_VERSION:
    {
        PDESKMOUSE_VHF_VERSION_INFO versionInfo = NULL;
        size_t actualLength = 0;

        status = WdfRequestRetrieveOutputBuffer(
            Request,
            sizeof(DESKMOUSE_VHF_VERSION_INFO),
            (PVOID*)&versionInfo,
            &actualLength);
        if (!NT_SUCCESS(status)) {
            break;
        }

        if (actualLength < sizeof(DESKMOUSE_VHF_VERSION_INFO)) {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        RtlZeroMemory(versionInfo, sizeof(DESKMOUSE_VHF_VERSION_INFO));
        versionInfo->StructSize = sizeof(DESKMOUSE_VHF_VERSION_INFO);
        versionInfo->ProtocolVersion = DESKMOUSE_VHF_PROTOCOL_VERSION;
        versionInfo->DriverMajor = DESKMOUSE_VHF_DRIVER_MAJOR;
        versionInfo->DriverMinor = DESKMOUSE_VHF_DRIVER_MINOR;
        versionInfo->DriverPatch = DESKMOUSE_VHF_DRIVER_PATCH;
        versionInfo->Reserved = 0;

        bytesReturned = sizeof(DESKMOUSE_VHF_VERSION_INFO);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD:
    {
        PUCHAR reportBytes = NULL;
        size_t actualLength = 0;

        status = WdfRequestRetrieveInputBuffer(
            Request,
            DESKMOUSE_KEYBOARD_REPORT_SIZE,
            (PVOID*)&reportBytes,
            &actualLength);
        if (!NT_SUCCESS(status)) {
            break;
        }

        if (actualLength != DESKMOUSE_KEYBOARD_REPORT_SIZE ||
            reportBytes[0] != DESKMOUSE_REPORT_ID_KEYBOARD) {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        status = DeskMouseSubmitPacket(
            context,
            reportBytes,
            DESKMOUSE_KEYBOARD_REPORT_SIZE,
            DESKMOUSE_REPORT_ID_KEYBOARD);
        break;
    }

    case IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE:
    {
        PUCHAR reportBytes = NULL;
        size_t actualLength = 0;

        status = WdfRequestRetrieveInputBuffer(
            Request,
            DESKMOUSE_MOUSE_REPORT_SIZE,
            (PVOID*)&reportBytes,
            &actualLength);
        if (!NT_SUCCESS(status)) {
            break;
        }

        if (actualLength != DESKMOUSE_MOUSE_REPORT_SIZE ||
            reportBytes[0] != DESKMOUSE_REPORT_ID_MOUSE) {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        status = DeskMouseSubmitPacket(
            context,
            reportBytes,
            DESKMOUSE_MOUSE_REPORT_SIZE,
            DESKMOUSE_REPORT_ID_MOUSE);
        break;
    }

    case IOCTL_DESKMOUSE_VHF_RELEASE_ALL:
        status = DeskMouseSubmitReleaseAll(context);
        break;

    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    WdfRequestCompleteWithInformation(Request, status, bytesReturned);
}

//! DeskMouse VHF 复合虚拟 HID 驱动的 Windows IOCTL 客户端（SetupAPI + `CreateFileW` + `DeviceIoControl`）。
//! 与 `native/DeskMouse.VhfHid/DeskMouseVhfHid.h` 及 C# `VhfHidClient.cs` 保持字节级完全一致。

use desk_core::input::vhf::{
    VhfHidTransport, VhfVersionInfo, DEVICE_INTERFACE_GUID, IOCTL_GET_VERSION, IOCTL_RELEASE_ALL,
    IOCTL_SUBMIT_KEYBOARD, IOCTL_SUBMIT_MOUSE, KEYBOARD_REPORT_SIZE, MOUSE_REPORT_SIZE,
    PROTOCOL_VERSION, REPORT_ID_KEYBOARD, REPORT_ID_MOUSE, VERSION_INFO_SIZE,
};

#[cfg(windows)]
use std::ffi::c_void;

#[cfg(windows)]
use crate::win32_ffi::{
    self, CreateFileW, DeviceIoControl, GetLastError, OwnedHandle, DWORD, ERROR_ACCESS_DENIED,
    FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, GENERIC_READ, GENERIC_WRITE, GUID,
    OPEN_EXISTING,
};

/// 只读探测 VHF 驱动接口的结果（用于 `status` 诊断）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VhfInterfaceProbeResult {
    pub interface_present: bool,
    pub device_path: Option<String>,
    pub can_open_control: bool,
    pub access_denied: bool,
    pub version: Option<VhfVersionInfo>,
    pub error_message: Option<String>,
}

/// 基于 Win32 SetupAPI + `CreateFileW` + `DeviceIoControl` 的 VHF 虚拟 HID 驱动客户端。
pub struct WinVhfHidClient {
    #[cfg(windows)]
    handle: Option<OwnedHandle>,
    version: Option<VhfVersionInfo>,
    last_error: Option<String>,
    pending_fault: Option<String>,
}

impl Default for WinVhfHidClient {
    fn default() -> Self {
        Self::new()
    }
}

impl WinVhfHidClient {
    /// 创建一个尚未打开句柄的 VHF 客户端；实际连接将在 `try_ensure_connected` 时发生。
    pub fn new() -> Self {
        Self {
            #[cfg(windows)]
            handle: None,
            version: None,
            last_error: None,
            pending_fault: None,
        }
    }

    #[cfg(windows)]
    fn vhf_guid() -> GUID {
        GUID {
            data1: DEVICE_INTERFACE_GUID.data1,
            data2: DEVICE_INTERFACE_GUID.data2,
            data3: DEVICE_INTERFACE_GUID.data3,
            data4: DEVICE_INTERFACE_GUID.data4,
        }
    }

    #[cfg(windows)]
    fn send_input_ioctl(&mut self, ioctl_code: u32, input: &[u8], failure_prefix: &str) -> bool {
        let Some(handle) = self.handle.as_ref() else {
            self.last_error = Some(format!("{failure_prefix}：驱动控制句柄未打开。"));
            return false;
        };

        let mut returned: DWORD = 0;
        let in_ptr = if input.is_empty() {
            std::ptr::null()
        } else {
            input.as_ptr().cast::<c_void>()
        };
        let ok = unsafe {
            DeviceIoControl(
                handle.as_raw(),
                ioctl_code,
                in_ptr,
                input.len() as DWORD,
                std::ptr::null_mut(),
                0,
                &mut returned,
                std::ptr::null_mut(),
            )
        };

        if ok != 0 {
            return true;
        }

        let err = unsafe { GetLastError() };
        let reason = format!(
            "{failure_prefix}：{}（错误码 {err}）。",
            win32_ffi::format_win32_error(err)
        );
        self.last_error = Some(reason.clone());
        self.pending_fault = Some(reason);
        self.close_handle();
        false
    }

    fn close_handle(&mut self) {
        #[cfg(windows)]
        {
            self.handle = None;
        }
        self.version = None;
    }
}

impl Drop for WinVhfHidClient {
    fn drop(&mut self) {
        #[cfg(windows)]
        if let Some(handle) = self.handle.as_ref() {
            let mut returned: DWORD = 0;
            unsafe {
                let _ = DeviceIoControl(
                    handle.as_raw(),
                    IOCTL_RELEASE_ALL,
                    std::ptr::null(),
                    0,
                    std::ptr::null_mut(),
                    0,
                    &mut returned,
                    std::ptr::null_mut(),
                );
            }
        }
        self.close_handle();
    }
}

impl VhfHidTransport for WinVhfHidClient {
    fn is_connected(&self) -> bool {
        #[cfg(windows)]
        {
            self.handle.is_some()
        }
        #[cfg(not(windows))]
        {
            false
        }
    }

    fn driver_version(&self) -> Option<VhfVersionInfo> {
        self.version
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    fn take_fault(&mut self) -> Option<String> {
        self.pending_fault.take()
    }

    fn try_ensure_connected(&mut self) -> bool {
        #[cfg(windows)]
        {
            if self.handle.is_some() {
                return true;
            }

            let paths = match win32_ffi::enumerate_device_interface_paths(&Self::vhf_guid()) {
                Ok(paths) => paths,
                Err(err) => {
                    self.last_error = Some(err);
                    return false;
                }
            };

            if paths.is_empty() {
                self.last_error = Some("未检测到 DeskMouse VHF 虚拟 HID 驱动设备接口。".to_string());
                return false;
            }

            let mut last_open_error: Option<String> = None;
            for path in paths {
                let wide = win32_ffi::to_wide_null(&path);
                let raw = unsafe {
                    CreateFileW(
                        wide.as_ptr(),
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        std::ptr::null(),
                        OPEN_EXISTING,
                        FILE_ATTRIBUTE_NORMAL,
                        std::ptr::null_mut(),
                    )
                };

                let Some(handle) = OwnedHandle::from_raw(raw) else {
                    let err = unsafe { GetLastError() };
                    last_open_error = Some(if err == ERROR_ACCESS_DENIED {
                        "没有权限打开 DeskMouse VHF 控制接口（仅限管理员或 SYSTEM）。".to_string()
                    } else {
                        format!(
                            "打开 DeskMouse VHF 设备接口失败：{}（错误码 {err}）。",
                            win32_ffi::format_win32_error(err)
                        )
                    });
                    continue;
                };

                let version = match query_vhf_version(&handle) {
                    Ok(v) => v,
                    Err(err) => {
                        last_open_error = Some(err);
                        continue;
                    }
                };

                if version.protocol_version != PROTOCOL_VERSION {
                    last_open_error = Some(format!(
                        "DeskMouse VHF 驱动协议版本不匹配（期望 {PROTOCOL_VERSION}，实际 {}）。",
                        version.protocol_version
                    ));
                    continue;
                }

                self.handle = Some(handle);
                self.version = Some(version);
                self.last_error = None;
                self.pending_fault = None;
                return true;
            }

            self.last_error =
                Some(last_open_error.unwrap_or_else(|| "无法连接 DeskMouse VHF 虚拟 HID 驱动。".to_string()));
            false
        }

        #[cfg(not(windows))]
        {
            self.last_error = Some("VHF 虚拟 HID 驱动仅支持 Windows。".to_string());
            false
        }
    }

    fn submit_keyboard_report(&mut self, report: &[u8]) -> bool {
        if report.len() != KEYBOARD_REPORT_SIZE || report[0] != REPORT_ID_KEYBOARD {
            self.last_error = Some("键盘 HID 报告格式无效。".to_string());
            return false;
        }

        #[cfg(windows)]
        {
            self.send_input_ioctl(IOCTL_SUBMIT_KEYBOARD, report, "下发 VHF 键盘报告失败")
        }

        #[cfg(not(windows))]
        {
            false
        }
    }

    fn submit_mouse_report(&mut self, report: &[u8]) -> bool {
        if report.len() != MOUSE_REPORT_SIZE || report[0] != REPORT_ID_MOUSE {
            self.last_error = Some("鼠标 HID 报告格式无效。".to_string());
            return false;
        }

        #[cfg(windows)]
        {
            self.send_input_ioctl(IOCTL_SUBMIT_MOUSE, report, "下发 VHF 鼠标报告失败")
        }

        #[cfg(not(windows))]
        {
            false
        }
    }

    fn release_all(&mut self) -> bool {
        #[cfg(windows)]
        {
            self.send_input_ioctl(IOCTL_RELEASE_ALL, &[], "下发 VHF 全部释放指令失败")
        }

        #[cfg(not(windows))]
        {
            false
        }
    }

    fn disconnect(&mut self) {
        self.close_handle();
    }
}

/// 只读探测当前系统上的 DeskMouse VHF 驱动接口与版本握手状态（供 `status` 诊断命令使用）。
pub fn probe_vhf_interface() -> VhfInterfaceProbeResult {
    #[cfg(not(windows))]
    {
        return VhfInterfaceProbeResult {
            interface_present: false,
            device_path: None,
            can_open_control: false,
            access_denied: false,
            version: None,
            error_message: Some("仅支持 Windows。".to_string()),
        };
    }

    #[cfg(windows)]
    {
        let guid = WinVhfHidClient::vhf_guid();
        let paths = match win32_ffi::enumerate_device_interface_paths(&guid) {
            Ok(p) => p,
            Err(err) => {
                return VhfInterfaceProbeResult {
                    interface_present: false,
                    device_path: None,
                    can_open_control: false,
                    access_denied: false,
                    version: None,
                    error_message: Some(err),
                };
            }
        };

        let Some(first_path) = paths.into_iter().next() else {
            return VhfInterfaceProbeResult {
                interface_present: false,
                device_path: None,
                can_open_control: false,
                access_denied: false,
                version: None,
                error_message: Some("未检测到 DeskMouse VHF 设备接口。".to_string()),
            };
        };

        let wide = win32_ffi::to_wide_null(&first_path);
        let raw = unsafe {
            CreateFileW(
                wide.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                std::ptr::null_mut(),
            )
        };

        let Some(handle) = OwnedHandle::from_raw(raw) else {
            let err = unsafe { GetLastError() };
            let denied = err == ERROR_ACCESS_DENIED;
            let msg = if denied {
                "检测到 VHF 驱动设备接口，但当前进程无管理员/SYSTEM 权限打开控制句柄。".to_string()
            } else {
                format!(
                    "检测到 VHF 驱动设备接口，但打开失败：{}（错误码 {err}）。",
                    win32_ffi::format_win32_error(err)
                )
            };
            return VhfInterfaceProbeResult {
                interface_present: true,
                device_path: Some(first_path),
                can_open_control: false,
                access_denied: denied,
                version: None,
                error_message: Some(msg),
            };
        };

        match query_vhf_version(&handle) {
            Ok(version) => VhfInterfaceProbeResult {
                interface_present: true,
                device_path: Some(first_path),
                can_open_control: true,
                access_denied: false,
                version: Some(version),
                error_message: None,
            },
            Err(err) => VhfInterfaceProbeResult {
                interface_present: true,
                device_path: Some(first_path),
                can_open_control: false,
                access_denied: false,
                version: None,
                error_message: Some(err),
            },
        }
    }
}

#[cfg(windows)]
fn query_vhf_version(handle: &OwnedHandle) -> Result<VhfVersionInfo, String> {
    let mut out_buf = [0u8; VERSION_INFO_SIZE];
    let mut bytes_returned: DWORD = 0;

    let ok = unsafe {
        DeviceIoControl(
            handle.as_raw(),
            IOCTL_GET_VERSION,
            std::ptr::null(),
            0,
            out_buf.as_mut_ptr().cast::<c_void>(),
            VERSION_INFO_SIZE as DWORD,
            &mut bytes_returned,
            std::ptr::null_mut(),
        )
    };

    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!(
            "VHF 版本握手失败：{}（错误码 {err}）。",
            win32_ffi::format_win32_error(err)
        ));
    }

    let valid_len = (bytes_returned as usize).min(VERSION_INFO_SIZE);
    VhfVersionInfo::try_parse(&out_buf[..valid_len])
        .ok_or_else(|| format!("VHF 版本握手返回字节无效（返回 {bytes_returned} 字节）。"))
}

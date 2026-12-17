//! Win32 最小 FFI 绑定与 RAII 资源封装（仅在 Windows 下编译）。
//! 采用直接 `extern "system"` 声明以消除重型外部依赖，确保极速编译与最小二进制体积。

#![allow(non_snake_case, non_camel_case_types, dead_code)]

use std::ffi::{c_char, c_void, CStr, OsStr};
use std::os::windows::ffi::{OsStrExt, OsStringExt};
use std::path::Path;

pub type BOOL = i32;
pub type DWORD = u32;
pub type HANDLE = *mut c_void;
pub type HMODULE = *mut c_void;
pub type HWND = *mut c_void;
pub type HKEY = *mut c_void;
pub type HDEVINFO = *mut c_void;
pub type HRESULT = i32;
pub type LPARAM = isize;
pub type WPARAM = usize;

pub const INVALID_HANDLE_VALUE: HANDLE = (-1isize) as HANDLE;

pub const GENERIC_READ: DWORD = 0x8000_0000;
pub const GENERIC_WRITE: DWORD = 0x4000_0000;
pub const FILE_SHARE_READ: DWORD = 0x0000_0001;
pub const FILE_SHARE_WRITE: DWORD = 0x0000_0002;
pub const OPEN_EXISTING: DWORD = 3;
pub const FILE_ATTRIBUTE_NORMAL: DWORD = 0x0000_0080;

pub const ERROR_ACCESS_DENIED: DWORD = 5;
pub const ERROR_INSUFFICIENT_BUFFER: DWORD = 122;
pub const ERROR_NO_MORE_ITEMS: DWORD = 259;

pub const DIGCF_PRESENT: DWORD = 0x0000_0002;
pub const DIGCF_DEVICEINTERFACE: DWORD = 0x0000_0010;

pub const PROCESS_TERMINATE: DWORD = 0x0001;
pub const PROCESS_QUERY_LIMITED_INFORMATION: DWORD = 0x1000;
pub const SYNCHRONIZE: DWORD = 0x0010_0000;
pub const STILL_ACTIVE: DWORD = 259;
pub const WAIT_OBJECT_0: DWORD = 0;
pub const WAIT_TIMEOUT: DWORD = 258;
pub const INFINITE: DWORD = 0xFFFF_FFFF;

pub const TH32CS_SNAPPROCESS: DWORD = 0x0000_0002;

pub const TOKEN_QUERY: DWORD = 0x0008;
pub const TOKEN_ELEVATION_CLASS: u32 = 20;
pub const TOKEN_INTEGRITY_LEVEL_CLASS: u32 = 25;

pub const HKEY_CURRENT_USER: HKEY = 0x8000_0001u32 as usize as HKEY;
pub const KEY_READ: DWORD = 0x20019;
pub const REG_SZ: DWORD = 1;
pub const REG_EXPAND_SZ: DWORD = 2;
pub const REG_DWORD: DWORD = 4;
pub const REG_QWORD: DWORD = 11;

pub const INPUT_MOUSE: DWORD = 0;
pub const INPUT_KEYBOARD: DWORD = 1;
pub const KEYEVENTF_EXTENDEDKEY: DWORD = 0x0001;
pub const KEYEVENTF_KEYUP: DWORD = 0x0002;
pub const KEYEVENTF_SCANCODE: DWORD = 0x0008;

pub const MOUSEEVENTF_MOVE: DWORD = 0x0001;
pub const MOUSEEVENTF_LEFTDOWN: DWORD = 0x0002;
pub const MOUSEEVENTF_LEFTUP: DWORD = 0x0004;
pub const MOUSEEVENTF_RIGHTDOWN: DWORD = 0x0008;
pub const MOUSEEVENTF_RIGHTUP: DWORD = 0x0010;
pub const MOUSEEVENTF_MIDDLEDOWN: DWORD = 0x0020;
pub const MOUSEEVENTF_MIDDLEUP: DWORD = 0x0040;
pub const MOUSEEVENTF_WHEEL: DWORD = 0x0800;
pub const MOUSEEVENTF_HWHEEL: DWORD = 0x1000;

pub const WM_CLOSE: u32 = 0x0010;
pub const GW_OWNER: u32 = 4;

pub const COINIT_APARTMENTTHREADED: DWORD = 0x2;
pub const CLSCTX_INPROC_SERVER: DWORD = 0x1;
pub const CLSCTX_LOCAL_SERVER: DWORD = 0x4;

pub const CREATE_NO_WINDOW: DWORD = 0x0800_0000;

pub const CTRL_C_EVENT: DWORD = 0;
pub const CTRL_BREAK_EVENT: DWORD = 1;
pub const CTRL_CLOSE_EVENT: DWORD = 2;
pub const CTRL_LOGOFF_EVENT: DWORD = 5;
pub const CTRL_SHUTDOWN_EVENT: DWORD = 6;

#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct GUID {
    pub data1: u32,
    pub data2: u16,
    pub data3: u16,
    pub data4: [u8; 8],
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct SP_DEVICE_INTERFACE_DATA {
    pub cb_size: DWORD,
    pub interface_class_guid: GUID,
    pub flags: DWORD,
    pub reserved: usize,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct HIDD_ATTRIBUTES {
    pub size: DWORD,
    pub vendor_id: u16,
    pub product_id: u16,
    pub version_number: u16,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct HIDP_CAPS {
    pub usage: u16,
    pub usage_page: u16,
    pub input_report_byte_length: u16,
    pub output_report_byte_length: u16,
    pub feature_report_byte_length: u16,
    pub reserved: [u16; 17],
    pub number_link_collection_nodes: u16,
    pub number_input_button_caps: u16,
    pub number_input_value_caps: u16,
    pub number_input_data_indices: u16,
    pub number_output_button_caps: u16,
    pub number_output_value_caps: u16,
    pub number_output_data_indices: u16,
    pub number_feature_button_caps: u16,
    pub number_feature_value_caps: u16,
    pub number_feature_data_indices: u16,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct PROCESSENTRY32W {
    pub dw_size: DWORD,
    pub cnt_usage: DWORD,
    pub th32_process_id: DWORD,
    pub th32_default_heap_id: usize,
    pub th32_module_id: DWORD,
    pub cnt_threads: DWORD,
    pub th32_parent_process_id: DWORD,
    pub pc_pri_class_base: i32,
    pub dw_flags: DWORD,
    pub sz_exe_file: [u16; 260],
}

impl Default for PROCESSENTRY32W {
    fn default() -> Self {
        Self {
            dw_size: std::mem::size_of::<Self>() as DWORD,
            cnt_usage: 0,
            th32_process_id: 0,
            th32_default_heap_id: 0,
            th32_module_id: 0,
            cnt_threads: 0,
            th32_parent_process_id: 0,
            pc_pri_class_base: 0,
            dw_flags: 0,
            sz_exe_file: [0; 260],
        }
    }
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct TOKEN_ELEVATION {
    pub token_is_elevated: DWORD,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct MOUSEINPUT {
    pub dx: i32,
    pub dy: i32,
    pub mouse_data: DWORD,
    pub dw_flags: DWORD,
    pub time: DWORD,
    pub dw_extra_info: usize,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct KEYBDINPUT {
    pub w_vk: u16,
    pub w_scan: u16,
    pub dw_flags: DWORD,
    pub time: DWORD,
    pub dw_extra_info: usize,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub union INPUT_UNION {
    pub mi: MOUSEINPUT,
    pub ki: KEYBDINPUT,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct INPUT {
    pub r#type: DWORD,
    pub u: INPUT_UNION,
}

#[link(name = "kernel32")]
extern "system" {
    pub fn GetLastError() -> DWORD;
    pub fn CloseHandle(hObject: HANDLE) -> BOOL;
    pub fn CreateFileW(
        lpFileName: *const u16,
        dwDesiredAccess: DWORD,
        dwShareMode: DWORD,
        lpSecurityAttributes: *const c_void,
        dwCreationDisposition: DWORD,
        dwFlagsAndAttributes: DWORD,
        hTemplateFile: HANDLE,
    ) -> HANDLE;
    pub fn WriteFile(
        hFile: HANDLE,
        lpBuffer: *const u8,
        nNumberOfBytesToWrite: DWORD,
        lpNumberOfBytesWritten: *mut DWORD,
        lpOverlapped: *mut c_void,
    ) -> BOOL;
    pub fn DeviceIoControl(
        hDevice: HANDLE,
        dwIoControlCode: DWORD,
        lpInBuffer: *const c_void,
        nInBufferSize: DWORD,
        lpOutBuffer: *mut c_void,
        nOutBufferSize: DWORD,
        lpBytesReturned: *mut DWORD,
        lpOverlapped: *mut c_void,
    ) -> BOOL;
    pub fn LoadLibraryW(lpLibFileName: *const u16) -> HMODULE;
    pub fn FreeLibrary(hLibModule: HMODULE) -> BOOL;
    pub fn GetProcAddress(hModule: HMODULE, lpProcName: *const c_char) -> *mut c_void;
    pub fn OpenProcess(dwDesiredAccess: DWORD, bInheritHandle: BOOL, dwProcessId: DWORD) -> HANDLE;
    pub fn GetCurrentProcess() -> HANDLE;
    pub fn GetExitCodeProcess(hProcess: HANDLE, lpExitCode: *mut DWORD) -> BOOL;
    pub fn WaitForSingleObject(hHandle: HANDLE, dwMilliseconds: DWORD) -> DWORD;
    pub fn TerminateProcess(hProcess: HANDLE, uExitCode: u32) -> BOOL;
    pub fn CreateToolhelp32Snapshot(dwFlags: DWORD, th32ProcessID: DWORD) -> HANDLE;
    pub fn Process32FirstW(hSnapshot: HANDLE, lppe: *mut PROCESSENTRY32W) -> BOOL;
    pub fn Process32NextW(hSnapshot: HANDLE, lppe: *mut PROCESSENTRY32W) -> BOOL;
    pub fn QueryFullProcessImageNameW(
        hProcess: HANDLE,
        dwFlags: DWORD,
        lpExeName: *mut u16,
        lpdwSize: *mut DWORD,
    ) -> BOOL;
    pub fn FormatMessageW(
        dwFlags: DWORD,
        lpSource: *const c_void,
        dwMessageId: DWORD,
        dwLanguageId: DWORD,
        lpBuffer: *mut u16,
        nSize: DWORD,
        Arguments: *const c_void,
    ) -> DWORD;
    pub fn LocalFree(hMem: *mut c_void) -> *mut c_void;
    pub fn SetConsoleCtrlHandler(
        HandlerRoutine: Option<unsafe extern "system" fn(DWORD) -> BOOL>,
        Add: BOOL,
    ) -> BOOL;
}

#[link(name = "user32")]
extern "system" {
    pub fn SendInput(cInputs: u32, pInputs: *const INPUT, cbSize: i32) -> u32;
    pub fn MapVirtualKeyW(uCode: u32, uMapType: u32) -> u32;
    pub fn GetForegroundWindow() -> HWND;
    pub fn GetDesktopWindow() -> HWND;
    pub fn GetWindowThreadProcessId(hWnd: HWND, lpdwProcessId: *mut DWORD) -> DWORD;
    pub fn EnumWindows(
        lpEnumFunc: unsafe extern "system" fn(HWND, LPARAM) -> BOOL,
        lParam: LPARAM,
    ) -> BOOL;
    pub fn IsWindowVisible(hWnd: HWND) -> BOOL;
    pub fn GetWindow(hWnd: HWND, uCmd: u32) -> HWND;
    pub fn PostMessageW(hWnd: HWND, Msg: u32, wParam: WPARAM, lParam: LPARAM) -> BOOL;
}

#[link(name = "advapi32")]
extern "system" {
    pub fn OpenProcessToken(
        ProcessHandle: HANDLE,
        DesiredAccess: DWORD,
        TokenHandle: *mut HANDLE,
    ) -> BOOL;
    pub fn GetTokenInformation(
        TokenHandle: HANDLE,
        TokenInformationClass: u32,
        TokenInformation: *mut c_void,
        TokenInformationLength: DWORD,
        ReturnLength: *mut DWORD,
    ) -> BOOL;
    pub fn GetSidSubAuthorityCount(pSid: *mut c_void) -> *mut u8;
    pub fn GetSidSubAuthority(pSid: *mut c_void, nSubAuthority: DWORD) -> *mut DWORD;
    pub fn RegOpenKeyExW(
        hKey: HKEY,
        lpSubKey: *const u16,
        ulOptions: DWORD,
        samDesired: DWORD,
        phkResult: *mut HKEY,
    ) -> i32;
    pub fn RegQueryValueExW(
        hKey: HKEY,
        lpValueName: *const u16,
        lpReserved: *mut DWORD,
        lpType: *mut DWORD,
        lpData: *mut u8,
        lpcbData: *mut DWORD,
    ) -> i32;
    pub fn RegCloseKey(hKey: HKEY) -> i32;
}

#[link(name = "setupapi")]
extern "system" {
    pub fn SetupDiGetClassDevsW(
        ClassGuid: *const GUID,
        Enumerator: *const u16,
        hwndParent: HWND,
        Flags: DWORD,
    ) -> HDEVINFO;
    pub fn SetupDiEnumDeviceInterfaces(
        DeviceInfoSet: HDEVINFO,
        DeviceInfoData: *const c_void,
        InterfaceClassGuid: *const GUID,
        MemberIndex: DWORD,
        DeviceInterfaceData: *mut SP_DEVICE_INTERFACE_DATA,
    ) -> BOOL;
    pub fn SetupDiGetDeviceInterfaceDetailW(
        DeviceInfoSet: HDEVINFO,
        DeviceInterfaceData: *mut SP_DEVICE_INTERFACE_DATA,
        DeviceInterfaceDetailData: *mut c_void,
        DeviceInterfaceDetailDataSize: DWORD,
        RequiredSize: *mut DWORD,
        DeviceInfoData: *mut c_void,
    ) -> BOOL;
    pub fn SetupDiDestroyDeviceInfoList(DeviceInfoSet: HDEVINFO) -> BOOL;
}

#[link(name = "hid")]
extern "system" {
    pub fn HidD_GetHidGuid(HidGuid: *mut GUID);
    pub fn HidD_GetAttributes(HidDeviceObject: HANDLE, Attributes: *mut HIDD_ATTRIBUTES) -> BOOL;
    pub fn HidD_SetFeature(
        HidDeviceObject: HANDLE,
        ReportBuffer: *const u8,
        ReportBufferLength: DWORD,
    ) -> BOOL;
    pub fn HidD_GetPreparsedData(
        HidDeviceObject: HANDLE,
        PreparsedData: *mut *mut c_void,
    ) -> BOOL;
    pub fn HidD_FreePreparsedData(PreparsedData: *mut c_void) -> BOOL;
    pub fn HidP_GetCaps(PreparsedData: *mut c_void, Capabilities: *mut HIDP_CAPS) -> i32;
}

#[link(name = "winmm")]
extern "system" {
    pub fn timeBeginPeriod(uPeriod: u32) -> u32;
    pub fn timeEndPeriod(uPeriod: u32) -> u32;
}

#[link(name = "ole32")]
extern "system" {
    pub fn CoInitializeEx(pvReserved: *mut c_void, dwCoInit: DWORD) -> HRESULT;
    pub fn CoUninitialize();
    pub fn CoCreateInstance(
        rclsid: *const GUID,
        pUnkOuter: *mut c_void,
        dwClsContext: DWORD,
        riid: *const GUID,
        ppv: *mut *mut c_void,
    ) -> HRESULT;
}

/// 安全持有 Win32 `HANDLE` 的 RAII 句柄包装。
pub struct OwnedHandle(HANDLE);

unsafe impl Send for OwnedHandle {}

impl OwnedHandle {
    pub fn from_raw(handle: HANDLE) -> Option<Self> {
        if handle.is_null() || handle == INVALID_HANDLE_VALUE {
            None
        } else {
            Some(Self(handle))
        }
    }

    pub fn as_raw(&self) -> HANDLE {
        self.0
    }
}

impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

/// 安全持有 `HDEVINFO` 的 RAII 句柄包装。
pub struct OwnedDevInfo(HDEVINFO);

impl OwnedDevInfo {
    pub fn from_raw(handle: HDEVINFO) -> Option<Self> {
        if handle.is_null() || handle == INVALID_HANDLE_VALUE {
            None
        } else {
            Some(Self(handle))
        }
    }

    pub fn as_raw(&self) -> HDEVINFO {
        self.0
    }
}

impl Drop for OwnedDevInfo {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                SetupDiDestroyDeviceInfoList(self.0);
            }
        }
    }
}

/// 安全持有 `HKEY` 的 RAII 包装。
pub struct OwnedRegKey(HKEY);

impl OwnedRegKey {
    pub fn open_hkcu(subkey: &str) -> Option<Self> {
        let wide = to_wide_null(subkey);
        let mut hkey: HKEY = std::ptr::null_mut();
        let rc = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, wide.as_ptr(), 0, KEY_READ, &mut hkey) };
        if rc == 0 && !hkey.is_null() {
            Some(Self(hkey))
        } else {
            None
        }
    }

    pub fn as_raw(&self) -> HKEY {
        self.0
    }
}

impl Drop for OwnedRegKey {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                RegCloseKey(self.0);
            }
        }
    }
}

/// 把 Rust 字符串转换为以 NUL 结尾的 UTF-16 序列。
pub fn to_wide_null(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(Some(0)).collect()
}

/// 把 Path 转换为以 NUL 结尾的 UTF-16 序列。
pub fn path_to_wide_null(p: &Path) -> Vec<u16> {
    p.as_os_str().encode_wide().chain(Some(0)).collect()
}

/// 从 NUL 结尾的 UTF-16 缓冲读取 String。
///
/// # Safety
/// 当 `ptr` 非空时，调用方必须保证其指向有效的以 NUL 结尾的 UTF-16 只读缓冲区。
pub unsafe fn wide_ptr_to_string(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    while *ptr.add(len) != 0 {
        len += 1;
    }
    let slice = std::slice::from_raw_parts(ptr, len);
    std::ffi::OsString::from_wide(slice)
        .to_string_lossy()
        .into_owned()
}

/// 从定长 UTF-16 数组（首个 NUL 处截断）读取 String。
pub fn wide_slice_to_string(buf: &[u16]) -> String {
    let len = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    std::ffi::OsString::from_wide(&buf[..len])
        .to_string_lossy()
        .into_owned()
}

/// 从 C UTF-8 指针安全读取 String。
///
/// # Safety
/// 当 `ptr` 非空时，调用方必须保证其指向有效的以 NUL 结尾的 C 字符串缓冲区。
pub unsafe fn c_utf8_ptr_to_string(ptr: *const c_char) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    Some(CStr::from_ptr(ptr).to_string_lossy().into_owned())
}

/// 格式化 Win32 错误码为中文可读描述。
pub fn format_win32_error(code: DWORD) -> String {
    const FORMAT_MESSAGE_ALLOCATE_BUFFER: DWORD = 0x0000_0100;
    const FORMAT_MESSAGE_FROM_SYSTEM: DWORD = 0x0000_1000;
    const FORMAT_MESSAGE_IGNORE_INSERTS: DWORD = 0x0000_0200;

    let mut buf: *mut u16 = std::ptr::null_mut();
    let len = unsafe {
        FormatMessageW(
            FORMAT_MESSAGE_ALLOCATE_BUFFER
                | FORMAT_MESSAGE_FROM_SYSTEM
                | FORMAT_MESSAGE_IGNORE_INSERTS,
            std::ptr::null(),
            code,
            0,
            (&mut buf as *mut *mut u16) as *mut u16,
            0,
            std::ptr::null(),
        )
    };

    if len == 0 || buf.is_null() {
        return format!("Win32 错误 {code}");
    }

    let msg = unsafe {
        let slice = std::slice::from_raw_parts(buf, len as usize);
        let text = std::ffi::OsString::from_wide(slice)
            .to_string_lossy()
            .trim()
            .to_string();
        LocalFree(buf as *mut c_void);
        text
    };

    if msg.is_empty() {
        format!("Win32 错误 {code}")
    } else {
        msg
    }
}

/// 按 SetupAPI 枚举指定设备接口 GUID 下的全部设备路径。
pub fn enumerate_device_interface_paths(guid: &GUID) -> Result<Vec<String>, String> {
    let dev_info_raw = unsafe {
        SetupDiGetClassDevsW(
            guid as *const GUID,
            std::ptr::null(),
            std::ptr::null_mut(),
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE,
        )
    };
    let Some(dev_info) = OwnedDevInfo::from_raw(dev_info_raw) else {
        let err = unsafe { GetLastError() };
        return Err(format!(
            "SetupDiGetClassDevsW 失败：{}（错误码 {err}）。",
            format_win32_error(err)
        ));
    };

    let mut paths = Vec::new();
    let mut iface_data = SP_DEVICE_INTERFACE_DATA {
        cb_size: std::mem::size_of::<SP_DEVICE_INTERFACE_DATA>() as DWORD,
        interface_class_guid: GUID {
            data1: 0,
            data2: 0,
            data3: 0,
            data4: [0; 8],
        },
        flags: 0,
        reserved: 0,
    };

    for index in 0u32.. {
        let ok = unsafe {
            SetupDiEnumDeviceInterfaces(
                dev_info.as_raw(),
                std::ptr::null(),
                guid as *const GUID,
                index,
                &mut iface_data,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err == ERROR_NO_MORE_ITEMS {
                break;
            }
            return Err(format!(
                "SetupDiEnumDeviceInterfaces 失败：{}（错误码 {err}）。",
                format_win32_error(err)
            ));
        }

        let mut required_bytes: DWORD = 0;
        unsafe {
            SetupDiGetDeviceInterfaceDetailW(
                dev_info.as_raw(),
                &mut iface_data,
                std::ptr::null_mut(),
                0,
                &mut required_bytes,
                std::ptr::null_mut(),
            );
        }
        let probe_err = unsafe { GetLastError() };
        if probe_err != ERROR_INSUFFICIENT_BUFFER || required_bytes < 8 {
            continue;
        }

        // 确保 8 字节对齐缓冲（u64 数组），容纳 SP_DEVICE_INTERFACE_DETAIL_DATA_W。
        let words = (required_bytes as usize).div_ceil(8);
        let mut buffer = vec![0u64; words];
        let header_size: u32 = if std::mem::size_of::<usize>() == 8 {
            8
        } else {
            6
        };
        let raw_ptr = buffer.as_mut_ptr() as *mut u8;
        unsafe {
            std::ptr::write_unaligned(raw_ptr as *mut u32, header_size);
        }

        let detail_ok = unsafe {
            SetupDiGetDeviceInterfaceDetailW(
                dev_info.as_raw(),
                &mut iface_data,
                raw_ptr as *mut c_void,
                required_bytes,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
        if detail_ok == 0 {
            continue;
        }

        let path = unsafe { wide_ptr_to_string(raw_ptr.add(4) as *const u16) };
        if !path.trim().is_empty() {
            paths.push(path);
        }
    }

    Ok(paths)
}

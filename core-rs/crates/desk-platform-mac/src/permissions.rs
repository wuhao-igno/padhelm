//! macOS TCC 权限状态探测：辅助功能（Accessibility）与输入监控（Input Monitoring）。

use serde::{Deserialize, Serialize};

#[cfg(target_os = "macos")]
use crate::mac_ffi::{
    AXIsProcessTrusted, IOHIDCheckAccess, K_IO_HID_ACCESS_TYPE_GRANTED,
    K_IO_HID_REQUEST_TYPE_LISTEN_EVENT,
};

/// macOS 权限快照（供 CLI `status --json` 与 SwiftUI 权限引导页展示）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MacPermissionsStatus {
    /// 辅助功能权限（`CGEventPost` 全局鼠键注入所需）。
    pub accessibility_granted: bool,
    /// 输入监控权限（IOKit HID 读取 Triton 手柄所需）。
    pub input_monitoring_granted: bool,
    /// 面向用户的中文提示（全通过时为 `None`）。
    pub guidance: Option<String>,
}

/// 探测当前进程是否已获授 macOS 辅助功能与输入监控权限。
pub fn probe_mac_permissions() -> MacPermissionsStatus {
    #[cfg(target_os = "macos")]
    {
        let accessibility_granted = unsafe { AXIsProcessTrusted() != 0 };
        let input_monitoring_granted =
            unsafe { IOHIDCheckAccess(K_IO_HID_REQUEST_TYPE_LISTEN_EVENT) == K_IO_HID_ACCESS_TYPE_GRANTED };
        build_permissions_status(accessibility_granted, input_monitoring_granted)
    }
    #[cfg(not(target_os = "macos"))]
    {
        build_permissions_status(false, false)
    }
}

/// 根据两个布尔状态组装带中文引导文案的权限诊断结果（供离线单测验证）。
pub fn build_permissions_status(
    accessibility_granted: bool,
    input_monitoring_granted: bool,
) -> MacPermissionsStatus {
    let mut missing = Vec::new();
    if !accessibility_granted {
        missing.push("辅助功能（Accessibility）");
    }
    if !input_monitoring_granted {
        missing.push("输入监控（Input Monitoring）");
    }

    let guidance = if missing.is_empty() {
        None
    } else {
        Some(format!(
            "请在「系统设置 → 隐私与安全性」中勾选本应用的 {} 权限后重试。",
            missing.join("与")
        ))
    };

    MacPermissionsStatus {
        accessibility_granted,
        input_monitoring_granted,
        guidance,
    }
}

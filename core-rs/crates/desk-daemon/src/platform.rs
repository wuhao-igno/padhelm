//! 跨平台桥接模块：在 Windows 接线 `desk-platform-win`，在 Linux/SteamOS 接线 `desk-platform-linux`。

use std::path::Path;

use desk_core::coexistence::SteamProbeResult;
use desk_core::config::AudioHapticsConfig;
use desk_core::input::InputBackendKind;
use desk_steamsync::SteamRegistryHint;

#[cfg(windows)]
pub use desk_platform_win::audio_haptics::AudioHapticsStatus;
#[cfg(windows)]
pub use desk_platform_win::paths::{
    default_config_path, default_executable_path, default_status_path, normalize_absolute_path,
    status_path_for_config,
};
#[cfg(windows)]
pub use desk_platform_win::process::{is_current_process_administrator, is_pid_alive};
#[cfg(windows)]
pub use desk_platform_win::sdl3::{probe_controllers, ControllerProbeResult};
#[cfg(windows)]
pub use desk_platform_win::vhf_client::VhfInterfaceProbeResult;

#[cfg(windows)]
pub const AUTOSTART_TASK_NAME: &str =
    desk_platform_win::autostart::ScheduledTaskAutoStart::DEFAULT_TASK_NAME;

#[cfg(windows)]
pub const VIRTUAL_HID_BACKEND_KIND: InputBackendKind = InputBackendKind::VhfVirtualHid;

#[cfg(windows)]
pub fn probe_steam() -> Result<SteamProbeResult, String> {
    use desk_core::coexistence::SteamProbe;
    let mut probe = desk_platform_win::steam_probe::WinSteamProcessProbe;
    Ok(probe.probe())
}

#[cfg(windows)]
pub fn read_steam_registry_hint() -> SteamRegistryHint {
    desk_platform_win::steam_probe::read_steam_registry_hint()
}

#[cfg(windows)]
pub fn probe_virtual_hid() -> Result<VhfInterfaceProbeResult, String> {
    Ok(desk_platform_win::vhf_client::probe_vhf_interface())
}

#[cfg(windows)]
pub fn is_autostart_enabled(exe_path: &Path) -> Result<bool, String> {
    desk_platform_win::autostart::ScheduledTaskAutoStart::new(exe_path)?.is_enabled()
}

#[cfg(windows)]
pub fn build_autostart_xml(exe_path: &Path) -> Result<String, String> {
    Ok(desk_platform_win::autostart::ScheduledTaskAutoStart::new(exe_path)?.build_task_xml())
}

#[cfg(windows)]
pub fn enable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_win::autostart::ScheduledTaskAutoStart::new(exe_path)?.enable()
}

#[cfg(windows)]
pub fn disable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_win::autostart::ScheduledTaskAutoStart::new(exe_path)?.disable()
}

#[cfg(windows)]
pub fn get_audio_haptics_status(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    desk_platform_win::audio_haptics::AudioHapticsManager::new().get_status(config)
}

#[cfg(windows)]
pub fn start_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    desk_platform_win::audio_haptics::AudioHapticsManager::new().start(config)
}

#[cfg(windows)]
pub fn stop_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    desk_platform_win::audio_haptics::AudioHapticsManager::new().stop(config)
}

// =========================================================================
// Linux / SteamOS 实现
// =========================================================================

#[cfg(target_os = "linux")]
pub use desk_platform_linux::neptune_hid::{probe_controllers, ControllerProbeResult};
#[cfg(target_os = "linux")]
pub use desk_platform_linux::paths::{
    default_config_path, default_executable_path, default_status_path, normalize_absolute_path,
    status_path_for_config,
};
#[cfg(target_os = "linux")]
pub use desk_platform_linux::process::is_pid_alive;

#[cfg(target_os = "linux")]
pub const AUTOSTART_TASK_NAME: &str =
    desk_platform_linux::autostart::SystemdUserAutoStart::DEFAULT_TASK_NAME;

#[cfg(target_os = "linux")]
pub const VIRTUAL_HID_BACKEND_KIND: InputBackendKind = InputBackendKind::LinuxUinput;

/// Linux 端与 Windows `VhfInterfaceProbeResult` 兼容的虚拟输入探测结构。
#[cfg(target_os = "linux")]
#[derive(Debug, Clone)]
pub struct VhfInterfaceProbeResult {
    pub interface_present: bool,
    pub device_path: Option<String>,
    pub can_open_control: bool,
    pub access_denied: bool,
    pub version: Option<desk_core::input::vhf::VhfVersionInfo>,
    pub error_message: Option<String>,
}

/// Linux 端与 Windows `AudioHapticsStatus` 兼容的状态占位（音频转震动仅限 Windows）。
#[cfg(target_os = "linux")]
#[derive(Debug, Clone)]
pub struct AudioHapticsStatus {
    pub is_running: bool,
    pub pid: Option<u32>,
    pub executable_path: String,
    pub file_exists: bool,
    pub has_auto_install_usbpcap_warning: bool,
    pub message: String,
}

#[cfg(target_os = "linux")]
pub fn is_current_process_administrator() -> bool {
    // Linux 用户态 systemd --user 与 /dev/uinput 不需要管理员权限
    true
}

#[cfg(target_os = "linux")]
pub fn probe_steam() -> Result<SteamProbeResult, String> {
    use desk_core::coexistence::SteamProbe;
    let mut probe = desk_platform_linux::steam_probe::LinuxSteamProbe::new();
    Ok(probe.probe())
}

#[cfg(target_os = "linux")]
pub fn read_steam_registry_hint() -> SteamRegistryHint {
    SteamRegistryHint::default()
}

#[cfg(target_os = "linux")]
pub fn probe_virtual_hid() -> Result<VhfInterfaceProbeResult, String> {
    let res = desk_platform_linux::uinput_injector::probe_uinput_interface();
    Ok(VhfInterfaceProbeResult {
        interface_present: Path::new(desk_platform_linux::uinput_injector::UINPUT_DEVICE_PATH)
            .exists(),
        device_path: Some(desk_platform_linux::uinput_injector::UINPUT_DEVICE_PATH.to_string()),
        can_open_control: res.ready,
        access_denied: !res.ready,
        version: res.ready.then_some(desk_core::input::vhf::VhfVersionInfo {
            struct_size: 16,
            protocol_version: 1,
            driver_major: 2,
            driver_minor: 0,
            driver_patch: 0,
            reserved: 0,
        }),
        error_message: (!res.ready).then_some(res.detail),
    })
}

#[cfg(target_os = "linux")]
pub fn is_autostart_enabled(exe_path: &Path) -> Result<bool, String> {
    desk_platform_linux::autostart::SystemdUserAutoStart::new(exe_path)?.is_enabled()
}

#[cfg(target_os = "linux")]
pub fn build_autostart_xml(exe_path: &Path) -> Result<String, String> {
    Ok(desk_platform_linux::autostart::SystemdUserAutoStart::new(exe_path)?.build_unit_text())
}

#[cfg(target_os = "linux")]
pub fn enable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_linux::autostart::SystemdUserAutoStart::new(exe_path)?.enable()
}

#[cfg(target_os = "linux")]
pub fn disable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_linux::autostart::SystemdUserAutoStart::new(exe_path)?.disable()
}

#[cfg(target_os = "linux")]
pub fn get_audio_haptics_status(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    AudioHapticsStatus {
        is_running: false,
        pid: None,
        executable_path: config.executable_path.clone(),
        file_exists: false,
        has_auto_install_usbpcap_warning: false,
        message: "音频转震动伴侣驱动仅支持 Windows，Steam Deck / Linux 端未启用。".to_string(),
    }
}

#[cfg(target_os = "linux")]
pub fn start_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    get_audio_haptics_status(config)
}

#[cfg(target_os = "linux")]
pub fn stop_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    get_audio_haptics_status(config)
}

// =========================================================================
// macOS 实现
// =========================================================================

#[cfg(target_os = "macos")]
pub use desk_platform_mac::paths::{
    default_config_path, default_executable_path, default_status_path, normalize_absolute_path,
    status_path_for_config,
};
#[cfg(target_os = "macos")]
pub use desk_platform_mac::process::is_pid_alive;
#[cfg(target_os = "macos")]
pub use desk_platform_mac::sdl3::{probe_controllers, ControllerProbeResult};

#[cfg(target_os = "macos")]
pub const AUTOSTART_TASK_NAME: &str =
    desk_platform_mac::autostart::LaunchAgentAutoStart::DEFAULT_TASK_NAME;

#[cfg(target_os = "macos")]
pub const VIRTUAL_HID_BACKEND_KIND: InputBackendKind = InputBackendKind::MacCoreGraphics;

/// macOS 端与 Windows `VhfInterfaceProbeResult` 兼容的权限/后端探测结构。
#[cfg(target_os = "macos")]
#[derive(Debug, Clone)]
pub struct VhfInterfaceProbeResult {
    pub interface_present: bool,
    pub device_path: Option<String>,
    pub can_open_control: bool,
    pub access_denied: bool,
    pub version: Option<desk_core::input::vhf::VhfVersionInfo>,
    pub error_message: Option<String>,
}

/// macOS 端与 Windows `AudioHapticsStatus` 兼容的状态占位（音频转震动为远期可选项，一期未启用）。
#[cfg(target_os = "macos")]
#[derive(Debug, Clone)]
pub struct AudioHapticsStatus {
    pub is_running: bool,
    pub pid: Option<u32>,
    pub executable_path: String,
    pub file_exists: bool,
    pub has_auto_install_usbpcap_warning: bool,
    pub message: String,
}

#[cfg(target_os = "macos")]
pub fn is_current_process_administrator() -> bool {
    // macOS 用户级 LaunchAgent 与 TCC 权限不需要 root 权限
    true
}

#[cfg(target_os = "macos")]
pub fn probe_steam() -> Result<SteamProbeResult, String> {
    use desk_core::coexistence::SteamProbe;
    let mut probe = desk_platform_mac::steam_probe::MacSteamProcessProbe::new();
    Ok(probe.probe())
}

#[cfg(target_os = "macos")]
pub fn read_steam_registry_hint() -> SteamRegistryHint {
    SteamRegistryHint::default()
}

#[cfg(target_os = "macos")]
pub fn probe_virtual_hid() -> Result<VhfInterfaceProbeResult, String> {
    let perms = desk_platform_mac::permissions::probe_mac_permissions();
    let ready = perms.accessibility_granted && perms.input_monitoring_granted;
    Ok(VhfInterfaceProbeResult {
        interface_present: true,
        device_path: Some("CoreGraphics + IOKit HID".to_string()),
        can_open_control: ready,
        access_denied: !ready,
        version: ready.then_some(desk_core::input::vhf::VhfVersionInfo {
            struct_size: 16,
            protocol_version: 1,
            driver_major: 2,
            driver_minor: 0,
            driver_patch: 0,
            reserved: 0,
        }),
        error_message: perms.guidance,
    })
}

#[cfg(target_os = "macos")]
pub fn is_autostart_enabled(exe_path: &Path) -> Result<bool, String> {
    desk_platform_mac::autostart::LaunchAgentAutoStart::new(exe_path)?.is_enabled()
}

#[cfg(target_os = "macos")]
pub fn build_autostart_xml(exe_path: &Path) -> Result<String, String> {
    Ok(desk_platform_mac::autostart::LaunchAgentAutoStart::new(exe_path)?.build_plist_xml())
}

#[cfg(target_os = "macos")]
pub fn enable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_mac::autostart::LaunchAgentAutoStart::new(exe_path)?.enable()
}

#[cfg(target_os = "macos")]
pub fn disable_autostart(exe_path: &Path) -> Result<(), String> {
    desk_platform_mac::autostart::LaunchAgentAutoStart::new(exe_path)?.disable()
}

#[cfg(target_os = "macos")]
pub fn get_audio_haptics_status(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    AudioHapticsStatus {
        is_running: false,
        pid: None,
        executable_path: config.executable_path.clone(),
        file_exists: false,
        has_auto_install_usbpcap_warning: false,
        message: "音频转震动伴侣驱动目前仅支持 Windows，macOS 一期未启用。".to_string(),
    }
}

#[cfg(target_os = "macos")]
pub fn start_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    get_audio_haptics_status(config)
}

#[cfg(target_os = "macos")]
pub fn stop_audio_haptics(config: &AudioHapticsConfig) -> AudioHapticsStatus {
    get_audio_haptics_status(config)
}

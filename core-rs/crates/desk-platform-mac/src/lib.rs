//! DeskMouse macOS 平台适配层（零第三方 C 绑定 crate）：
//! - `sdl3`：动态 `dlopen("libSDL3.dylib")`、`SDL_HINT_MAC_BACKGROUND_APP=1` + `CFRunLoopRunInMode`、
//!   独立后台线程 Triton `0x82` LRA 触觉与安全 `0x85/0x8E` Lizard 恢复；
//! - `mac_injector`：CoreGraphics `CGEventPost`（`*MouseDragged` 拖拽、像素级平滑 2D 滚轮、
//!   `VirtualKeyCode -> CGKeyCode` 与 `kCGEventFlagsChanged` 修饰键跟踪）；
//! - `steam_probe`：`libproc` 探测 `steam_osx` + `gameprocess_log.txt` / `controller.txt` 增量追踪与 PID 验活；
//! - `permissions`：Accessibility（`AXIsProcessTrusted`）与 Input Monitoring（`IOHIDCheckAccess`）状态探测；
//! - `autostart`：用户态 `~/Library/LaunchAgents/io.github.wuhao-igno.deskmouse.plist` 管理。

#[cfg(target_os = "macos")]
pub mod mac_ffi;
#[cfg(target_os = "macos")]
pub mod audio;

pub mod autostart;
pub mod mac_injector;
pub mod paths;
pub mod permissions;
pub mod process;
pub mod sdl3;
pub mod steam_probe;

pub use autostart::LaunchAgentAutoStart;
#[cfg(target_os = "macos")]
pub use mac_ffi::frontmost_app_pid;
pub use mac_injector::{
    modifier_flag_for_key, virtual_key_to_cg_keycode, MacCgInputInjector, SCROLL_PIXELS_PER_DETENT,
};
pub use paths::{
    default_config_path, default_data_dir, default_executable_path, default_status_path,
    normalize_absolute_path, status_path_for_config,
};
pub use permissions::{probe_mac_permissions, MacPermissionsStatus};
pub use process::{install_signal_handler, is_pid_alive, SignalGuard};
pub use sdl3::{
    probe_controllers, ControllerProbeResult, MacSdl3ControllerBackend, TritonMacHapticFeedback,
};
pub use steam_probe::{MacSteamLogState, MacSteamProcessProbe};

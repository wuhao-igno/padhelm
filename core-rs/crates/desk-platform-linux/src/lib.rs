//! DeskMouse Linux / SteamOS（Steam Deck）平台适配层：
//! - `neptune_hid`：被动读取 Steam Deck `/dev/hidrawX` `0x09` 原始报告，以及后台线程 `0xEA` LRA 触觉；
//! - `uinput_injector`：`/dev/uinput` 复合虚拟鼠键后端（Wayland / Xwayland 原生高分辨率 2D 滚轮与硬件键盘）；
//! - `steam_probe`：基于 `/proc` + `gameprocess_log.txt` + `controller.txt` 的大屏幕/软键盘/游戏态实时探测；
//! - `autostart`：绑定 `plasma-workspace.target` 的 `systemd --user` 服务（仅桌面模式运行，游戏模式完全不启动）。

#[cfg(target_os = "linux")]
pub mod linux_ffi;

pub mod autostart;
pub mod neptune_hid;
pub mod paths;
pub mod process;
pub mod steam_probe;
pub mod uinput_injector;

pub use autostart::SystemdUserAutoStart;
pub use neptune_hid::{
    parse_neptune_input_report, probe_controllers, ControllerProbeResult, NeptuneHidBackend,
    NeptuneHidHapticFeedback, NEPTUNE_DEVICE_NAME,
};
pub use paths::{
    default_config_path, default_data_dir, default_executable_path, default_status_path,
    normalize_absolute_path, status_path_for_config,
};
pub use process::{install_signal_handler, is_pid_alive, SignalGuard};
pub use steam_probe::{LinuxSteamProbe, SteamLogState};
pub use uinput_injector::{
    probe_uinput_interface, virtual_key_to_evdev, LinuxUinputInjector, UinputProbeResult,
};

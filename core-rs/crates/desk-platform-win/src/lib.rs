//! DeskMouse Windows 平台适配层（SDL3 后端、VHF IOCTL 客户端、Win32 SendInput 降级、Steam 注册表与伴侣进程管理）。

#[cfg(windows)]
pub mod win32_ffi;

pub mod audio_haptics;
pub mod autostart;
pub mod hid_triton;
pub mod paths;
pub mod process;
pub mod sdl3;
pub mod steam_probe;
pub mod timer;
pub mod vhf_client;
pub mod win32_injector;

pub use audio_haptics::{
    AudioHapticsManager, AudioHapticsProcessInfo, AudioHapticsProcessOps, AudioHapticsStatus,
    DefaultAudioHapticsProcessOps,
};
pub use autostart::{DefaultSchtasksRunner, ScheduledTaskAutoStart, SchtasksOutput, SchtasksRunner};
pub use hid_triton::{
    enumerate_triton_hid_interfaces, send_lizard_mode_restore_via_hid_feature, TritonHidDeviceInfo,
    TritonHidHandle, TritonHidHapticFeedback, TritonHidOpener, Win32TritonHidOpener,
};
pub use paths::{
    default_config_path, default_data_dir, default_executable_path, default_status_path,
    normalize_absolute_path, status_path_for_config,
};
pub use process::{
    enumerate_processes, install_console_ctrl_handler, is_current_process_administrator,
    is_foreground_window_elevated, is_pid_alive, is_process_name_running, kill_process_tree,
    query_process_full_path, try_close_main_window, wait_for_process_exit, ConsoleCtrlGuard,
    EnumeratedProcess,
};
pub use sdl3::{
    probe_controllers, probe_controllers_with_backend, ControllerProbeResult,
    Sdl3ControllerBackend,
};
pub use steam_probe::{
    is_steam_game_running, is_steam_process_running, read_steam_registry_hint,
    WinSteamProcessProbe,
};
pub use timer::HighResolutionTimerGuard;
pub use vhf_client::{probe_vhf_interface, VhfInterfaceProbeResult, WinVhfHidClient};
pub use win32_injector::{KeyboardInputPayload, Win32InputInjector, WHEEL_DELTA};

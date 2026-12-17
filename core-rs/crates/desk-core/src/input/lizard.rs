//! Triton 0 秒 Lizard Mode 恢复帧（0x85 / 0x8E）与安全恢复红线策略。

use crate::coexistence::SteamState;
use crate::input::ControllerReleaseReason;

/// 报告首字节（Report ID = 0x01）。
pub const REPORT_ID: u8 = 0x01;
/// Triton SET_SETTINGS 设置项：恢复默认数字映射。
pub const SET_DEFAULT_DIGITAL_MAPPINGS_COMMAND: u8 = 0x85;
/// Triton SET_SETTINGS 设置项：加载默认设置。
pub const LOAD_DEFAULT_SETTINGS_COMMAND: u8 = 0x8E;
/// 恢复帧固定长度：64 字节。
pub const REPORT_LENGTH: usize = 64;

/// 构造 `[0x01, 0x85, 0x00…]` 64 字节恢复帧。
pub const fn build_set_default_digital_mappings_frame() -> [u8; REPORT_LENGTH] {
    build_frame(SET_DEFAULT_DIGITAL_MAPPINGS_COMMAND)
}

/// 构造 `[0x01, 0x8E, 0x00…]` 64 字节恢复帧。
pub const fn build_load_default_settings_frame() -> [u8; REPORT_LENGTH] {
    build_frame(LOAD_DEFAULT_SETTINGS_COMMAND)
}

/// 按顺序返回需要发送的两条恢复帧（先 `0x85` 再 `0x8E`）。
pub const fn create_frames() -> [[u8; REPORT_LENGTH]; 2] {
    [
        build_set_default_digital_mappings_frame(),
        build_load_default_settings_frame(),
    ]
}

/// 后端发送前的最终安全判定：只有暂停/退出原因且调用方明确要求恢复时才允许。
/// `YieldToSteam` 与 `DisconnectOrError` 绝对返回 `false`。
pub const fn should_restore(reason: ControllerReleaseReason, restore_lizard_mode: bool) -> bool {
    restore_lizard_mode
        && matches!(
            reason,
            ControllerReleaseReason::PauseOrSuspend | ControllerReleaseReason::ProcessExit
        )
}

/// 引擎计算 `restore_lizard_mode` 参数的安全判定：
/// 仅 `PauseOrSuspend` / `ProcessExit` 且 `steam_state == SteamState::NoSteam` 时返回 `true`。
/// `YieldToSteam`（含进游戏交权）绝对返回 `false`。
pub const fn should_request_restore(
    reason: ControllerReleaseReason,
    steam_state: SteamState,
) -> bool {
    matches!(steam_state, SteamState::NoSteam)
        && matches!(
            reason,
            ControllerReleaseReason::PauseOrSuspend | ControllerReleaseReason::ProcessExit
        )
}

const fn build_frame(command: u8) -> [u8; REPORT_LENGTH] {
    let mut frame = [0u8; REPORT_LENGTH];
    frame[0] = REPORT_ID;
    frame[1] = command;
    frame
}

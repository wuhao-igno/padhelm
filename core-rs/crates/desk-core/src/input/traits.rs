//! 输入后端、注入器、触觉反馈等跨平台抽象接口。

use serde::{Deserialize, Serialize};

use crate::config::{SystemActionType, TrackpadHapticStrength};
use crate::input::{ControllerState, VirtualKeyCode};

/// 释放手柄后端的原因；决定是否允许做 Lizard Mode 恢复。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ControllerReleaseReason {
    /// 礼让 Steam（包括进入游戏时交权）；绝不发送任何 Lizard Mode 恢复帧。
    YieldToSteam = 0,
    /// 用户暂停或系统休眠挂起；仅当 Steam 未运行时才允许恢复 Lizard Mode。
    PauseOrSuspend = 1,
    /// 进程退出；仅当 Steam 未运行时才允许恢复 Lizard Mode。
    ProcessExit = 2,
    /// 手柄断开或后端出错；不恢复 Lizard Mode。
    DisconnectOrError = 3,
}

/// 手柄后端抽象：真实实现是 Windows/SDL3 HIDAPI 后端，离线测试可注入假后端。
pub trait IControllerBackend {
    /// 读取当前手柄快照。未连接返回 [`ControllerState::disconnected()`]。
    fn poll(&mut self) -> ControllerState;

    /// 按原因释放手柄。仅当 `reason` 为 `PauseOrSuspend` 或 `ProcessExit` 且
    /// `restore_lizard_mode == true` 时，才允许发送 Lizard Mode 恢复帧（0x85 / 0x8E）。
    fn release(&mut self, reason: ControllerReleaseReason, restore_lizard_mode: bool);

    /// 最近一次初始化/打开失败的中文描述；正常无错误时为 `None`。
    fn last_error(&self) -> Option<&str>;
}

/// 注入的鼠标按键种类。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum MouseButtonKind {
    /// 鼠标左键。
    Left = 0,
    /// 鼠标右键。
    Right = 1,
    /// 鼠标中键（滚轮按下）。
    Middle = 2,
}

impl MouseButtonKind {
    /// 规范名称字符串。
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Left => "Left",
            Self::Right => "Right",
            Self::Middle => "Middle",
        }
    }

    /// 按名称解析鼠标按键（忽略大小写与首尾空白，不接受数字）。
    pub fn try_parse(text: &str) -> Option<Self> {
        let trimmed = text.trim();
        if trimmed.eq_ignore_ascii_case("Left") {
            Some(Self::Left)
        } else if trimmed.eq_ignore_ascii_case("Right") {
            Some(Self::Right)
        } else if trimmed.eq_ignore_ascii_case("Middle") {
            Some(Self::Middle)
        } else {
            None
        }
    }
}

/// 输入注入后端种类。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum InputBackendKind {
    /// Win32 SendInput 后端（未安装 VHF 驱动或发生故障时的降级通道）。
    #[default]
    Win32SendInput = 0,
    /// 基于 VHF（Virtual HID Framework）的复合虚拟 HID 驱动后端（绕过 LLKHF_INJECTED 与 UIPI）。
    VhfVirtualHid = 1,
    /// Linux / SteamOS 内核 `/dev/uinput` 复合虚拟鼠键后端（原生支持 Wayland / Xwayland 与高分辨率 2D 滚轮）。
    LinuxUinput = 2,
    /// macOS CoreGraphics (`CGEventPost`) 原生输入注入后端（支持像素级平滑 2D 滚轮与 `kCGEventFlagsChanged` 修饰键）。
    MacCoreGraphics = 3,
}

/// 输入注入抽象：真实实现为 Win32 / VHF 复合注入器，离线单测使用 Mock。
pub trait IInputInjector {
    /// 发送相对鼠标移动；`dx` 正值向右，`dy` 正值向下，单位为屏幕像素。
    fn move_mouse(&mut self, dx: i32, dy: i32);

    /// 按下或抬起一个鼠标按键。
    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool);

    /// 发送滚轮刻度：`vertical_delta` 正值 = 向上滚动，`horizontal_delta` 正值 = 向右滚动。
    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32);

    /// 按下或抬起一个键盘虚拟键。
    fn key(&mut self, key: VirtualKeyCode, down: bool);

    /// 触发一个内置系统动作（例如切换 Windows 触摸键盘）。必须快速返回。
    fn system_action(&mut self, action: SystemActionType);

    /// 无条件释放本注入器发出的所有按键（防粘键兜底）。
    fn release_all(&mut self);

    /// 连删目标标识。无法跟踪前台的平台保留系统原生按住行为，临时失焦返回 0。
    fn foreground_id(&self) -> Option<i64> {
        None
    }

    /// 前台窗口进程的完整性级别是否高于当前进程。
    fn is_foreground_elevated(&self) -> bool;

    /// 可选返回输入后端诊断信息（供状态发布读取）。
    fn backend_info(&self) -> Option<&dyn IInputBackendInfo> {
        None
    }

    /// 可选在零按住输入时主动探测热恢复（复合注入器覆盖）。
    fn refresh_backend_if_idle(&mut self) {}
}

/// 输入后端的自描述信息（用于诊断与状态报告）。
pub trait IInputBackendInfo {
    /// 后端种类。
    fn backend_kind(&self) -> InputBackendKind;

    /// 面向用户的后端名称。
    fn backend_name(&self) -> &str;

    /// 一句话中文说明。
    fn backend_description(&self) -> String;

    /// VHF 虚拟 HID 驱动当前是否连接并就绪。
    fn virtual_hid_ready(&self) -> bool {
        false
    }

    /// VHF 虚拟 HID 驱动版本号；未就绪时为 `None`。
    fn virtual_hid_version(&self) -> Option<&str> {
        None
    }

    /// 处于 Win32 SendInput 降级模式时的中文原因；正常使用 VHF 时为 `None`。
    fn fallback_reason(&self) -> Option<&str> {
        None
    }
}

/// 触控板所在的一侧（用于触觉反馈寻址）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum TrackpadSide {
    /// 左触控板（2D 滚轮）。
    Left = 0,
    /// 右触控板（鼠标移动）。
    Right = 1,
}

/// 触控板 LRA 触觉反馈抽象。实现必须快速返回、绝不阻塞。
pub trait IHapticFeedback: Send + Sync {
    /// 在指定触控板下发一次短促的“刻度/tick”反馈。
    fn pulse_trackpad_tick(&self, side: TrackpadSide, strength: TrackpadHapticStrength);

    /// 触摸板被接受为一次有效按压时触发一次更重的 `CLICK_STRONG` 反馈。
    fn pulse_trackpad_click(&self, side: TrackpadSide, strength: TrackpadHapticStrength);

    /// 8 扇区轮盘换格时触发一次径向选择反馈（双触控板同时反馈）。
    fn pulse_radial_selection_changed(&self, strength: TrackpadHapticStrength);
}

/// 空实现：什么也不做（关闭触觉反馈或离线测试默认注入）。
#[derive(Debug, Clone, Copy, Default)]
pub struct NullHapticFeedback;

impl IHapticFeedback for NullHapticFeedback {
    fn pulse_trackpad_tick(&self, _side: TrackpadSide, _strength: TrackpadHapticStrength) {}
    fn pulse_trackpad_click(&self, _side: TrackpadSide, _strength: TrackpadHapticStrength) {}
    fn pulse_radial_selection_changed(&self, _strength: TrackpadHapticStrength) {}
}

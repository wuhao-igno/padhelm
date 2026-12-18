//! Triton 触控板 LRA 触觉报文打包（0x82 / 0x81）与优先级合并槽 `HapticPendingSlots`。

use crate::config::TrackpadHapticStrength;
use crate::input::TrackpadSide;

/// `0x82` 触觉命令输出报告 ID（ID_OUT_REPORT_HAPTIC_COMMAND）。
pub const HAPTIC_COMMAND_REPORT_ID: u8 = 0x82;
/// `0x81` 触觉脉冲输出报告 ID（ID_OUT_REPORT_HAPTIC_PULSE）。
pub const HAPTIC_PULSE_REPORT_ID: u8 = 0x81;

/// `0x82` 报告长度（含 report id 字节）。
pub const HAPTIC_COMMAND_REPORT_LENGTH: usize = 4;
/// `0x81` 报告长度（含 report id 字节）。
pub const HAPTIC_PULSE_REPORT_LENGTH: usize = 8;

/// `0x82` command：停止全部效果。
pub const COMMAND_STOP_ALL_EFFECTS: u8 = 0x00;
/// `0x82` command：单击 / 轻 tick。
pub const COMMAND_CLICK: u8 = 0x01;
/// `0x82` command：更重的点击（CLICK_STRONG）。
pub const COMMAND_CLICK_STRONG: u8 = 0x02;

/// `0x82` 的 side：左触控板。
pub const COMMAND_SIDE_LEFT_TRACKPAD: u8 = 0x00;
/// `0x82` 的 side：右触控板。
pub const COMMAND_SIDE_RIGHT_TRACKPAD: u8 = 0x01;
/// `0x82` 的 side：双触控板。
pub const COMMAND_SIDE_BOTH_TRACKPADS: u8 = 0x02;

/// `0x81` 的 side：右触控板（注意：与 `0x82` 相反！）。
pub const PULSE_SIDE_RIGHT_TRACKPAD: u8 = 0x00;
/// `0x81` 的 side：左触控板（注意：与 `0x82` 相反！）。
pub const PULSE_SIDE_LEFT_TRACKPAD: u8 = 0x01;
/// `0x81` 的 side：双触控板。
pub const PULSE_SIDE_BOTH_TRACKPADS: u8 = 0x02;

/// Steam Deck（Neptune `28DE:1205`）触觉 Feature Report 命令 ID（`ID_TRIGGER_HAPTIC_CMD`）。
pub const NEPTUNE_HAPTIC_COMMAND_ID: u8 = 0xEA;
/// Steam Deck（Neptune）`HIDIOCSFEATURE` 完整缓冲长度：1 字节 Report ID（`0x00`）+ 64 字节 Feature Report。
pub const NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH: usize = 65;
/// `MsgTriggerHaptic` 载荷长度（19 字节，与 SDL3 `controller_structs.h` 对齐）。
pub const NEPTUNE_HAPTIC_PAYLOAD_LENGTH: u8 = 19;
/// Neptune `0xEA` 的 side：左触控板（注意：与 Triton `0x82` 不同！）。
pub const NEPTUNE_SIDE_LEFT_TRACKPAD: u8 = 0x01;
/// Neptune `0xEA` 的 side：右触控板。
pub const NEPTUNE_SIDE_RIGHT_TRACKPAD: u8 = 0x02;
/// Neptune `0xEA` 的 side：双触控板。
pub const NEPTUNE_SIDE_BOTH_TRACKPADS: u8 = 0x03;

/// 计算强度对应的 `gain_db`（有符号 int8）：Low = -6 dB、Medium = -3 dB、High = 0 dB。
pub const fn get_gain_db(strength: TrackpadHapticStrength) -> i8 {
    match strength {
        TrackpadHapticStrength::Low => -6,
        TrackpadHapticStrength::Medium => -3,
        TrackpadHapticStrength::High => 0,
    }
}

/// 把逻辑左右侧换算成 `0x82 HAPTIC_COMMAND` 的 side 字节（0=左，1=右）。
pub const fn get_command_side(side: TrackpadSide) -> u8 {
    match side {
        TrackpadSide::Left => COMMAND_SIDE_LEFT_TRACKPAD,
        TrackpadSide::Right => COMMAND_SIDE_RIGHT_TRACKPAD,
    }
}

/// 按原始字段打包 4 字节 `0x82` 触觉命令报告（`gain_db` 按补码写入）。
pub const fn build_raw_command_report(side: u8, command: u8, gain_db: i8) -> [u8; HAPTIC_COMMAND_REPORT_LENGTH] {
    [HAPTIC_COMMAND_REPORT_ID, side, command, gain_db as u8]
}

/// 打包 4 字节 `0x82` 轻 tick 触觉报告：`[0x82, side, 0x01, gain_db]`。
pub const fn build_trackpad_command_report(
    side: TrackpadSide,
    strength: TrackpadHapticStrength,
) -> [u8; HAPTIC_COMMAND_REPORT_LENGTH] {
    build_raw_command_report(get_command_side(side), COMMAND_CLICK, get_gain_db(strength))
}

/// 打包按压确认 `0x82` 报告：`command = 0x02 (CLICK_STRONG)`。
pub const fn build_trackpad_click_report(
    side: TrackpadSide,
    strength: TrackpadHapticStrength,
) -> [u8; HAPTIC_COMMAND_REPORT_LENGTH] {
    build_raw_command_report(
        get_command_side(side),
        COMMAND_CLICK_STRONG,
        get_gain_db(strength),
    )
}

/// 打包轮盘换格 `0x82` 报告：双触控板（`side = 2`）轻 tick。
pub const fn build_radial_selection_report(
    strength: TrackpadHapticStrength,
) -> [u8; HAPTIC_COMMAND_REPORT_LENGTH] {
    build_raw_command_report(COMMAND_SIDE_BOTH_TRACKPADS, COMMAND_CLICK, get_gain_db(strength))
}

/// 打包 `0x81` 触觉脉冲报告（8 字节）：`[0x81, pulse_side, on_us LE16, off_us LE16, repeat_count LE16]`。
pub fn build_trackpad_pulse_report(
    pulse_side: u8,
    on_us: u16,
    off_us: u16,
    repeat_count: u16,
) -> [u8; HAPTIC_PULSE_REPORT_LENGTH] {
    let on = on_us.to_le_bytes();
    let off = off_us.to_le_bytes();
    let rep = repeat_count.to_le_bytes();
    [
        HAPTIC_PULSE_REPORT_ID,
        pulse_side,
        on[0],
        on[1],
        off[0],
        off[1],
        rep[0],
        rep[1],
    ]
}

/// 把逻辑左右侧换算成 Steam Deck Neptune `0xEA` 触觉命令的 side 字节（1=左，2=右）。
pub const fn get_neptune_side(side: TrackpadSide) -> u8 {
    match side {
        TrackpadSide::Left => NEPTUNE_SIDE_LEFT_TRACKPAD,
        TrackpadSide::Right => NEPTUNE_SIDE_RIGHT_TRACKPAD,
    }
}

/// 打包 Steam Deck Neptune（`28DE:1205`）65 字节 `HIDIOCSFEATURE` 触觉命令报告（`0xEA ID_TRIGGER_HAPTIC_CMD`）。
///
/// 布局：`[0]=0x00 (HID report id)`、`[1]=0xEA`、`[2]=19 (MsgTriggerHaptic len)`、
/// `[3]=side (1=L, 2=R, 3=Both)`、`[4]=cmd (1=TICK, 2=CLICK)`、`[5]=ui_intensity (0=default)`、
/// `[6]=dBgain (i8)`，其余字节填 0。
pub const fn build_neptune_haptic_feature_report(
    neptune_side: u8,
    cmd: u8,
    gain_db: i8,
) -> [u8; NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH] {
    let mut report = [0u8; NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH];
    report[0] = 0x00;
    report[1] = NEPTUNE_HAPTIC_COMMAND_ID;
    report[2] = NEPTUNE_HAPTIC_PAYLOAD_LENGTH;
    report[3] = neptune_side;
    report[4] = cmd;
    report[5] = 0; // HAPTIC_INTENSITY_SYSTEM / default
    report[6] = gain_db as u8;
    report
}

/// 触觉反馈请求的种类；数值越大优先级越高。
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum TrackpadHapticPulseKind {
    /// 普通滑动 / 滚轮 tick（0x82 command=1）。
    Tick = 0,
    /// 轮盘换格（双触控板 0x82 command=1）。
    RadialSelection = 1,
    /// 触摸板按压确认（0x82 command=2 CLICK_STRONG）。
    ClickStrong = 2,
}

/// 一次待发送的触觉反馈请求。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct TrackpadHapticPulse {
    pub kind: TrackpadHapticPulseKind,
    pub side: TrackpadSide,
    pub strength: TrackpadHapticStrength,
}

impl TrackpadHapticPulse {
    /// 数值越大越优先。
    pub const fn priority(&self) -> u8 {
        self.kind as u8
    }

    /// 构造普通 tick 请求。
    pub const fn tick(side: TrackpadSide, strength: TrackpadHapticStrength) -> Self {
        Self {
            kind: TrackpadHapticPulseKind::Tick,
            side,
            strength,
        }
    }

    /// 构造按压 `CLICK_STRONG` 请求。
    pub const fn click_strong(side: TrackpadSide, strength: TrackpadHapticStrength) -> Self {
        Self {
            kind: TrackpadHapticPulseKind::ClickStrong,
            side,
            strength,
        }
    }

    /// 构造轮盘换格请求（`side` 不参与寻址，固定双触控板）。
    pub const fn radial_selection(strength: TrackpadHapticStrength) -> Self {
        Self {
            kind: TrackpadHapticPulseKind::RadialSelection,
            side: TrackpadSide::Left,
            strength,
        }
    }

    /// 将当前请求打包为 4 字节 Triton `0x82` 报告。
    pub const fn to_report(&self) -> [u8; HAPTIC_COMMAND_REPORT_LENGTH] {
        match self.kind {
            TrackpadHapticPulseKind::ClickStrong => {
                build_trackpad_click_report(self.side, self.strength)
            }
            TrackpadHapticPulseKind::RadialSelection => build_radial_selection_report(self.strength),
            TrackpadHapticPulseKind::Tick => build_trackpad_command_report(self.side, self.strength),
        }
    }

    /// 将当前请求打包为 65 字节 Steam Deck Neptune `0xEA` `HIDIOCSFEATURE` 报告。
    pub const fn to_neptune_feature_report(&self) -> [u8; NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH] {
        let gain = get_gain_db(self.strength);
        match self.kind {
            TrackpadHapticPulseKind::ClickStrong => {
                build_neptune_haptic_feature_report(get_neptune_side(self.side), COMMAND_CLICK_STRONG, gain)
            }
            TrackpadHapticPulseKind::RadialSelection => {
                build_neptune_haptic_feature_report(NEPTUNE_SIDE_BOTH_TRACKPADS, COMMAND_CLICK, gain)
            }
            TrackpadHapticPulseKind::Tick => {
                build_neptune_haptic_feature_report(get_neptune_side(self.side), COMMAND_CLICK, gain)
            }
        }
    }
}

/// Triton 触觉后台发送槽：`CLICK_STRONG` 优先级最高，绝不会被紧随其后的普通 `TICK` 覆盖；
/// 同种类保持“只保留最新一次”的合并策略，避免写设备变慢时积压。
#[derive(Debug, Clone, Default)]
pub struct HapticPendingSlots {
    click_strong: Option<TrackpadHapticPulse>,
    radial_selection: Option<TrackpadHapticPulse>,
    tick: Option<TrackpadHapticPulse>,
}

impl HapticPendingSlots {
    /// 创建一个空的待发送槽容器。
    pub const fn new() -> Self {
        Self {
            click_strong: None,
            radial_selection: None,
            tick: None,
        }
    }

    /// 是否有任意待发送请求。
    pub const fn has_pending(&self) -> bool {
        self.click_strong.is_some() || self.radial_selection.is_some() || self.tick.is_some()
    }

    /// 当前占用的槽数。
    pub const fn count(&self) -> usize {
        (self.click_strong.is_some() as usize)
            + (self.radial_selection.is_some() as usize)
            + (self.tick.is_some() as usize)
    }

    /// 入队一个请求：按种类写入各自槽位，同种类新请求覆盖旧请求。
    pub fn enqueue(&mut self, pulse: TrackpadHapticPulse) {
        match pulse.kind {
            TrackpadHapticPulseKind::ClickStrong => self.click_strong = Some(pulse),
            TrackpadHapticPulseKind::RadialSelection => self.radial_selection = Some(pulse),
            TrackpadHapticPulseKind::Tick => self.tick = Some(pulse),
        }
    }

    /// 按优先级取出下一个请求：`ClickStrong` → `RadialSelection` → `Tick`。
    pub fn try_dequeue(&mut self) -> Option<TrackpadHapticPulse> {
        if let Some(click) = self.click_strong.take() {
            return Some(click);
        }
        if let Some(radial) = self.radial_selection.take() {
            return Some(radial);
        }
        if let Some(tick) = self.tick.take() {
            return Some(tick);
        }
        None
    }

    /// 清空全部槽位。
    pub fn clear(&mut self) {
        self.click_strong = None;
        self.radial_selection = None;
        self.tick = None;
    }
}

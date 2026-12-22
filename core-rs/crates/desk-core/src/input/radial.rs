//! 右扳机 8 扇区轮盘状态机与主机回调口子。

use std::sync::Arc;

use crate::config::{RadialMenuOptions, TrackpadHapticStrength};
use crate::input::{IHapticFeedback, NullHapticFeedback};

/// 轮盘 UI 的主机口子：实现必须快速返回、绝不阻塞。
pub trait IRadialMenuHost: Send + Sync {
    /// 将本次操作的设备顺序交给后台线程。
    fn cycle_microphone(&self, _ids: &[String]) {}

    /// 软键盘右板模式切换通知（`true` = 双触控板打字，`false` = 右板保持鼠标）。
    fn on_keyboard_dual_pad_changed(&self, _dual_pad: bool) {}

    /// 打开时取映射器已经生效的快照，避免热重载与界面标签不同步。
    fn open_menu(&self, session_id: i32, options: &RadialMenuOptions) {
        self.open(session_id, options.items.len());
    }

    /// 一次轮盘会话打开（`session_id` 递增唯一，`item_count` 为配置条目数）。
    fn open(&self, session_id: i32, item_count: usize);

    /// 当前选中的扇区（`0` = 正上，顺时针 `0..7`；`None` 表示位于中心死区）。
    fn update_selection(&self, session_id: i32, selected_index: Option<usize>);

    /// 会话关闭；`selected_index` 是关闭瞬间选中的扇区。
    fn close(&self, session_id: i32, selected_index: Option<usize>);
}

/// 空轮盘主机：什么也不做。
#[derive(Debug, Clone, Copy, Default)]
pub struct NullRadialMenuHost;

impl IRadialMenuHost for NullRadialMenuHost {
    fn open(&self, _session_id: i32, _item_count: usize) {}
    fn update_selection(&self, _session_id: i32, _selected_index: Option<usize>) {}
    fn close(&self, _session_id: i32, _selected_index: Option<usize>) {}
}

/// 一次 [`RadialMenuStateMachine::update`] 的结果快照。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RadialMenuUpdate {
    pub session_opened: bool,
    pub session_closed: bool,
    pub selection_changed: bool,
    pub session_id: i32,
    pub selected_index: Option<usize>,
    pub angle_degrees: f64,
    pub magnitude: f64,
    pub in_deadzone: bool,
}

/// 右扳机 8 扇区轮盘纯逻辑状态机（扇区 0 = 正上，顺时针 0..7）。
pub struct RadialMenuStateMachine {
    options: RadialMenuOptions,
    haptic_feedback: Arc<dyn IHapticFeedback>,
    enter_threshold: f64,
    exit_threshold: f64,
    open: bool,
    session_id: i32,
    selected_index: Option<usize>,
    angle_degrees: f64,
    magnitude: f64,
}

impl RadialMenuStateMachine {
    /// 扇区数量固定为 8。
    pub const SECTOR_COUNT: usize = 8;
    /// 每个扇区张角（度）。
    pub const SECTOR_ANGLE_DEGREES: f64 = 360.0 / (Self::SECTOR_COUNT as f64);

    /// 创建轮盘状态机。
    pub fn new(
        options: RadialMenuOptions,
        haptic_feedback: Arc<dyn IHapticFeedback>,
        enter_threshold: f64,
        exit_threshold: f64,
    ) -> Self {
        Self {
            options,
            haptic_feedback,
            enter_threshold,
            exit_threshold,
            open: false,
            session_id: 0,
            selected_index: None,
            angle_degrees: 0.0,
            magnitude: 0.0,
        }
    }

    /// 使用默认几何参数与空触觉创建状态机（便捷构造）。
    pub fn with_defaults() -> Self {
        Self::new(
            RadialMenuOptions::default(),
            Arc::new(NullHapticFeedback),
            0.65,
            0.45,
        )
    }

    /// 当前是否处于打开会话。
    pub const fn is_open(&self) -> bool {
        self.open
    }

    /// 会话编号：初始 0，每次打开递增 1。
    pub const fn session_id(&self) -> i32 {
        self.session_id
    }

    /// 当前选中的扇区（`0..7`）；在中心死区内为 `None`。
    pub const fn selected_index(&self) -> Option<usize> {
        self.selected_index
    }

    /// 最近一次更新的相对角度（已 wrap 到 `[-180, 180)` 并减去旋转偏移；死区内为 `0`）。
    pub const fn angle_degrees(&self) -> f64 {
        self.angle_degrees
    }

    /// 最近一次更新的摇杆矢量长度。
    pub const fn magnitude(&self) -> f64 {
        self.magnitude
    }

    /// 配置条目数（仅用于传给主机）。
    pub fn item_count(&self) -> usize {
        self.options.items.len()
    }

    /// 用一帧的右扳机模拟量（`0..1`）与右摇杆坐标（`-1..1`）推进状态机。
    pub fn update(
        &mut self,
        trigger: f64,
        x: f64,
        y: f64,
        strength: TrackpadHapticStrength,
    ) -> RadialMenuUpdate {
        let mut magnitude = (x * x + y * y).sqrt();
        if !magnitude.is_finite() {
            magnitude = 0.0;
        }

        let mut opened = false;
        let closed = self.open && (!trigger.is_finite() || trigger <= 0.0 || trigger < self.exit_threshold);

        if !self.open {
            if !trigger.is_finite() || trigger < self.enter_threshold {
                self.magnitude = magnitude;
                return RadialMenuUpdate {
                    session_opened: false,
                    session_closed: false,
                    selection_changed: false,
                    session_id: self.session_id,
                    selected_index: self.selected_index,
                    angle_degrees: self.angle_degrees,
                    magnitude,
                    in_deadzone: true,
                };
            }

            self.open = true;
            self.session_id += 1;
            self.selected_index = None;
            self.angle_degrees = 0.0;
            opened = true;
        }

        let previous_index = self.selected_index;
        self.magnitude = magnitude;

        let inner_deadzone = self.options.inner_deadzone;
        let exit_deadzone = (inner_deadzone - self.options.deadzone_hysteresis.max(0.0)).max(0.0);
        let mut has_angle = false;
        let mut angle = 0.0;

        if magnitude > 0.0
            && (magnitude >= inner_deadzone
                || (previous_index.is_some() && magnitude >= exit_deadzone))
        {
            has_angle = true;
            angle = Self::relative_angle(x, y, self.options.rotation_offset_degrees);
        }

        if let Some(current) = previous_index {
            if magnitude > 0.0 && magnitude >= exit_deadzone {
                if has_angle {
                    self.angle_degrees = angle;
                    if magnitude >= inner_deadzone {
                        let center = (current as f64) * Self::SECTOR_ANGLE_DEGREES;
                        let delta = Self::wrap_degrees(angle - center).abs();
                        if delta
                            > Self::SECTOR_ANGLE_DEGREES / 2.0
                                + self.options.angular_hysteresis_degrees.max(0.0)
                        {
                            self.selected_index = Some(Self::get_sector_index(angle));
                        }
                    }
                }
            } else {
                self.selected_index = None;
                self.angle_degrees = 0.0;
            }
        } else if magnitude >= inner_deadzone && has_angle {
            self.angle_degrees = angle;
            self.selected_index = Some(Self::get_sector_index(angle));
        } else {
            self.angle_degrees = 0.0;
        }

        // 松开帧也要采样摇杆，避免同帧回中误触；异常扳机读数只取消。
        let selected_index = if trigger.is_finite() {
            self.selected_index
        } else {
            None
        };
        let selection_changed = !closed && previous_index != selected_index;
        if closed {
            self.cancel();
        }
        if selection_changed && self.selected_index.is_some() {
            self.haptic_feedback
                .pulse_radial_selection_changed(strength);
        }

        RadialMenuUpdate {
            session_opened: opened,
            session_closed: closed,
            selection_changed,
            session_id: self.session_id,
            selected_index,
            angle_degrees: angle,
            magnitude,
            in_deadzone: selected_index.is_none(),
        }
    }

    /// 立即取消当前会话（断连、配置切换、关闭轮盘）；返回 `true` 表示此前确实打开。
    pub fn cancel(&mut self) -> bool {
        if !self.open {
            return false;
        }

        self.open = false;
        self.selected_index = None;
        self.angle_degrees = 0.0;
        self.magnitude = 0.0;
        true
    }

    /// 把任意角度 wrap 到 `[-180, 180)` 区间（180 归一到 -180，-0 归一到 0）。
    pub fn wrap_degrees(degrees: f64) -> f64 {
        if !degrees.is_finite() {
            return 0.0;
        }

        let mut wrapped = degrees % 360.0;
        if wrapped >= 180.0 {
            wrapped -= 360.0;
        } else if wrapped < -180.0 {
            wrapped += 360.0;
        }

        if wrapped == 0.0 {
            0.0
        } else {
            wrapped
        }
    }

    /// 把 `[-180, 180)` 的角度换算成扇区编号（`0` = 正上、顺时针）。
    pub fn get_sector_index(angle_degrees: f64) -> usize {
        let angle = Self::wrap_degrees(angle_degrees);
        let index = ((angle + Self::SECTOR_ANGLE_DEGREES / 2.0) / Self::SECTOR_ANGLE_DEGREES)
            .floor() as isize;
        let count = Self::SECTOR_COUNT as isize;
        (((index % count) + count) % count) as usize
    }

    /// 计算方向角：`atan2(x, -y)` 转度后 wrap 到 `[-180, 180)`，再减去旋转偏移。
    pub fn relative_angle(x: f64, y: f64, rotation_offset_degrees: f64) -> f64 {
        let degrees = x.atan2(-y) * 180.0 / std::f64::consts::PI;
        Self::wrap_degrees(degrees - rotation_offset_degrees)
    }
}

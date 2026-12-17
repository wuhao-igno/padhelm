//! 左触摸板「滚轮中防误按右键」纯逻辑门（120ms 滚动保护窗 + 75ms 防弹跳最小间隔）。

use std::sync::Arc;

use crate::clock::Clock;

/// 左触摸板按压防误触与防误吞门控。
pub struct LeftPadClickGate {
    clock: Arc<dyn Clock>,
    last_scroll_activity_ms: Option<u64>,
    last_accepted_press_ms: Option<u64>,
    press_down: bool,
    accepted_press_down: bool,
    suppressed_until_release: bool,
}

impl LeftPadClickGate {
    /// 滚动活动后的误触保护窗口（毫秒）。
    pub const LEFT_SCROLL_GUARD_MS: u64 = 120;
    /// 两次被接受的按压之间的最小间隔（毫秒），防按压弹跳。
    pub const LEFT_CLICK_MIN_INTERVAL_MS: u64 = 75;

    /// 使用注入的时钟创建门控。
    pub fn new(clock: Arc<dyn Clock>) -> Self {
        Self {
            clock,
            last_scroll_activity_ms: None,
            last_accepted_press_ms: None,
            press_down: false,
            accepted_press_down: false,
            suppressed_until_release: false,
        }
    }

    /// 当前物理按压是否正被接受并按住。
    pub const fn is_accepted_press_held(&self) -> bool {
        self.accepted_press_down
    }

    /// 按住已被接受的左板按压期间为 `true`：调用方必须暂停左板滚轮输出。
    pub const fn is_scroll_paused(&self) -> bool {
        self.accepted_press_down
    }

    /// 当前这次物理按压是否已被判为误触/弹跳并在等待抬起。
    pub const fn is_suppressed_until_release(&self) -> bool {
        self.suppressed_until_release
    }

    /// 记录一次“有意义的左板滚动活动”（实际产出滚轮刻度或相对防误触原点位移 `>= 0.06` 时调用）。
    pub fn register_scroll_activity(&mut self) {
        self.last_scroll_activity_ms = Some(self.clock.now_ms());
    }

    /// 处理左板按压的按下沿（重复调用同一次按住返回 `false`）。
    /// 返回 `true` 表示接受这次按压；返回 `false` 表示命中滚动保护或防弹跳被静默抑制。
    pub fn on_press_down(&mut self) -> bool {
        if self.press_down {
            return false;
        }

        self.press_down = true;
        let now = self.clock.now_ms();

        if let Some(scroll_at) = self.last_scroll_activity_ms {
            if now.saturating_sub(scroll_at) < Self::LEFT_SCROLL_GUARD_MS {
                self.suppressed_until_release = true;
                return false;
            }
        }

        if let Some(accepted_at) = self.last_accepted_press_ms {
            if now.saturating_sub(accepted_at) < Self::LEFT_CLICK_MIN_INTERVAL_MS {
                self.suppressed_until_release = true;
                return false;
            }
        }

        self.accepted_press_down = true;
        self.last_accepted_press_ms = Some(now);
        true
    }

    /// 处理左板按压的抬起沿。返回 `true` 表示这次按压此前被接受并按住。
    pub fn on_press_up(&mut self) -> bool {
        if !self.press_down {
            return false;
        }

        self.press_down = false;
        let accepted = self.accepted_press_down;
        self.accepted_press_down = false;
        self.suppressed_until_release = false;
        accepted
    }

    /// 清空全部内部状态（配置切换、断连、重置时调用）。
    pub fn reset(&mut self) {
        self.last_scroll_activity_ms = None;
        self.last_accepted_press_ms = None;
        self.press_down = false;
        self.accepted_press_down = false;
        self.suppressed_until_release = false;
    }
}

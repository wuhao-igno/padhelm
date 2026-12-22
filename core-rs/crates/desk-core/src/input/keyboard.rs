//! 浮动键盘的唯一键位表、左右板压力判定与浮层会话。只接收键位编号，不接收任意文本。
use super::{ControllerButton as Button, ControllerState, TouchpadState, VirtualKeyCode as Vk};
use serde::Serialize;

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum KeyboardAction {
    Ready,
    Dismiss,
    Fallback,
    ToggleDock,
    Key(usize),
    KeyDown(usize),
    CancelPress,
}

const REPEAT_DELAY_MS: u64 = 400;
const REPEAT_INTERVAL_MS: u64 = 60;
const REPEAT_STALE_MS: u64 = 500;

/// 指针退格和 LT+B 独立计时。轮询卡顿时不追补错过的次数。
#[derive(Default)]
pub(super) struct BackspaceRepeat {
    next_due_ms: Option<u64>,
}

impl BackspaceRepeat {
    pub(super) fn start(&mut self, now: u64) {
        self.next_due_ms = Some(now.saturating_add(REPEAT_DELAY_MS));
    }

    pub(super) fn cancel(&mut self) {
        self.next_due_ms = None;
    }

    pub(super) fn active(&self) -> bool {
        self.next_due_ms.is_some()
    }

    pub(super) fn tick(&mut self, now: u64) -> bool {
        let Some(due) = self.next_due_ms else { return false };
        if now < due {
            return false;
        }
        if now - due >= REPEAT_STALE_MS {
            self.cancel();
            return false;
        }
        self.next_due_ms = Some(now.saturating_add(REPEAT_INTERVAL_MS));
        true
    }
}

const SHIFT: usize = 30;
const SYMBOL: usize = 39;
const ROWS: [&str; 5] = [
    "1234567890",
    "QWERTYUIOP",
    "ASDFGHJKL⌫",
    "⇧ZXCVBNM↵",
    "符英控,顶空底.-+←→",
];
const SYMBOLS: [&str; 5] = [
    "!@#$%^&*()",
    "~_+-=[]{}|",
    "<>:;\"/?'@⌫",
    "⇧`\\()&*%↵",
    "字英控,顶空底.-+←→",
];
const WIDTHS: [&[u8]; 5] = [
    &[10; 10],
    &[10; 10],
    &[9, 9, 9, 9, 9, 9, 9, 9, 9, 19],
    &[14, 10, 10, 10, 10, 10, 10, 10, 16],
    &[8, 8, 10, 7, 8, 18, 8, 7, 6, 6, 7, 7],
];

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct KeyCap {
    pub row: u8,
    pub x: u8,
    pub width: u8,
    pub label: String,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct KeyboardView {
    pub session: u64,
    pub revision: u32,
    pub visible: bool,
    pub selected: Option<usize>,
    pub right_selected: Option<usize>,
    pub shift: bool,
    pub symbols: bool,
    pub blocked: bool,
    pub pressed: bool,
    pub right_pressed: bool,
    pub dual_pad: bool,
    /// 默认贴顶。收起再打开时沿用本次运行期间的选择。
    pub dock_bottom: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct KeyboardEvent {
    #[serde(flatten)]
    pub view: KeyboardView,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub keys: Option<Vec<KeyCap>>,
}

#[derive(Default)]
pub struct Keyboard {
    pub(super) enabled: bool,
    pub(super) open: bool,
    pub(super) view: KeyboardView,
    last_sent: KeyboardView,
    keys: Vec<KeyCap>,
    latched: bool,
    right_latched: bool,
    awaiting_since: Option<u64>,
    repeat: BackspaceRepeat,
    trigger_shift: bool,
    one_shot_shift: bool,
}

impl Keyboard {
    pub fn enable(&mut self) {
        self.enabled = true;
    }

    pub fn set_dual_pad(&mut self, dual_pad: bool) {
        self.view.dual_pad = dual_pad;
        if !dual_pad {
            self.view.right_selected = None;
            self.view.right_pressed = false;
            self.right_latched = false;
        }
    }

    pub fn is_repeating(&self) -> bool {
        self.repeat.active()
    }

    pub fn cancel_repeat(&mut self) {
        self.repeat.cancel();
    }

    pub(super) fn close(&mut self) {
        self.open = false;
        self.view.visible = false;
        self.view.selected = None;
        self.view.right_selected = None;
        self.view.pressed = false;
        self.view.right_pressed = false;
        self.latched = false;
        self.right_latched = false;
        self.awaiting_since = None;
        self.repeat.cancel();
    }

    pub(super) fn toggle(&mut self, now: u64) {
        if self.open {
            self.close();
            return;
        }
        let dual_pad = self.view.dual_pad;
        self.open = true;
        self.trigger_shift = false;
        self.one_shot_shift = false;
        self.view = KeyboardView {
            session: self.view.session.wrapping_add(1),
            visible: true,
            dual_pad,
            dock_bottom: self.view.dock_bottom,
            ..Default::default()
        };
        self.latched = false;
        self.right_latched = false;
        self.awaiting_since = Some(now);
        self.repeat.cancel();
        self.rebuild();
    }

    pub(super) fn suspend(&mut self) {
        self.view.visible = false;
        self.view.selected = None;
        self.view.right_selected = None;
        self.view.pressed = false;
        self.view.right_pressed = false;
        self.latched = false;
        self.right_latched = false;
        self.awaiting_since = None;
        self.repeat.cancel();
    }

    pub fn ready(&mut self, session: u64) {
        if self.view.session == session && self.view.visible {
            self.awaiting_since = None;
        }
    }

    pub(super) fn timed_out(&self, now: u64) -> bool {
        self.awaiting_since
            .is_some_and(|t| now.saturating_sub(t) >= 1500)
    }

    pub(super) fn accepts(&self, session: u64, revision: u32) -> bool {
        self.view.visible && self.view.session == session && self.view.revision == revision
    }

    pub fn event(&mut self) -> Option<KeyboardEvent> {
        let v = self.view;
        if v == self.last_sent || (!v.visible && !self.last_sent.visible) {
            return None;
        }
        let layout = v.visible
            && (!self.last_sent.visible
                || self.last_sent.session != v.session
                || self.last_sent.revision != v.revision);
        self.last_sent = v;
        Some(KeyboardEvent {
            view: v,
            keys: layout.then(|| self.keys.clone()),
        })
    }

    /// 只在轻按或实体按压的共同上升沿返回键号，按住滑动不连发。
    /// 返回 `(左板命中键号, 右板命中键号)`；未开启双触控板模式时右板始终为 `None`。
    pub(super) fn update(
        &mut self,
        state: &ControllerState,
        now: u64,
        blocked: bool,
    ) -> (Option<usize>, Option<usize>) {
        let v = &mut self.view;
        if !v.visible {
            v.session = v.session.wrapping_add(1);
            v.visible = true;
            self.awaiting_since = Some(now);
        }
        v.blocked = blocked;
        let waiting = blocked || self.awaiting_since.is_some();

        let left_pad = state.left_touchpad;
        let left_down =
            left_pad.light_pressed(state.is_pressed(Button::LEFT_TRACKPAD_CLICK), self.latched);
        let left_rising = left_down && !self.latched;
        self.latched = left_down;

        let left_hit = if waiting {
            v.selected = if blocked {
                None
            } else {
                hit(&self.keys, left_pad, 0.0, 56.0, None)
            };
            v.pressed = false;
            None
        } else {
            if !left_down || !v.pressed {
                v.selected = hit(&self.keys, left_pad, 0.0, 56.0, v.selected);
            }
            v.pressed = left_down && (left_rising || v.pressed) && v.selected.is_some();
            v.selected.filter(|_| left_rising)
        };

        let right_hit = if v.dual_pad {
            let right_pad = state.right_touchpad;
            let right_down = right_pad.light_pressed(
                state.is_pressed(Button::RIGHT_TRACKPAD_CLICK),
                self.right_latched,
            );
            let right_rising = right_down && !self.right_latched;
            self.right_latched = right_down;

            if waiting {
                v.right_selected = if blocked {
                    None
                } else {
                    hit(&self.keys, right_pad, 44.0, 56.0, None)
                };
                v.right_pressed = false;
                None
            } else {
                if !right_down || !v.right_pressed {
                    v.right_selected = hit(&self.keys, right_pad, 44.0, 56.0, v.right_selected);
                }
                v.right_pressed =
                    right_down && (right_rising || v.right_pressed) && v.right_selected.is_some();
                v.right_selected.filter(|_| right_rising)
            }
        } else {
            v.right_selected = None;
            v.right_pressed = false;
            self.right_latched = false;
            None
        };

        (left_hit, right_hit)
    }

    pub(super) fn set_trigger_shift(&mut self, active: bool) {
        self.trigger_shift = active;
        if self.view.shift != (active || self.one_shot_shift) {
            self.rebuild();
        }
    }

    pub(super) fn set_dock_bottom(&mut self, bottom: bool) {
        if !self.view.visible || self.awaiting_since.is_some() || self.view.blocked {
            return;
        }
        if self.view.dock_bottom != bottom {
            self.view.dock_bottom = bottom;
            // 面板移动后旧位置的点击与退格连发都失效。
            self.rebuild();
        }
    }

    fn rebuild(&mut self) {
        self.view.shift = self.trigger_shift || self.one_shot_shift;
        self.keys.clear();
        // 两个停靠键在空格两侧绘制，编号追加到末尾，原有键号保持不变。
        let mut dock_keys = Vec::with_capacity(2);
        let rows = if self.view.symbols { SYMBOLS } else { ROWS };
        for (row, line) in rows.iter().enumerate() {
            let mut x = 0;
            for (ch, &width) in line.chars().zip(WIDTHS[row]) {
                let label = match ch {
                    '顶' => "贴顶".into(),
                    '底' => "贴底".into(),
                    '空' => "空格".into(),
                    '符' => "#+=".into(),
                    '字' => "ABC".into(),
                    '英' => "⇧切".into(),
                    '控' => "Ctrl切".into(),
                    '⇧' => "Shift".into(),
                    '↵' => "回车".into(),
                    '⌫' => "退格".into(),
                    c if self.view.shift => shifted(c).to_string(),
                    c => c.to_string(),
                };
                let keys = if matches!(ch, '顶' | '底') {
                    &mut dock_keys
                } else {
                    &mut self.keys
                };
                keys.push(KeyCap {
                    row: row as u8,
                    x,
                    width,
                    label,
                });
                x += width;
            }
            debug_assert_eq!(x, 100);
        }
        self.keys.extend(dock_keys);
        self.view.revision += 1;
        self.repeat.cancel();
    }

    /// 指针按下键帽：退格键立即触发一次并启动 400ms/60ms 连发，其余键待抬起时由 `Key` 触发。
    pub(super) fn begin_key_down(&mut self, id: usize, now: u64) -> Option<(Vk, bool)> {
        if !self.view.visible || self.awaiting_since.is_some() || self.view.blocked {
            self.repeat.cancel();
            return None;
        }
        let is_backspace = self.keys.get(id).is_some_and(|cap| cap.label == "退格");
        if !is_backspace {
            self.repeat.cancel();
            return None;
        }
        let stroke = self.activate(id)?;
        self.repeat.start(now);
        Some(stroke)
    }

    /// 驱动退格长按连删计时；失焦、隐藏、阻塞或长时间卡顿时立即停止连发。
    pub(super) fn tick_repeat(&mut self, now: u64, blocked: bool) -> Option<(Vk, bool)> {
        if blocked || !self.view.visible || self.awaiting_since.is_some() {
            self.repeat.cancel();
            return None;
        }
        self.repeat.tick(now).then_some((Vk::Backspace, false))
    }

    pub(super) fn activate(&mut self, id: usize) -> Option<(Vk, bool)> {
        if !self.view.visible || self.awaiting_since.is_some() || self.view.blocked {
            return None;
        }
        let cap = self.keys.get(id)?;
        if id == SHIFT || id == SYMBOL {
            if id == SHIFT {
                if self.trigger_shift {
                    return None;
                }
                self.one_shot_shift = !self.one_shot_shift;
            } else {
                self.view.symbols = !self.view.symbols;
                self.one_shot_shift = false;
            }
            self.rebuild();
            return None;
        }
        let (key, shift) = match cap.label.as_str() {
            // 主层的 + 对应物理 =/+ 键，输入法翻页不附带 Shift。符号层仍输入字面加号。
            "+" if !self.view.symbols => (Vk::Equals, self.view.shift),
            // 语言切换独立短按，由映射器定时松开，不走大写层。
            "⇧切" => (Vk::LeftShift, false),
            "Ctrl切" => (Vk::LeftControl, false),
            "贴顶" | "贴底" => {
                self.set_dock_bottom(cap.label == "贴底");
                return None;
            }
            "空格" => (Vk::Space, false),
            "回车" => (Vk::Return, false),
            "退格" => (Vk::Backspace, false),
            "←" => (Vk::Left, false),
            "→" => (Vk::Right, false),
            s => stroke(s.chars().next()?, self.view.shift)?,
        };
        if self.one_shot_shift && key != Vk::Backspace {
            self.one_shot_shift = false;
            self.rebuild();
        }
        Some((key, shift))
    }
}

fn hit(
    keys: &[KeyCap],
    pad: TouchpadState,
    x_offset: f64,
    x_span: f64,
    previous: Option<usize>,
) -> Option<usize> {
    if !pad.down || !pad.x.is_finite() || !pad.y.is_finite() {
        return None;
    }
    let x = x_offset + pad.x.clamp(0., 1.) * x_span;
    let y = pad.y.clamp(0., 1.) * 5.;
    // 键边留出细小的回差，避免按压位移把选中的键推到邻格。
    if let Some(k) = previous.and_then(|p| keys.get(p)) {
        if (x - k.x as f64) >= -0.65
            && x <= (k.x + k.width) as f64 + 0.65
            && y >= k.row as f64 - 0.06
            && y <= k.row as f64 + 1.06
        {
            return previous;
        }
    }
    keys.iter()
        .position(|k| {
            k.row == (y as u8).min(4)
                && (k.x == 0 || x > f64::from(k.x))
                && x <= f64::from(k.x + k.width)
        })
}

const PLAIN: &str = "1234567890`-=[]\\;',./";
const UPPER: &str = "!@#$%^&*()~_+{}|:\"<>?";
fn shifted(ch: char) -> char {
    PLAIN
        .find(ch)
        .map(|i| UPPER.as_bytes()[i] as char)
        .unwrap_or(ch)
}
fn stroke(ch: char, shift: bool) -> Option<(Vk, bool)> {
    if ch.is_ascii_uppercase() {
        return Vk::ALL
            .iter()
            .copied()
            .find(|&k| k as u16 == ch as u16)
            .map(|k| (k, shift));
    }
    let i = PLAIN.find(ch).or_else(|| UPPER.find(ch))?;
    let keys = [
        Vk::Number1,
        Vk::Number2,
        Vk::Number3,
        Vk::Number4,
        Vk::Number5,
        Vk::Number6,
        Vk::Number7,
        Vk::Number8,
        Vk::Number9,
        Vk::Number0,
        Vk::Backquote,
        Vk::Minus,
        Vk::Equals,
        Vk::LeftBracket,
        Vk::RightBracket,
        Vk::Backslash,
        Vk::Semicolon,
        Vk::Quote,
        Vk::Comma,
        Vk::Period,
        Vk::Slash,
    ];
    Some((keys[i], UPPER.contains(ch)))
}

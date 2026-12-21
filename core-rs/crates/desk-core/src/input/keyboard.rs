//! 浮动键盘的唯一键位表、左板压力判定与浮层会话。只接收键位编号，不接收任意文本。
use super::{ControllerButton as Button, ControllerState, TouchpadState, VirtualKeyCode as Vk};
use serde::Serialize;

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum KeyboardAction {
    Ready,
    Dismiss,
    Fallback,
    Key(usize),
    KeyDown(usize),
    CancelPress,
}

const REPEAT_DELAY_MS: u64 = 400;
const REPEAT_INTERVAL_MS: u64 = 60;
const REPEAT_STALE_MS: u64 = 500;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct RepeatState {
    key_id: usize,
    next_due_ms: u64,
}

const SHIFT: usize = 30;
const SYMBOL: usize = 39;
const ROWS: [&str; 5] = [
    "1234567890",
    "QWERTYUIOP",
    "ASDFGHJKL⌫",
    "⇧ZXCVBNM↵",
    "符,空.-+←→",
];
const SYMBOLS: [&str; 5] = [
    "!@#$%^&*()",
    "~_+-=[]{}|",
    "<>:;\"/?'@⌫",
    "⇧`\\()&*%↵",
    "字,空.-+←→",
];
const WIDTHS: [&[u8]; 5] = [
    &[10; 10],
    &[10; 10],
    &[9, 9, 9, 9, 9, 9, 9, 9, 9, 19],
    &[14, 10, 10, 10, 10, 10, 10, 10, 16],
    &[14, 10, 36, 8, 8, 8, 8, 8],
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
    pub shift: bool,
    pub symbols: bool,
    pub blocked: bool,
    pub pressed: bool,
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
    awaiting_since: Option<u64>,
    repeat: Option<RepeatState>,
}

impl Keyboard {
    pub fn enable(&mut self) {
        self.enabled = true;
    }

    pub fn is_repeating(&self) -> bool {
        self.repeat.is_some()
    }

    pub fn cancel_repeat(&mut self) {
        self.repeat = None;
    }

    pub(super) fn close(&mut self) {
        self.open = false;
        self.view.visible = false;
        self.latched = false;
        self.awaiting_since = None;
        self.repeat = None;
    }

    pub(super) fn toggle(&mut self, now: u64) {
        if self.open {
            self.close();
            return;
        }
        self.open = true;
        self.view = KeyboardView {
            session: self.view.session.wrapping_add(1),
            visible: true,
            ..Default::default()
        };
        self.awaiting_since = Some(now);
        self.repeat = None;
        self.rebuild();
    }

    pub(super) fn suspend(&mut self) {
        self.view.visible = false;
        self.latched = false;
        self.awaiting_since = None;
        self.repeat = None;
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
    pub(super) fn update(
        &mut self,
        state: &ControllerState,
        now: u64,
        blocked: bool,
    ) -> Option<usize> {
        let v = &mut self.view;
        if !v.visible {
            v.session = v.session.wrapping_add(1);
            v.visible = true;
            self.awaiting_since = Some(now);
        }
        v.blocked = blocked;
        let pad = state.left_touchpad;
        let down = pad.light_pressed(state.is_pressed(Button::LEFT_TRACKPAD_CLICK), self.latched);
        let rising = down && !self.latched;
        self.latched = down;

        // 等待浮层或 LT 占用时也跟踪按压，恢复后必须先松开才允许输入。
        if blocked || self.awaiting_since.is_some() {
            v.selected = if blocked {
                None
            } else {
                hit(&self.keys, pad, None)
            };
            v.pressed = false;
            return None;
        }
        if !down || !v.pressed {
            v.selected = hit(&self.keys, pad, v.selected);
        }
        v.pressed = down && (rising || v.pressed) && v.selected.is_some();
        v.selected.filter(|_| rising)
    }

    fn rebuild(&mut self) {
        self.keys.clear();
        let rows = if self.view.symbols { SYMBOLS } else { ROWS };
        for (row, line) in rows.iter().enumerate() {
            let mut x = 0;
            for (ch, &width) in line.chars().zip(WIDTHS[row]) {
                let label = match ch {
                    '空' => "空格".into(),
                    '符' => "#+=".into(),
                    '字' => "ABC".into(),
                    '⇧' => "Shift".into(),
                    '↵' => "回车".into(),
                    '⌫' => "退格".into(),
                    c if self.view.shift => shifted(c).to_string(),
                    c => c.to_string(),
                };
                self.keys.push(KeyCap {
                    row: row as u8,
                    x,
                    width,
                    label,
                });
                x += width;
            }
            debug_assert_eq!(x, 100);
        }
        self.view.revision += 1;
        self.repeat = None;
    }

    /// 指针按下键帽：退格键立即触发一次并启动 400ms/60ms 连发，其余键待抬起时由 `Key` 触发。
    pub(super) fn begin_key_down(&mut self, id: usize, now: u64) -> Option<(Vk, bool)> {
        if !self.view.visible || self.awaiting_since.is_some() || self.view.blocked {
            self.repeat = None;
            return None;
        }
        let is_backspace = self.keys.get(id).is_some_and(|cap| cap.label == "退格");
        if !is_backspace {
            self.repeat = None;
            return None;
        }
        let stroke = self.activate(id)?;
        self.repeat = Some(RepeatState {
            key_id: id,
            next_due_ms: now.saturating_add(REPEAT_DELAY_MS),
        });
        Some(stroke)
    }

    /// 驱动退格长按连删计时；失焦、隐藏、阻塞或长时间卡顿时立即停止连发。
    pub(super) fn tick_repeat(&mut self, now: u64, blocked: bool) -> Option<(Vk, bool)> {
        if blocked || !self.view.visible || self.awaiting_since.is_some() {
            self.repeat = None;
            return None;
        }
        let mut rep = self.repeat?;
        if now < rep.next_due_ms {
            return None;
        }
        if now.saturating_sub(rep.next_due_ms) >= REPEAT_STALE_MS {
            self.repeat = None;
            return None;
        }
        let stroke = self.activate(rep.key_id);
        if stroke.is_some() {
            rep.next_due_ms = now.saturating_add(REPEAT_INTERVAL_MS);
            self.repeat = Some(rep);
        } else {
            self.repeat = None;
        }
        stroke
    }

    pub(super) fn activate(&mut self, id: usize) -> Option<(Vk, bool)> {
        if !self.view.visible || self.awaiting_since.is_some() || self.view.blocked {
            return None;
        }
        let cap = self.keys.get(id)?;
        if id == SHIFT || id == SYMBOL {
            if id == SHIFT {
                self.view.shift = !self.view.shift;
            } else {
                self.view.symbols = !self.view.symbols;
                self.view.shift = false;
            }
            self.rebuild();
            return None;
        }
        let (key, shift) = match cap.label.as_str() {
            // 主层的 + 对应物理 =/+ 键，输入法翻页不附带 Shift。符号层仍输入字面加号。
            "+" if !self.view.symbols => (Vk::Equals, self.view.shift),
            "空格" => (Vk::Space, false),
            "回车" => (Vk::Return, false),
            "退格" => (Vk::Backspace, false),
            "←" => (Vk::Left, false),
            "→" => (Vk::Right, false),
            s => stroke(s.chars().next()?, self.view.shift)?,
        };
        if self.view.shift && key != Vk::Backspace {
            self.view.shift = false;
            self.rebuild();
        }
        Some((key, shift))
    }
}

fn hit(keys: &[KeyCap], pad: TouchpadState, previous: Option<usize>) -> Option<usize> {
    if !pad.down || !pad.x.is_finite() || !pad.y.is_finite() {
        return None;
    }
    let x = pad.x.clamp(0., 1.) * 56.;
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
        .position(|k| k.row == (y as u8).min(4) && x <= (k.x + k.width) as f64)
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

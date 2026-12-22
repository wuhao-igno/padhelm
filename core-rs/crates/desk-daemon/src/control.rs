//! `--control-stdin` 零 FFI 双向 NDJSON 控制协议与 `IRadialMenuHost` 事件桥接。

use std::io::{BufRead, BufReader, Write};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::thread;

use desk_core::config::RadialMenuItem;
use desk_core::input::IRadialMenuHost;
use desk_core::runtime::RuntimeStatus;
use serde::{Deserialize, Serialize};

/// 从 `stdin` 接收的控制命令（每行一条 JSON）。
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(tag = "cmd", rename_all = "camelCase")]
pub enum ControlCommand {
    /// 仅支持自制键盘的桌面界面会主动声明能力。
    KeyboardEnable,
    /// 手动切换浮动键盘开关（复用与 View 键一致的状态机）。
    KeyboardToggle,
    Keyboard {
        session: u64,
        revision: u32,
        action: desk_core::input::keyboard::KeyboardAction,
        #[serde(default)]
        foreground: i64,
    },
    /// 暂停桌面输入。
    Pause,
    /// 恢复桌面输入。
    Resume,
    /// 立即重新加载 `config.json`。
    Reload,
    /// `Manual` 共存模式下设置手动礼让状态。
    Yield { active: bool },
    /// 请求守护进程优雅退出。
    Shutdown,
}

/// 通道内部消息（包含 `stdin` EOF 感知）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ControlChannelMsg {
    Command(ControlCommand),
    InvalidLine(String),
    Eof,
}

/// 轮盘事件动作类型。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum RadialEventAction {
    Open,
    Update,
    Commit,
    Cancel,
}

/// 日志事件级别。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum LogLevel {
    Info,
    Warn,
    Error,
}

/// 向 `stdout` 输出的 NDJSON 事件（每行一条并立即 flush）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(tag = "event", rename_all = "camelCase")]
pub enum ControlEvent {
    Keyboard { state: desk_core::input::keyboard::KeyboardEvent },
    /// 守护进程初始化就绪。
    Ready { pid: u32, version: String },
    /// 运行时状态变化或心跳。
    Status { status: RuntimeStatus },
    /// 右扳机 8 扇区轮盘状态事件。
    #[serde(rename_all = "camelCase")]
    Radial {
        action: RadialEventAction,
        session_id: u64,
        active_index: i32,
        items: Vec<RadialMenuItem>,
    },
    /// 后台切换结果，供桌面浮层短暂显示。
    Microphone { ok: bool, message: String },
    /// 软键盘右板模式切换结果，供桌面浮层短暂显示并同步界面状态。
    #[serde(rename_all = "camelCase")]
    KeyboardMode { dual_pad: bool, message: String },
    /// 诊断日志事件。
    Log { level: LogLevel, message: String },
}

/// 解析单行 NDJSON 控制命令。
pub fn parse_control_command_line(line: &str) -> Result<ControlCommand, String> {
    let trimmed = line.trim();
    if trimmed.is_empty() {
        return Err("控制命令行为空。".to_string());
    }
    serde_json::from_str::<ControlCommand>(trimmed)
        .map_err(|e| format!("无法解析控制命令：{e}"))
}

/// 将控制事件序列化为单行 NDJSON（不含换行符）。
pub fn serialize_control_event(event: &ControlEvent) -> Result<String, String> {
    serde_json::to_string(event).map_err(|e| format!("序列化控制事件失败：{e}"))
}

/// 线程安全的 NDJSON 事件输出器（默认写向 `stdout`，测试可注入内存缓冲区）。
pub struct NdjsonEventSink<W: Write + Send> {
    writer: Mutex<W>,
}

impl<W: Write + Send> NdjsonEventSink<W> {
    /// 创建 NDJSON 输出器。
    pub fn new(writer: W) -> Self {
        Self {
            writer: Mutex::new(writer),
        }
    }

    /// 序列化并写入一行 NDJSON，随后立即 `flush`。
    pub fn emit(&self, event: &ControlEvent) {
        let Ok(line) = serialize_control_event(event) else {
            return;
        };
        if let Ok(mut guard) = self.writer.lock() {
            let _ = writeln!(guard, "{line}");
            let _ = guard.flush();
        }
    }

    /// 便捷发送日志事件。
    pub fn log(&self, level: LogLevel, message: impl Into<String>) {
        self.emit(&ControlEvent::Log {
            level,
            message: message.into(),
        });
    }

    /// 取出内部写入器（测试断言用）。
    pub fn into_inner(self) -> Result<W, String> {
        self.writer
            .into_inner()
            .map_err(|_| "NDJSON 输出器锁已被污染。".to_string())
    }
}

/// 对接 `desk_core::input::IRadialMenuHost`，把轮盘回调实时转为 NDJSON `"radial"` 事件。
pub struct NdjsonRadialMenuHost<W: Write + Send + 'static> {
    sink: Arc<NdjsonEventSink<W>>,
    items: Arc<Mutex<Vec<RadialMenuItem>>>,
    microphone: mpsc::SyncSender<Vec<String>>,
}

impl<W: Write + Send + 'static> NdjsonRadialMenuHost<W> {
    /// 创建轮盘事件桥接宿主。
    pub fn new(sink: Arc<NdjsonEventSink<W>>, items: Vec<RadialMenuItem>) -> Self {
        let (microphone, requests) = mpsc::sync_channel::<Vec<String>>(4);
        let output = Arc::downgrade(&sink);
        thread::spawn(move || {
            for ids in requests {
                let result = crate::audio::cycle(&ids);
                let Some(output) = output.upgrade() else { break };
                output.emit(&ControlEvent::Microphone {
                    ok: result.is_ok(),
                    message: result.map(|d| d.name).unwrap_or_else(|err| err),
                });
            }
        });
        Self { sink, items: Arc::new(Mutex::new(items)), microphone }
    }

    /// 热重载后更新轮盘条目列表。
    pub fn set_items(&self, next_items: Vec<RadialMenuItem>) {
        if let Ok(mut guard) = self.items.lock() {
            *guard = next_items;
        }
    }

    fn current_items(&self) -> Vec<RadialMenuItem> {
        self.items
            .lock()
            .map(|guard| guard.clone())
            .unwrap_or_default()
    }
}

impl<W: Write + Send + 'static> IRadialMenuHost for NdjsonRadialMenuHost<W> {
    fn cycle_microphone(&self, ids: &[String]) {
        if self.microphone.try_send(ids.to_vec()).is_err() {
            self.sink.emit(&ControlEvent::Microphone {
                ok: false, message: "系统音频繁忙，请稍后重试".into(),
            });
        }
    }

    fn on_keyboard_dual_pad_changed(&self, dual_pad: bool) {
        self.sink.emit(&ControlEvent::KeyboardMode {
            dual_pad,
            message: if dual_pad {
                "双触控板打字".into()
            } else {
                "右板鼠标模式".into()
            },
        });
    }

    fn open_menu(&self, session_id: i32, options: &desk_core::config::RadialMenuOptions) {
        self.set_items(options.items.clone());
        self.open(session_id, options.items.len());
    }

    fn open(&self, session_id: i32, _item_count: usize) {
        self.sink.emit(&ControlEvent::Radial {
            action: RadialEventAction::Open,
            session_id: session_id.max(0) as u64,
            active_index: -1,
            items: self.current_items(),
        });
    }

    fn update_selection(&self, session_id: i32, selected_index: Option<usize>) {
        let active_index = selected_index.map(|i| i as i32).unwrap_or(-1);
        self.sink.emit(&ControlEvent::Radial {
            action: RadialEventAction::Update,
            session_id: session_id.max(0) as u64,
            active_index,
            items: self.current_items(),
        });
    }

    fn close(&self, session_id: i32, selected_index: Option<usize>) {
        let (action, active_index) = match selected_index {
            Some(idx) => (RadialEventAction::Commit, idx as i32),
            None => (RadialEventAction::Cancel, -1),
        };
        self.sink.emit(&ControlEvent::Radial {
            action,
            session_id: session_id.max(0) as u64,
            active_index,
            items: self.current_items(),
        });
    }
}

/// 从任意可读流启动非阻塞控制命令读取线程（遇到 EOF 或读取错误时立即发送 [`ControlChannelMsg::Eof`]）。
pub fn spawn_control_reader<R: std::io::Read + Send + 'static>(
    reader: R,
) -> Receiver<ControlChannelMsg> {
    let (tx, rx): (Sender<ControlChannelMsg>, Receiver<ControlChannelMsg>) = mpsc::channel();
    let _ = thread::Builder::new()
        .name("DeskMouse 控制协议读取".to_string())
        .spawn(move || {
            let mut buf = BufReader::new(reader);
            let mut line = String::new();
            loop {
                line.clear();
                match buf.read_line(&mut line) {
                    Ok(0) => {
                        let _ = tx.send(ControlChannelMsg::Eof);
                        break;
                    }
                    Ok(_) => {
                        let trimmed = line.trim();
                        if trimmed.is_empty() {
                            continue;
                        }
                        let msg = match parse_control_command_line(trimmed) {
                            Ok(cmd) => ControlChannelMsg::Command(cmd),
                            Err(err) => ControlChannelMsg::InvalidLine(err),
                        };
                        if tx.send(msg).is_err() {
                            break;
                        }
                    }
                    Err(_) => {
                        let _ = tx.send(ControlChannelMsg::Eof);
                        break;
                    }
                }
            }
        });
    rx
}

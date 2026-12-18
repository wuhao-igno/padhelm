//! Linux / SteamOS 实时 Steam 状态探针：
//! - 通过 `/proc` 判断 Steam 客户端与 Gamescope 游戏模式会话；
//! - 增量 tail `~/.local/share/Steam/logs/gameprocess_log.txt`（UI mode 4=大屏幕 / 7=桌面 + 游戏 PID 验活）；
//! - 增量 tail `~/.local/share/Steam/logs/controller.txt`（`app: 413080` 桌面 vs `app: 769` 大屏幕/虚拟键盘/覆盖层 vs 游戏 AppID）。
//!
//! 只要处于 Gamescope 游戏模式、大屏幕 UI、SteamOS 虚拟键盘弹出或游戏中，均报告 `game_running = true`，
//! 令 `SteamWatcher(OffOnlyInGame)` 立即释放按键并 100% 交还 Steam 原生接管。

use std::collections::HashMap;
use std::env;
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use desk_core::coexistence::{SteamProbe, SteamProbeResult};

use crate::process::is_pid_alive;

/// Steam 桌面配置 AppID。
pub const STEAM_DESKTOP_APP_ID: u64 = 413_080;
/// Steam 大屏幕（GamepadUI）在 `gameprocess_log.txt` 中的 UI mode 编号。
pub const STEAM_UI_MODE_GAMEPAD: u32 = 4;
/// Steam 桌面客户端在 `gameprocess_log.txt` 中的 UI mode 编号。
pub const STEAM_UI_MODE_DESKTOP: u32 = 7;

const INITIAL_TAIL_BYTES: u64 = 65_536;
/// `/proc` 与日志文件探测最小节流间隔（150ms ≈ 6.7Hz），兼顾秒级礼让与极低待机功耗。
const STEAM_PROBE_MIN_INTERVAL: Duration = Duration::from_millis(150);

/// 纯逻辑 Steam 日志状态机（可 100% 离线确定性单测）。
#[derive(Debug, Clone, Default)]
pub struct SteamLogState {
    /// 最近一次观察到的 `SSGL: UI mode (x->y)` 中的目标模式 `y`。
    pub ui_mode: Option<u32>,
    /// 当前被 Steam 追踪的活跃游戏进程：`pid -> app_id`。
    pub active_game_pids: HashMap<u32, u64>,
    /// 最近一次 `controller.txt` 中 `Queueing activation for controller: <id> app: <appid>` 的 AppID。
    pub active_controller_app: Option<u64>,
}

impl SteamLogState {
    /// 喂入一行 `gameprocess_log.txt`。
    pub fn ingest_gameprocess_line(&mut self, line: &str) {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            return;
        }

        // 新一轮 Steam 客户端启动，清空旧会话残留状态
        if trimmed.contains("Client version:") {
            self.active_game_pids.clear();
            self.ui_mode = None;
            return;
        }

        // 例：[2026-12-18 19:41:47] SSGL: UI mode (0->4)
        if let Some(idx) = trimmed.find("SSGL: UI mode (") {
            let after = &trimmed[idx + "SSGL: UI mode (".len()..];
            if let Some(arrow) = after.find("->") {
                let target_part = &after[arrow + 2..];
                if let Some(end) = target_part.find(')') {
                    if let Ok(mode) = target_part[..end].trim().parse::<u32>() {
                        self.ui_mode = Some(mode);
                    }
                }
            }
            return;
        }

        // 例：AppID 1942280 adding PID 3928 as a tracked process
        if let Some((app_id, pid)) = parse_appid_pid_line(trimmed, "adding PID ") {
            self.active_game_pids.insert(pid, app_id);
            return;
        }

        // 例：AppID 1942280 no longer tracking PID 3928, exit code 0
        if let Some((_app_id, pid)) = parse_appid_pid_line(trimmed, "no longer tracking PID ") {
            self.active_game_pids.remove(&pid);
            return;
        }

        // 例：Remove 1942280 from running list
        if let Some(idx) = trimmed.find("Remove ") {
            let after = &trimmed[idx + "Remove ".len()..];
            if let Some(rest) = after.strip_suffix(" from running list") {
                if let Ok(app_id) = rest.trim().parse::<u64>() {
                    self.active_game_pids.retain(|_, v| *v != app_id);
                }
            }
        }
    }

    /// 喂入一行 `controller.txt`。
    pub fn ingest_controller_line(&mut self, line: &str) {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            return;
        }
        // 例：[2026-12-18 19:43:11] Queueing activation for controller: 15 app: 769
        if let Some(idx) = trimmed.find("Queueing activation for controller:") {
            let after = &trimmed[idx..];
            if let Some(app_idx) = after.find("app:") {
                let num_str = after[app_idx + "app:".len()..].trim();
                let digits: String = num_str.chars().take_while(|c| c.is_ascii_digit()).collect();
                if let Ok(app_id) = digits.parse::<u64>() {
                    self.active_controller_app = Some(app_id);
                }
            }
        }
    }

    /// 按提供的探活函数清理已退出的游戏 PID，避免 Steam 异常崩溃造成永久 `InGame` 假阳性。
    pub fn prune_dead_pids<F>(&mut self, mut pid_alive: F)
    where
        F: FnMut(u32) -> bool,
    {
        self.active_game_pids.retain(|&pid, _| pid_alive(pid));
    }

    /// 当前日志状态是否表明 Steam 应接管手柄（处于大屏幕、游戏运行中、或 Steam UI / 虚拟键盘 `app != 413080`）。
    pub fn should_steam_take_over(&self) -> bool {
        if self.ui_mode == Some(STEAM_UI_MODE_GAMEPAD) {
            return true;
        }
        if !self.active_game_pids.is_empty() {
            return true;
        }
        if let Some(app) = self.active_controller_app {
            if app != STEAM_DESKTOP_APP_ID {
                return true;
            }
        }
        false
    }
}

fn parse_appid_pid_line(line: &str, marker: &str) -> Option<(u64, u32)> {
    let app_idx = line.find("AppID ")?;
    let after_app = &line[app_idx + "AppID ".len()..];
    let app_digits: String = after_app.chars().take_while(|c| c.is_ascii_digit()).collect();
    let app_id = app_digits.parse::<u64>().ok()?;

    let pid_idx = after_app.find(marker)?;
    let after_pid = &after_app[pid_idx + marker.len()..];
    let pid_digits: String = after_pid.chars().take_while(|c| c.is_ascii_digit()).collect();
    let pid = pid_digits.parse::<u32>().ok()?;
    Some((app_id, pid))
}

/// 增量读取单个日志文件尾部（自动处理日志截断/轮转与跨块半行）。
#[derive(Debug, Default)]
struct IncrementalLogTail {
    path: PathBuf,
    offset: u64,
    initialized: bool,
    pending_line: String,
}

impl IncrementalLogTail {
    fn new(path: PathBuf) -> Self {
        Self {
            path,
            offset: 0,
            initialized: false,
            pending_line: String::new(),
        }
    }

    fn read_new_lines<F>(&mut self, mut on_line: F)
    where
        F: FnMut(&str),
    {
        let Ok(meta) = fs::metadata(&self.path) else {
            return;
        };
        let file_len = meta.len();

        if !self.initialized {
            self.initialized = true;
            self.offset = file_len.saturating_sub(INITIAL_TAIL_BYTES);
            self.pending_line.clear();
        } else if file_len < self.offset {
            // 文件被 Steam 重写或轮转
            self.offset = 0;
            self.pending_line.clear();
        } else if file_len == self.offset {
            return;
        }

        let Ok(mut file) = File::open(&self.path) else {
            return;
        };
        if file.seek(SeekFrom::Start(self.offset)).is_err() {
            return;
        }

        let mut buf = Vec::new();
        if file.read_to_end(&mut buf).is_err() || buf.is_empty() {
            return;
        }
        let starting_mid_file = self.offset > 0 && self.pending_line.is_empty() && !self.initialized;
        let _ = starting_mid_file;
        self.offset = self.offset.saturating_add(buf.len() as u64);

        let text = String::from_utf8_lossy(&buf);
        self.pending_line.push_str(&text);

        while let Some(pos) = self.pending_line.find('\n') {
            let line = self.pending_line[..pos].to_string();
            self.pending_line.drain(..=pos);
            on_line(&line);
        }
    }
}

/// 探测默认的 Linux Steam 日志目录（`$HOME/.local/share/Steam/logs`）。
pub fn default_steam_logs_dir() -> PathBuf {
    if let Some(home) = env::var_os("HOME") {
        let local = PathBuf::from(&home)
            .join(".local")
            .join("share")
            .join("Steam")
            .join("logs");
        if local.is_dir() {
            return local;
        }
        let legacy = PathBuf::from(home).join(".steam").join("steam").join("logs");
        if legacy.is_dir() {
            return legacy;
        }
        return local;
    }
    PathBuf::from("/home/deck/.local/share/Steam/logs")
}

/// 扫描 `/proc` 判定 Steam 进程与 Gamescope 会话状态。
#[derive(Debug, Clone, Copy, Default)]
struct ProcSteamSnapshot {
    steam_running: bool,
    gamescope_only_session: bool,
}

fn scan_proc_steam_snapshot() -> ProcSteamSnapshot {
    #[cfg(target_os = "linux")]
    {
        let mut steam_running = false;
        let mut gamescope_running = false;
        let mut plasma_running = false;

        if let Ok(entries) = fs::read_dir("/proc") {
            for entry in entries.flatten() {
                let name = entry.file_name();
                let Some(name_str) = name.to_str() else {
                    continue;
                };
                if !name_str.bytes().all(|b| b.is_ascii_digit()) {
                    continue;
                }
                let proc_path = entry.path();
                let Ok(comm) = fs::read_to_string(proc_path.join("comm")) else {
                    continue;
                };
                let comm_trimmed = comm.trim();
                if comm_trimmed == "steam" {
                    steam_running = true;
                } else if comm_trimmed == "gamescope" || comm_trimmed == "gamescope-wl" {
                    gamescope_running = true;
                } else if comm_trimmed == "plasmashell" || comm_trimmed == "kwin_wayland" {
                    plasma_running = true;
                }
            }
        }

        ProcSteamSnapshot {
            steam_running,
            // 若在 Gamescope 会话且没有 KDE 桌面，强制礼让保护游戏模式
            gamescope_only_session: gamescope_running && !plasma_running,
        }
    }
    #[cfg(not(target_os = "linux"))]
    {
        ProcSteamSnapshot::default()
    }
}

/// Linux / SteamOS 实时 Steam 探针实现。
pub struct LinuxSteamProbe {
    state: SteamLogState,
    gameprocess_tail: IncrementalLogTail,
    controller_tail: IncrementalLogTail,
    last_probe_at: Option<Instant>,
    cached_result: SteamProbeResult,
}

impl LinuxSteamProbe {
    /// 使用默认 Steam 日志目录创建探针。
    pub fn new() -> Self {
        Self::with_logs_dir(default_steam_logs_dir())
    }

    /// 使用指定日志目录创建探针（便于隔离测试）。
    pub fn with_logs_dir(logs_dir: impl AsRef<Path>) -> Self {
        let dir = logs_dir.as_ref();
        Self {
            state: SteamLogState::default(),
            gameprocess_tail: IncrementalLogTail::new(dir.join("gameprocess_log.txt")),
            controller_tail: IncrementalLogTail::new(dir.join("controller.txt")),
            last_probe_at: None,
            cached_result: SteamProbeResult::NONE,
        }
    }

    /// 只读访问当前解析到的日志状态（诊断用）。
    pub const fn log_state(&self) -> &SteamLogState {
        &self.state
    }
}

impl Default for LinuxSteamProbe {
    fn default() -> Self {
        Self::new()
    }
}

impl SteamProbe for LinuxSteamProbe {
    fn probe(&mut self) -> SteamProbeResult {
        let now = Instant::now();
        if self
            .last_probe_at
            .is_some_and(|last| now.duration_since(last) < STEAM_PROBE_MIN_INTERVAL)
        {
            return self.cached_result;
        }
        self.last_probe_at = Some(now);

        let snap = scan_proc_steam_snapshot();
        let result = if snap.gamescope_only_session {
            SteamProbeResult::new(true, true)
        } else if !snap.steam_running {
            self.state.active_game_pids.clear();
            self.state.active_controller_app = None;
            self.state.ui_mode = None;
            SteamProbeResult::NONE
        } else {
            let state_ref = &mut self.state;
            self.gameprocess_tail
                .read_new_lines(|line| state_ref.ingest_gameprocess_line(line));
            self.controller_tail
                .read_new_lines(|line| state_ref.ingest_controller_line(line));
            self.state.prune_dead_pids(is_pid_alive);
            SteamProbeResult::new(true, self.state.should_steam_take_over())
        };

        self.cached_result = result;
        result
    }
}

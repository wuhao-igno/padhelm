//! macOS 零 root Steam 共存探针：
//! - 通过 `libproc`（`proc_listallpids` + `proc_name`）探测 `steam_osx` 进程（`NoSteam` 判定）；
//! - 增量 tail `~/Library/Application Support/Steam/logs/gameprocess_log.txt` 并用 `kill(pid, 0)` 验活
//!   （`InGame` 判定，150ms 节流防高频扫描）。

use std::collections::HashMap;
use std::env;
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use desk_core::coexistence::{SteamProbe, SteamProbeResult};

use crate::process::is_pid_alive;

#[cfg(target_os = "macos")]
use crate::mac_ffi::{proc_listallpids, proc_name};

const INITIAL_TAIL_BYTES: u64 = 65_536;
const STEAM_PROBE_MIN_INTERVAL: Duration = Duration::from_millis(150);

/// macOS Steam 日志状态机（纯逻辑，可 100% 离线单测）。
#[derive(Debug, Clone, Default)]
pub struct MacSteamLogState {
    /// 当前被 Steam 追踪的活跃游戏进程：`pid -> app_id`。
    pub active_game_pids: HashMap<u32, u64>,
}

impl MacSteamLogState {
    /// 喂入一行 `gameprocess_log.txt`。
    pub fn ingest_gameprocess_line(&mut self, line: &str) {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            return;
        }
        if trimmed.contains("Client version:") {
            self.active_game_pids.clear();
            return;
        }
        if let Some((app_id, pid)) = parse_appid_pid_line(trimmed, "adding PID ") {
            self.active_game_pids.insert(pid, app_id);
            return;
        }
        if let Some((_app_id, pid)) = parse_appid_pid_line(trimmed, "no longer tracking PID ") {
            self.active_game_pids.remove(&pid);
            return;
        }
        if let Some(idx) = trimmed.find("Remove ") {
            let after = &trimmed[idx + "Remove ".len()..];
            if let Some(rest) = after.strip_suffix(" from running list") {
                if let Ok(app_id) = rest.trim().parse::<u64>() {
                    self.active_game_pids.retain(|_, v| *v != app_id);
                }
            }
        }
    }

    /// 清理已退出的游戏 PID，防止 Steam 异常崩溃造成永久 `InGame` 假阳性。
    pub fn prune_dead_pids<F>(&mut self, mut pid_alive: F)
    where
        F: FnMut(u32) -> bool,
    {
        self.active_game_pids.retain(|&pid, _| pid_alive(pid));
    }

    /// 当前是否有存活的 Steam 游戏进程。
    pub fn is_game_running(&self) -> bool {
        !self.active_game_pids.is_empty()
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

/// 默认 macOS Steam 日志目录：`~/Library/Application Support/Steam/logs`。
pub fn default_steam_logs_dir() -> PathBuf {
    if let Some(home) = env::var_os("HOME") {
        return PathBuf::from(home)
            .join("Library")
            .join("Application Support")
            .join("Steam")
            .join("logs");
    }
    PathBuf::from("/tmp/Steam/logs")
}

/// 探测 `steam_osx` 进程是否运行。
pub fn is_steam_osx_running() -> bool {
    #[cfg(target_os = "macos")]
    unsafe {
        let approx_bytes = proc_listallpids(std::ptr::null_mut(), 0);
        if approx_bytes <= 0 {
            return false;
        }
        let capacity = (approx_bytes as usize / std::mem::size_of::<std::ffi::c_int>()) + 64;
        let mut pids: Vec<std::ffi::c_int> = vec![0; capacity];
        let actual_bytes = proc_listallpids(
            pids.as_mut_ptr().cast(),
            (pids.len() * std::mem::size_of::<std::ffi::c_int>()) as std::ffi::c_int,
        );
        if actual_bytes <= 0 {
            return false;
        }
        let count = (actual_bytes as usize) / std::mem::size_of::<std::ffi::c_int>();
        let mut name_buf = [0u8; 256];
        for &pid in &pids[..count.min(pids.len())] {
            if pid <= 0 {
                continue;
            }
            let len = proc_name(pid, name_buf.as_mut_ptr().cast(), name_buf.len() as u32);
            if len > 0 {
                let slice = &name_buf[..(len as usize).min(name_buf.len())];
                let name = String::from_utf8_lossy(slice);
                if name.eq_ignore_ascii_case("steam_osx") {
                    return true;
                }
            }
        }
        false
    }
    #[cfg(not(target_os = "macos"))]
    {
        false
    }
}

/// macOS 实时 Steam 探针实现。
pub struct MacSteamProcessProbe {
    state: MacSteamLogState,
    gameprocess_tail: IncrementalLogTail,
    last_probe_at: Option<Instant>,
    cached_result: SteamProbeResult,
}

impl MacSteamProcessProbe {
    /// 使用默认 macOS Steam 日志目录创建探针。
    pub fn new() -> Self {
        Self::with_logs_dir(default_steam_logs_dir())
    }

    /// 使用指定日志目录创建探针（便于隔离测试）。
    pub fn with_logs_dir(logs_dir: impl AsRef<Path>) -> Self {
        Self {
            state: MacSteamLogState::default(),
            gameprocess_tail: IncrementalLogTail::new(
                logs_dir.as_ref().join("gameprocess_log.txt"),
            ),
            last_probe_at: None,
            cached_result: SteamProbeResult::NONE,
        }
    }
}

impl Default for MacSteamProcessProbe {
    fn default() -> Self {
        Self::new()
    }
}

impl SteamProbe for MacSteamProcessProbe {
    fn probe(&mut self) -> SteamProbeResult {
        let now = Instant::now();
        if self
            .last_probe_at
            .is_some_and(|last| now.duration_since(last) < STEAM_PROBE_MIN_INTERVAL)
        {
            return self.cached_result;
        }
        self.last_probe_at = Some(now);

        let result = if !is_steam_osx_running() {
            self.state.active_game_pids.clear();
            SteamProbeResult::NONE
        } else {
            let state_ref = &mut self.state;
            self.gameprocess_tail
                .read_new_lines(|line| state_ref.ingest_gameprocess_line(line));
            self.state.prune_dead_pids(is_pid_alive);
            SteamProbeResult::new(true, self.state.is_game_running())
        };

        self.cached_result = result;
        result
    }
}

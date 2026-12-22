//! DeskMouse 守护引擎子命令（125Hz 主循环、配置热重载、500ms 状态原子写、`SetConsoleCtrlHandler` 优雅退出）。

use std::fs;
use std::io::{self, Stdout};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::TryRecvError;
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime};

use desk_core::clock::{format_utc_iso8601, Clock, SystemClock};
use desk_core::coexistence::SteamWatcher;
use desk_core::config::{ConfigStore, SteamCoexistenceMode};
use desk_core::input::radial::IRadialMenuHost;
use desk_core::runtime::{DeskMouseEngine, DeskMouseEngineOptions, RuntimeStatusStore};

#[cfg(windows)]
use desk_core::input::vhf::CompositeInputInjector;
#[cfg(windows)]
use desk_platform_win::process::install_console_ctrl_handler;
#[cfg(windows)]
use desk_platform_win::sdl3::Sdl3ControllerBackend;
#[cfg(windows)]
use desk_platform_win::steam_probe::WinSteamProcessProbe;
#[cfg(windows)]
use desk_platform_win::timer::HighResolutionTimerGuard;
#[cfg(windows)]
use desk_platform_win::vhf_client::WinVhfHidClient;
#[cfg(windows)]
use desk_platform_win::win32_injector::Win32InputInjector;

#[cfg(target_os = "linux")]
use desk_platform_linux::neptune_hid::NeptuneHidBackend;
#[cfg(target_os = "linux")]
use desk_platform_linux::process::install_signal_handler;
#[cfg(target_os = "linux")]
use desk_platform_linux::steam_probe::LinuxSteamProbe;
#[cfg(target_os = "linux")]
use desk_platform_linux::uinput_injector::LinuxUinputInjector;

#[cfg(target_os = "macos")]
use desk_platform_mac::mac_injector::MacCgInputInjector;
#[cfg(target_os = "macos")]
use desk_platform_mac::process::install_signal_handler;
#[cfg(target_os = "macos")]
use desk_platform_mac::sdl3::MacSdl3ControllerBackend;
#[cfg(target_os = "macos")]
use desk_platform_mac::steam_probe::MacSteamProcessProbe;

use crate::control::{
    spawn_control_reader, ControlChannelMsg, ControlCommand, ControlEvent, LogLevel,
    NdjsonEventSink, NdjsonRadialMenuHost,
};

const POLL_INTERVAL: Duration = Duration::from_millis(8);
const CONFIG_POLL_INTERVAL: Duration = Duration::from_millis(250);
const CONFIG_DEBOUNCE: Duration = Duration::from_millis(300);
const STATUS_HEARTBEAT_INTERVAL: Duration = Duration::from_millis(500);

/// 守护进程启动选项。
#[derive(Debug, Clone)]
pub struct DaemonOptions {
    pub config_path: PathBuf,
    pub status_path: PathBuf,
    pub control_stdin: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct FileFingerprint {
    exists: bool,
    len: u64,
    modified: Option<SystemTime>,
    content: Vec<u8>,
}

impl FileFingerprint {
    fn capture(path: &Path) -> Self {
        let Ok(meta) = fs::metadata(path) else {
            return Self {
                exists: false,
                len: 0,
                modified: None,
                content: Vec::new(),
            };
        };

        let len = meta.len();
        let modified = meta.modified().ok();
        let content = fs::read(path).unwrap_or_default();
        Self {
            exists: true,
            len,
            modified,
            content,
        }
    }
}

/// 基于 mtime/大小/内容轮询（约 250ms）+ 300ms 防抖的配置文件热重载监控器。
pub struct ConfigFileWatcher {
    path: PathBuf,
    poll_interval: Duration,
    debounce: Duration,
    last_poll: Instant,
    last_observed: FileFingerprint,
    last_applied: FileFingerprint,
    pending_since: Option<Instant>,
}

impl ConfigFileWatcher {
    /// 创建配置文件监控器并记录当前基线指纹。
    pub fn new(path: impl Into<PathBuf>, poll_interval: Duration, debounce: Duration) -> Self {
        let path = path.into();
        let baseline = FileFingerprint::capture(&path);
        Self {
            path,
            poll_interval,
            debounce,
            last_poll: Instant::now(),
            last_observed: baseline.clone(),
            last_applied: baseline,
            pending_since: None,
        }
    }

    /// 显式刷新当前基线（用于主动 `reload` 命令之后）。
    pub fn refresh_baseline(&mut self) {
        let current = FileFingerprint::capture(&self.path);
        self.last_observed = current.clone();
        self.last_applied = current;
        self.pending_since = None;
        self.last_poll = Instant::now();
    }

    /// 轮询一次文件状态；当变化通过防抖窗口时返回 `true`。
    pub fn poll_should_reload(&mut self, now: Instant) -> bool {
        if now.duration_since(self.last_poll) >= self.poll_interval {
            self.last_poll = now;
            let current = FileFingerprint::capture(&self.path);
            if current != self.last_observed {
                self.last_observed = current;
                self.pending_since = Some(now);
            }
        }

        let Some(since) = self.pending_since else {
            return false;
        };

        if now.duration_since(since) < self.debounce {
            return false;
        }

        self.pending_since = None;
        if self.last_observed != self.last_applied {
            self.last_applied = self.last_observed.clone();
            true
        } else {
            false
        }
    }
}

#[cfg(windows)]
fn current_foreground_id() -> i64 {
    unsafe { desk_platform_win::win32_ffi::GetForegroundWindow() as i64 }
}

#[cfg(target_os = "macos")]
fn current_foreground_id() -> i64 {
    desk_platform_mac::frontmost_app_pid()
}

#[cfg(not(any(windows, target_os = "macos")))]
fn current_foreground_id() -> i64 {
    0
}

/// 运行原生守护进程主循环直到收到退出信号、`shutdown` 命令或 `stdin` EOF。
pub fn run_daemon(options: DaemonOptions) -> Result<(), String> {
    #[cfg(windows)]
    let _timer_guard = HighResolutionTimerGuard::begin_1ms();

    let stop_requested = Arc::new(AtomicBool::new(false));
    let cleanup_done = Arc::new(AtomicBool::new(false));
    #[cfg(windows)]
    let _ctrl_guard = install_console_ctrl_handler(stop_requested.clone(), cleanup_done.clone());
    #[cfg(target_os = "linux")]
    let _ctrl_guard = install_signal_handler(stop_requested.clone());
    #[cfg(target_os = "macos")]
    let _ctrl_guard = install_signal_handler(stop_requested.clone());

    let config_store = ConfigStore::new(&options.config_path);
    let status_store_engine = RuntimeStatusStore::new(&options.status_path);
    let status_store_heartbeat = RuntimeStatusStore::new(&options.status_path);

    #[cfg(windows)]
    let (backend, haptic_feedback, injector, steam_watcher) = {
        let backend = Sdl3ControllerBackend::new(None);
        let haptic_feedback = backend.haptic_feedback_trait();
        let injector = CompositeInputInjector::new(WinVhfHidClient::new(), Win32InputInjector::new());
        let steam_watcher =
            SteamWatcher::new(WinSteamProcessProbe, SteamCoexistenceMode::OffWhileSteam);
        (backend, haptic_feedback, injector, steam_watcher)
    };

    #[cfg(target_os = "linux")]
    let (backend, haptic_feedback, injector, steam_watcher) = {
        let backend = NeptuneHidBackend::new();
        let haptic_feedback = backend.haptic_feedback_trait();
        let injector = LinuxUinputInjector::new();
        let steam_watcher =
            SteamWatcher::new(LinuxSteamProbe::new(), SteamCoexistenceMode::OffOnlyInGame);
        (backend, haptic_feedback, injector, steam_watcher)
    };

    #[cfg(target_os = "macos")]
    let (backend, haptic_feedback, injector, steam_watcher) = {
        let backend = MacSdl3ControllerBackend::new(None);
        let haptic_feedback = backend.haptic_feedback_trait();
        let injector = MacCgInputInjector::new();
        let steam_watcher =
            SteamWatcher::new(MacSteamProcessProbe::new(), SteamCoexistenceMode::OffWhileSteam);
        (backend, haptic_feedback, injector, steam_watcher)
    };

    let sink: Option<Arc<NdjsonEventSink<Stdout>>> = if options.control_stdin {
        Some(Arc::new(NdjsonEventSink::new(io::stdout())))
    } else {
        None
    };

    let radial_host_ndjson: Option<Arc<NdjsonRadialMenuHost<Stdout>>> = sink
        .as_ref()
        .map(|s| Arc::new(NdjsonRadialMenuHost::new(s.clone(), Vec::new())));

    let radial_host_trait: Arc<dyn IRadialMenuHost> = match radial_host_ndjson {
        Some(ref host) => host.clone(),
        None => Arc::new(NdjsonRadialMenuHost::new(
            Arc::new(NdjsonEventSink::new(io::sink())), Vec::new(),
        )),
    };

    let engine_options = DeskMouseEngineOptions {
        poll_interval_ms: 8,
        enable_config_watcher: true,
        config_watcher_debounce_ms: 300,
        write_runtime_status: true,
        stop_timeout_ms: 2000,
        use_high_resolution_timer: true,
    };

    let clock = Arc::new(SystemClock::new());
    let mut engine = DeskMouseEngine::new(
        config_store,
        backend,
        injector,
        steam_watcher,
        Some(status_store_engine),
        engine_options,
        clock.clone(),
        haptic_feedback,
        radial_host_trait,
    )?;

    let last_status_write_at = Arc::new(std::sync::Mutex::new(Instant::now()));

    {
        let sink_cb = sink.clone();
        let write_ts = last_status_write_at.clone();
        engine.set_status_changed_callback(move |status| {
            if let Ok(mut guard) = write_ts.lock() {
                *guard = Instant::now();
            }
            if let Some(ref s) = sink_cb {
                s.emit(&ControlEvent::Status {
                    status: status.clone(),
                });
            }
        });
    }

    engine.start()?;

    let mut config_watcher = ConfigFileWatcher::new(
        &options.config_path,
        CONFIG_POLL_INTERVAL,
        CONFIG_DEBOUNCE,
    );

    let control_rx = if options.control_stdin {
        let rx = spawn_control_reader(io::stdin());
        if let Some(ref s) = sink {
            s.emit(&ControlEvent::Ready {
                pid: std::process::id(),
                version: env!("CARGO_PKG_VERSION").to_string(),
            });
        }
        Some(rx)
    } else {
        None
    };

    let mut next_tick = Instant::now();
    #[cfg(any(windows, target_os = "macos"))]
    let mut keyboard_repeat_foreground: Option<i64> = None;

    while !stop_requested.load(Ordering::Acquire) {
        if let Some(ref rx) = control_rx {
            loop {
                match rx.try_recv() {
                    Ok(ControlChannelMsg::Command(cmd)) => match cmd {
                        ControlCommand::KeyboardEnable => {
                            #[cfg(any(windows, target_os = "macos"))]
                            if let Some(k) = engine.keyboard_mut() { k.enable(); }
                        }
                        ControlCommand::KeyboardToggle => {
                            #[cfg(any(windows, target_os = "macos"))]
                            {
                                keyboard_repeat_foreground = None;
                                engine.toggle_keyboard();
                            }
                        }
                        ControlCommand::Keyboard { session, revision, action, foreground } => {
                            #[cfg(any(windows, target_os = "macos"))]
                            {
                                use desk_core::input::keyboard::KeyboardAction;
                                match action {
                                    KeyboardAction::Key(_) | KeyboardAction::KeyDown(_) => {
                                        // 只向鼠标按下时的前台窗口/应用投递，跨应用的旧点击直接丢弃。
                                        if foreground != 0 && foreground == current_foreground_id() {
                                            engine.keyboard_command(session, revision, action);
                                            if matches!(action, KeyboardAction::KeyDown(_))
                                                && engine.keyboard_mut().is_some_and(|k| k.is_repeating())
                                            {
                                                keyboard_repeat_foreground = Some(foreground);
                                            } else {
                                                keyboard_repeat_foreground = None;
                                            }
                                        }
                                    }
                                    KeyboardAction::CancelPress => {
                                        keyboard_repeat_foreground = None;
                                        engine.keyboard_command(session, revision, action);
                                    }
                                    KeyboardAction::Fallback => {
                                        keyboard_repeat_foreground = None;
                                        engine.keyboard_command(session, revision, action);
                                        #[cfg(target_os = "macos")]
                                        if let Some(ref s) = sink {
                                            s.log(
                                                LogLevel::Warn,
                                                "macOS 暂未接入系统辅助功能键盘自动切换，请在「系统设置 → 辅助功能 → 键盘」中按需开启。",
                                            );
                                        }
                                    }
                                    KeyboardAction::Ready | KeyboardAction::Dismiss | KeyboardAction::ToggleDock => {
                                        if matches!(action, KeyboardAction::Dismiss) {
                                            keyboard_repeat_foreground = None;
                                        }
                                        engine.keyboard_command(session, revision, action);
                                    }
                                }
                            }
                            #[cfg(not(any(windows, target_os = "macos")))]
                            let _ = (session, revision, action, foreground);
                        }
                        ControlCommand::Pause => engine.pause(),
                        ControlCommand::Resume => engine.resume(),
                        ControlCommand::Reload => {
                            engine.reload_config();
                            config_watcher.refresh_baseline();
                        }
                        ControlCommand::Yield { active } => engine.set_manual_yield(active),
                        ControlCommand::Shutdown => {
                            stop_requested.store(true, Ordering::Release);
                            break;
                        }
                    },
                    Ok(ControlChannelMsg::InvalidLine(err)) => {
                        if let Some(ref s) = sink {
                            s.log(LogLevel::Warn, err);
                        }
                    }
                    Ok(ControlChannelMsg::Eof) | Err(TryRecvError::Disconnected) => {
                        stop_requested.store(true, Ordering::Release);
                        break;
                    }
                    Err(TryRecvError::Empty) => break,
                }
            }
        }

        if stop_requested.load(Ordering::Acquire) {
            break;
        }

        let now = Instant::now();
        if config_watcher.poll_should_reload(now) {
            engine.reload_config();
            if let Some(ref s) = sink {
                s.log(LogLevel::Info, "检测到 config.json 变更，已触发防抖热重载。");
            }
        }

        #[cfg(any(windows, target_os = "macos"))]
        if let Some(target_fg) = keyboard_repeat_foreground {
            if !engine.keyboard_mut().is_some_and(|k| k.is_repeating()) {
                keyboard_repeat_foreground = None;
            } else if target_fg != current_foreground_id() {
                keyboard_repeat_foreground = None;
                engine.cancel_keyboard_repeat();
            }
        }

        engine.tick();
        if engine.take_config_persisted() {
            config_watcher.refresh_baseline();
        }

        if let Some(ref s) = sink {
            if let Some(state) = engine.keyboard_mut().and_then(|k| k.event()) {
                s.emit(&ControlEvent::Keyboard { state });
            }
        }

        // 确保至少每 500ms 原子写一次 runtime-status.json
        let heartbeat_due = last_status_write_at
            .lock()
            .map(|t| t.elapsed() >= STATUS_HEARTBEAT_INTERVAL)
            .unwrap_or(false);
        if heartbeat_due {
            let mut snapshot = engine.snapshot().clone();
            snapshot.updated_at_utc = format_utc_iso8601(clock.utc_now_ms());
            let _ = status_store_heartbeat.write(&snapshot);
            if let Ok(mut guard) = last_status_write_at.lock() {
                *guard = Instant::now();
            }
        }

        next_tick += POLL_INTERVAL;
        let after_tick = Instant::now();
        if next_tick <= after_tick {
            next_tick = after_tick;
            continue;
        }

        while !stop_requested.load(Ordering::Acquire) {
            let now_wait = Instant::now();
            if now_wait >= next_tick {
                break;
            }
            let remaining = next_tick - now_wait;
            #[cfg(any(target_os = "linux", target_os = "macos"))]
            {
                std::thread::sleep(remaining);
            }
            #[cfg(not(any(target_os = "linux", target_os = "macos")))]
            {
                if remaining > Duration::from_millis(2) {
                    std::thread::sleep(remaining - Duration::from_millis(1));
                } else {
                    std::thread::yield_now();
                }
            }
        }
    }

    if let Some(ref s) = sink {
        s.log(LogLevel::Info, "守护进程收到退出信号，正在释放按键与手柄…");
    }

    engine.stop();
    cleanup_done.store(true, Ordering::Release);
    Ok(())
}

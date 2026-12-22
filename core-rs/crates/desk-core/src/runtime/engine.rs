//! Padhelm 核心状态机驱动引擎（纯跨平台、可注入时钟与全部 I/O 抽象，支持离线步进集成测试）。

use std::sync::Arc;

use crate::clock::{format_utc_iso8601, Clock, SystemClock};
use crate::coexistence::{SteamProbe, SteamState, SteamWatcher};
use crate::config::{AppConfig, ConfigStore, DefaultConfig};
use crate::input::lizard;
use crate::input::radial::{IRadialMenuHost, NullRadialMenuHost};
use crate::input::{
    ControllerReleaseReason, IControllerBackend, IHapticFeedback, IInputInjector, InputBackendKind,
    InputMapper, NullHapticFeedback,
};
use crate::runtime::{RuntimeState, RuntimeStatus, RuntimeStatusStore};

/// `DeskMouseEngine` 的可选参数；默认值适合本机日常使用（约 125Hz 轮询）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DeskMouseEngineOptions {
    /// 轮询间隔（毫秒），默认 `8ms`（125Hz）。
    pub poll_interval_ms: u64,
    /// 是否启用配置文件防抖热重载（由平台宿主实现文件监听，核心层按 `reload_config()` 响应）。
    pub enable_config_watcher: bool,
    /// 配置热重载防抖时长（毫秒），默认 `300ms`。
    pub config_watcher_debounce_ms: u64,
    /// 是否写入 `runtime-status.json`（默认启用）。
    pub write_runtime_status: bool,
    /// 停止等待超时（毫秒），默认 `2000ms`。
    pub stop_timeout_ms: u64,
    /// 是否在轮询线程请求高精度定时器（默认启用）。
    pub use_high_resolution_timer: bool,
}

impl Default for DeskMouseEngineOptions {
    fn default() -> Self {
        Self {
            poll_interval_ms: 8,
            enable_config_watcher: true,
            config_watcher_debounce_ms: 300,
            write_runtime_status: true,
            stop_timeout_ms: 2000,
            use_high_resolution_timer: true,
        }
    }
}

/// 状态变化回调函数类型。
pub type StatusChangedCallback = Box<dyn FnMut(&RuntimeStatus)>;

/// Padhelm 核心驱动引擎：协调 `SteamWatcher`、`IControllerBackend`、`InputMapper`、
/// `IInputInjector`、`ConfigStore` 与 `RuntimeStatusStore`。
///
/// 通过显式 `start()` / `tick()` / `stop()` 步进推进，无需内部起线程即可完成 100% 确定性集成测试，
/// 也便于 `desk-daemon` 按固定 8ms 节拍驱动。
pub struct DeskMouseEngine<B, I, P>
where
    B: IControllerBackend,
    I: IInputInjector,
    P: SteamProbe,
{
    config_store: ConfigStore,
    backend: B,
    injector: I,
    steam_watcher: SteamWatcher<P>,
    status_store: Option<RuntimeStatusStore>,
    options: DeskMouseEngineOptions,
    clock: Arc<dyn Clock>,
    haptic_feedback: Arc<dyn IHapticFeedback>,
    radial_menu_host: Arc<dyn IRadialMenuHost>,
    pid: u32,

    config: AppConfig,
    mapper: Option<InputMapper>,
    snapshot: RuntimeStatus,
    published_status: Option<RuntimeStatus>,
    next_heartbeat_ms: Option<u64>,
    next_elevated_check_ms: Option<u64>,
    foreground_elevated: bool,
    was_gated: bool,
    was_connected: bool,
    last_controller_name: String,
    config_notice: Option<String>,

    pause_requested: bool,
    suspended: bool,
    reload_requested: bool,
    config_persisted: bool,
    running: bool,
    on_status_changed: Option<StatusChangedCallback>,
}

impl<B, I, P> DeskMouseEngine<B, I, P>
where
    B: IControllerBackend,
    I: IInputInjector,
    P: SteamProbe,
{
    /// 前台提权检测与状态心跳周期（1000ms）。
    const HEARTBEAT_INTERVAL_MS: u64 = 1000;

    /// 创建核心驱动引擎（需调用 [`Self::start`] 初始化配置与映射器）。
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        config_store: ConfigStore,
        backend: B,
        injector: I,
        steam_watcher: SteamWatcher<P>,
        status_store: Option<RuntimeStatusStore>,
        options: DeskMouseEngineOptions,
        clock: Arc<dyn Clock>,
        haptic_feedback: Arc<dyn IHapticFeedback>,
        radial_menu_host: Arc<dyn IRadialMenuHost>,
    ) -> Result<Self, String> {
        if options.poll_interval_ms == 0 {
            return Err("PollInterval 必须大于 0。".to_string());
        }

        let config = DefaultConfig::create();
        let pid = std::process::id();
        let initial_snapshot = Self::build_status_from(
            pid,
            &clock,
            RuntimeState::NoController,
            SteamState::NoSteam,
            "",
            false,
            &config_store,
            &config,
            &injector,
            None,
        );

        Ok(Self {
            config_store,
            backend,
            injector,
            steam_watcher,
            status_store,
            options,
            clock,
            haptic_feedback,
            radial_menu_host,
            pid,
            config,
            mapper: None,
            snapshot: initial_snapshot,
            published_status: None,
            next_heartbeat_ms: None,
            next_elevated_check_ms: None,
            foreground_elevated: false,
            was_gated: false,
            was_connected: false,
            last_controller_name: String::new(),
            config_notice: None,
            pause_requested: false,
            suspended: false,
            reload_requested: false,
            config_persisted: false,
            running: false,
            on_status_changed: None,
        })
    }

    /// 使用默认系统时钟、空触觉与空轮盘主机创建引擎。
    pub fn with_defaults(
        config_store: ConfigStore,
        backend: B,
        injector: I,
        steam_watcher: SteamWatcher<P>,
        status_store: Option<RuntimeStatusStore>,
    ) -> Result<Self, String> {
        Self::new(
            config_store,
            backend,
            injector,
            steam_watcher,
            status_store,
            DeskMouseEngineOptions::default(),
            Arc::new(SystemClock::new()),
            Arc::new(NullHapticFeedback),
            Arc::new(NullRadialMenuHost),
        )
    }

    /// 设置状态变化回调。
    pub fn set_status_changed_callback(
        &mut self,
        callback: impl FnMut(&RuntimeStatus) + 'static,
    ) {
        self.on_status_changed = Some(Box::new(callback));
    }

    /// 是否正在运行。
    pub const fn is_running(&self) -> bool {
        self.running
    }

    /// 是否处于用户暂停或系统休眠挂起。
    pub const fn is_paused(&self) -> bool {
        self.pause_requested || self.suspended
    }

    /// 是否处于系统休眠挂起。
    pub const fn is_suspended(&self) -> bool {
        self.suspended
    }

    /// 当前生效配置。
    pub const fn current_config(&self) -> &AppConfig {
        &self.config
    }

    /// 最近一次已发布的状态快照。
    pub const fn snapshot(&self) -> &RuntimeStatus {
        &self.snapshot
    }

    /// 只读访问手柄后端（测试/诊断用）。
    pub const fn backend(&self) -> &B {
        &self.backend
    }

    /// 可变访问手柄后端（测试注入手柄帧用）。
    pub fn backend_mut(&mut self) -> &mut B {
        &mut self.backend
    }

    /// 只读访问输入注入器（测试/诊断用）。
    pub const fn injector(&self) -> &I {
        &self.injector
    }

    /// 可变访问输入注入器。
    pub fn injector_mut(&mut self) -> &mut I {
        &mut self.injector
    }

    /// 只读访问 Steam 监视器。
    pub const fn steam_watcher(&self) -> &SteamWatcher<P> {
        &self.steam_watcher
    }

    /// 可变访问 Steam 监视器。
    pub fn steam_watcher_mut(&mut self) -> &mut SteamWatcher<P> {
        &mut self.steam_watcher
    }

    /// 只读访问配置存储。
    pub const fn config_store(&self) -> &ConfigStore {
        &self.config_store
    }

    /// 只读访问状态存储。
    pub const fn status_store(&self) -> Option<&RuntimeStatusStore> {
        self.status_store.as_ref()
    }

    /// 启动引擎：加载配置、初始化映射器并同步 Steam 共存模式。重复启动返回错误。
    pub fn start(&mut self) -> Result<(), String> {
        if self.running {
            return Err("引擎已经在运行。".to_string());
        }

        self.pause_requested = false;
        self.suspended = false;
        self.reload_requested = false;
        self.was_gated = false;
        self.was_connected = false;
        self.last_controller_name.clear();
        self.foreground_elevated = false;
        self.next_elevated_check_ms = None;
        self.next_heartbeat_ms = None;
        self.published_status = None;
        self.config_notice = None;

        match self.config_store.load_with_result() {
            Ok(result) => {
                self.config = result.config;
                if result.recovered_from_corrupt_file {
                    let suffix = result
                        .backup_path
                        .as_ref()
                        .map(|p| format!("：{}", p.display()))
                        .unwrap_or_else(|| "。".to_string());
                    self.config_notice =
                        Some(format!("配置文件损坏，已备份并回退默认配置{suffix}"));
                }
            }
            Err(err) => {
                self.config = DefaultConfig::create();
                self.config_notice = Some(format!("配置加载失败，暂用内存默认配置：{err}"));
            }
        }

        self.mapper = Some(InputMapper::with_dependencies(
            self.config.clone(),
            self.haptic_feedback.clone(),
            self.clock.clone(),
            self.radial_menu_host.clone(),
        ));
        self.steam_watcher
            .set_mode(self.config.steam_coexistence_mode);
        self.running = true;
        Ok(())
    }

    /// 请求暂停：下一个周期释放全部按键并按 `PauseOrSuspend` 规则释放手柄。
    pub fn pause(&mut self) {
        self.pause_requested = true;
    }

    /// 恢复用户暂停。
    pub fn resume(&mut self) {
        self.pause_requested = false;
    }

    /// 系统即将休眠：立即进入挂起态。
    pub fn notify_power_suspend(&mut self) {
        self.suspended = true;
    }

    /// 系统已唤醒：退出休眠态并请求重新加载配置。
    pub fn notify_power_resume(&mut self) {
        self.suspended = false;
        self.reload_requested = true;
    }

    /// 请求从磁盘重新加载配置（热重载入口）。
    pub fn reload_config(&mut self) {
        self.reload_requested = true;
    }

    /// `Manual` 共存模式下设置手动礼让开关。
    pub fn set_manual_yield(&mut self, yield_flag: bool) {
        self.steam_watcher.set_manual_yield(yield_flag);
    }

    /// 界面事件与输入注入始终在引擎线程串行处理。
    pub fn keyboard_mut(&mut self) -> Option<&mut crate::input::keyboard::Keyboard> {
        self.mapper.as_mut().map(|mapper| &mut mapper.keyboard)
    }

    pub fn keyboard_command(&mut self, session: u64, revision: u32, action: crate::input::keyboard::KeyboardAction) {
        if let Some(mapper) = &mut self.mapper {
            mapper.keyboard_command(session, revision, action, &mut self.injector);
        }
    }

    pub fn toggle_keyboard(&mut self) {
        if let Some(mapper) = &mut self.mapper {
            mapper.toggle_keyboard();
        }
    }

    pub fn cancel_keyboard_repeat(&mut self) {
        if let Some(mapper) = &mut self.mapper {
            mapper.cancel_keyboard_repeat();
        }
    }

    /// 取出“引擎内部已持久化配置变更”标志（供守护进程刷新热重载基线，避免自我触发重载）。
    pub fn take_config_persisted(&mut self) -> bool {
        std::mem::take(&mut self.config_persisted)
    }

    /// 推进一个轮询周期（由宿主的 8ms 循环或离线集成测试直接调用）。
    pub fn tick(&mut self) {
        if !self.running {
            return;
        }

        if self.reload_requested {
            self.reload_requested = false;
            self.apply_reload();
        }

        let has_active_mapper = self
            .mapper
            .as_ref()
            .is_some_and(InputMapper::has_active_state);
        if !has_active_mapper {
            self.injector.refresh_backend_if_idle();
        }

        let steam_state = self.steam_watcher.poll();
        let gated = self.pause_requested || self.suspended || self.steam_watcher.should_yield();

        if gated {
            if !self.was_gated {
                if let Some(mapper) = self.mapper.as_mut() {
                    mapper.reset_and_release(&mut self.injector);
                }
                let reason = if self.pause_requested || self.suspended {
                    ControllerReleaseReason::PauseOrSuspend
                } else {
                    ControllerReleaseReason::YieldToSteam
                };
                let restore = lizard::should_request_restore(reason, self.steam_watcher.state());
                self.backend.release(reason, restore);
                self.was_gated = true;
                self.was_connected = false;
                self.last_controller_name.clear();
            }

            if self.suspended {
                self.publish(
                    RuntimeState::Paused,
                    steam_state,
                    "",
                    Some("系统休眠，已暂停注入"),
                );
            } else if self.pause_requested {
                self.publish(RuntimeState::Paused, steam_state, "", Some("已暂停"));
            } else {
                self.publish(
                    RuntimeState::YieldedToSteam,
                    steam_state,
                    "",
                    Some("检测到 Steam 运行，已让出控制权"),
                );
            }
            return;
        }

        self.was_gated = false;

        let snapshot = self.backend.poll();
        if !snapshot.connected {
            let mapper_active = self
                .mapper
                .as_ref()
                .is_some_and(InputMapper::has_active_state);
            if self.was_connected || mapper_active {
                if let Some(mapper) = self.mapper.as_mut() {
                    mapper.reset_and_release(&mut self.injector);
                }
            }
            if self.was_connected {
                self.backend
                    .release(ControllerReleaseReason::DisconnectOrError, false);
            }

            self.was_connected = false;
            self.last_controller_name.clear();

            if let Some(err) = self
                .backend
                .last_error()
                .filter(|s| !s.trim().is_empty())
                .map(str::to_string)
            {
                self.publish(RuntimeState::Error, steam_state, "", Some(&err));
            } else {
                self.publish(RuntimeState::NoController, steam_state, "", None);
            }
            return;
        }

        self.was_connected = true;
        self.last_controller_name = snapshot.device_name.clone();
        let ctrl_name = self.last_controller_name.clone();

        if let Some(mapper) = self.mapper.as_mut() {
            mapper.process(&snapshot, &mut self.injector);
            let next_dual = mapper.config().keyboard_dual_pad;
            if next_dual != self.config.keyboard_dual_pad {
                self.config.keyboard_dual_pad = next_dual;
                if self.config_store.save(&self.config).is_ok() {
                    self.config_persisted = true;
                }
            }
        }

        self.publish(RuntimeState::Active, steam_state, &ctrl_name, None);
    }

    /// 优雅停止：释放所有按键与手柄后端，按策略决定是否恢复 Lizard Mode，并删除状态文件。
    pub fn stop(&mut self) {
        if !self.running {
            return;
        }

        if let Some(mapper) = self.mapper.as_mut() {
            mapper.reset_and_release(&mut self.injector);
        }

        let exit_reason = ControllerReleaseReason::ProcessExit;
        let restore = lizard::should_request_restore(exit_reason, self.steam_watcher.state());
        self.backend.release(exit_reason, restore);

        if self.options.write_runtime_status {
            if let Some(store) = self.status_store.as_ref() {
                let _ = store.delete();
            }
        }

        self.running = false;
    }

    fn apply_reload(&mut self) {
        match self.config_store.load_with_result() {
            Ok(result) => {
                self.config = result.config;
                self.config_notice = if result.recovered_from_corrupt_file {
                    let suffix = result
                        .backup_path
                        .as_ref()
                        .map(|p| format!("：{}", p.display()))
                        .unwrap_or_else(|| "。".to_string());
                    Some(format!("配置文件损坏，已备份并回退默认配置{suffix}"))
                } else {
                    None
                };

                if let Some(mapper) = self.mapper.as_mut() {
                    mapper.apply_config(self.config.clone(), &mut self.injector);
                }
                self.steam_watcher
                    .set_mode(self.config.steam_coexistence_mode);
            }
            Err(err) => {
                self.config_notice = Some(format!("配置重新加载失败：{err}"));
            }
        }
    }

    fn publish(
        &mut self,
        state: RuntimeState,
        steam_state: SteamState,
        controller_name: &str,
        message: Option<&str>,
    ) {
        let now = self.clock.now_ms();
        let due_elevated = self
            .next_elevated_check_ms
            .is_none_or(|next| now >= next);
        if due_elevated {
            self.next_elevated_check_ms = Some(now.saturating_add(Self::HEARTBEAT_INTERVAL_MS));
            self.foreground_elevated = self.injector.is_foreground_elevated();
        }

        let effective_message = match (message, self.config_notice.as_deref()) {
            (Some(msg), Some(notice)) if !msg.is_empty() => Some(format!("{msg}；{notice}")),
            (Some(msg), None) if !msg.is_empty() => Some(msg.to_string()),
            (_, Some(notice)) => Some(notice.to_string()),
            _ => None,
        };

        let status = Self::build_status_from(
            self.pid,
            &self.clock,
            state,
            steam_state,
            controller_name,
            self.foreground_elevated,
            &self.config_store,
            &self.config,
            &self.injector,
            effective_message,
        );

        let changed = self
            .published_status
            .as_ref()
            .is_none_or(|prev| !same_status(prev, &status));
        let heartbeat_due = self
            .next_heartbeat_ms
            .is_none_or(|next| now >= next);

        if !changed && !heartbeat_due {
            return;
        }

        self.next_heartbeat_ms = Some(now.saturating_add(Self::HEARTBEAT_INTERVAL_MS));
        self.published_status = Some(status.clone());
        self.snapshot = status.clone();

        if self.options.write_runtime_status {
            if let Some(store) = self.status_store.as_ref() {
                let _ = store.write(&status);
            }
        }

        if let Some(cb) = self.on_status_changed.as_mut() {
            cb(&status);
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn build_status_from(
        pid: u32,
        clock: &Arc<dyn Clock>,
        state: RuntimeState,
        steam_state: SteamState,
        controller_name: &str,
        foreground_elevated: bool,
        config_store: &ConfigStore,
        config: &AppConfig,
        injector: &I,
        last_message: Option<String>,
    ) -> RuntimeStatus {
        let info = injector.backend_info();
        RuntimeStatus {
            pid,
            updated_at_utc: format_utc_iso8601(clock.utc_now_ms()),
            state,
            steam_state,
            controller_name: controller_name.to_string(),
            foreground_elevated,
            config_path: config_store.config_path().to_string_lossy().into_owned(),
            bindings_count: config.count_effective_bindings(),
            input_backend: info
                .map(|i| i.backend_kind())
                .unwrap_or(InputBackendKind::Win32SendInput),
            input_backend_name: info
                .map(|i| i.backend_name().to_string())
                .unwrap_or_else(|| "Win32 SendInput".to_string()),
            virtual_hid_ready: info.is_some_and(|i| i.virtual_hid_ready()),
            virtual_hid_version: info
                .and_then(|i| i.virtual_hid_version().map(str::to_string)),
            fallback_reason: info.and_then(|i| i.fallback_reason().map(str::to_string)),
            last_message,
        }
    }
}

fn same_status(a: &RuntimeStatus, b: &RuntimeStatus) -> bool {
    a.pid == b.pid
        && a.state == b.state
        && a.steam_state == b.steam_state
        && a.controller_name == b.controller_name
        && a.foreground_elevated == b.foreground_elevated
        && a.config_path == b.config_path
        && a.bindings_count == b.bindings_count
        && a.input_backend == b.input_backend
        && a.input_backend_name == b.input_backend_name
        && a.virtual_hid_ready == b.virtual_hid_ready
        && a.virtual_hid_version == b.virtual_hid_version
        && a.fallback_reason == b.fallback_reason
        && a.last_message == b.last_message
}

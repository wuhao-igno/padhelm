//! Steam 共存监视器：支持 `OffWhileSteam`（6s 退出去抖）、`OffOnlyInGame`（400ms 退游戏去抖）与 `Manual`。

use std::sync::Arc;

use serde::{Deserialize, Serialize};

use crate::clock::{Clock, SystemClock};
use crate::config::SteamCoexistenceMode;

/// Steam 的运行状态。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum SteamState {
    /// `steam.exe` 未运行。
    #[default]
    NoSteam = 0,
    /// Steam 客户端在运行，但没有游戏在运行。
    SteamIdle = 1,
    /// Steam 正在运行某个游戏（`RunningAppID != 0`）。
    InGame = 2,
}

/// 一次 Steam 探测的结果。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SteamProbeResult {
    /// `steam.exe` 是否正在运行。
    pub steam_running: bool,
    /// 是否有 Steam 游戏正在运行（仅在 `steam_running` 为 true 时有意义）。
    pub game_running: bool,
}

impl SteamProbeResult {
    /// Steam 未运行。
    pub const NONE: Self = Self {
        steam_running: false,
        game_running: false,
    };

    /// 构造一次探测结果。
    pub const fn new(steam_running: bool, game_running: bool) -> Self {
        Self {
            steam_running,
            game_running,
        }
    }
}

/// Steam 运行状态探测抽象（真实实现探测进程 + `HKCU\Software\Valve\Steam\RunningAppID`；离线单测可注入假实现）。
pub trait SteamProbe {
    /// 执行一次探测。
    fn probe(&mut self) -> SteamProbeResult;
}

impl<F> SteamProbe for F
where
    F: FnMut() -> SteamProbeResult,
{
    fn probe(&mut self) -> SteamProbeResult {
        self()
    }
}

/// 注册表 `RunningAppID` 读取到的值类型抽象，避免核心层直接依赖 Win32 注册表 API。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SteamRegValue {
    /// 无符号 32/64 位整数（REG_DWORD / REG_QWORD）。
    Integer(u64),
    /// 字符串形式（如 `"1"` 或 `"1088850"`）。
    Text(String),
}

/// Steam 共存监视器。
pub struct SteamWatcher<P: SteamProbe> {
    probe: P,
    clock: Arc<dyn Clock>,
    mode: SteamCoexistenceMode,
    state: SteamState,
    should_yield: bool,
    manual_yield: bool,
    steam_absent_since_ms: Option<u64>,
    in_game_reclaim_since_ms: Option<u64>,
    resume_debounce_ms: u64,
    in_game_reclaim_debounce_ms: u64,
}

impl<P: SteamProbe> SteamWatcher<P> {
    /// 默认 Steam 退出后去抖时长：6 秒。
    pub const DEFAULT_RESUME_DEBOUNCE_MS: u64 = 6_000;
    /// `OffOnlyInGame` 下退出游戏（`InGame → SteamIdle`）后的默认短去抖：400ms。
    pub const DEFAULT_IN_GAME_RECLAIM_DEBOUNCE_MS: u64 = 400;

    /// 使用默认去抖时长创建监视器。
    pub fn new(probe: P, mode: SteamCoexistenceMode) -> Self {
        Self::with_options(
            probe,
            Arc::new(SystemClock::new()),
            mode,
            Self::DEFAULT_RESUME_DEBOUNCE_MS,
            Self::DEFAULT_IN_GAME_RECLAIM_DEBOUNCE_MS,
        )
    }

    /// 使用自定义时钟与去抖时长创建监视器（适合确定性离线单测）。
    pub fn with_options(
        probe: P,
        clock: Arc<dyn Clock>,
        mode: SteamCoexistenceMode,
        resume_debounce_ms: u64,
        in_game_reclaim_debounce_ms: u64,
    ) -> Self {
        Self {
            probe,
            clock,
            mode,
            state: SteamState::NoSteam,
            should_yield: false,
            manual_yield: false,
            steam_absent_since_ms: None,
            in_game_reclaim_since_ms: None,
            resume_debounce_ms,
            in_game_reclaim_debounce_ms,
        }
    }

    /// 退出后去抖时长（毫秒）。
    pub const fn resume_debounce_ms(&self) -> u64 {
        self.resume_debounce_ms
    }

    /// `OffOnlyInGame` 下退出游戏回到 `SteamIdle` 的短去抖时长（毫秒）。
    pub const fn in_game_reclaim_debounce_ms(&self) -> u64 {
        self.in_game_reclaim_debounce_ms
    }

    /// 当前共存模式。
    pub const fn mode(&self) -> SteamCoexistenceMode {
        self.mode
    }

    /// 切换共存模式：清空旧去抖计时并统一走 `compute_should_yield()`，
    /// 避免从 `OffWhileSteam` 切到 `OffOnlyInGame` 时残留礼让状态。
    pub fn set_mode(&mut self, mode: SteamCoexistenceMode) {
        if self.mode == mode {
            return;
        }
        self.mode = mode;
        self.steam_absent_since_ms = None;
        self.in_game_reclaim_since_ms = None;
        self.should_yield = self.compute_should_yield();
    }

    /// 最近一次 `poll` 得到的 Steam 状态。
    pub const fn state(&self) -> SteamState {
        self.state
    }

    /// 当前是否应礼让（停止打开手柄并释放所有输入）。
    pub const fn should_yield(&self) -> bool {
        self.should_yield
    }

    /// `Manual` 模式下的手动礼让开关；在自动模式下只记录不生效。
    pub const fn manual_yield(&self) -> bool {
        self.manual_yield
    }

    /// 设置手动礼让开关。
    pub fn set_manual_yield(&mut self, yield_flag: bool) {
        self.manual_yield = yield_flag;
        if self.mode == SteamCoexistenceMode::Manual {
            self.should_yield = self.compute_should_yield();
        }
    }

    /// 处于去抖宽限期时返回剩余等待毫秒数；其余情况返回 `None`。
    pub fn remaining_grace_ms(&self) -> Option<u64> {
        if !self.should_yield || self.mode == SteamCoexistenceMode::Manual {
            return None;
        }

        let now = self.clock.now_ms();
        if self.mode == SteamCoexistenceMode::OffOnlyInGame && self.state == SteamState::SteamIdle {
            if let Some(since) = self.in_game_reclaim_since_ms {
                let elapsed = now.saturating_sub(since);
                return Some(self.in_game_reclaim_debounce_ms.saturating_sub(elapsed));
            }
        }

        if self.state == SteamState::NoSteam {
            if let Some(since) = self.steam_absent_since_ms {
                let elapsed = now.saturating_sub(since);
                return Some(self.resume_debounce_ms.saturating_sub(elapsed));
            }
        }

        None
    }

    /// 执行一次探测并推进状态机。
    pub fn poll(&mut self) -> SteamState {
        let probe = self.probe.probe();
        let previous_state = self.state;
        self.state = if !probe.steam_running {
            SteamState::NoSteam
        } else if probe.game_running {
            SteamState::InGame
        } else {
            SteamState::SteamIdle
        };

        let now = self.clock.now_ms();

        match self.mode {
            SteamCoexistenceMode::Manual => {
                self.steam_absent_since_ms = None;
                self.in_game_reclaim_since_ms = None;
                self.should_yield = self.compute_should_yield();
                return self.state;
            }
            SteamCoexistenceMode::OffWhileSteam => {
                self.in_game_reclaim_since_ms = None;
                if self.state != SteamState::NoSteam {
                    self.steam_absent_since_ms = None;
                } else if previous_state != SteamState::NoSteam || self.should_yield {
                    self.steam_absent_since_ms.get_or_insert(now);
                }
            }
            SteamCoexistenceMode::OffOnlyInGame => {
                match self.state {
                    SteamState::InGame => {
                        self.in_game_reclaim_since_ms = None;
                        self.steam_absent_since_ms = None;
                    }
                    SteamState::SteamIdle => {
                        self.steam_absent_since_ms = None;
                        if previous_state == SteamState::InGame {
                            self.in_game_reclaim_since_ms = Some(now);
                        }
                    }
                    SteamState::NoSteam => {
                        self.in_game_reclaim_since_ms = None;
                        if previous_state == SteamState::InGame
                            || (previous_state == SteamState::SteamIdle && self.should_yield)
                            || (previous_state == SteamState::NoSteam && self.should_yield)
                        {
                            self.steam_absent_since_ms.get_or_insert(now);
                        }
                    }
                }
            }
        }

        self.should_yield = self.compute_should_yield();
        if !self.should_yield {
            self.steam_absent_since_ms = None;
            self.in_game_reclaim_since_ms = None;
        }

        self.state
    }

    fn compute_should_yield(&self) -> bool {
        if self.mode == SteamCoexistenceMode::Manual {
            return self.manual_yield;
        }

        let now = self.clock.now_ms();
        if self.mode == SteamCoexistenceMode::OffWhileSteam {
            if self.state != SteamState::NoSteam {
                return true;
            }
            return self
                .steam_absent_since_ms
                .is_some_and(|since| now.saturating_sub(since) < self.resume_debounce_ms);
        }

        // OffOnlyInGame
        if self.state == SteamState::InGame {
            return true;
        }

        if self.state == SteamState::SteamIdle {
            if let Some(since) = self.in_game_reclaim_since_ms {
                if now.saturating_sub(since) < self.in_game_reclaim_debounce_ms {
                    return true;
                }
            }
        }

        self.state == SteamState::NoSteam
            && self
                .steam_absent_since_ms
                .is_some_and(|since| now.saturating_sub(since) < self.resume_debounce_ms)
    }

    /// 用注入的注册表读取器判定“是否在游戏中”：**只读 `RunningAppID` 这一项**，
    /// 绝不回退扫描残留的 `Apps\*\Running`（防止卸载残留造成永久 InGame 假阳性）。
    pub fn is_steam_game_running_from<F>(read_steam_value: F) -> bool
    where
        F: FnOnce(&str) -> Option<SteamRegValue>,
    {
        match read_steam_value("RunningAppID") {
            Some(SteamRegValue::Integer(v)) => v != 0,
            Some(SteamRegValue::Text(s)) => s.trim().parse::<i64>().is_ok_and(|v| v != 0),
            None => false,
        }
    }
}

//! Steam 共存策略与状态机。

pub mod steam_watcher;

pub use steam_watcher::{SteamProbe, SteamProbeResult, SteamRegValue, SteamState, SteamWatcher};

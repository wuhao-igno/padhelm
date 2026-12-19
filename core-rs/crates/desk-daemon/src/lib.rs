//! DeskMouse v2.4.1 统一原生二进制库接口（守护进程 + 完整 Agent CLI + NDJSON 控制协议）。

mod audio;
pub mod cli;
pub mod config_sync_adapter;
pub mod control;
pub mod daemon;
pub mod platform;

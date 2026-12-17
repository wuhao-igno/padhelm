//! 运行时状态持久化与核心步进驱动引擎。

pub mod engine;
pub mod status;

pub use engine::{DeskMouseEngine, DeskMouseEngineOptions};
pub use status::{RuntimeState, RuntimeStatus, RuntimeStatusStore};

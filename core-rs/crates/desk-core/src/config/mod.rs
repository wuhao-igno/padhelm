//! 配置模型、默认配置、无损迁移、校验与原子存储。

pub mod action_binding;
pub mod app_config;
pub mod default_config;
pub mod migrations;
pub mod store;
pub mod validator;

pub use action_binding::{ActionBinding, ActionKind, KeyCombo, SystemActionType};
pub use app_config::{
    AppConfig, AudioHapticsConfig, RadialMenuItem, RadialMenuOptions, RightTriggerHoldConfig,
    SteamCoexistenceMode, TrackpadHapticStrength, TriggerHoldLayerConfig,
};
pub use default_config::DefaultConfig;
pub use migrations::ConfigMigrations;
pub use store::{write_text_atomic, ConfigLoadResult, ConfigStore, ConfigStoreError};
pub use validator::{ConfigValidationError, ConfigValidator};

//! Steam Desktop Layout KV1 VDF 解析、模板生成（Mapped / BlankPassthrough）与序列号布局巡检库。

pub mod builtin_baseline;
pub mod error;
pub mod key_token_map;
pub mod models;
pub mod sync_service;
pub mod vdf;

pub use error::{SteamSyncError, VdfParseError};
pub use key_token_map::{SteamKeyMapping, SteamKeyMappingKind};
pub use models::{
    AppliedBinding, AppliedTrackpadMode, SteamConfigSetScan, SteamDesktopLayoutReport,
    SteamDesktopLayoutScan, SteamKeyBindingSummary, SteamRegistryHint, SteamSyncProfile,
    SteamSyncResult, SteamTemplateMode, SteamTrackpadMode, BINDING_INPUT_NAMES,
    BLANK_TEMPLATE_TITLE, DEFAULT_TEMPLATE_TITLE, NEPTUNE_BLANK_TEMPLATE_TITLE,
    NEPTUNE_CONTROLLER_TYPE, TRITON_CONTROLLER_TYPE,
};
pub use sync_service::{
    detect_steam_install_dir, detect_steam_install_dir_with, generate_blank_template_vdf,
    generate_neptune_blank_template_vdf, generate_triton_template_vdf,
    inspect_current_desktop_layouts, resolve_controller_base_dir, sync_template_to_steam,
    BLANK_TEMPLATE_FILE_NAME, DEFAULT_TEMPLATE_FILE_NAME, DESKTOP_APP_ID,
    NEPTUNE_BLANK_TEMPLATE_FILE_NAME,
};
pub use vdf::{VdfDocument, VdfNode};

//! 输入映射引擎、状态机、Triton 触觉/Lizard 协议与 VHF 虚拟 HID 抽象。

pub mod controller;
pub mod haptics;
pub mod keyboard;
pub mod left_pad_gate;
pub mod lizard;
pub mod mapper;
pub mod radial;
pub mod sdl_whitelist;
pub mod traits;
pub mod vhf;
pub mod virtual_key;

pub(crate) use crate::config::ActionBinding as ActionBindingCompat;

pub use controller::{
    ControllerButton, ControllerButtonCatalog, ControllerState, TouchpadState,
};
pub use haptics::{
    build_neptune_haptic_feature_report, build_radial_selection_report, build_raw_command_report,
    build_trackpad_click_report, build_trackpad_command_report, build_trackpad_pulse_report,
    get_command_side, get_gain_db, get_neptune_side, HapticPendingSlots, TrackpadHapticPulse,
    TrackpadHapticPulseKind, NEPTUNE_HAPTIC_COMMAND_ID, NEPTUNE_HAPTIC_FEATURE_REPORT_LENGTH,
    NEPTUNE_HAPTIC_PAYLOAD_LENGTH, NEPTUNE_SIDE_BOTH_TRACKPADS, NEPTUNE_SIDE_LEFT_TRACKPAD,
    NEPTUNE_SIDE_RIGHT_TRACKPAD,
};
pub use left_pad_gate::LeftPadClickGate;
pub use mapper::InputMapper;
pub use radial::{
    IRadialMenuHost, NullRadialMenuHost, RadialMenuStateMachine, RadialMenuUpdate,
};
pub use sdl_whitelist::{
    is_physical_steam_controller, is_physical_steam_deck, normalize_stick, normalize_trigger,
    PHYSICAL_STEAM_CONTROLLER_PRODUCT_IDS, STEAM_DECK_PRODUCT_ID,
    STEAM_VIRTUAL_GAMEPAD_PRODUCT_ID, VALVE_VENDOR_ID,
};
pub use traits::{
    ControllerReleaseReason, IControllerBackend, IHapticFeedback, IInputBackendInfo,
    IInputInjector, InputBackendKind, MouseButtonKind, NullHapticFeedback, TrackpadSide,
};
pub use virtual_key::{KeyNameCatalog, VirtualKeyCode};

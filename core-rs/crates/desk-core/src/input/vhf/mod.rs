//! VHF 复合虚拟 HID 协议、HID Usage 映射、6KRO 状态跟踪器与复合输入注入器。

pub mod composite;
pub mod hid_usage;
pub mod keyboard_tracker;
pub mod protocol;
pub mod transport;

pub use composite::CompositeInputInjector;
pub use hid_usage::{HidKeyMapping, HidUsageMap};
pub use keyboard_tracker::KeyboardStateTracker;
pub use protocol::{
    VhfGuid, VhfProtocol, VhfVersionInfo, DEVICE_INTERFACE_GUID, DEVICE_INTERFACE_GUID_STR,
    HARDWARE_ID, IOCTL_GET_VERSION, IOCTL_RELEASE_ALL, IOCTL_SUBMIT_KEYBOARD, IOCTL_SUBMIT_MOUSE,
    KEYBOARD_REPORT_SIZE, MAX_KEYBOARD_KEYS, MAX_MOUSE_DELTA, MAX_WHEEL_DELTA, MOUSE_REPORT_SIZE,
    PROTOCOL_VERSION, REPORT_ID_KEYBOARD, REPORT_ID_MOUSE, REQUIRED_SDDL, VERSION_INFO_SIZE,
};
pub use transport::VhfHidTransport;

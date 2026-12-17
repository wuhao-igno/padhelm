//! `desk-core::input::vhf` 字节级协议、HID Usage 全覆盖、6KRO 状态跟踪与复合注入器无粘键回归测试。

use std::sync::Arc;

use desk_core::clock::ManualClock;
use desk_core::config::SystemActionType;
use desk_core::input::vhf::{
    CompositeInputInjector, HidUsageMap, KeyboardStateTracker, VhfHidTransport, VhfProtocol,
    VhfVersionInfo, DEVICE_INTERFACE_GUID, DEVICE_INTERFACE_GUID_STR, HARDWARE_ID,
    IOCTL_GET_VERSION, IOCTL_RELEASE_ALL, IOCTL_SUBMIT_KEYBOARD, IOCTL_SUBMIT_MOUSE,
    KEYBOARD_REPORT_SIZE, MOUSE_REPORT_SIZE, PROTOCOL_VERSION, REPORT_ID_KEYBOARD,
    REPORT_ID_MOUSE, REQUIRED_SDDL, VERSION_INFO_SIZE,
};
use desk_core::input::{
    IInputBackendInfo, IInputInjector, InputBackendKind, KeyNameCatalog, MouseButtonKind,
    VirtualKeyCode,
};

#[derive(Default)]
struct FakeVhfTransport {
    can_connect: bool,
    connected: bool,
    version: Option<VhfVersionInfo>,
    last_error: Option<String>,
    connect_error: Option<String>,
    fail_mouse_writes: bool,
    fail_keyboard_writes: bool,
    pending_fault: Option<String>,
    keyboard_reports: Vec<Vec<u8>>,
    mouse_reports: Vec<Vec<u8>>,
    release_all_calls: usize,
}

impl FakeVhfTransport {
    fn ready() -> Self {
        Self {
            can_connect: true,
            version: Some(VhfVersionInfo {
                struct_size: 16,
                protocol_version: 1,
                driver_major: 1,
                driver_minor: 3,
                driver_patch: 0,
                reserved: 0,
            }),
            ..Default::default()
        }
    }
}

impl VhfHidTransport for FakeVhfTransport {
    fn is_connected(&self) -> bool {
        self.connected
    }

    fn driver_version(&self) -> Option<VhfVersionInfo> {
        self.version
    }

    fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    fn take_fault(&mut self) -> Option<String> {
        self.pending_fault.take()
    }

    fn try_ensure_connected(&mut self) -> bool {
        if self.connected {
            return true;
        }
        if !self.can_connect {
            self.last_error = Some(
                self.connect_error
                    .clone()
                    .unwrap_or_else(|| "未检测到 VHF 驱动".to_string()),
            );
            return false;
        }
        self.connected = true;
        self.last_error = None;
        if self.version.is_none() {
            self.version = Some(VhfVersionInfo {
                struct_size: 16,
                protocol_version: 1,
                driver_major: 1,
                driver_minor: 3,
                driver_patch: 0,
                reserved: 0,
            });
        }
        true
    }

    fn submit_keyboard_report(&mut self, report: &[u8]) -> bool {
        if !self.connected || self.fail_keyboard_writes {
            self.last_error = Some("模拟键盘写入失败".to_string());
            return false;
        }
        self.keyboard_reports.push(report.to_vec());
        true
    }

    fn submit_mouse_report(&mut self, report: &[u8]) -> bool {
        if !self.connected || self.fail_mouse_writes {
            self.last_error = Some("模拟鼠标写入失败".to_string());
            return false;
        }
        self.mouse_reports.push(report.to_vec());
        true
    }

    fn release_all(&mut self) -> bool {
        self.release_all_calls += 1;
        self.connected
    }

    fn disconnect(&mut self) {
        self.connected = false;
    }
}

#[derive(Default)]
struct FallbackRecordingInjector {
    moves: Vec<(i32, i32)>,
    wheels: Vec<(i32, i32)>,
    mouse_events: Vec<(MouseButtonKind, bool)>,
    key_events: Vec<(VirtualKeyCode, bool)>,
    system_actions: Vec<SystemActionType>,
    release_all_count: usize,
}

impl IInputInjector for FallbackRecordingInjector {
    fn move_mouse(&mut self, dx: i32, dy: i32) {
        self.moves.push((dx, dy));
    }

    fn mouse_button(&mut self, btn: MouseButtonKind, down: bool) {
        self.mouse_events.push((btn, down));
    }

    fn mouse_wheel(&mut self, vertical_delta: i32, horizontal_delta: i32) {
        self.wheels.push((vertical_delta, horizontal_delta));
    }

    fn key(&mut self, key: VirtualKeyCode, down: bool) {
        self.key_events.push((key, down));
    }

    fn system_action(&mut self, action: SystemActionType) {
        self.system_actions.push(action);
    }

    fn release_all(&mut self) {
        self.release_all_count += 1;
    }

    fn is_foreground_elevated(&self) -> bool {
        false
    }
}

#[test]
fn vhf_protocol_guid_and_ioctls_match_header_bytes() {
    assert_eq!(DEVICE_INTERFACE_GUID_STR, "7a4d8b92-3e1f-4c6a-9d52-8b1e4f7c2a10");
    assert_eq!(DEVICE_INTERFACE_GUID.data1, 0x7a4d_8b92);
    assert_eq!(DEVICE_INTERFACE_GUID.data2, 0x3e1f);
    assert_eq!(DEVICE_INTERFACE_GUID.data3, 0x4c6a);
    assert_eq!(
        DEVICE_INTERFACE_GUID.data4,
        [0x9d, 0x52, 0x8b, 0x1e, 0x4f, 0x7c, 0x2a, 0x10]
    );
    assert_eq!(HARDWARE_ID, r"ROOT\DESKMOUSE_VHF_HID");
    assert_eq!(REQUIRED_SDDL, "D:P(A;;GA;;;SY)(A;;GA;;;BA)");
    assert_eq!(PROTOCOL_VERSION, 1);
    assert_eq!(VERSION_INFO_SIZE, 16);
    assert_eq!(REPORT_ID_KEYBOARD, 0x01);
    assert_eq!(REPORT_ID_MOUSE, 0x02);
    assert_eq!(KEYBOARD_REPORT_SIZE, 9);
    assert_eq!(MOUSE_REPORT_SIZE, 8);
    assert_eq!(IOCTL_GET_VERSION, 0x0022_6004);
    assert_eq!(IOCTL_SUBMIT_KEYBOARD, 0x0022_A008);
    assert_eq!(IOCTL_SUBMIT_MOUSE, 0x0022_A00C);
    assert_eq!(IOCTL_RELEASE_ALL, 0x0022_A010);
}

#[test]
fn vhf_version_info_parses_16_bytes_and_rejects_short_or_bad_size() {
    let info = VhfVersionInfo {
        struct_size: 16,
        protocol_version: 1,
        driver_major: 1,
        driver_minor: 3,
        driver_patch: 0,
        reserved: 0,
    };
    let bytes = info.to_le_bytes();
    let parsed = VhfVersionInfo::try_parse(&bytes).unwrap();
    assert_eq!(parsed, info);
    assert_eq!(parsed.version_text(), "1.3.0");
    assert!(VhfVersionInfo::try_parse(&bytes[..15]).is_none());

    let mut bad = bytes;
    bad[0] = 12;
    assert!(VhfVersionInfo::try_parse(&bad).is_none());
}

#[test]
fn vhf_keyboard_report_9_bytes_and_truncates_beyond_6_keys() {
    let kbd = VhfProtocol::build_keyboard_report(0x10, &[0x28, 0x04]);
    assert_eq!(kbd, [0x01, 0x10, 0x00, 0x28, 0x04, 0x00, 0x00, 0x00, 0x00]);

    let full = VhfProtocol::build_keyboard_report(0x01, &[4, 5, 6, 7, 8, 9, 10, 11]);
    assert_eq!(full, [0x01, 0x01, 0x00, 4, 5, 6, 7, 8, 9]);
}

#[test]
fn vhf_mouse_report_8_bytes_little_endian_and_clamps_bounds() {
    let mouse = VhfProtocol::build_mouse_report(0x05, -1234, 25000, -2, 3);
    assert_eq!(mouse[0], 0x02);
    assert_eq!(mouse[1], 0x05);
    assert_eq!(i16::from_le_bytes([mouse[2], mouse[3]]), -1234);
    assert_eq!(i16::from_le_bytes([mouse[4], mouse[5]]), 25000);
    assert_eq!(mouse[6] as i8, -2);
    assert_eq!(mouse[7] as i8, 3);

    let clamped = VhfProtocol::build_mouse_report(0xFF, -40000, 40000, -200, 200);
    assert_eq!(clamped[1], 0x1F);
    assert_eq!(i16::from_le_bytes([clamped[2], clamped[3]]), -32767);
    assert_eq!(i16::from_le_bytes([clamped[4], clamped[5]]), 32767);
    assert_eq!(clamped[6] as i8, -127);
    assert_eq!(clamped[7] as i8, 127);
}

#[test]
fn hid_usage_map_covers_all_130_virtual_keys_exclusively() {
    assert_eq!(VirtualKeyCode::ALL.len(), 130);
    for &vk in VirtualKeyCode::ALL {
        assert!(HidUsageMap::is_known_key(vk), "未覆盖 {vk:?}");
        let boot = HidUsageMap::try_map(vk);
        let consumer = HidUsageMap::is_consumer_only_key(vk);
        assert_ne!(boot.is_some(), consumer, "{vk:?} 只能属于 Boot 或 Consumer 之一");
        if let Some(m) = boot {
            assert!(m.is_boot_keyboard_key());
        }
    }
}

#[test]
fn hid_usage_map_modifiers_and_navigation_keys_match_usb_hid() {
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::LeftControl).unwrap().modifier_bit, 0x01);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::LeftShift).unwrap().modifier_bit, 0x02);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::LeftAlt).unwrap().modifier_bit, 0x04);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::LeftWindows).unwrap().modifier_bit, 0x08);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::RightControl).unwrap().modifier_bit, 0x10);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::RightShift).unwrap().modifier_bit, 0x20);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::RightAlt).unwrap().modifier_bit, 0x40);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::RightWindows).unwrap().modifier_bit, 0x80);

    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::Return).unwrap().usage_id, 0x28);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::Escape).unwrap().usage_id, 0x29);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::Backspace).unwrap().usage_id, 0x2A);
    assert_eq!(HidUsageMap::try_map(KeyNameCatalog::try_get_key("Back").unwrap()).unwrap().usage_id, 0x2A);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::Space).unwrap().usage_id, 0x2C);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::Up).unwrap().usage_id, 0x52);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::F1).unwrap().usage_id, 0x3A);
    assert_eq!(HidUsageMap::try_map(VirtualKeyCode::F24).unwrap().usage_id, 0x73);
}

#[test]
fn keyboard_tracker_modifiers_idempotent_and_combined() {
    let mut tracker = KeyboardStateTracker::new();
    assert!(tracker.key_down(VirtualKeyCode::RightControl));
    assert!(!tracker.key_down(VirtualKeyCode::RightControl));
    assert_eq!(tracker.modifiers(), 0x10);
    assert!(tracker.key_down(VirtualKeyCode::LeftControl));
    assert_eq!(tracker.modifiers(), 0x11);
    assert!(tracker.key_up(VirtualKeyCode::RightControl));
    assert_eq!(tracker.modifiers(), 0x01);
    assert!(!tracker.key_up(VirtualKeyCode::RightControl));
}

#[test]
fn keyboard_tracker_6kro_spillover_promotes_7th_key_on_release() {
    let mut tracker = KeyboardStateTracker::new();
    for k in [
        VirtualKeyCode::A,
        VirtualKeyCode::B,
        VirtualKeyCode::C,
        VirtualKeyCode::D,
        VirtualKeyCode::E,
        VirtualKeyCode::F,
    ] {
        assert!(tracker.key_down(k));
    }
    assert!(tracker.key_down(VirtualKeyCode::G));
    assert_eq!(tracker.active_key_count(), 7);
    let r6 = tracker.to_report_bytes();
    assert_eq!(r6[3], 0x04);
    assert_eq!(r6[8], 0x09);

    assert!(tracker.key_up(VirtualKeyCode::A));
    let r_after = tracker.to_report_bytes();
    assert_eq!(r_after[3], 0x05);
    assert_eq!(r_after[8], 0x0A);
}

#[test]
fn keyboard_tracker_release_all_zeroes_report() {
    let mut tracker = KeyboardStateTracker::new();
    tracker.key_down(VirtualKeyCode::RightControl);
    tracker.key_down(VirtualKeyCode::A);
    tracker.release_all();
    assert!(!tracker.has_any_pressed());
    assert_eq!(tracker.to_report_bytes(), [0x01, 0, 0, 0, 0, 0, 0, 0, 0]);
}

#[test]
fn composite_injector_routes_standard_inputs_to_vhf() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut composite = CompositeInputInjector::with_options(
        FakeVhfTransport::ready(),
        FallbackRecordingInjector::default(),
        clock,
        3000,
    );

    assert_eq!(composite.backend_kind(), InputBackendKind::VhfVirtualHid);
    assert!(composite.virtual_hid_ready());
    assert_eq!(composite.virtual_hid_version(), Some("1.3.0"));
    assert_eq!(composite.fallback_reason(), None);

    composite.key(VirtualKeyCode::RightControl, true);
    composite.move_mouse(-300, 450);
    composite.mouse_button(MouseButtonKind::Left, true);
    composite.mouse_wheel(2, -1);
    composite.mouse_button(MouseButtonKind::Left, false);
    composite.key(VirtualKeyCode::RightControl, false);

    assert_eq!(composite.vhf_transport().keyboard_reports.len(), 2);
    assert_eq!(composite.vhf_transport().keyboard_reports[0][1], 0x10);
    assert_eq!(composite.vhf_transport().keyboard_reports[1][1], 0x00);
    assert_eq!(composite.vhf_transport().mouse_reports.len(), 4);
    assert!(composite.fallback_injector().key_events.is_empty());
    assert!(composite.fallback_injector().moves.is_empty());
}

#[test]
fn composite_injector_routes_system_action_and_consumer_keys_to_fallback() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut composite = CompositeInputInjector::with_options(
        FakeVhfTransport::ready(),
        FallbackRecordingInjector::default(),
        clock,
        3000,
    );

    composite.system_action(SystemActionType::ToggleTouchKeyboard);
    assert_eq!(
        composite.fallback_injector().system_actions,
        vec![SystemActionType::ToggleTouchKeyboard]
    );
    composite.key(VirtualKeyCode::MediaPlayPause, true);
    composite.key(VirtualKeyCode::MediaPlayPause, false);
    assert_eq!(composite.fallback_injector().key_events.len(), 2);
    assert!(composite.vhf_transport().keyboard_reports.is_empty());
}

#[test]
fn composite_injector_pending_fallback_prevents_unpaired_up_events() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut composite = CompositeInputInjector::with_options(
        FakeVhfTransport::ready(),
        FallbackRecordingInjector::default(),
        clock,
        3000,
    );

    composite.key(VirtualKeyCode::RightControl, true);
    composite.vhf_transport_mut().fail_mouse_writes = true;
    composite.mouse_button(MouseButtonKind::Left, true);

    assert!(composite.is_pending_fallback());
    assert!(!composite.virtual_hid_ready());
    assert_eq!(composite.backend_kind(), InputBackendKind::VhfVirtualHid);

    composite.key(VirtualKeyCode::RightControl, false);
    assert!(composite.is_pending_fallback());
    assert!(composite.fallback_injector().key_events.is_empty());

    composite.mouse_button(MouseButtonKind::Left, false);
    assert!(!composite.is_pending_fallback());
    assert_eq!(composite.backend_kind(), InputBackendKind::Win32SendInput);
    assert!(composite.fallback_injector().mouse_events.is_empty());

    composite.key(VirtualKeyCode::A, true);
    composite.key(VirtualKeyCode::A, false);
    assert_eq!(composite.fallback_injector().key_events.len(), 2);
}

#[test]
fn composite_injector_zero_held_fault_falls_back_immediately_and_replays() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut composite = CompositeInputInjector::with_options(
        FakeVhfTransport::ready(),
        FallbackRecordingInjector::default(),
        clock,
        3000,
    );

    composite.vhf_transport_mut().fail_mouse_writes = true;
    composite.move_mouse(15, -20);
    assert_eq!(composite.backend_kind(), InputBackendKind::Win32SendInput);
    assert_eq!(composite.fallback_injector().moves, vec![(15, -20)]);
}

#[test]
fn composite_injector_release_all_finalizes_pending_fallback() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let mut composite = CompositeInputInjector::with_options(
        FakeVhfTransport::ready(),
        FallbackRecordingInjector::default(),
        clock,
        3000,
    );

    composite.key(VirtualKeyCode::RightControl, true);
    composite.notify_transport_fault("驱动主动断链");
    assert!(composite.is_pending_fallback());

    composite.release_all();
    assert!(!composite.is_pending_fallback());
    assert_eq!(composite.backend_kind(), InputBackendKind::Win32SendInput);
    assert_eq!(composite.fallback_injector().release_all_count, 1);
}

#[test]
fn composite_injector_hot_recovers_when_idle_after_reconnect_interval() {
    let clock = Arc::new(ManualClock::at_2026_epoch());
    let transport = FakeVhfTransport {
        can_connect: false,
        connect_error: Some("尚未安装 VHF 驱动".to_string()),
        ..Default::default()
    };
    let mut composite = CompositeInputInjector::with_options(
        transport,
        FallbackRecordingInjector::default(),
        clock.clone(),
        3000,
    );

    assert_eq!(composite.backend_kind(), InputBackendKind::Win32SendInput);
    assert_eq!(composite.fallback_reason(), Some("尚未安装 VHF 驱动"));

    composite.key(VirtualKeyCode::Space, true);
    composite.vhf_transport_mut().can_connect = true;
    clock.advance_ms(5000);
    composite.refresh_backend_if_idle();
    assert_eq!(composite.backend_kind(), InputBackendKind::Win32SendInput);

    composite.key(VirtualKeyCode::Space, false);
    composite.refresh_backend_if_idle();
    assert_eq!(composite.backend_kind(), InputBackendKind::VhfVirtualHid);
    assert!(composite.virtual_hid_ready());
    assert_eq!(composite.fallback_reason(), None);
}

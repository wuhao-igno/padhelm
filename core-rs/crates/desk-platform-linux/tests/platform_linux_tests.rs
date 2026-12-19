//! `desk-platform-linux` 跨平台离线单测：
//! 覆盖 Neptune `0x09` 原始 HID 报文解析、130 键 Linux evdev 映射、Steam 日志状态机、
//! `hidraw` uevent 识别以及 `plasma-workspace.target` systemd 用户单元生成。

use std::path::Path;

use desk_core::input::{ControllerButton, VirtualKeyCode};
use desk_platform_linux::autostart::SystemdUserAutoStart;
use desk_platform_linux::neptune_hid::{
    build_neptune_simple_feature_cmd, is_neptune_qam_pressed, is_neptune_vendor_hidraw_uevent,
    parse_neptune_input_report, NEPTUNE_DEVICE_NAME,
};
use desk_platform_linux::steam_probe::{
    SteamLogState, STEAM_DESKTOP_APP_ID, STEAM_UI_MODE_DESKTOP, STEAM_UI_MODE_GAMEPAD,
};
use desk_platform_linux::uinput_injector::virtual_key_to_evdev;

fn make_empty_deck_report() -> [u8; 64] {
    let mut pkt = [0u8; 64];
    pkt[0] = 0x01;
    pkt[1] = 0x00;
    pkt[2] = 0x09;
    pkt[3] = 0x40;
    pkt
}

#[test]
fn neptune_rejects_short_or_wrong_header_packets() {
    assert!(parse_neptune_input_report(&[0u8; 32]).is_none());
    let mut bad = make_empty_deck_report();
    bad[2] = 0x04; // 非 0x09 deck state
    assert!(parse_neptune_input_report(&bad).is_none());
}

#[test]
fn neptune_parses_all_buttons_triggers_and_touchpads() {
    let mut pkt = make_empty_deck_report();
    // b8: R2Click(0), L2Click(1), R1(2), L1(3), Y(4), B(5), X(6), A(7)
    pkt[8] = 0b1010_0100; // A(7) + B(5) + R1(2)
    // b9: DPadUp(0), DPadRight(1), DPadLeft(2), DPadDown(3), View(4), Steam(5), Menu(6), L5(7)
    pkt[9] = (1 << 0) | (1 << 4) | (1 << 7); // DPadUp + View + L5
    // b10: R5(0), LPClick(1), RPClick(2), LPTouch(3), RPTouch(4)
    pkt[10] = (1 << 2) | (1 << 3) | (1 << 4); // RPClick + LPTouch + RPTouch
    // b13: L4(1), R4(2)
    pkt[13] = (1 << 1) | (1 << 2);
    // b14: QAM(2)
    pkt[14] = 1 << 2;

    // 左板坐标 (x = -16384 -> 0.25, y = +16384 -> Y翻转后 0.25)
    pkt[16..18].copy_from_slice(&(-16384i16).to_le_bytes());
    pkt[18..20].copy_from_slice(&(16384i16).to_le_bytes());
    // 右板坐标 (x = +16384 -> 0.75, y = -16384 -> Y翻转后 0.75)
    pkt[20..22].copy_from_slice(&(16384i16).to_le_bytes());
    pkt[22..24].copy_from_slice(&(-16384i16).to_le_bytes());
    // 扳机：LT = 32767 (1.0), RT = 16383 (~0.5)
    pkt[44..46].copy_from_slice(&32767u16.to_le_bytes());
    pkt[46..48].copy_from_slice(&16383u16.to_le_bytes());
    // 触控板压力
    pkt[56..58].copy_from_slice(&16384u16.to_le_bytes());
    pkt[58..60].copy_from_slice(&32768u16.to_le_bytes());

    let state = parse_neptune_input_report(&pkt).expect("合法 0x09 报文必须解析成功");
    assert!(state.connected);
    assert_eq!(state.device_name, NEPTUNE_DEVICE_NAME);
    assert!(state.is_pressed(ControllerButton::A));
    assert!(state.is_pressed(ControllerButton::B));
    assert!(state.is_pressed(ControllerButton::R1));
    assert!(!state.is_pressed(ControllerButton::X));
    assert!(state.is_pressed(ControllerButton::DPAD_UP));
    assert!(state.is_pressed(ControllerButton::VIEW));
    assert!(state.is_pressed(ControllerButton::L5));
    assert!(state.is_pressed(ControllerButton::L4));
    assert!(state.is_pressed(ControllerButton::R4));
    assert!(state.is_pressed(ControllerButton::RIGHT_TRACKPAD_CLICK));
    assert!(!state.is_pressed(ControllerButton::LEFT_TRACKPAD_CLICK));

    assert!(state.left_touchpad.down);
    assert!((state.left_touchpad.x - 0.25).abs() < 1e-4);
    assert!((state.left_touchpad.y - 0.25).abs() < 1e-4);
    assert!((state.left_touchpad.pressure - 0.5).abs() < 1e-4);

    assert!(state.right_touchpad.down);
    assert!((state.right_touchpad.x - 0.75).abs() < 1e-4);
    assert!((state.right_touchpad.y - 0.75).abs() < 1e-4);
    assert!((state.right_touchpad.pressure - 1.0).abs() < 1e-4);

    assert!((state.left_trigger - 1.0).abs() < 1e-4);
    assert!((state.right_trigger - 0.5).abs() < 1e-3);
    assert!(is_neptune_qam_pressed(&pkt));
}

#[test]
fn neptune_uevent_matches_only_vendor_input2_interface() {
    let input2 = "\
DRIVER=hid-steam
HID_ID=0003:000028DE:00001205
HID_NAME=Valve Software Steam Deck Controller
HID_PHYS=usb-0000:04:00.4-3/input2
";
    let input0 = "\
DRIVER=hid-steam
HID_ID=0003:000028DE:00001205
HID_NAME=Valve Software Steam Deck Controller
HID_PHYS=usb-0000:04:00.4-3/input0
";
    let touchscreen = "\
DRIVER=hid-multitouch
HID_ID=0018:00002808:00001015
HID_NAME=FTS3528:00 2808:1015
HID_PHYS=i2c-FTS3528:00
";
    assert!(is_neptune_vendor_hidraw_uevent(input2));
    assert!(!is_neptune_vendor_hidraw_uevent(input0));
    assert!(!is_neptune_vendor_hidraw_uevent(touchscreen));

    let cmd = build_neptune_simple_feature_cmd(0x81);
    assert_eq!(cmd[0], 0x00);
    assert_eq!(cmd[1], 0x81);
    assert_eq!(cmd[2], 0x00);
}

#[test]
fn evdev_mapping_covers_all_130_virtual_keys() {
    assert_eq!(VirtualKeyCode::ALL.len(), 130);
    for &vk in VirtualKeyCode::ALL {
        assert!(
            virtual_key_to_evdev(vk).is_some(),
            "VirtualKeyCode::{vk:?} 缺少 Linux evdev 映射"
        );
    }
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Return), Some(28));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Escape), Some(1));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Backspace), Some(14));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Space), Some(57));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::RightControl), Some(97));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Up), Some(103));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Down), Some(108));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Left), Some(105));
    assert_eq!(virtual_key_to_evdev(VirtualKeyCode::Right), Some(106));
}

#[test]
fn steam_log_state_tracks_desktop_bigpicture_osk_and_games() {
    let mut s = SteamLogState::default();

    // 1. 刚进桌面模式：UI mode 7 + controller app 413080 -> Padhelm 接管
    s.ingest_gameprocess_line("[2026-12-18 19:42:55] Client version: 1797451042");
    s.ingest_gameprocess_line("[2026-12-18 19:42:55] SSGL: UI mode (0->7)");
    s.ingest_controller_line(
        "[2026-12-18 19:43:10] Queueing activation for controller: 15 app: 413080",
    );
    assert_eq!(s.ui_mode, Some(STEAM_UI_MODE_DESKTOP));
    assert_eq!(s.active_controller_app, Some(STEAM_DESKTOP_APP_ID));
    assert!(!s.should_steam_take_over());

    // 2. 按 View 弹出 SteamOS 虚拟键盘（或进 Big Picture Overlay）-> app: 769 -> 立刻礼让
    s.ingest_controller_line(
        "[2026-12-18 19:43:11] Queueing activation for controller: 15 app: 769",
    );
    assert!(s.should_steam_take_over());

    // 3. 关闭虚拟键盘 -> 回到 413080 -> 恢复接管
    s.ingest_controller_line(
        "[2026-12-18 19:43:42] Queueing activation for controller: 15 app: 413080",
    );
    assert!(!s.should_steam_take_over());

    // 4. 在桌面切进大屏幕模式 -> UI mode 4 -> 礼让
    s.ingest_gameprocess_line("[2026-12-18 19:45:00] SSGL: UI mode (7->4)");
    assert_eq!(s.ui_mode, Some(STEAM_UI_MODE_GAMEPAD));
    assert!(s.should_steam_take_over());

    // 5. 退回桌面模式 -> UI mode 7 -> 恢复
    s.ingest_gameprocess_line("[2026-12-18 19:46:00] SSGL: UI mode (4->7)");
    assert!(!s.should_steam_take_over());

    // 6. 启动游戏 -> adding PID -> 礼让；退出游戏或 PID 死亡 -> 恢复
    s.ingest_gameprocess_line(
        "[2026-12-18 19:50:00] AppID 1942280 adding PID 9999 as a tracked process",
    );
    assert!(s.should_steam_take_over());
    s.prune_dead_pids(|pid| pid == 9999);
    assert!(s.should_steam_take_over());
    s.prune_dead_pids(|_| false);
    assert!(!s.should_steam_take_over());
}

#[test]
fn systemd_unit_binds_strictly_to_plasma_desktop_target() {
    let autostart = SystemdUserAutoStart::with_unit_dir(
        Path::new("/home/deck/.local/bin/desk-daemon"),
        "/tmp/fake-systemd-user",
    )
    .expect("应成功构造自启管理器");
    let unit = autostart.build_unit_text();
    assert!(unit.contains("PartOf=plasma-workspace.target"));
    assert!(unit.contains("WantedBy=plasma-workspace.target"));
    assert!(unit.contains("ExecStart=\"/home/deck/.local/bin/desk-daemon\" daemon"));
}

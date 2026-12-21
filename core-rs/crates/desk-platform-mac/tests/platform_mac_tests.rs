//! `desk-platform-mac` 跨平台离线单测：
//! 覆盖 macOS `CGKeyCode` 与独立修饰键掩码表、鼠标拖拽事件优先级、`LaunchAgent` plist 生成与转义、
//! `libSDL3.dylib` 搜索顺序、TCC 权限引导文案与 `gameprocess_log.txt` 状态机。

use std::collections::HashSet;
use std::path::Path;

use desk_core::input::{MouseButtonKind, VirtualKeyCode};
use desk_platform_mac::autostart::LaunchAgentAutoStart;
use desk_platform_mac::mac_injector::{
    clamp_cursor_to_displays, modifier_flag_for_key, select_drag_button, virtual_key_to_cg_keycode,
    DisplayRect, MouseClickTracker, CG_DEVICE_FLAG_LEFT_ALT, CG_DEVICE_FLAG_LEFT_COMMAND,
    CG_DEVICE_FLAG_LEFT_SHIFT, CG_DEVICE_FLAG_RIGHT_ALT, CG_DEVICE_FLAG_RIGHT_CONTROL,
    CG_FLAG_ALTERNATE, CG_FLAG_COMMAND, CG_FLAG_CONTROL, CG_FLAG_SHIFT,
    DEFAULT_DOUBLE_CLICK_INTERVAL_MS, DISPLAY_EDGE_EPSILON,
};
use desk_platform_mac::permissions::build_permissions_status;
use desk_platform_mac::sdl3::build_sdl3_search_candidates;
use desk_platform_mac::steam_probe::MacSteamLogState;

#[test]
fn cg_keycode_and_modifier_flags_match_macos_hitoolbox() {
    // 核心高频键位与修饰键精确核对
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Return), Some(0x24));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Escape), Some(0x35));
    assert_eq!(
        virtual_key_to_cg_keycode(VirtualKeyCode::Backspace),
        Some(0x33)
    );
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Space), Some(0x31));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Tab), Some(0x30));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Left), Some(0x7B));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Right), Some(0x7C));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Down), Some(0x7D));
    assert_eq!(virtual_key_to_cg_keycode(VirtualKeyCode::Up), Some(0x7E));
    assert_eq!(
        virtual_key_to_cg_keycode(VirtualKeyCode::RightControl),
        Some(0x3E)
    );
    assert_eq!(
        virtual_key_to_cg_keycode(VirtualKeyCode::LeftWindows),
        Some(0x37)
    );
    assert_eq!(
        virtual_key_to_cg_keycode(VirtualKeyCode::RightAlt),
        Some(0x3D)
    );

    // 独立修饰键必须返回对应的 CGEventFlags 掩码（含左右设备级位掩码，用于 kCGEventFlagsChanged）
    assert_eq!(
        modifier_flag_for_key(VirtualKeyCode::RightControl),
        Some(CG_FLAG_CONTROL | CG_DEVICE_FLAG_RIGHT_CONTROL)
    );
    assert_eq!(
        modifier_flag_for_key(VirtualKeyCode::LeftShift),
        Some(CG_FLAG_SHIFT | CG_DEVICE_FLAG_LEFT_SHIFT)
    );
    assert_eq!(
        modifier_flag_for_key(VirtualKeyCode::LeftAlt),
        Some(CG_FLAG_ALTERNATE | CG_DEVICE_FLAG_LEFT_ALT)
    );
    assert_eq!(
        modifier_flag_for_key(VirtualKeyCode::RightAlt),
        Some(CG_FLAG_ALTERNATE | CG_DEVICE_FLAG_RIGHT_ALT)
    );
    assert_eq!(
        modifier_flag_for_key(VirtualKeyCode::LeftWindows),
        Some(CG_FLAG_COMMAND | CG_DEVICE_FLAG_LEFT_COMMAND)
    );
    assert_eq!(modifier_flag_for_key(VirtualKeyCode::A), None);
}

#[test]
fn clamp_cursor_to_displays_prevents_edge_overshoot_and_supports_multi_monitor() {
    let main = DisplayRect::new(0.0, 0.0, 1728.0, 1117.0);
    let right_edge = 1728.0 - DISPLAY_EDGE_EPSILON;

    // 单屏向右冲出右边缘：钳制在 [0, 1728 - eps]，不越界
    let (x, y) = clamp_cursor_to_displays(1720.0, 500.0, 25.0, 0.0, &[main]);
    assert_eq!(x, right_edge);
    assert_eq!(y, 500.0);
    assert!(x < 1728.0 && x > 1727.0);

    // 紧贴右边缘继续右推后立刻向左拉：0 粘滞直接回到屏幕内
    let (x2, _) = clamp_cursor_to_displays(x, y, 40.0, 0.0, &[main]);
    assert_eq!(x2, right_edge);
    let (x3, _) = clamp_cursor_to_displays(x2, y, -5.0, 0.0, &[main]);
    assert!((x3 - (right_edge - 5.0)).abs() < 1e-6);

    // 多显示器横向拼接：从主屏右边缘平滑跨入副屏，不在中间卡住
    let ext = DisplayRect::new(1728.0, 0.0, 2560.0, 1440.0);
    let (mx, my) = clamp_cursor_to_displays(1720.0, 500.0, 25.0, 0.0, &[main, ext]);
    assert_eq!((mx, my), (1745.0, 500.0));

    // 多显示器右外缘同样精确钳制
    let (ex, ey) = clamp_cursor_to_displays(4280.0, 700.0, 50.0, 0.0, &[main, ext]);
    assert_eq!(ex, 4288.0 - DISPLAY_EDGE_EPSILON);
    assert_eq!(ey, 700.0);
}

#[test]
fn mouse_drag_selection_prioritizes_left_then_right_then_middle() {
    let mut pressed = HashSet::new();
    assert_eq!(select_drag_button(&pressed), None);

    pressed.insert(MouseButtonKind::Middle);
    assert_eq!(select_drag_button(&pressed), Some(MouseButtonKind::Middle));

    pressed.insert(MouseButtonKind::Right);
    assert_eq!(select_drag_button(&pressed), Some(MouseButtonKind::Right));

    pressed.insert(MouseButtonKind::Left);
    assert_eq!(select_drag_button(&pressed), Some(MouseButtonKind::Left));
}

#[test]
fn mouse_click_tracker_handles_double_triple_click_drag_and_resets() {
    let mut tracker = MouseClickTracker::new();
    let interval = DEFAULT_DOUBLE_CLICK_INTERVAL_MS;

    // 第一次单击：down/up 均为 clickState = 1
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (120.0, 24.0), 1000, interval), 1);
    assert_eq!(tracker.drag_click_state(MouseButtonKind::Left), 1);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 1);

    // 220ms 后在同一标题栏区域轻微偏移 3pt 再次按下：应递增为双击（clickState = 2）
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (123.0, 24.0), 1220, interval), 2);
    assert_eq!(tracker.drag_click_state(MouseButtonKind::Left), 2);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 2);

    // 再过 200ms 连续第三次按下：三击（clickState = 3）
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (124.0, 25.0), 1420, interval), 3);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 3);

    // 超过双击时间窗口：重置为单击（1）
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (124.0, 25.0), 2100, interval), 1);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 1);

    // 时间窗口内但先划出容差区再划回：不得误判为双击
    tracker.on_cursor_moved((200.0, 25.0));
    tracker.on_cursor_moved((124.0, 25.0));
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (124.0, 25.0), 2250, interval), 1);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 1);

    // 换用右键再换回左键：均重置为 1
    assert_eq!(tracker.on_button_down(MouseButtonKind::Right, (124.0, 25.0), 2350, interval), 1);
    assert_eq!(tracker.on_button_up(MouseButtonKind::Right), 1);
    assert_eq!(tracker.on_button_down(MouseButtonKind::Left, (124.0, 25.0), 2450, interval), 1);

    // release_all 重置后清空活跃按键状态
    tracker.reset();
    assert_eq!(tracker.on_button_up(MouseButtonKind::Left), 1);
}

#[cfg(target_os = "macos")]
#[test]
fn system_double_click_interval_returns_reasonable_milliseconds() {
    let ms = desk_platform_mac::mac_ffi::system_double_click_interval_ms();
    assert!(
        (150..=2000).contains(&ms),
        "系统双击间隔应在合理范围内（150..=2000ms），实际为 {ms}ms"
    );
}

#[test]
fn launch_agent_plist_handles_app_bundle_and_raw_daemon_with_xml_escaping() {
    let daemon_auto = LaunchAgentAutoStart::with_agents_dir(
        Path::new("/Applications/Padhelm.app/Contents/MacOS/desk-daemon"),
        "/tmp/fake-launch-agents",
    )
    .expect("应构造成功");
    let daemon_xml = daemon_auto.build_plist_xml();
    assert!(daemon_xml.contains("<string>io.github.wuhao-igno.deskmouse</string>"));
    assert!(daemon_xml.contains("<string>daemon</string>"));
    assert!(daemon_xml.contains("<key>RunAtLoad</key>"));

    let app_auto = LaunchAgentAutoStart::with_agents_dir(
        Path::new("/Applications/Desk & Mouse.app/Contents/MacOS/DeskMouseMac"),
        "/tmp/fake-launch-agents",
    )
    .expect("应构造成功");
    let app_xml = app_auto.build_plist_xml();
    assert!(app_xml.contains("Desk &amp; Mouse.app"));
    assert!(!app_xml.contains("<string>daemon</string>"));
}

#[test]
fn sdl3_search_order_prefers_app_frameworks_then_exe_dir_then_homebrew() {
    let exe_dir = Path::new("/Applications/Padhelm.app/Contents/MacOS");
    let cands = build_sdl3_search_candidates(None, Some(exe_dir));
    assert!(cands[0]
        .to_string_lossy()
        .replace('\\', "/")
        .ends_with("Contents/Frameworks/libSDL3.dylib"));
    assert!(cands[1]
        .to_string_lossy()
        .replace('\\', "/")
        .ends_with("Contents/MacOS/libSDL3.dylib"));
    assert!(cands
        .iter()
        .any(|p| p.to_string_lossy().replace('\\', "/") == "/opt/homebrew/lib/libSDL3.dylib"));
}

#[test]
fn permissions_status_and_steam_log_state_work_deterministically() {
    let ok = build_permissions_status(true, true);
    assert!(ok.guidance.is_none());

    let missing_both = build_permissions_status(false, false);
    let msg = missing_both.guidance.expect("缺权限时应返回中文引导");
    assert!(msg.contains("Accessibility"));
    assert!(msg.contains("Input Monitoring"));

    let mut steam = MacSteamLogState::default();
    assert!(!steam.is_game_running());
    steam.ingest_gameprocess_line(
        "[2026-12-18 20:00:00] AppID 1088850 adding PID 4242 as a tracked process",
    );
    assert!(steam.is_game_running());
    steam.prune_dead_pids(|pid| pid == 4242);
    assert!(steam.is_game_running());
    steam.prune_dead_pids(|_| false);
    assert!(!steam.is_game_running());
}

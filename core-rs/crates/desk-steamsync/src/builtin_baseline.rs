//! 找不到本机 Steam 的 `controller_base\desktop_neptune.vdf` 时使用的内置最小合法基线（仅用于 Mapped 模式回退）。
//!
//! 用 AST 直接构造，结构固定，不依赖外部文件；包含 `Default` 与 `Preset_1000001`（Gamepad）两个预设、
//! 全部待改输入口与两只触摸板。

use crate::vdf::VdfNode;

/// 内置基线来源标签。
pub const SOURCE_LABEL: &str = "内置最小合法基线";

/// 构造内置最小合法桌面 VDF AST。
pub fn create() -> VdfNode {
    let mut root = VdfNode::block("controller_mappings");
    root.add_scalar("version", "3");
    root.add_scalar("revision", "1");
    root.add_scalar("title", "Desktop Configuration");
    root.add_scalar("description", "DeskMouse 内置最小桌面基线");
    root.add_scalar("controller_type", "controller_neptune");
    root.add_scalar("major_revision", "0");
    root.add_scalar("minor_revision", "0");
    root.add_scalar("Timestamp", "0");

    {
        let actions = root.add_block("actions");
        let default_action = actions.add_block("Default");
        default_action.add_scalar("title", "Desktop");
        default_action.add_scalar("legacy_set", "1");
        let gamepad_action = actions.add_block("Preset_1000001");
        gamepad_action.add_scalar("title", "Gamepad");
        gamepad_action.add_scalar("legacy_set", "1");
    }

    root.add_block("action_layers");

    // Default（Desktop）动作集使用的 group：0/1/7/26/14。
    root.add(create_four_buttons_group(
        "0",
        "key_press RETURN",
        "key_press ESCAPE",
        "controller_action SHOW_KEYBOARD",
        "key_press SPACE",
    ));
    root.add(create_dpad_group(
        "1",
        "key_press UP_ARROW",
        "key_press DOWN_ARROW",
        "key_press LEFT_ARROW",
        "key_press RIGHT_ARROW",
    ));
    root.add(create_switches_group(
        "7",
        &[
            ("button_escape", "key_press ESCAPE"),
            ("button_menu", "key_press TAB"),
            ("left_bumper", "key_press LEFT_CONTROL"),
            ("right_bumper", "key_press LEFT_ALT"),
            ("button_back_right", "key_press PAGE_DOWN"),
            ("button_back_left", "key_press LEFT_WINDOWS"),
            ("button_back_left_upper", "key_press LEFT_SHIFT"),
            ("button_back_right_upper", "key_press PAGE_UP"),
        ],
    ));
    root.add(create_scroll_wheel_group("26"));
    root.add(create_mouse_group("14"));

    // Gamepad 动作集使用的 group，生成模板时必须原样保留。
    root.add(create_four_buttons_group(
        "17",
        "xinput_button A",
        "xinput_button B",
        "xinput_button X",
        "xinput_button Y",
    ));
    root.add(create_dpad_group(
        "24",
        "xinput_button DPAD_UP",
        "xinput_button DPAD_DOWN",
        "xinput_button DPAD_LEFT",
        "xinput_button DPAD_RIGHT",
    ));
    root.add(create_switches_group(
        "16",
        &[
            ("button_escape", "xinput_button start"),
            ("button_menu", "xinput_button select"),
            ("left_bumper", "xinput_button shoulder_left"),
            ("right_bumper", "xinput_button shoulder_right"),
        ],
    ));
    root.add(create_mouse_group("18"));
    root.add(create_mouse_group("19"));

    root.add(create_preset(
        "0",
        "Default",
        &[
            ("7", "switch active"),
            ("0", "button_diamond active"),
            ("26", "left_trackpad active"),
            ("14", "right_trackpad active"),
            ("1", "dpad active"),
        ],
    ));
    root.add(create_preset(
        "1",
        "Preset_1000001",
        &[
            ("16", "switch active"),
            ("17", "button_diamond active"),
            ("24", "dpad active"),
            ("18", "left_trackpad active"),
            ("19", "right_trackpad active"),
        ],
    ));

    let settings = root.add_block("settings");
    settings.add_scalar("left_trackpad_mode", "0");
    settings.add_scalar("right_trackpad_mode", "0");

    root
}

fn create_preset(id: &str, name: &str, sources: &[(&str, &str)]) -> VdfNode {
    let mut preset = VdfNode::block("preset");
    preset.add_scalar("id", id);
    preset.add_scalar("name", name);
    let bindings = preset.add_block("group_source_bindings");
    for &(group_id, binding) in sources {
        bindings.add_scalar(group_id, binding);
    }
    preset
}

fn create_four_buttons_group(
    id: &str,
    binding_a: &str,
    binding_b: &str,
    binding_x: &str,
    binding_y: &str,
) -> VdfNode {
    let mut group = new_group(id, "four_buttons");
    let inputs = group.add_block("inputs");
    inputs.add(create_full_press_input("button_a", binding_a));
    inputs.add(create_full_press_input("button_b", binding_b));
    inputs.add(create_full_press_input("button_x", binding_x));
    inputs.add(create_full_press_input("button_y", binding_y));
    group
}

fn create_dpad_group(id: &str, up: &str, down: &str, left: &str, right: &str) -> VdfNode {
    let mut group = new_group(id, "dpad");
    {
        let inputs = group.add_block("inputs");
        inputs.add(create_full_press_input("dpad_north", up));
        inputs.add(create_full_press_input("dpad_south", down));
        inputs.add(create_full_press_input("dpad_east", right));
        inputs.add(create_full_press_input("dpad_west", left));
    }
    group.add_block("settings").add_scalar("requires_click", "0");
    group
}

fn create_switches_group(id: &str, entries: &[(&str, &str)]) -> VdfNode {
    let mut group = new_group(id, "switches");
    let inputs = group.add_block("inputs");
    for &(input, binding) in entries {
        inputs.add(create_full_press_input(input, binding));
    }
    group
}

fn create_scroll_wheel_group(id: &str) -> VdfNode {
    let mut group = new_group(id, "scrollwheel");
    {
        let inputs = group.add_block("inputs");
        inputs.add(create_activator_input(
            "scroll_clockwise",
            "Full_Press",
            "mouse_wheel SCROLL_DOWN",
        ));
        inputs.add(create_activator_input(
            "scroll_counterclockwise",
            "Full_Press",
            "mouse_wheel SCROLL_UP",
        ));
        inputs.add(create_activator_input(
            "click",
            "Soft_Press",
            "mouse_button MIDDLE",
        ));
    }
    group.add_block("settings").add_scalar("scroll_angle", "160");
    group
}

fn create_mouse_group(id: &str) -> VdfNode {
    let mut group = new_group(id, "absolute_mouse");
    let inputs = group.add_block("inputs");
    inputs.add(create_activator_input(
        "click",
        "Soft_Press",
        "mouse_button LEFT",
    ));
    group
}

fn new_group(id: &str, mode: &str) -> VdfNode {
    let mut group = VdfNode::block("group");
    group.add_scalar("id", id);
    group.add_scalar("mode", mode);
    group.add_scalar("name", "");
    group.add_scalar("description", "");
    group
}

fn create_full_press_input(input_name: &str, binding: &str) -> VdfNode {
    create_activator_input(input_name, "Full_Press", binding)
}

pub(crate) fn create_activator_input(
    input_name: &str,
    activator_name: &str,
    binding: &str,
) -> VdfNode {
    let mut input = VdfNode::block(input_name);
    {
        let activators = input.add_block("activators");
        let activator = activators.add_block(activator_name);
        activator
            .add_block("bindings")
            .add_scalar("binding", binding);
    }
    input.add_block("disabled_activators");
    input
}

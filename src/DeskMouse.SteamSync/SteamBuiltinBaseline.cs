namespace DeskMouse.SteamSync;

/// <summary>
/// 找不到本机 Steam 的 controller_base\desktop_neptune.vdf 时使用的内置最小合法基线。
/// 用 AST 直接构造，结构固定，不依赖外部文件；包含 Default 与 Gamepad 两个预设、全部待改输入口与两只触摸板。
/// </summary>
internal static class SteamBuiltinBaseline
{
    public const string SourceLabel = "内置最小合法基线";

    public static VdfNode Create()
    {
        var root = new VdfNode("controller_mappings");
        root.Add("version", "3");
        root.Add("revision", "1");
        root.Add("title", "Desktop Configuration");
        root.Add("description", "DeskMouse 内置最小桌面基线");
        root.Add("controller_type", "controller_neptune");
        root.Add("major_revision", "0");
        root.Add("minor_revision", "0");
        root.Add("Timestamp", "0");

        var actions = root.AddBlock("actions");
        var defaultAction = actions.AddBlock("Default");
        defaultAction.Add("title", "Desktop");
        defaultAction.Add("legacy_set", "1");
        var gamepadAction = actions.AddBlock("Preset_1000001");
        gamepadAction.Add("title", "Gamepad");
        gamepadAction.Add("legacy_set", "1");

        root.AddBlock("action_layers");

        // Default（Desktop）动作集使用的 group：0/1/7/26/14。
        root.Add(CreateFourButtonsGroup("0", "key_press RETURN", "key_press ESCAPE",
            "controller_action SHOW_KEYBOARD", "key_press SPACE"));
        root.Add(CreateDpadGroup("1", "key_press UP_ARROW", "key_press DOWN_ARROW",
            "key_press LEFT_ARROW", "key_press RIGHT_ARROW"));
        root.Add(CreateSwitchesGroup("7",
            ("button_escape", "key_press ESCAPE"),
            ("button_menu", "key_press TAB"),
            ("left_bumper", "key_press LEFT_CONTROL"),
            ("right_bumper", "key_press LEFT_ALT"),
            ("button_back_right", "key_press PAGE_DOWN"),
            ("button_back_left", "key_press LEFT_WINDOWS"),
            ("button_back_left_upper", "key_press LEFT_SHIFT"),
            ("button_back_right_upper", "key_press PAGE_UP")));
        root.Add(CreateScrollWheelGroup("26"));
        root.Add(CreateMouseGroup("14"));

        // Gamepad 动作集使用的 group，生成模板时必须原样保留。
        root.Add(CreateFourButtonsGroup("17", "xinput_button A", "xinput_button B",
            "xinput_button X", "xinput_button Y"));
        root.Add(CreateDpadGroup("24", "xinput_button DPAD_UP", "xinput_button DPAD_DOWN",
            "xinput_button DPAD_LEFT", "xinput_button DPAD_RIGHT"));
        root.Add(CreateSwitchesGroup("16",
            ("button_escape", "xinput_button start"),
            ("button_menu", "xinput_button select"),
            ("left_bumper", "xinput_button shoulder_left"),
            ("right_bumper", "xinput_button shoulder_right")));
        root.Add(CreateMouseGroup("18"));
        root.Add(CreateMouseGroup("19"));

        root.Add(CreatePreset("0", "Default", new[]
        {
            ("7", "switch active"),
            ("0", "button_diamond active"),
            ("26", "left_trackpad active"),
            ("14", "right_trackpad active"),
            ("1", "dpad active")
        }));
        root.Add(CreatePreset("1", "Preset_1000001", new[]
        {
            ("16", "switch active"),
            ("17", "button_diamond active"),
            ("24", "dpad active"),
            ("18", "left_trackpad active"),
            ("19", "right_trackpad active")
        }));

        var settings = root.AddBlock("settings");
        settings.Add("left_trackpad_mode", "0");
        settings.Add("right_trackpad_mode", "0");
        return root;
    }

    private static VdfNode CreatePreset(string id, string name, (string GroupId, string Binding)[] sources)
    {
        var preset = new VdfNode("preset");
        preset.Add("id", id);
        preset.Add("name", name);
        var bindings = preset.AddBlock("group_source_bindings");
        foreach (var (groupId, binding) in sources)
        {
            bindings.Add(groupId, binding);
        }

        return preset;
    }

    private static VdfNode CreateFourButtonsGroup(
        string id, string bindingA, string bindingB, string bindingX, string bindingY)
    {
        var group = NewGroup(id, "four_buttons");
        var inputs = group.AddBlock("inputs");
        inputs.Add(CreateFullPressInput("button_a", bindingA));
        inputs.Add(CreateFullPressInput("button_b", bindingB));
        inputs.Add(CreateFullPressInput("button_x", bindingX));
        inputs.Add(CreateFullPressInput("button_y", bindingY));
        return group;
    }

    private static VdfNode CreateDpadGroup(
        string id, string up, string down, string left, string right)
    {
        var group = NewGroup(id, "dpad");
        var inputs = group.AddBlock("inputs");
        inputs.Add(CreateFullPressInput("dpad_north", up));
        inputs.Add(CreateFullPressInput("dpad_south", down));
        inputs.Add(CreateFullPressInput("dpad_east", right));
        inputs.Add(CreateFullPressInput("dpad_west", left));
        group.AddBlock("settings").Add("requires_click", "0");
        return group;
    }

    private static VdfNode CreateSwitchesGroup(string id, params (string Input, string Binding)[] entries)
    {
        var group = NewGroup(id, "switches");
        var inputs = group.AddBlock("inputs");
        foreach (var (input, binding) in entries)
        {
            inputs.Add(CreateFullPressInput(input, binding));
        }

        return group;
    }

    private static VdfNode CreateScrollWheelGroup(string id)
    {
        var group = NewGroup(id, "scrollwheel");
        var inputs = group.AddBlock("inputs");
        inputs.Add(CreateActivatorInput("scroll_clockwise", "Full_Press", "mouse_wheel SCROLL_DOWN"));
        inputs.Add(CreateActivatorInput("scroll_counterclockwise", "Full_Press", "mouse_wheel SCROLL_UP"));
        inputs.Add(CreateActivatorInput("click", "Soft_Press", "mouse_button MIDDLE"));
        group.AddBlock("settings").Add("scroll_angle", "160");
        return group;
    }

    private static VdfNode CreateMouseGroup(string id)
    {
        var group = NewGroup(id, "absolute_mouse");
        var inputs = group.AddBlock("inputs");
        inputs.Add(CreateActivatorInput("click", "Soft_Press", "mouse_button LEFT"));
        return group;
    }

    private static VdfNode NewGroup(string id, string mode)
    {
        var group = new VdfNode("group");
        group.Add("id", id);
        group.Add("mode", mode);
        group.Add("name", "");
        group.Add("description", "");
        return group;
    }

    private static VdfNode CreateFullPressInput(string inputName, string binding) =>
        CreateActivatorInput(inputName, "Full_Press", binding);

    private static VdfNode CreateActivatorInput(string inputName, string activatorName, string binding)
    {
        var input = new VdfNode(inputName);
        var activators = input.AddBlock("activators");
        var activator = activators.AddBlock(activatorName);
        activator.AddBlock("bindings").Add("binding", binding);
        input.AddBlock("disabled_activators");
        return input;
    }
}

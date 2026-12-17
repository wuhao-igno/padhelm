using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Companion;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;
using DeskMouse.Core.Runtime;

namespace DeskMouse.Tests;

/// <summary>
/// DeskMouse.Core 离线自检：不依赖手柄硬件、SDL3.dll 或运行中的 Steam。
/// 覆盖默认键位、InputMapper 触控板/按键状态机、Win32 扩展键标志、SteamWatcher 6 秒去抖、
/// ConfigStore 原子保存与坏文件恢复、ConfigWatcher 防抖、AutoStart、RuntimeStatus 与引擎整合。
/// </summary>
internal static class Program
{
    private static int _passedGroups;
    private static int _assertions;
    private static readonly List<string> Failures = new();
    private static string TempRoot = string.Empty;

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        TempRoot = Path.Combine(Path.GetTempPath(), "DeskMouse.Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempRoot);

        try
        {
            Run("默认配置数值与一期键位", TestDefaults);
            Run("动作绑定文本与 JSON 往返", TestActionBinding);
            Run("键名目录与合法性校验", TestKeyCatalog);
            Run("右触控板：首次防跳、亚像素累积、死区、抬手重置", TestRightTouchpad);
            Run("左触控板：垂直/水平滚动、累积与反转", TestLeftTouchpadScroll);
            Run("按键边沿、长按保持与 R1 拖拽", TestButtonEdgesAndHold);
            Run("全部默认键位端到端映射", TestDefaultBindingsMapping);
            Run("配置切换与断连释放全部按键", TestResetAndConfigSwitch);
            Run("Win32 扩展键标志与 MapVirtualKeyW 扫描码", TestWin32ExtendedFlags);
            Run("触控板触觉：右板滑行/左板滚轮、节流与开关", TestTrackpadHaptics);
            Run("Triton 触觉报文打包与字节序", TestTritonHapticPackets);
            Run("SteamWatcher：立即礼让与 6 秒退出去抖", TestSteamWatcher);
            Run("SteamWatcher：Manual 模式", TestSteamManualMode);
            Run("SteamWatcher：OffOnlyInGame 与 400ms 退出游戏去抖", TestSteamWatcherOffOnlyInGame);
            Run("SteamWatcher：RunningAppID 唯一 InGame 信号（Apps 残留不再假阳性）", TestSteamGameRunningSignal);
            Run("SystemAction：ToggleTouchKeyboard 解析/序列化/映射", TestSystemAction);
            Run("LeftPadClickGate：误按门控与 75ms 防抖", TestLeftPadClickGatePure);
            Run("双触摸板按压：默认映射、门控、CLICK_STRONG 触觉与滚轮暂停", TestTrackpadClickIntegration);
            Run("左扳机修饰层：阈值迟滞与切层防卡键", TestLeftTriggerHoldLayer);
            Run("RadialMenuStateMachine：8 扇区/迟滞/SessionId/取消", TestRadialMenuStateMachine);
            Run("RadialMenu 与 LeftTriggerHold 的优先级及主机口子", TestRadialMenuIntegration);
            Run("SDL 白名单、模拟量归一化与 Lizard Mode 恢复安全策略", TestControllerIdentityAndLizardFrames);
            Run("HapticPendingSlots：CLICK_STRONG 优先级与 0x02 报文", TestHapticStrongPriority);
            Run("Schema v3：v1 链式迁移为 v3 并补齐默认绑定", TestV1ToV2Migration);
            Run("Schema v3：v2 配置无损迁移（空白 LT 补齐默认 / 自定义 LT 保留）", TestV2ToV3Migration);
            Run("AudioHapticsConfig：默认序列化、深拷贝与校验", TestAudioHapticsConfig);
            Run("AudioHapticsManager：防双开启动、SC_LIZARD_RESCUE=0 与优雅关闭", TestAudioHapticsManager);
            Run("引擎释放原因：仅暂停/退出且 NoSteam 才恢复 Lizard Mode", TestEngineReleaseReasons);
            Run("输入后端抽象与 RuntimeStatus 诊断字段", TestInputBackendAbstraction);
            Run("HidUsageMap：全枚举覆盖与左右修饰位精准映射", TestHidUsageMap);
            Run("KeyboardStateTracker：修饰位、6KRO 与 ReleaseAll", TestKeyboardStateTracker);
            Run("VhfProtocol：GUID/IOCTL/9字节键盘帧与8字节鼠标帧", TestVhfProtocol);
            Run("CompositeInputInjector：VHF 路由、防跨后端断链降级与热恢复", TestCompositeInputInjector);
            Run("ConfigStore：首次默认、原子保存、读回", TestConfigStoreSave);
            Run("ConfigStore：坏 JSON 自动备份并回退默认", TestConfigStoreCorruptRecovery);
            Run("ConfigStore / ConfigValidator：非法键名拒绝", TestConfigValidationRejects);
            Run("ConfigWatcher：防抖热重载", TestConfigWatcherDebounce);
            Run("AutoStartManager：Run 键值格式与开关", TestAutoStart);
            Run("RuntimeStatusStore：JSON 字段与原子读写", TestRuntimeStatusStore);
            Run("DeskMouseEngine：离线集成（礼让/暂停/休眠/热重载/退出）", TestEngineIntegration);
        }
        finally
        {
            try
            {
                Directory.Delete(TempRoot, recursive: true);
            }
            catch (Exception)
            {
                // 清理失败不影响测试结论。
            }
        }

        Console.WriteLine();
        Console.WriteLine($"通过 {_passedGroups} 项，失败 {Failures.Count} 项；共执行 {_assertions} 条断言。");
        foreach (var failure in Failures)
        {
            Console.WriteLine("失败：" + failure);
        }

        return Failures.Count == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------
    // 断言与执行辅助
    // ------------------------------------------------------------------

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passedGroups++;
            Console.WriteLine($"[通过] {name}");
        }
        catch (Exception ex)
        {
            Failures.Add($"{name}：{ex.Message}");
            Console.WriteLine($"[失败] {name}：{ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        _assertions++;
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        _assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message}：期望 {Format(expected)}，实际 {Format(actual)}");
        }
    }

    private static void Near(double expected, double actual, double tolerance, string message)
    {
        _assertions++;
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
        {
            throw new InvalidOperationException($"{message}：期望约 {expected}，实际 {actual}");
        }
    }

    private static void AssertThrows<TException>(Action action, string message) where TException : Exception
    {
        _assertions++;
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{message}：抛出了 {ex.GetType().Name} 而不是 {typeof(TException).Name}");
        }

        throw new InvalidOperationException(message + "：没有抛出异常");
    }

    private static string Format(object? value)
    {
        return value switch
        {
            null => "null",
            string s => "“" + s + "”",
            _ => value.ToString() ?? string.Empty,
        };
    }

    private static void WaitUntil(Func<bool> condition, string message, int timeoutMs = 4000)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs / 1000.0 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (condition())
            {
                _assertions++;
                return;
            }

            Thread.Sleep(10);
        }

        Assert(condition(), message);
    }

    private static string NewTempDirectory(string label)
    {
        var directory = Path.Combine(TempRoot, label + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    // ------------------------------------------------------------------
    // 测试用状态构造
    // ------------------------------------------------------------------

    private static ControllerState Connected(
        ControllerButton buttons = ControllerButton.None,
        TouchpadState left = default,
        TouchpadState right = default,
        string name = "Steam Controller")
    {
        return new ControllerState(true, name, buttons, left, right);
    }

    private static TouchpadState Pad(double x, double y, bool down = true, double pressure = 0.5)
    {
        return new TouchpadState(down, x, y, pressure);
    }

    // ------------------------------------------------------------------
    // 1. 默认配置
    // ------------------------------------------------------------------

    private static void TestDefaults()
    {
        var config = DefaultConfig.Create();

        Equal(3, config.SchemaVersion, "默认 schemaVersion 应为 3");
        Equal(false, config.AutoStart, "默认不设开机自启");
        Equal(SteamCoexistenceMode.OffWhileSteam, config.SteamCoexistenceMode, "默认共存模式应为 OffWhileSteam");
        Near(1200.0, config.MouseSensitivity, 0.0, "默认鼠标灵敏度 1200");
        Near(0.0005, config.MouseDeadzone, 0.0, "默认死区 0.0005");
        Near(32.0, config.ScrollSensitivity, 0.0, "默认滚轮灵敏度 32");
        Equal(false, config.InvertVerticalScroll, "默认不反转垂直滚动");
        Equal(false, config.InvertHorizontalScroll, "默认不反转水平滚动");
        Equal(true, config.TrackpadHapticsEnabled, "默认开启触控板震动反馈");
        Equal(TrackpadHapticStrength.Medium, config.TrackpadHapticsStrength, "默认触觉强度应为 Medium");
        Equal(12, config.Bindings.Count, "默认键位共 12 条（基础 10 条 + 右触摸板按压 1 条 + View 触摸键盘 1 条）");
        Assert(!config.Bindings.ContainsKey("LeftTrackpadClick"), "左触摸板按压默认不绑定（专注纯净 2D 滚轮）");

        // 旧版 v1.0.0 的 config.json 没有触觉字段：反序列化必须自动取 true / Medium（而不是 false / Low）。
        var legacyJson = ConfigJson.SerializeConfig(config)
            .Split('\n')
            .Where(line => !line.Contains("\"trackpadHapticsEnabled\"", StringComparison.Ordinal)
                           && !line.Contains("\"trackpadHapticsStrength\"", StringComparison.Ordinal))
            .Aggregate(new StringBuilder(), (builder, line) => builder.Append(line).Append('\n'))
            .ToString();
        Assert(!legacyJson.Contains("trackpadHaptics", StringComparison.Ordinal), "模拟的旧配置 JSON 中不应有触觉字段");
        var legacy = ConfigJson.DeserializeConfig(legacyJson);
        Assert(legacy is not null, "缺少触觉字段的旧 config.json 应能正常反序列化");
        Equal(true, legacy!.TrackpadHapticsEnabled, "旧配置缺 trackpadHapticsEnabled 时取默认 true");
        Equal(TrackpadHapticStrength.Medium, legacy.TrackpadHapticsStrength, "旧配置缺 trackpadHapticsStrength 时取默认 Medium");
        Equal(0, ConfigValidator.Validate(legacy).Count, "旧配置补默认后应通过校验");

        // R1 / L1 / Y：鼠标三键。
        Equal(ActionBinding.Mouse(MouseButtonKind.Left), config.Bindings["RightShoulder"], "R1（RightShoulder）→ 鼠标左键");
        Equal(ActionBinding.Mouse(MouseButtonKind.Right), config.Bindings["LeftShoulder"], "L1（LeftShoulder）→ 鼠标右键");
        Equal(ActionBinding.Mouse(MouseButtonKind.Middle), config.Bindings["North"], "Y（North）→ 鼠标中键");

        // A / B / X：键盘。
        Equal(ActionBinding.Key(VirtualKeyCode.Return), config.Bindings["South"], "A（South）→ Return");
        Equal(ActionBinding.Key(VirtualKeyCode.Escape), config.Bindings["East"], "B（East）→ Escape");
        Equal(ActionBinding.Key(VirtualKeyCode.RightControl), config.Bindings["West"], "X（West）→ RightControl");
        Equal("RightControl", config.Bindings["West"].Value, "X 的规范键名应为 RightControl");
        Equal((ushort)0xA3, (ushort)VirtualKeyCode.RightControl, "VK_RCONTROL 必须为 0xA3");

        // D-Pad → 方向键。
        Equal(ActionBinding.Key(VirtualKeyCode.Up), config.Bindings["DPadUp"], "DPadUp → Up");
        Equal(ActionBinding.Key(VirtualKeyCode.Down), config.Bindings["DPadDown"], "DPadDown → Down");
        Equal(ActionBinding.Key(VirtualKeyCode.Left), config.Bindings["DPadLeft"], "DPadLeft → Left");
        Equal(ActionBinding.Key(VirtualKeyCode.Right), config.Bindings["DPadRight"], "DPadRight → Right");

        // 枚举必须同时提供 SDL 方位名与常用别名。
        Equal(ControllerButton.South, ControllerButton.A, "A 与 South 同值");
        Equal(ControllerButton.East, ControllerButton.B, "B 与 East 同值");
        Equal(ControllerButton.West, ControllerButton.X, "X 与 West 同值");
        Equal(ControllerButton.North, ControllerButton.Y, "Y 与 North 同值");
        Equal(ControllerButton.LeftShoulder, ControllerButton.L1, "L1 与 LeftShoulder 同值");
        Equal(ControllerButton.RightShoulder, ControllerButton.R1, "R1 与 RightShoulder 同值");
        Equal(ControllerButton.LeftTriggerClick, ControllerButton.L2Click, "L2Click 与 LeftTriggerClick 同值");
        Equal(ControllerButton.RightTriggerClick, ControllerButton.R2Click, "R2Click 与 RightTriggerClick 同值");

        // 枚举覆盖需求里点名的全部按键。
        foreach (var name in new[]
                 {
                     "A", "B", "X", "Y", "L1", "R1", "L2Click", "R2Click", "DPadUp", "DPadDown", "DPadLeft",
                     "DPadRight", "L4", "L5", "R4", "R5", "View", "Menu", "Steam",
                 })
        {
            Assert(Enum.TryParse<ControllerButton>(name, ignoreCase: false, out _), "ControllerButton 应包含 " + name);
        }

        Equal(0, ConfigValidator.Validate(config).Count, "默认配置应通过语义校验");
        Equal(21, ControllerButtonCatalog.CanonicalNames.Count, "21 个规范手柄按键（新增双触摸板按压）");

        // v1.2.0 新增的双触摸板按压位值与 SDL 按键号约定。
        Equal((ControllerButton)(1u << 19), ControllerButton.LeftTrackpadClick, "LeftTrackpadClick = 1u << 19");
        Equal((ControllerButton)(1u << 20), ControllerButton.RightTrackpadClick, "RightTrackpadClick = 1u << 20");
        Equal("LeftTrackpadClick", ControllerButtonCatalog.GetCanonicalName(ControllerButton.LeftTrackpadClick), "左板按压规范名");
        Equal("RightTrackpadClick", ControllerButtonCatalog.GetCanonicalName(ControllerButton.RightTrackpadClick), "右板按压规范名");
        Assert(ControllerButtonCatalog.TryParseName("LeftTrackpadClick", out var leftClickButton)
               && leftClickButton == ControllerButton.LeftTrackpadClick, "目录应能解析 LeftTrackpadClick");
        Assert(ControllerButtonCatalog.TryParseName("RightTrackpadClick", out var rightClickButton)
               && rightClickButton == ControllerButton.RightTrackpadClick, "目录应能解析 RightTrackpadClick");
        Equal(ActionBinding.Mouse(MouseButtonKind.Left), config.Bindings["RightTrackpadClick"], "右板按压默认 → 鼠标左键");
        Assert(!config.Bindings.ContainsKey("LeftTrackpadClick"), "左板按压默认未绑定（不写入 LeftTrackpadClick）");
        Equal(ActionBinding.System(SystemActionType.ToggleTouchKeyboard), config.Bindings["View"], "View（双框视图键）默认 → ToggleTouchKeyboard");

        // v1.4.0 LeftTriggerHold 默认启用并预设 LT+B=Backspace、LT+A=Space；右扳机轮盘仍默认关闭。
        Equal(true, config.LeftTriggerHold.Enabled, "LeftTriggerHold 默认启用");
        Near(0.65, config.LeftTriggerHold.EnterThreshold, 0.0, "LeftTriggerHold.EnterThreshold 默认 0.65");
        Near(0.45, config.LeftTriggerHold.ExitThreshold, 0.0, "LeftTriggerHold.ExitThreshold 默认 0.45");
        Equal(true, config.LeftTriggerHold.FallthroughToBase, "LeftTriggerHold.FallthroughToBase 默认 true");
        Equal(2, config.LeftTriggerHold.Bindings.Count, "LeftTriggerHold.Bindings 默认包含 2 条预设");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), config.LeftTriggerHold.Bindings["East"], "默认 LT + B (East) → Key: Backspace");
        Equal(ActionBinding.Key(VirtualKeyCode.Space), config.LeftTriggerHold.Bindings["South"], "默认 LT + A (South) → Key: Space");
        Assert(ActionBinding.TryParse("Key: Back", out var backAlias) && backAlias == ActionBinding.Key(VirtualKeyCode.Backspace), "Key: Back 别名解析为 Backspace");
        var ltPreset = DefaultConfig.CreateLeftTriggerHold();
        Assert(!ReferenceEquals(config.LeftTriggerHold, ltPreset), "DefaultConfig.CreateLeftTriggerHold 应返回独立实例");
        Equal(true, ltPreset.Enabled, "CreateLeftTriggerHold 默认启用");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), ltPreset.Bindings["East"], "CreateLeftTriggerHold 包含 East=Backspace");
        Equal(ActionBinding.Key(VirtualKeyCode.Space), ltPreset.Bindings["South"], "CreateLeftTriggerHold 包含 South=Space");
        Equal(false, config.RightTriggerHold.Enabled, "RightTriggerHold 默认关闭");
        Near(0.65, config.RightTriggerHold.EnterThreshold, 0.0, "RightTriggerHold.EnterThreshold 默认 0.65");
        Near(0.45, config.RightTriggerHold.ExitThreshold, 0.0, "RightTriggerHold.ExitThreshold 默认 0.45");
        Near(0.35, config.RightTriggerHold.RadialMenu.InnerDeadzone, 0.0, "RadialMenu.InnerDeadzone 默认 0.35");
        Near(0.05, config.RightTriggerHold.RadialMenu.DeadzoneHysteresis, 0.0, "RadialMenu.DeadzoneHysteresis 默认 0.05");
        Near(6.0, config.RightTriggerHold.RadialMenu.AngularHysteresisDegrees, 0.0, "RadialMenu.AngularHysteresisDegrees 默认 6.0");
        Near(0.0, config.RightTriggerHold.RadialMenu.RotationOffsetDegrees, 0.0, "RadialMenu.RotationOffsetDegrees 默认 0.0");
        Equal(0, config.RightTriggerHold.RadialMenu.Items.Count, "RadialMenu.Items 默认为空预留列表");

        // 旧构造函数（5 个位置参数）必须保持兼容，新模拟量字段默认 0。
        var legacyState = new ControllerState(true, "Steam Controller", ControllerButton.None, default, default);
        Near(0.0, legacyState.LeftTrigger, 0.0, "旧构造的 LeftTrigger 默认 0");
        Near(0.0, legacyState.RightTrigger, 0.0, "旧构造的 RightTrigger 默认 0");
        Near(0.0, legacyState.RightStickX, 0.0, "旧构造的 RightStickX 默认 0");
        Near(0.0, legacyState.RightStickY, 0.0, "旧构造的 RightStickY 默认 0");
        var analogState = new ControllerState(true, "Steam Controller", ControllerButton.None, default, default)
        {
            LeftTrigger = 0.8, RightTrigger = 0.7, RightStickX = -0.5, RightStickY = 0.25,
        };
        Near(0.8, analogState.LeftTrigger, 0.0, "init 属性可设置 LeftTrigger");
        Near(0.7, analogState.RightTrigger, 0.0, "init 属性可设置 RightTrigger");
        Near(-0.5, analogState.RightStickX, 0.0, "init 属性可设置 RightStickX");
        Near(0.25, analogState.RightStickY, 0.0, "init 属性可设置 RightStickY");

        // 每次 Create 都应返回独立实例与独立字典。
        var second = DefaultConfig.Create();
        Assert(!ReferenceEquals(config.Bindings, second.Bindings), "DefaultConfig.Create 每次应返回新的 Bindings 字典");
        config.Bindings["South"] = ActionBinding.Key(VirtualKeyCode.F5);
        Equal(ActionBinding.Key(VirtualKeyCode.Return), second.Bindings["South"], "修改一份默认配置不应污染另一份");
    }

    // ------------------------------------------------------------------
    // 2. 动作绑定文本与 JSON
    // ------------------------------------------------------------------

    private static void TestActionBinding()
    {
        Assert(ActionBinding.TryParse("MouseButton: Left", out var mouseLeft), "应能解析 MouseButton: Left");
        Equal(ActionKind.MouseButton, mouseLeft.Kind, "Kind 应为 MouseButton");
        Assert(mouseLeft.TryGetMouseButton(out var mb) && mb == MouseButtonKind.Left, "应取出 Left");
        Equal("MouseButton: Left", mouseLeft.ToString(), "ToString 规范形式");

        Assert(ActionBinding.TryParse("key: rctrl", out var rctrl), "Key 种类与键名别名应忽略大小写");
        Equal(ActionBinding.Key(VirtualKeyCode.RightControl), rctrl, "rctrl 规范化为 RightControl");
        Equal("RightControl", rctrl.Value, "Value 是规范键名");

        Assert(ActionBinding.TryParse(" Key = Return ", out var ret), "等号与首尾空白应兼容");
        Equal(VirtualKeyCode.Return, ret.TryGetKey(out var retKey) ? retKey : default, "解析出 Return");

        Assert(ActionBinding.TryParse("None", out var none), "应能解析 None");
        Assert(none.IsNone, "None 绑定 IsNone 应为 true");
        Equal(ActionBinding.None, none, "None 等于默认值");
        Equal("None", none.ToString(), "None 的规范文本");

        Assert(!ActionBinding.TryParse("Key: NotARealKey", out _), "不存在的键名必须解析失败");
        Assert(!ActionBinding.TryParse("MouseButton: Back", out _), "不存在的鼠标键必须解析失败");
        Assert(!ActionBinding.TryParse("Wat: Key", out _), "未知动作种类必须解析失败");
        Assert(!ActionBinding.TryParse("Key: 7A", out _), "键名不做十六进制解析");
        Assert(!ActionBinding.TryParse("", out _), "空文本解析失败");
        Assert(!ActionBinding.TryParse("   ", out _), "纯空白解析失败");
        Assert(!ActionBinding.TryParse(null, out _), "null 解析失败");

        // JSON：默认配置序列化后是脚本人可读的 "MouseButton: Left" 风格。
        var json = ConfigJson.SerializeConfig(DefaultConfig.Create());
        Assert(json.Contains("\"RightShoulder\": \"MouseButton: Left\"", StringComparison.Ordinal), "JSON 中 R1 应为可读字符串");
        Assert(json.Contains("\"West\": \"Key: RightControl\"", StringComparison.Ordinal), "JSON 中 X → RightControl 可读");
        Assert(json.Contains("\"schemaVersion\": 3", StringComparison.Ordinal), "JSON 属性名为 camelCase");
        Assert(json.Contains("\"steamCoexistenceMode\": \"OffWhileSteam\"", StringComparison.Ordinal), "枚举序列化为字符串");

        var roundTrip = ConfigJson.DeserializeConfig(json);
        Assert(roundTrip is not null, "默认配置 JSON 应能反序列化");
        Equal(ActionBinding.Key(VirtualKeyCode.RightControl), roundTrip!.Bindings["West"], "JSON 往返后绑定一致");

        // 兼容对象写法：{"key":"Return"} 和 {"kind":"MouseButton","value":"Middle"}。
        var objectJson = """
                         {
                           "schemaVersion": 1,
                           "bindings": {
                             "South": { "key": "Return" },
                             "West": { "kind": "MouseButton", "value": "Middle" },
                             "East": "None"
                           }
                         }
                         """;
        var obj = ConfigJson.DeserializeConfig(objectJson);
        Assert(obj is not null, "对象形式的动作绑定应能解析");
        Equal(ActionBinding.Key(VirtualKeyCode.Return), obj!.Bindings["South"], "对象写法 key: Return");
        Equal(ActionBinding.Mouse(MouseButtonKind.Middle), obj.Bindings["West"], "对象写法 kind/value");
        Assert(obj.Bindings["East"].IsNone, "East: None 解析为未绑定");

        AssertThrows<JsonException>(() => ConfigJson.DeserializeConfig("""
                                                                    {"schemaVersion":1,"bindings":{"South":"Key: NoSuchKey"}}
                                                                    """), "非法键名的 JSON 应抛出 JsonException 供 ConfigStore 捕获");
    }

    // ------------------------------------------------------------------
    // 3. 键名目录与校验辅助
    // ------------------------------------------------------------------

    private static void TestKeyCatalog()
    {
        foreach (var name in new[]
                 {
                     "Return", "Escape", "RightControl", "Up", "Down", "Left", "Right", "Backspace", "Tab", "Space",
                     "VolumeUp", "VolumeDown", "MediaPlayPause",
                 })
        {
            Assert(ConfigStore.IsValidKeyName(name), "规范键名应合法：" + name);
        }

        Assert(ConfigStore.IsValidKeyName("rctrl"), "别名 rctrl 应合法");
        Assert(ConfigStore.TryNormalizeKeyName("rctrl", out var canonical) && canonical == "RightControl", "rctrl 应规范化为 RightControl");
        Assert(ConfigStore.TryNormalizeKeyName("esc", out canonical) && canonical == "Escape", "esc 应规范化为 Escape");
        Assert(!ConfigStore.IsValidKeyName("NotARealKey"), "不存在的键名必须判为非法");
        Assert(!ConfigStore.IsValidKeyName(""), "空键名非法");
        Assert(!ConfigStore.IsValidKeyName(null), "null 键名非法");
        Assert(!ConfigStore.IsValidKeyName("Ctrl+Q"), "组合键字符串非法");

        Assert(ConfigStore.IsValidActionName("Key"), "动作名 Key 合法");
        Assert(ConfigStore.IsValidActionName("mousebutton"), "动作名大小写不敏感");
        Assert(ConfigStore.IsValidActionName("None"), "动作名 None 合法");
        Assert(!ConfigStore.IsValidActionName("NotAnAction"), "未知动作名非法");
        Assert(ConfigStore.IsValidActionBinding("Key: Return"), "完整绑定文本合法");
        Assert(ConfigStore.IsValidActionBinding("MouseButton: Middle"), "鼠标绑定文本合法");
        Assert(ConfigStore.IsValidActionBinding("None"), "None 绑定文本合法");
        Assert(!ConfigStore.IsValidActionBinding("Key: NotAKey"), "非法键名的动作文本必须被拒绝");
        Assert(!ConfigStore.IsValidActionBinding("MouseButton: Back"), "非法鼠标键被拒绝");

        Assert(ConfigStore.ValidKeyNames.Contains("RightControl"), "UI/CLI 可枚举合法键名");
        Assert(ConfigStore.ValidActionNames.Contains("MouseButton"), "UI/CLI 可枚举动作名");
        Equal("MediaPlayPause", KeyNameCatalog.GetCanonicalName(VirtualKeyCode.MediaPlayPause), "媒体键规范名");
        Assert(KeyNameCatalog.IsExtendedKey(VirtualKeyCode.RightControl), "RightControl 是扩展键");
        Assert(!KeyNameCatalog.IsExtendedKey(VirtualKeyCode.LeftControl), "LeftControl 不是扩展键");
        Assert(KeyNameCatalog.TryGetKey("Up", out var upKey) && upKey == VirtualKeyCode.Up, "Up 键可查");
        Assert(ControllerButtonCatalog.TryParseName("R1", out var r1) && r1 == ControllerButton.RightShoulder, "R1 别名解析");
        Assert(ControllerButtonCatalog.GetCanonicalName(r1) == "RightShoulder", "R1 规范名为 RightShoulder");
        Assert(ControllerButtonCatalog.TryParseName("rightshoulder", out var rs) && rs == ControllerButton.RightShoulder, "规范名忽略大小写");
        Assert(!ControllerButtonCatalog.TryParseName("NotAButton", out _), "未知手柄按键名解析失败");
    }

    // ------------------------------------------------------------------
    // 4. 右触控板
    // ------------------------------------------------------------------

    private static void TestRightTouchpad()
    {
        // 灵敏度 100，死区 0：所有位置取二进制精确值（1/64 的整数倍），避免浮点截断误差影响断言。
        var config = DefaultConfig.Create();
        config.MouseSensitivity = 100.0;
        config.MouseDeadzone = 0.0;

        var mapper = new InputMapper(config);
        var injector = new RecordingInjector();

        // 首次按下 + 同位置重复采样：只记基准，不产生位移。
        mapper.Process(Connected(right: Pad(0.5, 0.5)), injector);
        Equal(0, injector.Moves.Count, "右触控板首次 Down(false→true) 必须只记录基准，不应跳动");
        mapper.Process(Connected(right: Pad(0.5, 0.5)), injector);
        Equal(0, injector.Moves.Count, "停在基准点不应产生位移");

        // 0.0625 * 100 = 6.25 → 发 6px，剩 0.25 亚像素。
        mapper.Process(Connected(right: Pad(0.5625, 0.5)), injector);
        Equal(1, injector.Moves.Count, "第一次移动应发一个整数偏移");
        Equal((6, 0), injector.Moves[0], "6.25px 截断为 6px，余 0.25 留存");

        // 之后每次移动 1/64=0.015625 → 1.5625px。验证小数累积：0.25→0.8125(发1)→0.375(发2)→0.9375(发1)→...
        mapper.Process(Connected(right: Pad(0.578125, 0.5)), injector);
        Equal((1, 0), injector.Moves[^1], "0.25+1.5625=1.8125 → 发 1px，剩 0.8125");
        Equal(2, injector.Moves.Count, "第二次移动应累积出 1px");

        mapper.Process(Connected(right: Pad(0.59375, 0.5)), injector);
        Equal((2, 0), injector.Moves[^1], "0.8125+1.5625=2.375 → 发 2px，剩 0.375");
        Equal(3, injector.Moves.Count, "第三次移动");

        mapper.Process(Connected(right: Pad(0.609375, 0.5)), injector);
        Equal((1, 0), injector.Moves[^1], "0.375+1.5625=1.9375 → 发 1px，剩 0.9375");
        Equal(4, injector.Moves.Count, "第四次移动");

        // 垂直方向同样乘灵敏度：0.125 * 100 = 12.5 → 发 12px，剩 0.5。
        mapper.Process(Connected(right: Pad(0.609375, 0.625)), injector);
        Equal((0, 12), injector.Moves[^1], "垂直 12.5px 截断为 12px");
        Equal(5, injector.Moves.Count, "垂直移动应只产生一条 MoveMouse");

        // 抬手：重置状态（包括遗留的 0.9375 亚像素）。
        mapper.Process(Connected(right: Pad(0.609375, 0.625, down: false)), injector);
        Equal(5, injector.Moves.Count, "抬手本身不应产生移动");

        // 新的一次触摸（位置与上次完全不同）：重新记基准，不跳。
        mapper.Process(Connected(right: Pad(0.1, 0.1)), injector);
        Equal(5, injector.Moves.Count, "抬手后再次触摸必须重新记录基准，不得从旧位置跳变");

        // 0.015625 * 100 = 1.5625 → 若上次抬手没清掉 0.9375 的余数，这里会发 2px；实际应只发 1px。
        mapper.Process(Connected(right: Pad(0.115625, 0.1)), injector);
        Equal(6, injector.Moves.Count, "新触摸的第一段实际位移应产生一次整数移动");
        Equal((1, 0), injector.Moves[^1], "抬手应清零亚像素余数：1.5625 → 只发 1px");

        // 死区：低于阈值的移动忽略且不推进基准，缓慢移动累积到超过阈值后仍能生效。
        var dzConfig = DefaultConfig.Create();
        dzConfig.MouseSensitivity = 100.0;
        dzConfig.MouseDeadzone = 0.01;
        var dzMapper = new InputMapper(dzConfig);
        var dzInjector = new RecordingInjector();
        dzMapper.Process(Connected(right: Pad(0.5, 0.5)), dzInjector);
        dzMapper.Process(Connected(right: Pad(0.5078125, 0.5)), dzInjector); // 1/128 = 0.0078125 < 0.01
        Equal(0, dzInjector.Moves.Count, "低于死区的抖动应被忽略");
        dzMapper.Process(Connected(right: Pad(0.515625, 0.5)), dzInjector); // 从基准算 0.015625*100=1.5625
        Equal(1, dzInjector.Moves.Count, "基准未被抖动推进，累计超过死区后应正常移动");
        Equal((1, 0), dzInjector.Moves[^1], "死区后位移 1.5625px → 1px");

        // 未连接的 state 不应产生状态残留。
        mapper.Process(ControllerState.Disconnected, injector);
        Assert(!mapper.HasActiveState, "断连后映射器不应仍有活动状态");
    }

    // ------------------------------------------------------------------
    // 5. 左触控板 2D 滚轮
    // ------------------------------------------------------------------

    private static void TestLeftTouchpadScroll()
    {
        var config = DefaultConfig.Create();
        config.ScrollSensitivity = 10.0;
        config.MouseDeadzone = 0.0;

        var mapper = new InputMapper(config);
        var injector = new RecordingInjector();

        // 首次按下只记录基准：不滚动。
        mapper.Process(Connected(left: Pad(0.5, 0.5)), injector);
        Equal(0, injector.Wheels.Count, "左触控板首次 Down 不应滚动");
        mapper.Process(Connected(left: Pad(0.5, 0.5)), injector);
        Equal(0, injector.Wheels.Count, "基准点重复采样不应滚动");

        // 手指向下 0.125 → dy*10=1.25 → 垂直 -1 格（Win32 正值 = 向上）。
        mapper.Process(Connected(left: Pad(0.5, 0.625)), injector);
        Equal(1, injector.Wheels.Count, "手指向下移动应触发一次滚轮");
        Equal((-1, 0), injector.Wheels[^1], "默认手指向下 → verticalDelta=-1（向下滚动）");

        // 手指向右 0.25 → 水平 +2.5 → 2 格。
        mapper.Process(Connected(left: Pad(0.75, 0.625)), injector);
        Equal(2, injector.Wheels.Count, "向右移动应触发水平滚动");
        Equal((0, 2), injector.Wheels[^1], "默认手指向右 → horizontalDelta=+2（向右滚动）");

        // 水平小数累积：上一步余 0.5，之后每次 +0.04*10=0.4 格。
        // 0.5+0.4=0.9 不发；+0.4=1.3 发 1（余 0.3）；+0.4=0.7 不发。
        mapper.Process(Connected(left: Pad(0.79, 0.625)), injector);
        Equal(2, injector.Wheels.Count, "0.5+0.4=0.9 格不足一格不应发送");
        mapper.Process(Connected(left: Pad(0.83, 0.625)), injector);
        Equal(3, injector.Wheels.Count, "0.9+0.4=1.3 格应累计触发 1 格");
        Equal((0, 1), injector.Wheels[^1], "水平累积发出 1 格，余 0.3");
        mapper.Process(Connected(left: Pad(0.87, 0.625)), injector);
        Equal(3, injector.Wheels.Count, "0.3+0.4=0.7 格仍不足一格");

        // 垂直小数累积（向下继续）：首次下移留下 -0.25 的余数，之后每次 0.04*10=0.4 格。
        // -0.25-0.4=-0.65 不发；再 -0.4=-1.05 发 -1（余 -0.05）；再 -0.4=-0.45 不发。
        mapper.Process(Connected(left: Pad(0.87, 0.665)), injector);
        Equal(3, injector.Wheels.Count, "垂直 -0.65 不足一格");
        mapper.Process(Connected(left: Pad(0.87, 0.705)), injector);
        Equal(4, injector.Wheels.Count, "垂直累计 -1.05 应触发 -1 格");
        Equal((-1, 0), injector.Wheels[^1], "垂直累积向下发出 -1 格");
        mapper.Process(Connected(left: Pad(0.87, 0.745)), injector);
        Equal(4, injector.Wheels.Count, "垂直累计余 -0.45 不足一格");

        // 抬手后重置基准与余数：新触摸直接从新位置算起，不跳。
        mapper.Process(Connected(left: Pad(0.87, 0.745, down: false)), injector);
        mapper.Process(Connected(left: Pad(0.2, 0.2)), injector);
        Equal(4, injector.Wheels.Count, "抬手后新触摸（位置剧变）不应产生滚动");
        mapper.Process(Connected(left: Pad(0.23125, 0.2)), injector); // 1/32*10=0.3125；若旧水平余数 0.7 还在则会发 1 格
        Equal(4, injector.Wheels.Count, "抬手应清零余数：0.3125 格不足一格（旧 0.7 还在的话会凑到 1.0125）");

        // 反转开关。
        var inverted = DefaultConfig.Create();
        inverted.ScrollSensitivity = 10.0;
        inverted.MouseDeadzone = 0.0;
        inverted.InvertVerticalScroll = true;
        inverted.InvertHorizontalScroll = true;
        var invMapper = new InputMapper(inverted);
        var invInjector = new RecordingInjector();
        invMapper.Process(Connected(left: Pad(0.5, 0.5)), invInjector);
        invMapper.Process(Connected(left: Pad(0.5, 0.625)), invInjector);
        Equal((1, 0), invInjector.Wheels[^1], "InvertVerticalScroll=true 时手指向下 → 向上滚动 +1");
        invMapper.Process(Connected(left: Pad(0.75, 0.625)), invInjector);
        Equal((0, -2), invInjector.Wheels[^1], "InvertHorizontalScroll=true 时手指向右 → 向左滚动 -2");
        Equal(2, invInjector.Wheels.Count, "反转时每次位移只产生一条滚轮事件");

        // 主轴锁定防串扰：明显垂直滑动夹杂轻微横向漂移时不应泄露横向滚轮。
        var domConfig = DefaultConfig.Create();
        domConfig.ScrollSensitivity = 20.0;
        domConfig.MouseDeadzone = 0.0;
        var domMapper = new InputMapper(domConfig);
        var domInjector = new RecordingInjector();
        domMapper.Process(Connected(left: Pad(0.5, 0.5)), domInjector);
        domMapper.Process(Connected(left: Pad(0.55, 0.65)), domInjector); // |dy|=0.15 >= |dx|=0.05 * 1.5
        Equal(1, domInjector.Wheels.Count, "垂直主轴滑动应发出一次滚轮事件");
        Equal((-3, 0), domInjector.Wheels[^1], "垂直主轴滑动时轻微横向漂移应被抑制，horizontal=0");
    }

    // ------------------------------------------------------------------
    // 6. 按键边沿、长按保持与拖拽
    // ------------------------------------------------------------------

    private static void TestButtonEdgesAndHold()
    {
        var config = DefaultConfig.Create();
        var mapper = new InputMapper(config);
        var injector = new RecordingInjector();

        // 按下 R1 → 左键 down。
        mapper.Process(Connected(ControllerButton.RightShoulder), injector);
        Equal(1, injector.MouseEvents.Count, "R1 按下应发一次鼠标左键事件");
        Equal(new RecordingInjector.MouseEvent(MouseButtonKind.Left, true), injector.MouseEvents[0], "R1 → 鼠标左键 down=true");
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "左键应处于按下状态");

        // 长按保持：多帧相同状态不得重复 down。
        mapper.Process(Connected(ControllerButton.RightShoulder), injector);
        mapper.Process(Connected(ControllerButton.RightShoulder), injector);
        mapper.Process(Connected(ControllerButton.RightShoulder), injector);
        Equal(1, injector.MouseEvents.Count, "长按 R1 多帧不应重复发送 down");

        // R1 按住时右触控板移动：左键保持按下，同时发送相对位移（拖拽）。
        mapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.5, 0.5)), injector);
        Equal(0, injector.Moves.Count, "按住 R1 时首次触摸仍然只记录基准");
        mapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.625, 0.5)), injector);
        Equal(1, injector.Moves.Count, "按住 R1 拖动应产生 MoveMouse");
        Equal((150, 0), injector.Moves[^1], "默认灵敏度 1200 * 0.125 = 150px");
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "拖动期间左键必须保持按下");
        Equal(1, injector.MouseEvents.Count, "拖动期间不应额外发送左键事件");

        // 松开 R1 → 左键 up；触控板仍下压但 R1 状态清空。
        mapper.Process(Connected(ControllerButton.None, right: Pad(0.625, 0.5)), injector);
        Equal(2, injector.MouseEvents.Count, "R1 抬起应发一次 up");
        Equal(new RecordingInjector.MouseEvent(MouseButtonKind.Left, false), injector.MouseEvents[1], "R1 → 鼠标左键 up");
        Assert(injector.PressedMouseButtons.Count == 0, "松开后左键不应仍按下");

        // 点击防抖（Click Dampening）：拇指停在右触控板上按 R1，微小抖动 (<18px) 不应变成拖拽；超过阈值后解锁平滑拖拽。
        var dampConfig = DefaultConfig.Create();
        dampConfig.MouseSensitivity = 1000.0;
        dampConfig.MouseDeadzone = 0.0;
        var dampMapper = new InputMapper(dampConfig);
        var dampInjector = new RecordingInjector();
        dampMapper.Process(Connected(right: Pad(0.5, 0.5)), dampInjector);
        dampMapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.5, 0.5)), dampInjector);
        // 抖动 10px（0.01 * 1000 < 18px）：不应发射 MoveMouse。
        dampMapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.51, 0.5)), dampInjector);
        Equal(0, dampInjector.Moves.Count, "点击防抖阈值内（10px）不应产生误拖拽 MoveMouse");
        // 松开 R1：一次干脆单击完成。
        dampMapper.Process(Connected(ControllerButton.None, right: Pad(0.51, 0.5)), dampInjector);
        Equal(0, dampInjector.Moves.Count, "松开 R1 完成单击后仍为 0 次误拖拽");
        // 再次按住 R1 并明显拖拽 25px（先 10px 锁定，再 15px 合计 25px >= 18px 解锁并补发）。
        dampMapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.51, 0.5)), dampInjector);
        dampMapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.52, 0.5)), dampInjector);
        Equal(0, dampInjector.Moves.Count, "前 10px 仍在点击防抖内");
        dampMapper.Process(Connected(ControllerButton.RightShoulder, right: Pad(0.535, 0.5)), dampInjector);
        Equal(1, dampInjector.Moves.Count, "累计超过 18px 后应解锁进入真实拖拽");
        Equal((25, 0), dampInjector.Moves[^1], "解锁拖拽应平滑补发累计的 25px 位移");
        dampMapper.Process(Connected(ControllerButton.None, right: Pad(0.535, 0.5)), dampInjector);

        // X → RightControl：按下、保持、抬起直通。
        injector = new RecordingInjector();
        mapper = new InputMapper(config);
        mapper.Process(Connected(ControllerButton.West), injector);
        Equal(1, injector.KeyEvents.Count, "X 按下应发一次键事件");
        Equal(new RecordingInjector.KeyEvent(VirtualKeyCode.RightControl, true), injector.KeyEvents[0], "X → RightControl down=true");
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "RightControl 应处于按下状态");
        mapper.Process(Connected(ControllerButton.West), injector);
        mapper.Process(Connected(ControllerButton.West), injector);
        Equal(1, injector.KeyEvents.Count, "按住 X 应直通保持，不重复发 down");
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "按住期间 RightControl 必须一直保持");
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.LeftControl), "不得误用 LeftControl");
        mapper.Process(Connected(ControllerButton.None), injector);
        Equal(2, injector.KeyEvents.Count, "X 抬起应发一次 up");
        Equal(new RecordingInjector.KeyEvent(VirtualKeyCode.RightControl, false), injector.KeyEvents[^1], "X 抬起 → RightControl up=false");
        Assert(injector.PressedKeys.Count == 0, "抬起后 RightControl 应释放");

        // 两个物理键映射到同一动作时用引用计数保持（避免一个松开就断掉另一个的长按）。
        var shared = DefaultConfig.Create();
        shared.Bindings["East"] = ActionBinding.Key(VirtualKeyCode.Return);
        var sharedMapper = new InputMapper(shared);
        var sharedInjector = new RecordingInjector();
        sharedMapper.Process(Connected(ControllerButton.South), sharedInjector);
        sharedMapper.Process(Connected(ControllerButton.South | ControllerButton.East), sharedInjector);
        Equal(1, sharedInjector.KeyEvents.Count, "两个键映射同一动作时只发一次 down");
        sharedMapper.Process(Connected(ControllerButton.East), sharedInjector);
        Equal(1, sharedInjector.KeyEvents.Count, "仍有一个键按住时不得发 up");
        Assert(sharedInjector.PressedKeys.Contains(VirtualKeyCode.Return), "引用计数保持 Return 按下");
        sharedMapper.Process(Connected(ControllerButton.None), sharedInjector);
        Equal(2, sharedInjector.KeyEvents.Count, "最后一个键松开才发 up");
        Equal(new RecordingInjector.KeyEvent(VirtualKeyCode.Return, false), sharedInjector.KeyEvents[^1], "Return up");
    }

    // ------------------------------------------------------------------
    // 7. 默认键位端到端映射
    // ------------------------------------------------------------------

    private static void TestDefaultBindingsMapping()
    {
        var config = DefaultConfig.Create();

        foreach (var pair in config.Bindings)
        {
            Assert(ControllerButtonCatalog.TryParseName(pair.Key, out var button), "默认键名应能解析为手柄按键：" + pair.Key);
            var binding = pair.Value;
            var mapper = new InputMapper(config);
            var injector = new RecordingInjector();

            mapper.Process(Connected(button), injector);

            if (binding.TryGetKey(out var key))
            {
                Equal(1, injector.KeyEvents.Count, $"按下 {pair.Key} 应注入一次键盘事件");
                Equal(new RecordingInjector.KeyEvent(key, true), injector.KeyEvents[0], $"{pair.Key} 按下应对应 {key} down");
                Equal(0, injector.MouseEvents.Count, $"{pair.Key} 不应产生鼠标按键事件");
                mapper.Process(Connected(button), injector);
                Equal(1, injector.KeyEvents.Count, $"{pair.Key} 长按不应重复 down");
                mapper.Process(Connected(ControllerButton.None), injector);
                Equal(2, injector.KeyEvents.Count, $"{pair.Key} 抬起应发 up");
                Equal(new RecordingInjector.KeyEvent(key, false), injector.KeyEvents[^1], $"{pair.Key} 抬起应对应 {key} up");
            }
            else if (binding.TryGetSystemAction(out var systemAction))
            {
                Equal(1, injector.SystemActions.Count, $"按下 {pair.Key} 应注入一次系统动作");
                Equal(systemAction, injector.SystemActions[0], $"{pair.Key} 按下应对应 {systemAction}");
                Equal(0, injector.KeyEvents.Count, $"{pair.Key} 不应产生键盘事件");
                Equal(0, injector.MouseEvents.Count, $"{pair.Key} 不应产生鼠标事件");
                mapper.Process(Connected(button), injector);
                Equal(1, injector.SystemActions.Count, $"{pair.Key} 长按不应重复触发系统动作");
                mapper.Process(Connected(ControllerButton.None), injector);
                Equal(1, injector.SystemActions.Count, $"{pair.Key} 抬起不应额外触发系统动作");
            }
            else
            {
                Assert(binding.TryGetMouseButton(out var mouseButton), $"{pair.Key} 应是合法的键、鼠标或系统动作绑定");
                Equal(1, injector.MouseEvents.Count, $"按下 {pair.Key} 应注入一次鼠标事件");
                Equal(new RecordingInjector.MouseEvent(mouseButton, true), injector.MouseEvents[0], $"{pair.Key} 按下应对应鼠标 {mouseButton} down");
                Equal(0, injector.KeyEvents.Count, $"{pair.Key} 不应产生键盘事件");
                mapper.Process(Connected(button), injector);
                Equal(1, injector.MouseEvents.Count, $"{pair.Key} 长按不应重复 down");
                mapper.Process(Connected(ControllerButton.None), injector);
                Equal(2, injector.MouseEvents.Count, $"{pair.Key} 抬起应发 up");
                Equal(new RecordingInjector.MouseEvent(mouseButton, false), injector.MouseEvents[^1], $"{pair.Key} 抬起应对应鼠标 {mouseButton} up");
            }

            Assert(injector.PressedKeys.Count == 0 && injector.PressedMouseButtons.Count == 0, $"{pair.Key} 全部松开后不应有残留按下");
        }
    }

    // ------------------------------------------------------------------
    // 8. ResetAndRelease / 配置切换 / 断连
    // ------------------------------------------------------------------

    private static void TestResetAndConfigSwitch()
    {
        // ResetAndRelease：同时按住的键盘键与鼠标键全部抬起，并调用 ReleaseAll 兜底。
        var mapper = new InputMapper(DefaultConfig.Create());
        var injector = new RecordingInjector();
        mapper.Process(Connected(ControllerButton.RightShoulder | ControllerButton.West), injector);
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "R1 应按下左键");
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "X 应按下 RightControl");

        mapper.ResetAndRelease(injector);
        Assert(injector.PressedKeys.Count == 0, "ResetAndRelease 后键盘键应全部抬起");
        Assert(injector.PressedMouseButtons.Count == 0, "ResetAndRelease 后鼠标键应全部抬起");
        Assert(injector.ReleaseAllCount >= 1, "ResetAndRelease 必须调用 ReleaseAll 兜底");
        Assert(!mapper.HasActiveState, "ResetAndRelease 后映射器不应有活动状态");
        Assert(injector.KeyEvents.Any(e => e.Key == VirtualKeyCode.RightControl && !e.Down), "应发出 RightControl 的显式 up");
        Assert(injector.MouseEvents.Any(e => e.Button == MouseButtonKind.Left && !e.Down), "应发出鼠标左键的显式 up");

        // 切换配置：旧配置下按住的左键要先抬起；下一帧同一按键使用新绑定。
        var switched = new InputMapper(DefaultConfig.Create());
        var switchInjector = new RecordingInjector();
        switched.Process(Connected(ControllerButton.RightShoulder), switchInjector);
        Assert(switchInjector.PressedMouseButtons.Contains(MouseButtonKind.Left), "旧配置：R1 按下左键");

        var next = DefaultConfig.Create();
        next.Bindings["RightShoulder"] = ActionBinding.Key(VirtualKeyCode.F13);
        next.Bindings["South"] = ActionBinding.None;
        switched.ApplyConfig(next, switchInjector);

        Assert(switchInjector.PressedMouseButtons.Count == 0, "ApplyConfig 必须释放旧配置按住的鼠标左键");
        Assert(switchInjector.ReleaseAllCount >= 1, "ApplyConfig 应调用 ResetAndRelease → ReleaseAll");
        Assert(switchInjector.MouseEvents.Any(e => e.Button == MouseButtonKind.Left && !e.Down), "应显式发出旧左键的 up");

        switched.Process(Connected(ControllerButton.RightShoulder), switchInjector);
        Assert(switchInjector.PressedKeys.Contains(VirtualKeyCode.F13), "切换后同一 R1 应使用新绑定 F13");
        Assert(switchInjector.PressedMouseButtons.Count == 0, "切换后不应再按旧鼠标绑定");
        switched.Process(Connected(ControllerButton.None), switchInjector);
        Assert(switchInjector.PressedKeys.Count == 0, "切换后的新键松开也应正常释放");

        // 断连：Process(Connected=false) 自动全键释放，且不会每帧重复调用 ReleaseAll。
        var disconnectMapper = new InputMapper(DefaultConfig.Create());
        var disconnectInjector = new RecordingInjector();
        disconnectMapper.Process(Connected(ControllerButton.RightShoulder | ControllerButton.West), disconnectInjector);
        disconnectMapper.Process(ControllerState.Disconnected, disconnectInjector);
        Assert(disconnectInjector.PressedKeys.Count == 0, "断连后键盘键应全部抬起");
        Assert(disconnectInjector.PressedMouseButtons.Count == 0, "断连后鼠标键应全部抬起");
        Equal(1, disconnectInjector.ReleaseAllCount, "断连应触发一次 ReleaseAll 兜底");
        var eventsAfterDisconnect = disconnectInjector.KeyEvents.Count + disconnectInjector.MouseEvents.Count;

        disconnectInjector.ClearLog();
        disconnectMapper.Process(ControllerState.Disconnected, disconnectInjector);
        Equal(0, disconnectInjector.ReleaseAllCount, "持续断连不应每帧重复 ReleaseAll");
        Equal(0, disconnectInjector.KeyEvents.Count + disconnectInjector.MouseEvents.Count, "持续断连不应再发按键事件");

        // 断连时若触控板仍 Down，也不得残留触摸状态；重新连接后要重新记录基准。
        var touchMapper = new InputMapper(DefaultConfig.Create());
        var touchInjector = new RecordingInjector();
        touchMapper.Process(Connected(right: Pad(0.5, 0.5)), touchInjector);
        touchMapper.Process(ControllerState.Disconnected, touchInjector);
        touchMapper.Process(Connected(right: Pad(0.9, 0.9)), touchInjector);
        Equal(0, touchInjector.Moves.Count, "断连重连后首次触摸必须重新记基准，不能从旧位置跳");
        Assert(eventsAfterDisconnect > 0, "断连前的按键事件应已被记录（用于验证断言有效）");
    }

    // ------------------------------------------------------------------
    // 9. Win32 扩展键标志与扫描码
    // ------------------------------------------------------------------

    private static void TestWin32ExtendedFlags()
    {
        Equal(0x0001u, Win32InputInjector.KeyEventExtendedKey, "KEYEVENTF_EXTENDEDKEY = 0x0001");
        Equal(0x0002u, Win32InputInjector.KeyEventKeyUp, "KEYEVENTF_KEYUP = 0x0002");
        Equal(0x0008u, Win32InputInjector.KeyEventScanCode, "KEYEVENTF_SCANCODE = 0x0008");

        var e = Win32InputInjector.KeyEventExtendedKey;
        var u = Win32InputInjector.KeyEventKeyUp;
        var s = Win32InputInjector.KeyEventScanCode;

        // ---- v1.1.0 修复 1：标准键改为 wVk=0 + 硬件扫描码 + KEYEVENTF_SCANCODE ----
        // RightControl：按下 0x0009 = SCANCODE|EXTENDEDKEY，抬起 0x000B 再多一个 KEYUP。
        var rcDown = Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.RightControl, true);
        Equal((ushort)0, rcDown.VirtualKey, "RightControl 按下：wVk 必须为 0（内核才会派发 wParam=VK_CONTROL 0x11 + E0）");
        Equal((ushort)0x1D, rcDown.ScanCode, "RightControl 按下：硬件 Set-1 扫描码 0x1D");
        Equal(0x0009u, rcDown.Flags, "RightControl 按下：dwFlags 必须为 0x0009（SCANCODE|EXTENDEDKEY）");

        var rcUp = Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.RightControl, false);
        Equal((ushort)0, rcUp.VirtualKey, "RightControl 抬起：wVk 必须为 0");
        Equal((ushort)0x1D, rcUp.ScanCode, "RightControl 抬起：扫描码仍为 0x1D");
        Equal(0x000Bu, rcUp.Flags, "RightControl 抬起：dwFlags 必须为 0x000B（SCANCODE|EXTENDEDKEY|KEYUP）");

        var lcDown = Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.LeftControl, true);
        Equal((ushort)0, lcDown.VirtualKey, "LeftControl 按下：wVk 必须为 0");
        Equal((ushort)0x1D, lcDown.ScanCode, "LeftControl 按下：扫描码 0x1D");
        Equal(0x0008u, lcDown.Flags, "LeftControl 按下：dwFlags 必须为 0x0008（只有 SCANCODE，不带 EXTENDEDKEY）");

        var lcUp = Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.LeftControl, false);
        Equal(0x000Au, lcUp.Flags, "LeftControl 抬起：dwFlags 必须为 0x000A（SCANCODE|KEYUP）");
        Assert(Win32InputInjector.UsesScanCodeInjection(VirtualKeyCode.RightControl), "RightControl 应走扫描码注入");
        Assert(Win32InputInjector.UsesScanCodeInjection(VirtualKeyCode.LeftControl), "LeftControl 应走扫描码注入");

        // 左右修饰键：RightShift 是 0x36 且不带 EXTENDEDKEY；RightAlt 是 0x38 + EXTENDEDKEY。
        foreach (var (modifier, scan, extended) in new[]
                 {
                     (VirtualKeyCode.LeftShift, (ushort)0x2A, false),
                     (VirtualKeyCode.RightShift, (ushort)0x36, false),
                     (VirtualKeyCode.LeftAlt, (ushort)0x38, false),
                     (VirtualKeyCode.RightAlt, (ushort)0x38, true),
                 })
        {
            var downPayload = Win32InputInjector.CreateKeyboardInputPayload(modifier, true);
            Equal((ushort)0, downPayload.VirtualKey, $"{modifier} 按下：wVk 必须为 0");
            Equal(scan, downPayload.ScanCode, $"{modifier} 的硬件扫描码应为 0x{scan:X2}");
            Equal(s | (extended ? e : 0u), downPayload.Flags, $"{modifier} 按下：dwFlags 只应含 SCANCODE 与必要的 EXTENDEDKEY");
            Equal(s | (extended ? e : 0u) | u, Win32InputInjector.CreateKeyboardInputPayload(modifier, false).Flags, $"{modifier} 抬起：再 OR 上 KEYUP");
            Equal(extended, Win32InputInjector.IsExtendedKey(modifier), $"{modifier} 的扩展键判定");
        }

        foreach (var arrow in new[] { VirtualKeyCode.Up, VirtualKeyCode.Down, VirtualKeyCode.Left, VirtualKeyCode.Right })
        {
            var downPayload = Win32InputInjector.CreateKeyboardInputPayload(arrow, true);
            Equal((ushort)0, downPayload.VirtualKey, $"{arrow} 按下：wVk 必须为 0");
            Equal(s | e, downPayload.Flags, $"{arrow} 按下必须带 SCANCODE|EXTENDEDKEY");
            Equal(s | e | u, Win32InputInjector.CreateKeyboardInputPayload(arrow, false).Flags, $"{arrow} 抬起必须带 SCANCODE|EXTENDEDKEY|KEYUP");
            Assert(Win32InputInjector.IsExtendedKey(arrow), $"{arrow} 应被判定为扩展键");
        }

        // 方向键的经典扫描码 + 标准控制键的扫描码。
        foreach (var (key, scan) in new[]
                 {
                     (VirtualKeyCode.Up, (ushort)0x48), (VirtualKeyCode.Down, (ushort)0x50),
                     (VirtualKeyCode.Left, (ushort)0x4B), (VirtualKeyCode.Right, (ushort)0x4D),
                     (VirtualKeyCode.PageUp, (ushort)0x49), (VirtualKeyCode.PageDown, (ushort)0x51),
                     (VirtualKeyCode.Home, (ushort)0x47), (VirtualKeyCode.End, (ushort)0x4F),
                     (VirtualKeyCode.Insert, (ushort)0x52), (VirtualKeyCode.Delete, (ushort)0x53),
                     (VirtualKeyCode.Return, (ushort)0x1C), (VirtualKeyCode.Escape, (ushort)0x01),
                     (VirtualKeyCode.Backspace, (ushort)0x0E), (VirtualKeyCode.Space, (ushort)0x39),
                     (VirtualKeyCode.Tab, (ushort)0x0F),
                 })
        {
            Equal(scan, Win32InputInjector.GetScanCode(key), $"{key} 的 MapVirtualKeyW 扫描码应为 0x{scan:X2}");
            var downPayload = Win32InputInjector.CreateKeyboardInputPayload(key, true);
            Equal((ushort)0, downPayload.VirtualKey, $"{key} 按下：wVk 必须为 0");
            Assert(Win32InputInjector.UsesScanCodeInjection(key), $"{key} 应走扫描码注入");
            Equal(s | (Win32InputInjector.IsExtendedKey(key) ? e : 0u), downPayload.Flags, $"{key} 按下标志只应带 SCANCODE 与必要的 EXTENDEDKEY");
        }

        // 字母 / 数字 / F1~F12：全部走扫描码注入，且不得误加 EXTENDEDKEY。
        Equal(0x1E, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.A, true).ScanCode, "A 扫描码 0x1E");
        Equal(0x2C, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.Z, true).ScanCode, "Z 扫描码 0x2C");
        Equal(0x0B, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.Number0, true).ScanCode, "数字 0 扫描码 0x0B");
        Equal(0x0A, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.Number9, true).ScanCode, "数字 9 扫描码 0x0A");
        Equal(0x3B, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.F1, true).ScanCode, "F1 扫描码 0x3B");
        Equal(0x58, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.F12, true).ScanCode, "F12 扫描码 0x58");
        for (var code = 0x41; code <= 0x5A; code++)
        {
            var letter = (VirtualKeyCode)code;
            Assert(Win32InputInjector.UsesScanCodeInjection(letter), $"字母 {letter} 应走扫描码注入");
            Equal(s, Win32InputInjector.GetKeyEventFlags(letter, true), $"字母 {letter} 按下只应带 SCANCODE");
            Equal(s | u, Win32InputInjector.GetKeyEventFlags(letter, false), $"字母 {letter} 抬起带 SCANCODE|KEYUP");
        }

        for (var code = 0x30; code <= 0x39; code++)
        {
            Assert(Win32InputInjector.UsesScanCodeInjection((VirtualKeyCode)code), $"数字键 0x{code:X2} 应走扫描码注入");
        }

        for (var code = 0x70; code <= 0x7B; code++)
        {
            var fkey = (VirtualKeyCode)code;
            Assert(Win32InputInjector.UsesScanCodeInjection(fkey), $"{fkey} 应走扫描码注入");
            Equal((ushort)0, Win32InputInjector.CreateKeyboardInputPayload(fkey, true).VirtualKey, $"{fkey} 应使用 wVk=0");
            Equal(s, Win32InputInjector.GetKeyEventFlags(fkey, true), $"{fkey} 按下只带 SCANCODE");
        }

        // ---- 特殊媒体 / 浏览器 / F13~F24 / Windows / Apps 等继续原有 wVk 模式 ----
        var volumeUpDown = Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.VolumeUp, true);
        Equal((ushort)0xAF, volumeUpDown.VirtualKey, "VolumeUp 仍走 wVk=0xAF（不得改成扫描码模式）");
        Equal(e, volumeUpDown.Flags, "VolumeUp 按下：保留 EXTENDEDKEY，不加 SCANCODE");
        Equal(e | u, Win32InputInjector.CreateKeyboardInputPayload(VirtualKeyCode.VolumeUp, false).Flags, "VolumeUp 抬起：EXTENDEDKEY|KEYUP");
        Assert(!Win32InputInjector.UsesScanCodeInjection(VirtualKeyCode.VolumeUp), "VolumeUp 不走扫描码注入");

        foreach (var (special, extended) in new[]
                 {
                     (VirtualKeyCode.VolumeMute, true), (VirtualKeyCode.VolumeDown, true),
                     (VirtualKeyCode.MediaNextTrack, true), (VirtualKeyCode.MediaPrevTrack, true),
                     (VirtualKeyCode.MediaStop, true), (VirtualKeyCode.MediaPlayPause, true),
                     (VirtualKeyCode.BrowserBack, true), (VirtualKeyCode.BrowserFavorites, true),
                     (VirtualKeyCode.BrowserHome, true), (VirtualKeyCode.F13, false),
                     (VirtualKeyCode.F24, false), (VirtualKeyCode.Apps, true),
                     (VirtualKeyCode.LeftWindows, true), (VirtualKeyCode.RightWindows, true),
                     (VirtualKeyCode.Pause, false), (VirtualKeyCode.PrintScreen, true),
                     (VirtualKeyCode.NumLock, true), (VirtualKeyCode.NumpadDivide, true),
                     (VirtualKeyCode.Numpad0, false), (VirtualKeyCode.CapsLock, false),
                     (VirtualKeyCode.ScrollLock, false),
                 })
        {
            Assert(!Win32InputInjector.UsesScanCodeInjection(special), $"{special} 是特殊键，不得走扫描码注入");
            var downPayload = Win32InputInjector.CreateKeyboardInputPayload(special, true);
            Equal((ushort)special, downPayload.VirtualKey, $"{special} 必须保留原 wVk 模式");
            var expectedFlags = extended ? e : 0u;
            Equal(expectedFlags, Win32InputInjector.GetKeyEventFlags(special, true), $"{special} 的标志");
            Equal(expectedFlags | u, Win32InputInjector.GetKeyEventFlags(special, false), $"{special} 抬起标志");
        }

        // 只读地调用前台完整性探测，确认本机可安全调用且结果稳定。
        using var injector = new Win32InputInjector();
        var elevated = injector.IsForegroundElevated();
        Equal(elevated, injector.IsForegroundElevated(), "IsForegroundElevated 应可安全调用并返回稳定布尔结果");
    }

    // ------------------------------------------------------------------
    // 9b. 触控板 LRA 触觉反馈（InputMapper + Mock IHapticFeedback）
    // ------------------------------------------------------------------

    private static void TestTrackpadHaptics()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var injector = new RecordingInjector();

        // ---- 右触控板：归一化欧氏位移累积 0.045 + 18ms 节流 ----
        var config = DefaultConfig.Create();
        config.MouseSensitivity = 100.0;
        config.MouseDeadzone = 0.0;
        config.ScrollSensitivity = 10.0;

        var haptic = new RecordingHapticFeedback();
        var mapper = new InputMapper(config, haptic, clock);

        // 首次按下只记基准：距离再大也不能当成“滑动”。
        mapper.Process(Connected(right: Pad(0.5, 0.5)), injector);
        Equal(0, haptic.Count, "右触控板首次 Down 只记基准，不应发触觉");

        // 0.05 ≥ 0.045 → 发一次 Right 侧 tick（默认 Medium）。
        mapper.Process(Connected(right: Pad(0.55, 0.5)), injector);
        Equal(1, haptic.Count, "右触控板滑过 0.045 应发一次触觉");
        Equal(TrackpadSide.Right, haptic.Pulses[0].Side, "右板反馈应寻址 Right 侧");
        Equal(TrackpadHapticStrength.Medium, haptic.Pulses[0].Strength, "默认强度应为 Medium");

        // 5ms 后再滑 0.05：虽然又跨过阈值，但距上次 < 18ms → 节流。
        clock.Advance(TimeSpan.FromMilliseconds(5));
        mapper.Process(Connected(right: Pad(0.6, 0.5)), injector);
        Equal(1, haptic.Count, "距上次不足 18ms 时右板触觉必须被节流");

        // 累计 15ms 仍不足 18ms：继续节流。
        clock.Advance(TimeSpan.FromMilliseconds(10));
        mapper.Process(Connected(right: Pad(0.62, 0.5)), injector);
        Equal(1, haptic.Count, "15ms 仍小于 18ms，不得提前触发");

        // 累计 18ms：恢复触发（累积器在节流期被钳在阈值，不是无限积压）。
        clock.Advance(TimeSpan.FromMilliseconds(3));
        mapper.Process(Connected(right: Pad(0.63, 0.5)), injector);
        Equal(2, haptic.Count, "满 18ms 后右板触觉应恢复触发");
        Equal(TrackpadSide.Right, haptic.Pulses[1].Side, "第二次脉冲仍寻址 Right 侧");

        // 抬手清除累积器：只移动 0.03（不足阈值）；若没清零，新触摸再 0.03 就会凑成 0.06。
        clock.Advance(TimeSpan.FromMilliseconds(50));
        mapper.Process(Connected(right: Pad(0.63, 0.5, down: false)), injector);
        mapper.Process(Connected(right: Pad(0.5, 0.5)), injector);
        mapper.Process(Connected(right: Pad(0.53, 0.5)), injector);
        Equal(2, haptic.Count, "抬手应清除累积器：新触摸的 0.03 不应借旧累积触发");
        mapper.Process(Connected(right: Pad(0.56, 0.5)), injector);
        Equal(3, haptic.Count, "新触摸累计 0.06 才应触发一次");

        // 欧氏距离（不是只看单轴）：dx=dy=0.032 → sqrt(0.032²+0.032²)=0.045255 ≥ 0.045 应触发。
        var diagonalClock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var diagonalConfig = DefaultConfig.Create();
        diagonalConfig.MouseSensitivity = 100.0;
        diagonalConfig.MouseDeadzone = 0.0;
        var diagonalHaptic = new RecordingHapticFeedback();
        var diagonalMapper = new InputMapper(diagonalConfig, diagonalHaptic, diagonalClock);
        var diagonalInjector = new RecordingInjector();
        diagonalMapper.Process(Connected(right: Pad(0.5, 0.5)), diagonalInjector);
        diagonalMapper.Process(Connected(right: Pad(0.532, 0.532)), diagonalInjector);
        Equal(1, diagonalHaptic.Count, "欧氏位移 sqrt(0.032²+0.032²)=0.0453 ≥ 0.045 应触发右板触觉");
        Equal(TrackpadSide.Right, diagonalHaptic.Pulses[0].Side, "斜向滑动也寻址 Right 侧");

        // 强度配置必须原样传给触觉实现。
        var highConfig = DefaultConfig.Create();
        highConfig.MouseSensitivity = 100.0;
        highConfig.MouseDeadzone = 0.0;
        highConfig.TrackpadHapticsStrength = TrackpadHapticStrength.High;
        var highHaptic = new RecordingHapticFeedback();
        var highMapper = new InputMapper(highConfig, highHaptic, clock);
        highMapper.Process(Connected(right: Pad(0.5, 0.5)), injector);
        highMapper.Process(Connected(right: Pad(0.55, 0.5)), injector);
        Equal(1, highHaptic.Count, "强度改动不应影响触发");
        Equal(TrackpadHapticStrength.High, highHaptic.Pulses[0].Strength, "配置的 High 强度应原样传给触觉反馈");

        // ---- 左触控板：只有真正发出滚轮刻度才触发，且 25ms 节流 ----
        var leftClock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var leftConfig = DefaultConfig.Create();
        leftConfig.ScrollSensitivity = 10.0;
        leftConfig.MouseDeadzone = 0.0;
        var leftHaptic = new RecordingHapticFeedback();
        var leftMapper = new InputMapper(leftConfig, leftHaptic, leftClock);
        var leftInjector = new RecordingInjector();

        leftMapper.Process(Connected(left: Pad(0.5, 0.5)), leftInjector);
        Equal(0, leftHaptic.Count, "左触控板首次 Down 不应发触觉");

        // 只移动 0.01：不够一格滚轮 → 既不滚动也不响。
        leftMapper.Process(Connected(left: Pad(0.5, 0.51)), leftInjector);
        Equal(0, leftInjector.Wheels.Count, "不足一格的位移不应发出滚轮");
        Equal(0, leftHaptic.Count, "没有实际滚轮输出时不应发左侧触觉");

        // 再移动 0.115（总 dy=0.125 → -1.25 格）：发出一次滚轮 + 一次 Left 侧 tick。
        leftMapper.Process(Connected(left: Pad(0.5, 0.625)), leftInjector);
        Equal(1, leftInjector.Wheels.Count, "累计位移应触发一次滚轮");
        Equal(1, leftHaptic.Count, "实际滚轮输出应伴随一次左侧触觉");
        Equal(TrackpadSide.Left, leftHaptic.Pulses[0].Side, "左板滚轮触觉应寻址 Left 侧");
        Equal(TrackpadHapticStrength.Medium, leftHaptic.Pulses[0].Strength, "左板默认强度应为 Medium");

        // 5ms 后再次滚轮：滚轮输出照常，但触觉被 25ms 节流。
        leftClock.Advance(TimeSpan.FromMilliseconds(5));
        leftMapper.Process(Connected(left: Pad(0.5, 0.75)), leftInjector);
        Equal(2, leftInjector.Wheels.Count, "节流只影响触觉，不影响滚轮输出");
        Equal(1, leftHaptic.Count, "距上次不足 25ms 时左板触觉必须被节流");

        // 再等 20ms（累计 25ms）→ 恢复触发。
        leftClock.Advance(TimeSpan.FromMilliseconds(20));
        leftMapper.Process(Connected(left: Pad(0.5, 0.875)), leftInjector);
        Equal(3, leftInjector.Wheels.Count, "第三次滚动仍应正常发出");
        Equal(2, leftHaptic.Count, "满 25ms 后左板触觉应恢复触发");
        Equal(TrackpadSide.Left, leftHaptic.Pulses[1].Side, "第二次左板脉冲仍寻址 Left 侧");

        // ---- TrackpadHapticsEnabled=false：左右两侧都不发任何脉冲，但输入功能照常 ----
        var offConfig = DefaultConfig.Create();
        offConfig.MouseSensitivity = 100.0;
        offConfig.MouseDeadzone = 0.0;
        offConfig.ScrollSensitivity = 10.0;
        offConfig.TrackpadHapticsEnabled = false;
        var offHaptic = new RecordingHapticFeedback();
        var offMapper = new InputMapper(offConfig, offHaptic, clock);
        var offInjector = new RecordingInjector();
        offMapper.Process(Connected(right: Pad(0.5, 0.5)), offInjector);
        offMapper.Process(Connected(right: Pad(0.65, 0.5)), offInjector);
        offMapper.Process(Connected(left: Pad(0.5, 0.5)), offInjector);
        offMapper.Process(Connected(left: Pad(0.5, 0.65)), offInjector);
        Equal(0, offHaptic.Count, "TrackpadHapticsEnabled=false 时左右板都不发任何触觉脉冲");
        Assert(offInjector.Moves.Count > 0, "关闭触觉不应影响右触控板的鼠标移动");
        Assert(offInjector.Wheels.Count > 0, "关闭触觉不应影响左触控板的滚轮输出");
    }

    // ------------------------------------------------------------------
    // 9c. Triton 触觉报文（离线字节序断言）
    // ------------------------------------------------------------------

    private static void TestTritonHapticPackets()
    {
        Equal((byte)0x82, TritonHidHapticFeedback.HapticCommandReportId, "0x82 = ID_OUT_REPORT_HAPTIC_COMMAND");
        Equal((byte)0x81, TritonHidHapticFeedback.HapticPulseReportId, "0x81 = ID_OUT_REPORT_HAPTIC_PULSE");

        // 0x82 的 side：0=左、1=右、2=双；0x81 的 side 反过来（0=右、1=左、2=双）。
        Equal((byte)0x00, TritonHidHapticFeedback.CommandSideLeftTrackpad, "0x82 side 0 = 左触控板");
        Equal((byte)0x01, TritonHidHapticFeedback.CommandSideRightTrackpad, "0x82 side 1 = 右触控板");
        Equal((byte)0x02, TritonHidHapticFeedback.CommandSideBothTrackpads, "0x82 side 2 = 双触控板");
        Equal((byte)0x00, TritonHidHapticFeedback.PulseSideRightTrackpad, "0x81 side 0 = 右触控板（与 0x82 相反）");
        Equal((byte)0x01, TritonHidHapticFeedback.PulseSideLeftTrackpad, "0x81 side 1 = 左触控板（与 0x82 相反）");
        Equal((byte)0x00, TritonHidHapticFeedback.GetCommandSide(TrackpadSide.Left), "TrackpadSide.Left → 0x82 side 0");
        Equal((byte)0x01, TritonHidHapticFeedback.GetCommandSide(TrackpadSide.Right), "TrackpadSide.Right → 0x82 side 1");
        Equal((byte)0x01, TritonHidHapticFeedback.CommandClick, "command 1 = CLICK / TICK（轻）");
        Equal((byte)0x02, TritonHidHapticFeedback.CommandClickStrong, "command 2 = CLICK_STRONG（重）");

        // gain_db 是有符号 int8：Low=-6(0xFA) / Medium=-3(0xFD) / High=0(0x00)。
        Equal((sbyte)-6, TritonHidHapticFeedback.GetGainDb(TrackpadHapticStrength.Low), "Low → -6 dB");
        Equal((sbyte)-3, TritonHidHapticFeedback.GetGainDb(TrackpadHapticStrength.Medium), "Medium → -3 dB");
        Equal((sbyte)0, TritonHidHapticFeedback.GetGainDb(TrackpadHapticStrength.High), "High → 0 dB");

        // 0x82 报告字节：[0x82, side, command(1), gain_db]。
        var rightMedium = TritonHidHapticFeedback.BuildTrackpadCommandReport(TrackpadSide.Right, TrackpadHapticStrength.Medium);
        Equal(4, rightMedium.Length, "0x82 报告含 report id 共 4 字节");
        Assert(rightMedium.SequenceEqual(new byte[] { 0x82, 0x01, 0x01, 0xFD }), "右板 Medium 应为 82 01 01 FD（gain_db=-3 的补码 0xFD）");

        var leftMedium = TritonHidHapticFeedback.BuildTrackpadCommandReport(TrackpadSide.Left, TrackpadHapticStrength.Medium);
        Assert(leftMedium.SequenceEqual(new byte[] { 0x82, 0x00, 0x01, 0xFD }), "左板 Medium 应为 82 00 01 FD");

        var rightLow = TritonHidHapticFeedback.BuildTrackpadCommandReport(TrackpadSide.Right, TrackpadHapticStrength.Low);
        Assert(rightLow.SequenceEqual(new byte[] { 0x82, 0x01, 0x01, 0xFA }), "右板 Low 应为 82 01 01 FA（-6 的补码 0xFA）");

        var leftHigh = TritonHidHapticFeedback.BuildTrackpadCommandReport(TrackpadSide.Left, TrackpadHapticStrength.High);
        Assert(leftHigh.SequenceEqual(new byte[] { 0x82, 0x00, 0x01, 0x00 }), "左板 High 应为 82 00 01 00");

        var strongBoth = TritonHidHapticFeedback.BuildTrackpadCommandReport(0x02, 0x02, -3);
        Assert(strongBoth.SequenceEqual(new byte[] { 0x82, 0x02, 0x02, 0xFD }), "原始重载：双侧 + CLICK_STRONG + -3dB 应为 82 02 02 FD");

        // 0x81 报告字节：[0x81, side, on_us LE16, off_us LE16, repeat LE16]，共 8 字节。
        var pulse = TritonHidHapticFeedback.BuildTrackpadPulseReport(
            TritonHidHapticFeedback.PulseSideLeftTrackpad,
            onUs: 0x1234,
            offUs: 0xABCD,
            repeatCount: 0x0102);
        Equal(8, pulse.Length, "0x81 报告含 report id 共 8 字节");
        Assert(
            pulse.SequenceEqual(new byte[] { 0x81, 0x01, 0x34, 0x12, 0xCD, 0xAB, 0x02, 0x01 }),
            "0x81 的 on_us/off_us/repeat 必须是小端：on 0x1234 → 34 12、off 0xABCD → CD AB、repeat 0x0102 → 02 01");

        // 未接通时静默降级；未 Attach 不创建后台线程、不写任何东西、不抛异常。
        using var feedback = new TritonHidHapticFeedback();
        feedback.PulseTrackpadTick(TrackpadSide.Right, TrackpadHapticStrength.Medium);
        Equal(false, feedback.IsOpen, "未 Attach 时不会打开 HID 句柄");
        Equal(0L, feedback.WriteCount, "未 Attach 时不会写入任何报告");
        feedback.Detach();
        feedback.Dispose();
        feedback.Dispose();
        Assert(true, "未接通与重复 Dispose 都应静默安全");

        // 打不开的路径（或离线环境根本没有 SDL3.dll）也必须静默降级：不抛、不崩、IsOpen=false。
        using var invalid = new TritonHidHapticFeedback();
        invalid.Attach("Z:\\DeskMouse-Tests-不存在的-HID-路径");
        invalid.PulseTrackpadTick(TrackpadSide.Left, TrackpadHapticStrength.High);
        invalid.Detach();
        Equal(false, invalid.IsOpen, "打不开的 HID 路径应静默降级（IsOpen=false）");
    }

    // ------------------------------------------------------------------
    // 10. SteamWatcher
    // ------------------------------------------------------------------

    private static void TestSteamWatcher()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var steamRunning = false;
        var gameRunning = false;

        var watcher = new SteamWatcher(
            () => new SteamProbeResult(steamRunning, steamRunning && gameRunning),
            clock);

        Equal(TimeSpan.FromSeconds(6), watcher.ResumeDebounce, "默认退出后去抖时长必须是 6 秒");

        // 初始：没有 Steam，不礼让。
        Equal(SteamState.NoSteam, watcher.Poll(), "初始探测应为 NoSteam");
        Assert(!watcher.ShouldYield, "NoSteam 时不应礼让");

        // Steam 一出现：立刻礼让。
        steamRunning = true;
        Equal(SteamState.SteamIdle, watcher.Poll(), "steam.exe 在运行但没游戏 → SteamIdle");
        Assert(watcher.ShouldYield, "检测到 steam.exe 运行必须立即进入礼让态（SteamIdle）");
        gameRunning = true;
        Equal(SteamState.InGame, watcher.Poll(), "RunningAppID 非 0 → InGame");
        Assert(watcher.ShouldYield, "InGame 同样保持礼让");

        // Steam 退出：开始 6 秒连续去抖。
        steamRunning = false;
        gameRunning = false;
        Equal(SteamState.NoSteam, watcher.Poll(), "Steam 退出后状态应为 NoSteam");
        Assert(watcher.ShouldYield, "刚退出时不能立即收回，仍应礼让");
        Assert(watcher.RemainingGrace is not null && watcher.RemainingGrace <= TimeSpan.FromSeconds(6), "去抖期间应报告剩余宽限");

        clock.Advance(TimeSpan.FromSeconds(5.999));
        watcher.Poll();
        Assert(watcher.ShouldYield, "退出未满 6 秒（5.999s）不得收回控制权");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "连续 6 秒探测不到 Steam 后应恢复接管");
        Assert(watcher.RemainingGrace is null, "恢复后不应再报告剩余宽限");

        // 中途 Steam 重启会重置计时：再退出后必须重新连续等满 6 秒。
        steamRunning = true;
        watcher.Poll();
        Assert(watcher.ShouldYield, "Steam 重启后应立即再次礼让");
        steamRunning = false;
        watcher.Poll();
        clock.Advance(TimeSpan.FromSeconds(4));
        watcher.Poll();
        Assert(watcher.ShouldYield, "退出 4 秒仍在去抖中");

        steamRunning = true;
        watcher.Poll(); // 中途重启 → 计时清零
        steamRunning = false;
        watcher.Poll(); // 新的 6 秒从此开始
        clock.Advance(TimeSpan.FromSeconds(5.9));
        watcher.Poll();
        Assert(watcher.ShouldYield, "中途重启后只过了 5.9 秒，不得提前收回");

        steamRunning = true;
        watcher.Poll();
        steamRunning = false;
        watcher.Poll();
        clock.Advance(TimeSpan.FromSeconds(5.999));
        watcher.Poll();
        Assert(watcher.ShouldYield, "重启重置后 5.999 秒仍未满 6 秒");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "重启重置后满 6 秒才恢复");

        // 两个独立委托的构造重载。
        var twoDelegate = new SteamWatcher(() => true, () => false, clock);
        Equal(SteamState.SteamIdle, twoDelegate.Poll(), "双委托重载应组合出 SteamIdle");
        Assert(twoDelegate.ShouldYield, "双委托重载下 Steam 在运行也应礼让");
    }

    private static void TestSteamManualMode()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var watcher = new SteamWatcher(
            () => new SteamProbeResult(true, false),
            clock,
            mode: SteamCoexistenceMode.Manual);

        Equal(SteamState.SteamIdle, watcher.Poll(), "Manual 模式仍应汇报 Steam 状态");
        Assert(!watcher.ShouldYield, "Manual 模式不得因 Steam 运行而自动礼让");

        watcher.ManualYield = true;
        Assert(watcher.ShouldYield, "Manual 模式 ManualYield=true 应礼让");
        watcher.Poll();
        Assert(watcher.ShouldYield, "Manual 礼让在 Poll 后保持");

        watcher.ManualYield = false;
        Assert(!watcher.ShouldYield, "Manual 模式 ManualYield=false 应恢复");
        watcher.Poll();
        Assert(!watcher.ShouldYield, "Manual 恢复后 Poll 不得自动重新礼让");

        watcher.Mode = SteamCoexistenceMode.OffWhileSteam;
        Assert(watcher.ShouldYield, "Manual 切回 OffWhileSteam 且 Steam 在运行应立即礼让");
        watcher.Poll();
        Assert(watcher.ShouldYield, "切回自动模式后持续礼让");

        // 切回自动后 Steam 退出仍遵循 6 秒去抖。
        var clock2 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var running = true;
        var autoWatcher = new SteamWatcher(() => new SteamProbeResult(running, false), clock2);
        autoWatcher.Poll();
        Assert(autoWatcher.ShouldYield, "自动模式 Steam 运行时礼让");
        running = false;
        autoWatcher.Poll();
        clock2.Advance(TimeSpan.FromSeconds(5));
        autoWatcher.Poll();
        Assert(autoWatcher.ShouldYield, "自动模式退出 5 秒仍礼让");
        clock2.Advance(TimeSpan.FromSeconds(1));
        autoWatcher.Poll();
        Assert(!autoWatcher.ShouldYield, "自动模式退出满 6 秒恢复");
    }

    // ------------------------------------------------------------------
    // 10b. SteamWatcher v1.2.0：OffOnlyInGame、reclaim 短去抖、RunningAppID 唯一信号
    // ------------------------------------------------------------------

    private static void TestSteamWatcherOffOnlyInGame()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var steamRunning = false;
        var gameRunning = false;
        var watcher = new SteamWatcher(
            () => new SteamProbeResult(steamRunning, steamRunning && gameRunning),
            clock,
            mode: SteamCoexistenceMode.OffOnlyInGame);

        Equal(TimeSpan.FromMilliseconds(400), SteamWatcher.DefaultInGameReclaimDebounce, "退出游戏默认短去抖 400ms");
        Equal(TimeSpan.FromMilliseconds(400), watcher.InGameReclaimDebounce, "实例的 InGameReclaimDebounce=400ms");
        Equal((int)2, (int)SteamCoexistenceMode.OffOnlyInGame, "OffOnlyInGame 枚举值为 2");

        Equal(SteamState.NoSteam, watcher.Poll(), "初始 NoSteam");
        Assert(!watcher.ShouldYield, "NoSteam 时 OffOnlyInGame 接管");

        steamRunning = true;
        Equal(SteamState.SteamIdle, watcher.Poll(), "Steam 运行但未进游戏 → SteamIdle");
        Assert(!watcher.ShouldYield, "OffOnlyInGame 的 SteamIdle 仍由 DeskMouse 接管（不礼让）");

        gameRunning = true;
        Equal(SteamState.InGame, watcher.Poll(), "RunningAppID 生效 → InGame");
        Assert(watcher.ShouldYield, "OffOnlyInGame 的 InGame 立即礼让");

        gameRunning = false;
        Equal(SteamState.SteamIdle, watcher.Poll(), "退出游戏回到 SteamIdle");
        Assert(watcher.ShouldYield, "InGame → SteamIdle 的 400ms 短去抖期间仍礼让");
        var grace = watcher.RemainingGrace;
        Assert(grace is not null && grace > TimeSpan.Zero && grace <= TimeSpan.FromMilliseconds(400),
            "reclaim 短去抖期间应报告 ≤400ms 的剩余宽限");
        clock.Advance(TimeSpan.FromMilliseconds(399));
        watcher.Poll();
        Assert(watcher.ShouldYield, "399ms 仍未收回控制权");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "满 400ms 后 OffOnlyInGame 收回控制权");
        Assert(watcher.RemainingGrace is null, "收回后 RemainingGrace=null");

        // 短去抖中重新进游戏必须重置计时：再次退出游戏重新等满 400ms。
        gameRunning = true;
        watcher.Poll();
        gameRunning = false;
        watcher.Poll();
        clock.Advance(TimeSpan.FromMilliseconds(200));
        watcher.Poll();
        Assert(watcher.ShouldYield, "短去抖中 200ms 仍礼让");
        gameRunning = true;
        watcher.Poll();
        gameRunning = false;
        watcher.Poll();
        clock.Advance(TimeSpan.FromMilliseconds(399));
        watcher.Poll();
        Assert(watcher.ShouldYield, "重新进游戏后仅过 399ms，不得提前收回");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "重新进游戏后再满 400ms 才收回");

        // 从 InGame 直接整个 Steam 退出 → 仍是 6 秒 ResumeDebounce，不是 400ms。
        gameRunning = true;
        watcher.Poll();
        steamRunning = false;
        gameRunning = false;
        Equal(SteamState.NoSteam, watcher.Poll(), "Steam 整个退出 → NoSteam");
        Assert(watcher.ShouldYield, "InGame → NoSteam 立即进入 6 秒去抖");
        clock.Advance(TimeSpan.FromMilliseconds(399));
        watcher.Poll();
        Assert(watcher.ShouldYield, "NoSteam 去抖 399ms 仍礼让（不会被 400ms 短去抖提前结束）");
        clock.Advance(TimeSpan.FromSeconds(5));
        watcher.Poll();
        Assert(watcher.ShouldYield, "NoSteam 去抖 5.399s 仍礼让");
        clock.Advance(TimeSpan.FromMilliseconds(600));
        watcher.Poll();
        Assert(watcher.ShouldYield, "NoSteam 去抖 5.999s 仍礼让");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "连续 6 秒探测不到 Steam 后恢复接管");

        // SteamIdle 且处于接管态时 Steam 退出：本来就不礼让，不应凭空进入去抖。
        steamRunning = true;
        watcher.Poll();
        Assert(!watcher.ShouldYield, "NoSteam 去抖结束后 Steam 回到 SteamIdle 仍接管");
        steamRunning = false;
        watcher.Poll();
        Assert(!watcher.ShouldYield, "SteamIdle(接管中) → NoSteam 不产生去抖");
        clock.Advance(TimeSpan.FromSeconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "SteamIdle → NoSteam 后仍接管");

        // 短去抖中 Steam 整个退出：仍需 6 秒。
        steamRunning = true;
        gameRunning = true;
        watcher.Poll();
        gameRunning = false;
        watcher.Poll();
        steamRunning = false;
        watcher.Poll();
        Assert(watcher.ShouldYield, "短去抖中 Steam 退出就转入 6 秒去抖");
        clock.Advance(TimeSpan.FromMilliseconds(399));
        watcher.Poll();
        Assert(watcher.ShouldYield, "短去抖中 Steam 退出 399ms 仍礼让");
        clock.Advance(TimeSpan.FromMilliseconds(5600));
        watcher.Poll();
        Assert(watcher.ShouldYield, "短去抖中 Steam 退出 5.999s 仍礼让");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        watcher.Poll();
        Assert(!watcher.ShouldYield, "短去抖中 Steam 退出满 6 秒才收回");

        // Mode setter：运行中 OffWhileSteam(SteamIdle) → OffOnlyInGame 必须立刻清掉残留的礼让态。
        var clock2 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var steam2 = true;
        var game2 = false;
        var watcher2 = new SteamWatcher(() => new SteamProbeResult(steam2, game2), clock2);
        Equal(SteamState.SteamIdle, watcher2.Poll(), "OffWhileSteam 下 SteamIdle");
        Assert(watcher2.ShouldYield, "OffWhileSteam 下 SteamIdle 礼让");
        watcher2.Mode = SteamCoexistenceMode.OffOnlyInGame;
        Assert(!watcher2.ShouldYield, "运行中从 OffWhileSteam 切到 OffOnlyInGame 不得残留 _shouldYield=true");
        Equal(SteamState.SteamIdle, watcher2.Poll(), "切换后 Poll 仍是 SteamIdle");
        Assert(!watcher2.ShouldYield, "切换后 SteamIdle 保持接管");
        watcher2.Mode = SteamCoexistenceMode.OffWhileSteam;
        Assert(watcher2.ShouldYield, "再切回 OffWhileSteam 立即恢复礼让");
        watcher2.Mode = SteamCoexistenceMode.OffOnlyInGame;
        Assert(!watcher2.ShouldYield, "第二次切回 OffOnlyInGame 仍立即接管");
        game2 = true;
        watcher2.Poll();
        Assert(watcher2.ShouldYield, "切回后进入 InGame 仍立即礼让");
        watcher2.Mode = SteamCoexistenceMode.OffWhileSteam;
        Assert(watcher2.ShouldYield, "InGame 下切回 OffWhileSteam 仍礼让");

        // Manual → OffOnlyInGame（SteamIdle）也应立即接管。
        var clock3 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var watcher3 = new SteamWatcher(
            () => new SteamProbeResult(true, false), clock3, mode: SteamCoexistenceMode.Manual);
        watcher3.Poll();
        Assert(!watcher3.ShouldYield, "Manual 默认不礼让");
        watcher3.Mode = SteamCoexistenceMode.OffOnlyInGame;
        Assert(!watcher3.ShouldYield, "Manual → OffOnlyInGame（SteamIdle）立即接管");
        watcher3.ManualYield = true;
        Assert(!watcher3.ShouldYield, "ManualYield 在 OffOnlyInGame 下不生效");

        // NoSteam 的 6 秒 grace 里切到 OffOnlyInGame → 立即接管。
        var clock4 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var steam4 = true;
        var watcher4 = new SteamWatcher(() => new SteamProbeResult(steam4, false), clock4);
        watcher4.Poll();
        steam4 = false;
        watcher4.Poll();
        Assert(watcher4.ShouldYield, "OffWhileSteam 退出后 6 秒 grace");
        watcher4.Mode = SteamCoexistenceMode.OffOnlyInGame;
        Assert(!watcher4.ShouldYield, "NoSteam grace 中切到 OffOnlyInGame 立即接管");
    }

    private static void TestSteamGameRunningSignal()
    {
        var reads = new List<string>();
        var falsePositive = SteamWatcher.IsSteamGameRunningFrom(name =>
        {
            reads.Add(name);
            // 模拟本机实锤的卸载残留：Apps\1088850\Running=1，但 RunningAppID=0。
            return name == "RunningAppID" ? 0 : 1;
        });
        Equal(false, falsePositive, "RunningAppID=0 时即使 Apps\\* 残留全是 1 也必须判定不在游戏中");
        Equal(1, reads.Count, "只允许读取 RunningAppID 这一项，绝不能遍历 Apps\\*");
        Equal("RunningAppID", reads[0], "唯一读取的注册表值名是 RunningAppID");
        Assert(!reads.Any(name => name.Contains("Apps", StringComparison.OrdinalIgnoreCase)), "绝不读取 Apps\\* 作为 OR 回退");

        Equal(true, SteamWatcher.IsSteamGameRunningFrom(name => name == "RunningAppID" ? 1 : 0), "RunningAppID=1 → InGame");
        Equal(true, SteamWatcher.IsSteamGameRunningFrom(_ => "1"), "字符串形式的非 0 也判为在游戏中");
        Equal(true, SteamWatcher.IsSteamGameRunningFrom(_ => 1088850L), "非 0 的 long 也判为在游戏中");
        Equal(false, SteamWatcher.IsSteamGameRunningFrom(_ => null), "缺失 RunningAppID → 不在游戏中");
        Equal(false, SteamWatcher.IsSteamGameRunningFrom(_ => "不是数字"), "无法转换的值 → 不在游戏中");
        Equal(false, SteamWatcher.IsSteamGameRunningFrom(_ => throw new InvalidOperationException("注册表不可用")),
            "读取器抛异常 → 按不在游戏中处理");
    }

    // ------------------------------------------------------------------
    // 10c. v1.2.0 输入扩展：SystemAction、LeftPadClickGate、左扳机层、轮盘
    // ------------------------------------------------------------------

    private static void TestSystemAction()
    {
        Assert(ActionBinding.TryParse("SystemAction: ToggleTouchKeyboard", out var parsed), "应能解析 SystemAction: ToggleTouchKeyboard");
        Equal(ActionKind.SystemAction, parsed.Kind, "Kind 应为 SystemAction");
        Equal("ToggleTouchKeyboard", parsed.Value, "Value 是系统动作规范名");
        Assert(parsed.TryGetSystemAction(out var action) && action == SystemActionType.ToggleTouchKeyboard,
            "TryGetSystemAction 取到 ToggleTouchKeyboard");
        Assert(!parsed.TryGetKey(out _), "SystemAction 不应被当作键盘键");
        Assert(!parsed.TryGetMouseButton(out _), "SystemAction 不应被当作鼠标键");
        Assert(parsed.IsValid, "SystemAction: ToggleTouchKeyboard 是合法动作");
        Equal("SystemAction: ToggleTouchKeyboard", parsed.ToString(), "ToString 规范形式");
        Equal(ActionBinding.System(SystemActionType.ToggleTouchKeyboard), parsed, "System 工厂与解析结果相等");

        Assert(ActionBinding.TryParse("systemaction: toggletouchkeyboard", out var lower), "种类与值均忽略大小写");
        Equal(parsed, lower, "小写解析结果相同");
        Assert(ActionBinding.TryParse("SystemAction = ToggleTouchKeyboard", out var withEquals), "等号分隔符也可用");
        Equal(parsed, withEquals, "等号解析结果相同");
        Assert(!ActionBinding.TryParse("SystemAction: None", out _), "SystemAction: None 非法");
        Assert(!ActionBinding.TryParse("SystemAction: 1", out _), "SystemAction 不接受数字");
        Assert(!ActionBinding.TryParse("SystemAction: NotAThing", out _), "未知系统动作非法");
        AssertThrows<ArgumentOutOfRangeException>(() => ActionBinding.System(SystemActionType.None), "System(None) 应被拒绝");

        Assert(ConfigStore.ValidActionNames.Contains("SystemAction"), "合法动作种类包含 SystemAction");
        Assert(ConfigStore.IsValidActionBinding("SystemAction: ToggleTouchKeyboard"), "ConfigStore 认可该动作文本");

        // JSON 字符串往返。
        var config = DefaultConfig.Create();
        config.Bindings["West"] = parsed;
        var json = ConfigJson.SerializeConfig(config);
        Assert(json.Contains("\"West\": \"SystemAction: ToggleTouchKeyboard\"", StringComparison.Ordinal),
            "SystemAction 序列化为可读字符串");
        var back = ConfigJson.DeserializeConfig(json);
        Assert(back is not null, "带 SystemAction 的配置应能反序列化");
        Equal(parsed, back!.Bindings["West"], "SystemAction JSON 往返一致");
        Equal(0, ConfigValidator.Validate(back).Count, "带合法 SystemAction 的配置应通过校验");

        var objectForm = ConfigJson.DeserializeConfig("""
                                                       {"schemaVersion":3,"bindings":{"West":{"kind":"SystemAction","value":"ToggleTouchKeyboard"}}}
                                                       """);
        Assert(objectForm is not null && objectForm.Bindings["West"] == parsed, "对象形式 kind/value 也能解析 SystemAction");

        // 映射：按下沿只调用一次 SystemAction，长按不重复，抬起没有对应 up。
        var mapper = new InputMapper(config);
        var injector = new RecordingInjector();
        mapper.Process(Connected(ControllerButton.West), injector);
        Equal(1, injector.SystemActions.Count, "West 按下应触发一次 SystemAction");
        Equal(SystemActionType.ToggleTouchKeyboard, injector.SystemActions[0], "触发的是 ToggleTouchKeyboard");
        Equal(0, injector.KeyEvents.Count(e => e.Down), "SystemAction 不应注入任何键盘 down");
        mapper.Process(Connected(ControllerButton.West), injector);
        Equal(1, injector.SystemActions.Count, "长按 West 不得重复触发 SystemAction");
        mapper.Process(Connected(), injector);
        Equal(0, injector.KeyEvents.Count(e => !e.Down), "SystemAction 抬起不发送键盘 up");
        mapper.Process(Connected(ControllerButton.West), injector);
        Equal(2, injector.SystemActions.Count, "松开再按 West 再次触发 SystemAction");

        // 左扳机层里也能使用 SystemAction。
        var layered = DefaultConfig.Create();
        layered.LeftTriggerHold.Enabled = true;
        layered.LeftTriggerHold.Bindings["RightShoulder"] = parsed;
        var layerMapper = new InputMapper(layered);
        var layerInjector = new RecordingInjector();
        layerMapper.Process(Analog(leftTrigger: 0.7), layerInjector);
        layerMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.RightShoulder), layerInjector);
        Equal(1, layerInjector.SystemActions.Count, "左扳机层中的 SystemAction 也能触发");
        Equal(0, layerInjector.MouseEvents.Count, "左扳机层激活后 R1 不再触发基础鼠标左键");
    }

    private static void TestLeftPadClickGatePure()
    {
        Equal(120, LeftPadClickGate.LeftScrollGuardMs, "LeftScrollGuardMs = 120");
        Equal(75, LeftPadClickGate.LeftClickMinIntervalMs, "LeftClickMinIntervalMs = 75");

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gate = new LeftPadClickGate(clock);

        // 1) 无滚动活动：第一次按压被接受，按住期间 IsScrollPaused=true，重复 down 不再接受。
        Assert(gate.OnPressDown(), "没有滚动活动时第一次按压应被接受");
        Assert(gate.IsAcceptedPressHeld && gate.IsScrollPaused, "被接受的按压按住期间应暂停左板滚轮输出");
        Assert(!gate.OnPressDown(), "同一按压的重复 down 返回 false");
        Assert(gate.OnPressUp(), "被接受按压的抬起返回 true");
        Assert(!gate.IsScrollPaused && !gate.IsAcceptedPressHeld, "抬起后解除滚轮暂停");
        Assert(!gate.OnPressUp(), "没有按下时 OnPressUp 返回 false");

        // 2) 滚动活动后 120ms 内按压被静默抑制；直到物理抬起都不补发。
        clock.Advance(TimeSpan.FromMilliseconds(100));
        gate.RegisterScrollActivity();
        clock.Advance(TimeSpan.FromMilliseconds(119));
        Assert(!gate.OnPressDown(), "滚动活动后 119.999ms 内的按压必须被抑制");
        Assert(gate.IsSuppressedUntilRelease, "被抑制的按压标记为等待物理抬起");
        Assert(!gate.IsAcceptedPressHeld && !gate.IsScrollPaused, "被抑制的按压不暂停滚轮");
        Assert(!gate.OnPressDown(), "被抑制期间重复 down 仍为 false");
        Assert(!gate.OnPressUp(), "被抑制的按压抬起返回 false（没有可抬起的动作）");
        Assert(!gate.IsSuppressedUntilRelease, "物理抬起后清除抑制标记");
        Assert(!gate.OnPressDown(), "滚动活动后 120ms 内的新按压仍被抑制（不补发）");
        gate.OnPressUp();
        clock.Advance(TimeSpan.FromMilliseconds(1)); // 距滚动活动正好 120ms
        Assert(gate.OnPressDown(), "满 120ms 后左板按压恢复可接受");
        gate.OnPressUp();

        // 3) 75ms 防按压弹跳：距上一次被接受的按下不足 75ms 的新按压被抑制到抬起。
        clock.Advance(TimeSpan.FromMilliseconds(200));
        var clock2 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var bounceGate = new LeftPadClickGate(clock2);
        Assert(bounceGate.OnPressDown(), "防抖门第一次按压被接受");
        bounceGate.OnPressUp();
        clock2.Advance(TimeSpan.FromMilliseconds(74));
        Assert(!bounceGate.OnPressDown(), "距上次接受仅 74ms 的按压判为弹跳被抑制");
        Assert(bounceGate.OnPressUp() == false, "弹跳按压抬起不产生动作");
        Assert(!bounceGate.OnPressDown(), "同一弹跳按压抬起后仍不足 75ms 时再次按下仍被抑制");
        bounceGate.OnPressUp();
        clock2.Advance(TimeSpan.FromMilliseconds(1)); // 距上一次被接受的按下 75ms
        Assert(bounceGate.OnPressDown(), "满 75ms 后允许下一次左板按压");
        bounceGate.OnPressUp();

        // 4) 接受按压期间不更新滚动保护：按住时 IsScrollPaused=true，抬起后立即恢复可接受（仍需 75ms 间隔）。
        var clock3 = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var holdGate = new LeftPadClickGate(clock3);
        Assert(holdGate.OnPressDown(), "初始按压被接受");
        holdGate.RegisterScrollActivity(); // 即使外部错误地报告滚动，也不影响按住状态
        Assert(holdGate.IsScrollPaused && holdGate.IsAcceptedPressHeld, "按住期间滚动始终暂停");
        clock3.Advance(TimeSpan.FromMilliseconds(500));
        Assert(holdGate.OnPressUp(), "按住 500ms 后抬起返回 true");
        clock3.Advance(TimeSpan.FromMilliseconds(1));
        Assert(holdGate.OnPressDown(), "抬起后只要过了 75ms 即可再次接受");
        holdGate.OnPressUp();

        // 5) Reset 清空全部状态（配置切换/断连）。
        var resetClock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var resetGate = new LeftPadClickGate(resetClock);
        resetGate.RegisterScrollActivity();
        Assert(!resetGate.OnPressDown(), "Reset 前滚动保护生效");
        resetGate.Reset();
        Assert(!resetGate.IsSuppressedUntilRelease && !resetGate.IsAcceptedPressHeld && !resetGate.IsScrollPaused,
            "Reset 清除门控全部状态");
        Assert(resetGate.OnPressDown(), "Reset 后不受旧滚动活动影响");
        resetGate.OnPressUp();
    }

    private static ControllerState Analog(
        double leftTrigger = 0,
        double rightTrigger = 0,
        double rightX = 0,
        double rightY = 0,
        ControllerButton buttons = ControllerButton.None,
        TouchpadState left = default,
        TouchpadState right = default)
    {
        return new ControllerState(true, "Steam Controller", buttons, left, right)
        {
            LeftTrigger = leftTrigger,
            RightTrigger = rightTrigger,
            RightStickX = rightX,
            RightStickY = rightY,
        };
    }

    private static void TestTrackpadClickIntegration()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var config = DefaultConfig.Create();
        config.Bindings["LeftTrackpadClick"] = ActionBinding.Mouse(MouseButtonKind.Right);
        config.MouseSensitivity = 100.0;
        config.MouseDeadzone = 0.0;
        config.ScrollSensitivity = 10.0;
        var haptic = new RecordingHapticFeedback();
        var injector = new RecordingInjector();
        var mapper = new InputMapper(config, haptic, clock);

        // 1) 右板按压 → 鼠标左键 + Right 侧 CLICK_STRONG 触觉。
        mapper.Process(Connected(ControllerButton.RightTrackpadClick), injector);
        Equal(1, injector.PressedMouseButtons.Count(b => b == MouseButtonKind.Left), "右板按压默认按下鼠标左键");
        Equal(1, haptic.Clicks.Count, "右板按压应触发一次 PulseTrackpadClick");
        Equal(TrackpadSide.Right, haptic.Clicks[0].Side, "右板按压触觉寻址 Right 侧");
        Equal(TrackpadHapticStrength.Medium, haptic.Clicks[0].Strength, "按压触觉使用配置的强度");
        mapper.Process(Connected(ControllerButton.RightTrackpadClick), injector);
        Equal(1, haptic.Clicks.Count, "长按右板不重复触发点击触觉");
        mapper.Process(Connected(), injector);
        Assert(injector.PressedMouseButtons.Count == 0, "松开右板按压抬起鼠标左键");
        mapper.ResetAndRelease(injector);

        // 2) 左板按压：没有滚动活动时直接接受，按下鼠标右键 + Left 侧 CLICK_STRONG。
        mapper.Process(Connected(left: Pad(0.5, 0.5)), injector);
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.5)), injector);
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "左板按压默认按下鼠标右键");
        Equal(1, haptic.Clicks.Count(c => c.Side == TrackpadSide.Left), "左板按压触发 Left 侧 CLICK_STRONG 触觉");
        mapper.Process(Connected(left: Pad(0.5, 0.5)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "松开左板按压抬起鼠标右键");

        // 3) 滚动活动后的左板按压被门控拦截：无右键、无触觉，直到抬起都不补发。
        injector.ClearLog();
        var clicksBefore = haptic.Clicks.Count;
        mapper.Process(Connected(left: Pad(0.5, 0.5625)), injector); // dy=0.0625*10=0.625 格，未满一格也会登记滚动活动
        Equal(0, injector.Wheels.Count, "0.625 格不足一格不发出滚轮");
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.5625)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "滚动活动后立即左板按压被抑制，不按右键");
        Equal(clicksBefore, haptic.Clicks.Count, "被门控拦截的左板按压不触发 CLICK_STRONG 触觉");
        Assert(injector.MouseEvents.Count == 0, "被拦截的按压不产生任何鼠标键事件");
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.5625)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "按住被拦截的按压期间仍不补发");
        mapper.Process(Connected(left: Pad(0.5, 0.5625)), injector);
        Assert(injector.MouseEvents.Count == 0, "被拦截的按压抬起也不补发任何事件");

        // 4) 等满 120ms 后重新按下被接受；按住期间暂停左板滚轮输出，抬起后清空余量恢复。
        clock.Advance(TimeSpan.FromMilliseconds(50));
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.5625)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "距滚动活动 50ms 仍被抑制");
        mapper.Process(Connected(left: Pad(0.5, 0.5625)), injector);
        clock.Advance(TimeSpan.FromMilliseconds(70)); // 共 120ms
        var wheelsBeforeAccept = injector.Wheels.Count;
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.5625)), injector);
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "满 120ms 后左板按压被接受并按下右键");
        Equal(clicksBefore + 1, haptic.Clicks.Count, "被接受的左板按压触发一次 CLICK_STRONG");
        Equal(TrackpadSide.Left, haptic.Clicks[^1].Side, "左板按压触觉寻址 Left 侧");

        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.625)), injector);
        Equal(wheelsBeforeAccept, injector.Wheels.Count, "已接受左板右键按住期间暂停左板滚轮输出");
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "按住期间右键保持按下");
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.625)), injector);
        Equal(wheelsBeforeAccept, injector.Wheels.Count, "暂停期间持续移动也不输出滚轮");

        mapper.Process(Connected(left: Pad(0.5, 0.625)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "抬起后释放鼠标右键");
        Equal(wheelsBeforeAccept, injector.Wheels.Count, "抬起当帧不瞬间喷出按住期间累积的滚轮");

        mapper.Process(Connected(left: Pad(0.5, 0.775)), injector); // dy=0.15*10=1.5 格
        Assert(injector.Wheels.Count > wheelsBeforeAccept, "抬起后清空余量并恢复左板滚轮输出");

        // 5) 抬起后紧接着 75ms 内的按压被当作弹跳抑制。
        mapper.Process(Connected(left: Pad(0.5, 0.775)), injector);
        var clicksBeforeBounce = haptic.Clicks.Count;
        clock.Advance(TimeSpan.FromMilliseconds(10));
        mapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.5, 0.775)), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Right), "距上次接受不足 75ms 的按压被当作弹跳抑制");
        Equal(clicksBeforeBounce, haptic.Clicks.Count, "弹跳按压不触发触觉");
        mapper.Process(Connected(left: Pad(0.5, 0.775)), injector);

        // 6) 关闭触觉时按压照常注入，但不发任何点击触觉。
        var offConfig = DefaultConfig.Create();
        offConfig.Bindings["LeftTrackpadClick"] = ActionBinding.Mouse(MouseButtonKind.Right);
        offConfig.TrackpadHapticsEnabled = false;
        var offHaptic = new RecordingHapticFeedback();
        var offInjector = new RecordingInjector();
        var offMapper = new InputMapper(offConfig, offHaptic, clock);
        offMapper.Process(Connected(ControllerButton.RightTrackpadClick), offInjector);
        Assert(offInjector.PressedMouseButtons.Contains(MouseButtonKind.Left), "关闭触觉不影响右板按压映射");
        offMapper.Process(Connected(ControllerButton.LeftTrackpadClick), offInjector);
        Assert(offInjector.PressedMouseButtons.Contains(MouseButtonKind.Right), "关闭触觉不影响左板按压映射");
        Equal(0, offHaptic.Clicks.Count, "TrackpadHapticsEnabled=false 时按压不触发任何触觉");

        // 7) 右板点击的 18px 防误拖点击锁仍然生效。
        var dampConfig = DefaultConfig.Create();
        dampConfig.MouseSensitivity = 100.0;
        dampConfig.MouseDeadzone = 0.0;
        var dampInjector = new RecordingInjector();
        var dampMapper = new InputMapper(dampConfig);
        dampMapper.Process(Connected(right: Pad(0.5, 0.5)), dampInjector);
        dampMapper.Process(Connected(ControllerButton.RightTrackpadClick, right: Pad(0.5, 0.5)), dampInjector);
        var movesBefore = dampInjector.Moves.Count;
        dampMapper.Process(Connected(ControllerButton.RightTrackpadClick, right: Pad(0.5, 0.6)), dampInjector); // 10px
        Equal(movesBefore, dampInjector.Moves.Count, "右板点击后 10px（<18px）抖动被点击锁冻结，不移动光标");
        dampMapper.Process(Connected(ControllerButton.RightTrackpadClick, right: Pad(0.5, 0.7)), dampInjector); // 累计 20px
        Assert(dampInjector.Moves.Count > movesBefore, "超过 18px 后解除点击锁并平滑进入拖拽");

        // 8) 回归：默认死区 0.0005 + 默认滚轮灵敏度 32 下，拇指落板按压产生 0.01~0.03 微抖不得激活 120ms 滚动门控，
        //    必须成功触发鼠标右键；只有真正滚出刻度（>=1 格）后 120ms 内按压才拦截。
        var jitterClock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var jitterConfig = DefaultConfig.Create(); // MouseDeadzone=0.0005, ScrollSensitivity=32
        jitterConfig.Bindings["LeftTrackpadClick"] = ActionBinding.Mouse(MouseButtonKind.Right);
        var jitterHaptic = new RecordingHapticFeedback();
        var jitterInjector = new RecordingInjector();
        var jitterMapper = new InputMapper(jitterConfig, jitterHaptic, jitterClock);

        jitterMapper.Process(Connected(left: Pad(0.500, 0.500)), jitterInjector);
        jitterClock.Advance(TimeSpan.FromMilliseconds(8));
        jitterMapper.Process(Connected(left: Pad(0.506, 0.515)), jitterInjector); // 约 0.016，越过 0.0005 死区但不足 1 格且 < 0.06
        jitterClock.Advance(TimeSpan.FromMilliseconds(8));
        jitterMapper.Process(Connected(left: Pad(0.510, 0.525)), jitterInjector); // 相对原点约 0.027（0.8 格），仍无滚轮刻度
        Equal(0, jitterInjector.Wheels.Count, "0.01~0.03 落板微抖不应产出滚轮刻度");
        jitterClock.Advance(TimeSpan.FromMilliseconds(10));
        jitterMapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.510, 0.525)), jitterInjector);
        Assert(jitterInjector.PressedMouseButtons.Contains(MouseButtonKind.Right),
            "手指落板微抖（0.01~0.03 偏移）后立刻轻按左触摸板必须成功触发鼠标右键");
        Equal(1, jitterHaptic.Clicks.Count(c => c.Side == TrackpadSide.Left), "成功触发右键伴随 Left 侧点击触觉");
        jitterMapper.Process(Connected(left: Pad(0.510, 0.525)), jitterInjector);
        Assert(!jitterInjector.PressedMouseButtons.Contains(MouseButtonKind.Right), "松开左板按压抬起鼠标右键");

        // 真正滑动滚出 >= 1 格刻度（0.04 * 32 = 1.28 → 1 格，即使位移 < 0.06）必须激活 120ms 保护窗。
        jitterClock.Advance(TimeSpan.FromMilliseconds(100));
        jitterMapper.Process(Connected(left: Pad(0.510, 0.565)), jitterInjector);
        Equal(1, jitterInjector.Wheels.Count, "真正滑动 0.04 应滚出 1 格垂直刻度");
        jitterClock.Advance(TimeSpan.FromMilliseconds(20));
        jitterMapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.510, 0.565)), jitterInjector);
        Assert(!jitterInjector.PressedMouseButtons.Contains(MouseButtonKind.Right),
            "真正滚出刻度后 120ms 内的左板按压必须被门控拦截");
        jitterMapper.Process(Connected(left: Pad(0.510, 0.565)), jitterInjector);

        // 停顿超过 120ms（手指不离板）后再有 0.01 微抖，不应因旧滚动起点被再次拦死，轻按必须成功。
        jitterClock.Advance(TimeSpan.FromMilliseconds(125));
        jitterMapper.Process(Connected(left: Pad(0.515, 0.573)), jitterInjector); // 距上次滚动终点约 0.0094
        jitterMapper.Process(Connected(ControllerButton.LeftTrackpadClick, left: Pad(0.515, 0.573)), jitterInjector);
        Assert(jitterInjector.PressedMouseButtons.Contains(MouseButtonKind.Right),
            "滚动结束超过 120ms 后再遇微抖，轻按左触摸板仍必须成功触发右键");
        jitterMapper.Process(Connected(left: Pad(0.515, 0.573)), jitterInjector);
    }

    private static void TestLeftTriggerHoldLayer()
    {
        // 0) 默认配置端到端：不按 LT 时 A=Return / B=Escape；按住 LT >= 0.65 时 A=Space / B=Backspace；松开 LT <= 0.45 恢复且绝不卡键。
        var defaultMapper = new InputMapper(DefaultConfig.Create());
        var defaultInjector = new RecordingInjector();
        defaultMapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.South), defaultInjector);
        Assert(defaultInjector.PressedKeys.Contains(VirtualKeyCode.Return), "不按 LT 时 A (South) → Return");
        defaultMapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.East), defaultInjector);
        Assert(!defaultInjector.PressedKeys.Contains(VirtualKeyCode.Return), "松开 A 后 Return 抬起");
        Assert(defaultInjector.PressedKeys.Contains(VirtualKeyCode.Escape), "不按 LT 时 B (East) → Escape");
        defaultMapper.Process(Analog(leftTrigger: 0.0), defaultInjector);
        Equal(0, defaultInjector.PressedKeys.Count, "松开 B 后无按键残留");

        defaultMapper.Process(Analog(leftTrigger: 0.65), defaultInjector);
        Assert(defaultMapper.IsLeftTriggerLayerActive, "默认配置按住 LT >= 0.65 进入 LT 组合键层");
        defaultMapper.Process(Analog(leftTrigger: 0.65, buttons: ControllerButton.South), defaultInjector);
        Assert(defaultInjector.PressedKeys.Contains(VirtualKeyCode.Space), "按住 LT 后 A (South) → Space");
        Assert(!defaultInjector.PressedKeys.Contains(VirtualKeyCode.Return), "按住 LT 后 A 不再触发 Return");
        defaultMapper.Process(Analog(leftTrigger: 0.65, buttons: ControllerButton.East), defaultInjector);
        Assert(!defaultInjector.PressedKeys.Contains(VirtualKeyCode.Space), "松开 A 后 Space 抬起");
        Assert(defaultInjector.PressedKeys.Contains(VirtualKeyCode.Backspace), "按住 LT 后 B (East) → Backspace");

        // 按住 B (Backspace) 时把 LT 松开到 ExitThreshold (0.45) 以下：Backspace 立即抬起且不卡键，B 也不误触发 Escape。
        defaultMapper.Process(Analog(leftTrigger: 0.449, buttons: ControllerButton.East), defaultInjector);
        Assert(!defaultMapper.IsLeftTriggerLayerActive, "LT <= 0.45（低于退出阈值）退出 LT 组合键层");
        Equal(0, defaultInjector.PressedKeys.Count, "退出瞬间 Backspace 立即抬起且不误触发 Escape（绝不卡键）");
        defaultMapper.Process(Analog(leftTrigger: 0.0), defaultInjector);
        defaultMapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.East), defaultInjector);
        Assert(defaultInjector.PressedKeys.Contains(VirtualKeyCode.Escape), "松开后重新按 B 恢复 Escape");
        defaultMapper.Process(Analog(leftTrigger: 0.0), defaultInjector);
        Equal(0, defaultInjector.PressedKeys.Count, "最终释放后无残留按键");

        // 1) 手动关闭：扳机值再高也不会切层。
        var disabled = DefaultConfig.Create();
        disabled.LeftTriggerHold.Enabled = false;
        var disabledMapper = new InputMapper(disabled);
        var disabledInjector = new RecordingInjector();
        disabledMapper.Process(Analog(leftTrigger: 0.95, buttons: ControllerButton.RightShoulder), disabledInjector);
        Assert(!disabledMapper.IsLeftTriggerLayerActive, "LeftTriggerHold 关闭时不切层");
        Assert(disabledInjector.PressedMouseButtons.Contains(MouseButtonKind.Left), "关闭时 R1 仍走基础左键");

        var config = DefaultConfig.Create();
        config.LeftTriggerHold.Enabled = true;
        config.LeftTriggerHold.Bindings["RightShoulder"] = ActionBinding.Key(VirtualKeyCode.F13);
        config.LeftTriggerHold.Bindings["South"] = ActionBinding.Key(VirtualKeyCode.Tab);
        var injector = new RecordingInjector();
        var mapper = new InputMapper(config);

        // 2) 迟滞进入：0.649 不进入，0.65 进入。
        mapper.Process(Analog(leftTrigger: 0.649), injector);
        Assert(!mapper.IsLeftTriggerLayerActive, "低于 EnterThreshold 0.65 不进入修饰层");
        mapper.Process(Analog(leftTrigger: 0.65), injector);
        Assert(mapper.IsLeftTriggerLayerActive, "达到 EnterThreshold 0.65 进入修饰层");
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13) && injector.PressedKeys.Count == 0,
            "进入修饰层本身不触发任何键（没有按住键时）");

        // 3) 修饰层激活后，R1 → F13（不是基础左键）。
        mapper.Process(Analog(leftTrigger: 0.65, buttons: ControllerButton.RightShoulder), injector);
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.F13), "修饰层内 R1 映射为 F13");
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "修饰层内 R1 不触发基础左键");
        mapper.Process(Analog(leftTrigger: 0.65), injector);
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13), "修饰层内松开 R1 抬起 F13");

        // 4) 退出迟滞：0.51 仍留在修饰层，0.449 退出并回到基础层。
        mapper.Process(Analog(leftTrigger: 0.51, buttons: ControllerButton.RightShoulder), injector);
        Assert(mapper.IsLeftTriggerLayerActive, "0.51 位于 0.45~0.65 迟滞带内仍保持修饰层");
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.F13), "迟滞带内 R1 仍是 F13");
        mapper.Process(Analog(leftTrigger: 0.45, buttons: ControllerButton.RightShoulder), injector);
        Assert(mapper.IsLeftTriggerLayerActive, "等于 ExitThreshold 0.45 仍保持修饰层");
        mapper.Process(Analog(leftTrigger: 0.449, buttons: ControllerButton.RightShoulder), injector);
        Assert(!mapper.IsLeftTriggerLayerActive, "低于 ExitThreshold 0.45 退出修饰层");

        // 退出瞬间正在按住 F13：必须被抬起 + 重播种；仍按住的 R1 不得立刻以基础层补发左键。
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13), "退出修饰层时立即抬起旧层的 F13");
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "退出修饰层不会把仍按住的 R1 误触发为基础左键");
        mapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.RightShoulder), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "松开 R1 时也只清除抑制，不补发左键");
        mapper.Process(Analog(leftTrigger: 0.0), injector);
        mapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.RightShoulder), injector);
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "松开后重新按 R1 才走基础层左键");
        mapper.Process(Analog(leftTrigger: 0.0), injector);
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "基础层松开 R1 抬起左键");

        // 5) 按住基础层的 R1 时切进修饰层：必须先抬起基础左键，且不得把仍按住的 R1 误触发成 F13。
        mapper.Process(Analog(leftTrigger: 0.0, buttons: ControllerButton.RightShoulder), injector);
        Assert(injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "切换前按住基础左键");
        injector.ClearLog();
        mapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.RightShoulder), injector);
        Assert(mapper.IsLeftTriggerLayerActive, "按住 R1 时扳机越过阈值进入修饰层");
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "切层立即抬起旧层按住的基础左键（不卡键）");
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13), "仍按住的 R1 切层后不误触发新层的 F13");
        mapper.Process(Analog(leftTrigger: 0.7), injector);
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13) && !injector.PressedMouseButtons.Contains(MouseButtonKind.Left),
            "松开被抑制的 R1 不产生任何 up 副作用");
        mapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.RightShoulder), injector);
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.F13), "松开后重新按 R1 才触发新层 F13");

        // 6) 再次切回基础层（按住 F13 时扳机降下去）：F13 被抬起，且不误弹回基础左键。
        mapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.RightShoulder), injector);
        injector.ClearLog();
        mapper.Process(Analog(leftTrigger: 0.3, buttons: ControllerButton.RightShoulder), injector);
        Assert(!mapper.IsLeftTriggerLayerActive, "扳机低于 0.45 退出修饰层");
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13), "切回基础层立即抬起修饰层 F13");
        Assert(!injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "仍按住的 R1 不会误弹回基础左键");
        mapper.Process(Analog(leftTrigger: 0.0), injector);
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13) && !injector.PressedMouseButtons.Contains(MouseButtonKind.Left),
            "抬起被抑制的 R1 无 up 副作用");

        // 7) FallthroughToBase=true：层内未绑定的 DPadUp 仍走基础 Up；显式 None 则吞掉。
        config.LeftTriggerHold.Bindings["DPadDown"] = ActionBinding.None;
        var fallMapper = new InputMapper(config);
        var fallInjector = new RecordingInjector();
        fallMapper.Process(Analog(leftTrigger: 0.7), fallInjector);
        fallMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.DPadUp), fallInjector);
        Assert(fallInjector.PressedKeys.Contains(VirtualKeyCode.Up), "FallthroughToBase=true：层内未绑定的键回退基础绑定");
        fallMapper.Process(Analog(leftTrigger: 0.7), fallInjector);
        fallMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.DPadDown), fallInjector);
        Assert(fallInjector.PressedKeys.Count == 0, "层内显式 None 的绑定吞掉该键，不回退基础绑定");
        fallMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.South), fallInjector);
        Assert(fallInjector.PressedKeys.Contains(VirtualKeyCode.Tab), "层内绑定的 South → Tab 生效");

        // 8) FallthroughToBase=false：层内未绑定的键一律不触发（连基础绑定也不触发）。
        config.LeftTriggerHold.FallthroughToBase = false;
        var strictMapper = new InputMapper(config);
        var strictInjector = new RecordingInjector();
        strictMapper.Process(Analog(leftTrigger: 0.7), strictInjector);
        strictMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.DPadUp), strictInjector);
        Assert(strictInjector.PressedKeys.Count == 0 && strictInjector.PressedMouseButtons.Count == 0,
            "FallthroughToBase=false 时层内未绑定的 DPadUp 不触发任何动作");
        strictMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.DPadUp | ControllerButton.RightShoulder), strictInjector);
        Assert(strictInjector.PressedKeys.Contains(VirtualKeyCode.F13), "FallthroughToBase=false 时层内已绑定键仍正常触发");

        // 9) 迟滞带内来回抖动不得反复切层（不会反复抬起/按下）。
        var bounceMapper = new InputMapper(config);
        var bounceInjector = new RecordingInjector();
        bounceMapper.Process(Analog(leftTrigger: 0.7), bounceInjector);
        bounceMapper.Process(Analog(leftTrigger: 0.7, buttons: ControllerButton.RightShoulder), bounceInjector);
        Assert(bounceInjector.PressedKeys.Contains(VirtualKeyCode.F13), "抖动测试：按住 F13");
        for (var i = 0; i < 5; i++)
        {
            bounceMapper.Process(Analog(leftTrigger: i % 2 == 0 ? 0.5 : 0.6, buttons: ControllerButton.RightShoulder), bounceInjector);
        }

        Assert(bounceMapper.IsLeftTriggerLayerActive, "在 0.5/0.6 迟滞带内抖动不会退出修饰层");
        Assert(bounceInjector.PressedKeys.Contains(VirtualKeyCode.F13), "迟滞带内抖动不会打断正在按住的 F13");
    }

    private static (double X, double Y) StickAt(double angleDegrees, double magnitude = 1.0)
    {
        var radians = angleDegrees * Math.PI / 180.0;
        return (Math.Sin(radians) * magnitude, -Math.Cos(radians) * magnitude);
    }

    private static void TestRadialMenuStateMachine()
    {
        // 纯几何函数。
        Near(0.0, RadialMenuStateMachine.WrapDegrees(0), 0.0, "Wrap 0 = 0");
        Near(-180.0, RadialMenuStateMachine.WrapDegrees(180), 0.0, "Wrap 180 = -180");
        Near(-170.0, RadialMenuStateMachine.WrapDegrees(190), 0.0, "Wrap 190 = -170");
        Near(170.0, RadialMenuStateMachine.WrapDegrees(-190), 0.0, "Wrap -190 = 170");
        Near(0.0, RadialMenuStateMachine.WrapDegrees(360), 0.0, "Wrap 360 = 0");
        Near(-180.0, RadialMenuStateMachine.WrapDegrees(540), 0.0, "Wrap 540 = -180");
        Equal(0, RadialMenuStateMachine.GetSectorIndex(0), "0° → 扇区 0（正上）");
        Equal(1, RadialMenuStateMachine.GetSectorIndex(45), "45° → 扇区 1（右上）");
        Equal(2, RadialMenuStateMachine.GetSectorIndex(90), "90° → 扇区 2（正右）");
        Equal(3, RadialMenuStateMachine.GetSectorIndex(135), "135° → 扇区 3（右下）");
        Equal(4, RadialMenuStateMachine.GetSectorIndex(180), "180° → 扇区 4（正下）");
        Equal(5, RadialMenuStateMachine.GetSectorIndex(-135), "-135° → 扇区 5（左下）");
        Equal(6, RadialMenuStateMachine.GetSectorIndex(-90), "-90° → 扇区 6（正左）");
        Equal(7, RadialMenuStateMachine.GetSectorIndex(-45), "-45° → 扇区 7（左上）");
        Equal(0, RadialMenuStateMachine.GetSectorIndex(22.4), "22.4° 仍在扇区 0");
        Equal(1, RadialMenuStateMachine.GetSectorIndex(22.6), "22.6° 进入扇区 1");
        Near(0.0, RadialMenuStateMachine.RelativeAngle(0, -1), 0.001, "正上（x=0,y=-1）→ 0°");
        Near(90.0, RadialMenuStateMachine.RelativeAngle(1, 0), 0.001, "正右 → 90°");
        Near(-180.0, RadialMenuStateMachine.RelativeAngle(0, 1), 0.001, "正下 → -180°");
        Near(-90.0, RadialMenuStateMachine.RelativeAngle(-1, 0), 0.001, "正左 → -90°");

        var haptic = new RecordingHapticFeedback();
        var machine = new RadialMenuStateMachine(new RadialMenuOptions(), haptic);
        Equal(8, RadialMenuStateMachine.SectorCount, "扇区数量固定 8");

        var before = machine.Update(0.64, 0, -1);
        Assert(!before.SessionOpened && !machine.IsOpen, "扳机低于 0.65 不打开轮盘");
        Equal(0, machine.SessionId, "未打开时 SessionId=0");
        Equal(0, haptic.RadialSelections.Count, "未打开不发轮盘触觉");

        var opened = machine.Update(0.65, 0, -1, TrackpadHapticStrength.High);
        Assert(opened.SessionOpened && opened.SelectionChanged, "达到 0.65 打开会话并立即选中正上扇区");
        Equal(1, machine.SessionId, "第一次打开 SessionId=1");
        Equal<int?>(0, machine.SelectedIndex, "正上是扇区 0");
        Equal(1, haptic.RadialSelections.Count, "打开后选中扇区触发一次 PulseRadialSelectionChanged");
        Equal(TrackpadHapticStrength.High, haptic.RadialSelections[0], "换格触觉使用传入的强度");

        // 换格：0 → 1（45°）。
        var toOne = machine.Update(0.7, StickAt(45).X, StickAt(45).Y);
        Assert(toOne.SelectionChanged && machine.SelectedIndex == 1, "转到 45° 换格到扇区 1");
        Equal(2, haptic.RadialSelections.Count, "换格再次触发轮盘触觉");
        var same = machine.Update(0.7, StickAt(50).X, StickAt(50).Y);
        Assert(!same.SelectionChanged && machine.SelectedIndex == 1, "同一扇区内转动不换格");
        Equal(2, haptic.RadialSelections.Count, "不换格不触发触觉");

        // 角度迟滞 6°：扇区 1 中心 45°，边界 67.5°；要越过 67.5+6=73.5° 才换到扇区 2。
        var insideBand = machine.Update(0.7, StickAt(73.4).X, StickAt(73.4).Y);
        Assert(!insideBand.SelectionChanged && machine.SelectedIndex == 1, "边界外 5.9° 迟滞带内保持扇区 1");
        var acrossBand = machine.Update(0.7, StickAt(73.6).X, StickAt(73.6).Y);
        Assert(acrossBand.SelectionChanged && machine.SelectedIndex == 2, "越过边界 + 6° 迟滞才换到扇区 2");
        Equal(3, haptic.RadialSelections.Count, "第二次换格触发触觉");
        // 反向跨边界同样带迟滞。
        var backInside = machine.Update(0.7, StickAt(61.6).X, StickAt(61.6).Y);
        Assert(!backInside.SelectionChanged && machine.SelectedIndex == 2, "反向 61.6° 仍在扇区 2 的迟滞带内");
        var backAcross = machine.Update(0.7, StickAt(61.4).X, StickAt(61.4).Y);
        Assert(backAcross.SelectionChanged && machine.SelectedIndex == 1, "反向越过 61.5° 才回到扇区 1");

        // 中心死区迟滞：InnerDeadzone 0.35，掉到 0.30 以下才取消选择；回到 0.35 才重新选中。
        var nearEdge = machine.Update(0.7, StickAt(45, 0.30).X, StickAt(45, 0.30).Y);
        Assert(nearEdge.SelectedIndex == 1, "0.30 仍处于中心死区迟滞带，保持扇区 1");
        var intoCenter = machine.Update(0.7, StickAt(45, 0.299).X, StickAt(45, 0.299).Y);
        Assert(intoCenter.SelectionChanged && machine.SelectedIndex is null && intoCenter.InDeadzone,
            "摇杆长度掉到 0.30 以下才取消选择（中心死区迟滞）");
        var pulsesAtCenter = haptic.RadialSelections.Count;
        var stillCenter = machine.Update(0.7, StickAt(0, 0.349).X, StickAt(0, 0.349).Y);
        Assert(stillCenter.SelectedIndex is null, "未选中时 0.349 < 0.35 不选中任何扇区");
        Equal(pulsesAtCenter, haptic.RadialSelections.Count, "取消选择/死区内不触发换格触觉");
        var reenter = machine.Update(0.7, 0, -0.35);
        Assert(reenter.SelectedIndex == 0 && reenter.SelectionChanged, "未选中时需要 ≥0.35 才重新选中扇区 0");
        Equal(pulsesAtCenter + 1, haptic.RadialSelections.Count, "重新进入扇区也视为换格并触发触觉");

        // 扳机迟滞：ExitThreshold 0.45；0.45 仍打开，0.449 关闭。
        var stillOpen = machine.Update(0.45, 0, -1);
        Assert(machine.IsOpen, "扳机 0.45 仍保持轮盘打开");
        var closed = machine.Update(0.449, 0, -1);
        Assert(closed.SessionClosed && !machine.IsOpen, "扳机低于 0.45 关闭轮盘");
        Equal<int?>(null, machine.SelectedIndex, "关闭后清空选中扇区");
        Equal(1, machine.SessionId, "关闭不改变 SessionId");
        var closedAgain = machine.Update(0.1, 0, -1);
        Assert(!closedAgain.SessionClosed, "已经关闭时不再重复报告关闭");

        // 重新打开 → SessionId 递增。
        var reopened = machine.Update(0.8, 0, -1);
        Assert(reopened.SessionOpened, "再次越过 0.65 重新打开");
        Equal(2, machine.SessionId, "第二次打开 SessionId=2");

        // 旋转偏移 45°：正上方向映射到扇区 7（原 0 号被顺时针挪到右上）。
        var rotated = new RadialMenuStateMachine(new RadialMenuOptions { RotationOffsetDegrees = 45 });
        var rotatedOpen = rotated.Update(0.7, 0, -1);
        Assert(rotatedOpen.SessionOpened && rotated.SelectedIndex == 7, "RotationOffsetDegrees=45：正上方向 → 扇区 7");
        Near(-45.0, rotated.AngleDegrees, 0.001, "旋转偏移后的相对角度 = -45°");

        // Cancel：立即结束当前会话并清空选择；再次打开 SessionId 继续递增。
        Assert(machine.IsOpen, "Cancel 前轮盘打开");
        Assert(machine.Cancel(), "Cancel 返回 true 表示此前打开");
        Assert(!machine.IsOpen && machine.SelectedIndex is null, "Cancel 后关闭并清空选择");
        Assert(!machine.Cancel(), "重复 Cancel 返回 false");
        var afterCancel = machine.Update(0.7, 0, -1);
        Assert(afterCancel.SessionOpened, "Cancel 后再次越过阈值重新打开");
        Equal(3, machine.SessionId, "Cancel 后重新打开 SessionId=3");

        // NaN 扳机按关闭处理，不抛异常。
        var nanClosed = machine.Update(double.NaN, 0, -1);
        Assert(nanClosed.SessionClosed && !machine.IsOpen, "NaN 扳机视为松开并关闭轮盘");
    }

    private static void TestRadialMenuIntegration()
    {
        var haptic = new RecordingHapticFeedback();
        var host = new RecordingRadialHost();
        var config = DefaultConfig.Create();
        config.RightTriggerHold.Enabled = true;
        config.LeftTriggerHold.Enabled = true;
        config.LeftTriggerHold.Bindings["RightShoulder"] = ActionBinding.Key(VirtualKeyCode.F13);
        var injector = new RecordingInjector();
        var mapper = new InputMapper(config, haptic, radialMenuHost: host);

        // 默认 RightTriggerHold 关闭时，右扳机拉满也不打开轮盘。
        var offConfig = DefaultConfig.Create();
        var offInjector = new RecordingInjector();
        var offMapper = new InputMapper(offConfig, new RecordingHapticFeedback());
        offMapper.Process(Analog(rightTrigger: 0.99, rightY: -1), offInjector);
        Assert(!offMapper.RadialMenu.IsOpen, "RightTriggerHold 默认关闭，不打开轮盘");

        // 左扳机修饰层先激活并按着 F13。
        mapper.Process(Analog(leftTrigger: 0.8), injector);
        Assert(mapper.IsLeftTriggerLayerActive, "左扳机进入修饰层");
        mapper.Process(Analog(leftTrigger: 0.8, buttons: ControllerButton.RightShoulder), injector);
        Assert(injector.PressedKeys.Contains(VirtualKeyCode.F13), "左扳机层内 R1 → F13 已按住");
        injector.ClearLog();

        // 右扳机拉满 → 轮盘打开，优先于左扳机层，并 flush 旧层按键（F13 抬起）。
        var open = Analog(leftTrigger: 0.8, rightTrigger: 0.7, rightY: -1, buttons: ControllerButton.RightShoulder);
        mapper.Process(open, injector);
        Assert(mapper.RadialMenu.IsOpen && mapper.RadialMenu.SessionId == 1, "右扳机打开轮盘会话 1");
        Assert(!mapper.IsLeftTriggerLayerActive, "轮盘打开优先于 LeftTriggerHold：左扳机层被关闭");
        Assert(!injector.PressedKeys.Contains(VirtualKeyCode.F13), "轮盘打开时 flush 旧层按住的 F13（不卡键）");
        Assert(host.Opened.Count == 1 && host.Opened[0] == 1, "IRadialMenuHost.Open 收到 SessionId 1");
        Assert(host.Selections.Count == 1 && host.Selections[0] == (1, 0), "IRadialMenuHost.UpdateSelection 收到扇区 0");
        Equal(1, haptic.RadialSelections.Count, "换格触发 PulseRadialSelectionChanged");

        // 轮盘打开期间左扳机层不得重新激活。
        mapper.Process(Analog(leftTrigger: 0.95, rightTrigger: 0.7, rightY: -1), injector);
        Assert(!mapper.IsLeftTriggerLayerActive, "轮盘打开期间即使左扳机拉满也不激活 LeftTriggerHold");
        // 换格到右侧 → host 再次收到选择更新。
        var right = StickAt(90);
        mapper.Process(Analog(leftTrigger: 0.95, rightTrigger: 0.7, rightX: right.X, rightY: right.Y), injector);
        Equal<int?>(2, mapper.RadialMenu.SelectedIndex, "右摇杆指向正右 → 扇区 2");
        Assert(host.Selections.Count == 2 && host.Selections[1] == (1, 2), "host 收到换格后的扇区 2");

        // 松开右扳机 → 会话关闭，host.Close 收到 SessionId；左扳机仍按住则重新进入左层。
        mapper.Process(Analog(leftTrigger: 0.95, rightTrigger: 0.1), injector);
        Assert(!mapper.RadialMenu.IsOpen, "松开右扳机闭合轮盘");
        Assert(host.Closes.Count == 1 && host.Closes[0] == 1, "host.Close 收到 SessionId 1");
        Assert(mapper.IsLeftTriggerLayerActive, "轮盘关闭后左扳机仍高于阈值可重新进入 LeftTriggerHold");
        Assert(injector.PressedKeys.Count == 0, "轮盘关闭瞬间不会误补发旧按键");

        // 断开/重置：打开中的轮盘也会通知 host.Close。
        mapper.Process(Analog(leftTrigger: 0.0, rightTrigger: 0.8, rightY: -1), injector);
        Assert(mapper.RadialMenu.IsOpen && mapper.RadialMenu.SessionId == 2, "第二次会话 SessionId=2");
        mapper.ResetAndRelease(injector);
        Assert(!mapper.RadialMenu.IsOpen, "ResetAndRelease 关闭轮盘");
        Assert(host.Closes.Count == 2 && host.Closes[1] == 2, "ResetAndRelease 通知 host.Close(SessionId=2)");
    }

    private sealed class RecordingRadialHost : IRadialMenuHost
    {
        public List<int> Opened { get; } = new();
        public List<(int SessionId, int? Index)> Selections { get; } = new();
        public List<int> Closes { get; } = new();

        public void Open(int sessionId, int itemCount)
        {
            Opened.Add(sessionId);
        }

        public void UpdateSelection(int sessionId, int? selectedIndex)
        {
            Selections.Add((sessionId, selectedIndex));
        }

        public void Close(int sessionId, int? selectedIndex)
        {
            Closes.Add(sessionId);
        }
    }

    private static void TestControllerIdentityAndLizardFrames()
    {
        const ushort valve = 0x28DE;
        foreach (var pid in new ushort[] { 0x1102, 0x1142, 0x1302, 0x1303, 0x1304, 0x1305 })
        {
            Assert(Sdl3ControllerBackend.IsPhysicalSteamController(valve, pid, "Steam Controller"),
                $"Valve 物理手柄 PID 0x{pid:X4} 应被识别");
        }

        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x11FF, "Steam Virtual Gamepad"),
            "0x11FF Steam Virtual Gamepad 必须被排除");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x11FF, "Steam Controller"),
            "即使名称像物理手柄，PID 0x11FF 也必须被排除");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x1304, "Steam Virtual Gamepad"),
            "名称含 Steam Virtual Gamepad 的虚拟手柄必须被排除");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x1304, "steam virtual gamepad (Xbox 360)"),
            "Steam Virtual Gamepad 名称匹配忽略大小写");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(0x045E, 0x1304, "Steam Controller"),
            "非 Valve 厂商的同 PID 设备不得误选");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x1306, "Steam Controller"),
            "不在白名单里的 PID 不得误选");
        Assert(!Sdl3ControllerBackend.IsPhysicalSteamController(valve, 0x0000, "Steam Controller"),
            "未知 PID 不得误选");
        Equal((ushort)0x11FF, Sdl3ControllerBackend.SteamVirtualGamepadProductId, "显式虚拟手柄 PID 常量");

        Near(0.0, Sdl3ControllerBackend.NormalizeTrigger(0), 0.0, "扳机轴 0 → 0");
        Near(1.0, Sdl3ControllerBackend.NormalizeTrigger(short.MaxValue), 0.0, "扳机轴 32767 → 1");
        Near(0.0, Sdl3ControllerBackend.NormalizeTrigger(-100), 0.0, "扳机轴负值被钳到 0");
        Near(1.0, Sdl3ControllerBackend.NormalizeTrigger(short.MaxValue), 0.0, "扳机轴上限钳到 1");
        Near(1.0, Sdl3ControllerBackend.NormalizeStick(short.MaxValue), 0.0, "右摇杆轴 32767 → 1");
        Near(-1.0, Sdl3ControllerBackend.NormalizeStick(short.MinValue), 0.0, "右摇杆轴 -32768 → -1");
        Near(0.0, Sdl3ControllerBackend.NormalizeStick(0), 0.0, "右摇杆轴 0 → 0");

        // Lizard Mode 恢复帧：两条 64 字节，[0x01, 0x85 / 0x8E, 0x00…]。
        var frames = TritonLizardModeRestore.CreateFrames();
        Equal(2, frames.Count, "恢复帧共两条");
        Equal(64, frames[0].Length, "第一条恢复帧 64 字节");
        Equal(64, frames[1].Length, "第二条恢复帧 64 字节");
        Equal((byte)0x01, frames[0][0], "恢复帧首字节报告 ID 0x01");
        Equal((byte)0x85, frames[0][1], "第一条是 ID_SET_DEFAULT_DIGITAL_MAPPINGS 0x85");
        Equal((byte)0x01, frames[1][0], "第二条恢复帧首字节报告 ID 0x01");
        Equal((byte)0x8E, frames[1][1], "第二条是 ID_LOAD_DEFAULT_SETTINGS 0x8E");
        Assert(frames[0].Skip(2).All(b => b == 0) && frames[1].Skip(2).All(b => b == 0), "恢复帧剩余 62 字节全为 0");
        Equal((byte)0x85, TritonLizardModeRestore.SetDefaultDigitalMappingsCommand, "命令常量 0x85");
        Equal((byte)0x8E, TritonLizardModeRestore.LoadDefaultSettingsCommand, "命令常量 0x8E");

        // 安全策略：只有 PauseOrSuspend / ProcessExit 且 Steam 未运行才允许恢复。
        Assert(TritonLizardModeRestore.ShouldRestore(ControllerReleaseReason.PauseOrSuspend, true),
            "PauseOrSuspend + restore=true 允许发送恢复帧");
        Assert(TritonLizardModeRestore.ShouldRestore(ControllerReleaseReason.ProcessExit, true),
            "ProcessExit + restore=true 允许发送恢复帧");
        Assert(!TritonLizardModeRestore.ShouldRestore(ControllerReleaseReason.YieldToSteam, true),
            "YieldToSteam 即使误传 restore=true 也绝不发送恢复帧");
        Assert(!TritonLizardModeRestore.ShouldRestore(ControllerReleaseReason.DisconnectOrError, true),
            "DisconnectOrError 不发送恢复帧");
        Assert(!TritonLizardModeRestore.ShouldRestore(ControllerReleaseReason.PauseOrSuspend, false),
            "restore=false 时暂停不发送恢复帧");
        Assert(TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.PauseOrSuspend, SteamState.NoSteam),
            "Steam 未运行 + 暂停 → 请求恢复");
        Assert(TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.ProcessExit, SteamState.NoSteam),
            "Steam 未运行 + 退出 → 请求恢复");
        Assert(!TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.PauseOrSuspend, SteamState.SteamIdle),
            "SteamIdle 时暂停不得恢复");
        Assert(!TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.ProcessExit, SteamState.InGame),
            "InGame 时退出不得恢复");
        Assert(!TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.YieldToSteam, SteamState.NoSteam),
            "YieldToSteam 永远不请求恢复");
        Assert(!TritonLizardModeRestore.ShouldRequestRestore(ControllerReleaseReason.DisconnectOrError, SteamState.NoSteam),
            "DisconnectOrError 不请求恢复");
    }

    private static void TestHapticStrongPriority()
    {
        Equal((byte)0x02, TritonHidHapticFeedback.CommandClickStrong, "command=0x02 CLICK_STRONG 常量");
        var strongRight = TritonHidHapticFeedback.BuildTrackpadClickReport(TrackpadSide.Right, TrackpadHapticStrength.Medium);
        Assert(strongRight.SequenceEqual(new byte[] { 0x82, 0x01, 0x02, 0xFD }),
            "右板按压 Medium 应为 82 01 02 FD（command=0x02 CLICK_STRONG）");
        var strongLeft = TritonHidHapticFeedback.BuildTrackpadClickReport(TrackpadSide.Left, TrackpadHapticStrength.High);
        Assert(strongLeft.SequenceEqual(new byte[] { 0x82, 0x00, 0x02, 0x00 }), "左板 High 应为 82 00 02 00");
        var radial = TritonHidHapticFeedback.BuildRadialSelectionReport(TrackpadHapticStrength.Low);
        Assert(radial.SequenceEqual(new byte[] { 0x82, 0x02, 0x01, 0xFA }), "轮盘换格应为双侧轻 tick 82 02 01 FA");
        Assert(TritonHidHapticFeedback.BuildReport(TrackpadHapticPulse.ClickStrong(TrackpadSide.Right, TrackpadHapticStrength.Medium))
            .SequenceEqual(strongRight), "BuildReport(ClickStrong) 走 0x02 报文");
        Assert(TritonHidHapticFeedback.BuildReport(TrackpadHapticPulse.Tick(TrackpadSide.Right, TrackpadHapticStrength.Medium))
            .SequenceEqual(new byte[] { 0x82, 0x01, 0x01, 0xFD }), "BuildReport(Tick) 仍走 0x01 报文");

        // CLICK_STRONG 优先级：随后到来的普通 tick 不能把它从 pending 槽里挤掉。
        var slots = new HapticPendingSlots();
        slots.Enqueue(TrackpadHapticPulse.Tick(TrackpadSide.Right, TrackpadHapticStrength.Medium));
        slots.Enqueue(TrackpadHapticPulse.ClickStrong(TrackpadSide.Left, TrackpadHapticStrength.High));
        slots.Enqueue(TrackpadHapticPulse.Tick(TrackpadSide.Right, TrackpadHapticStrength.Low));
        Equal(2, slots.Count, "ClickStrong 与 tick 分槽保存，后续 tick 只覆盖 tick 槽");
        Assert(slots.TryDequeue(out var first) && first.Kind == TrackpadHapticPulseKind.ClickStrong, "先出队 CLICK_STRONG（更高优先级）");
        Equal(TrackpadSide.Left, first.Side, "CLICK_STRONG 保留自己的 side");
        Equal(TrackpadHapticStrength.High, first.Strength, "CLICK_STRONG 保留自己的强度");
        Assert(slots.TryDequeue(out var second) && second.Kind == TrackpadHapticPulseKind.Tick, "再出队最新的普通 tick");
        Equal(TrackpadHapticStrength.Low, second.Strength, "普通 tick 同种类只保留最新一次");
        Assert(!slots.TryDequeue(out _), "槽位已空");

        var slots2 = new HapticPendingSlots();
        slots2.Enqueue(TrackpadHapticPulse.Tick(TrackpadSide.Left, TrackpadHapticStrength.Medium));
        slots2.Enqueue(TrackpadHapticPulse.RadialSelection(TrackpadHapticStrength.Medium));
        slots2.Enqueue(TrackpadHapticPulse.ClickStrong(TrackpadSide.Right, TrackpadHapticStrength.Medium));
        Assert(slots2.TryDequeue(out var a) && a.Kind == TrackpadHapticPulseKind.ClickStrong, "优先级：ClickStrong 最先");
        Assert(slots2.TryDequeue(out var b) && b.Kind == TrackpadHapticPulseKind.RadialSelection, "优先级：其次 RadialSelection");
        Assert(slots2.TryDequeue(out var c) && c.Kind == TrackpadHapticPulseKind.Tick, "优先级：Tick 最后");
        slots2.Enqueue(TrackpadHapticPulse.Tick(TrackpadSide.Left, TrackpadHapticStrength.Medium));
        slots2.Clear();
        Assert(!slots2.HasPending && slots2.Count == 0, "Clear 清空全部槽位");
        Assert(slots.TryDequeue(out _) == false, "空槽 TryDequeue 返回 false");

        // 未 Attach 的 TritonHidHapticFeedback 调新方法也必须静默安全。
        using var feedback = new TritonHidHapticFeedback();
        feedback.PulseTrackpadClick(TrackpadSide.Right, TrackpadHapticStrength.High);
        feedback.PulseRadialSelectionChanged(TrackpadHapticStrength.Medium);
        Equal(0L, feedback.WriteCount, "未 Attach 时新触觉方法也不写任何报告");
    }

    private static void TestV1ToV2Migration()
    {
        var dir = NewTempDirectory("v1-migration");
        var path = Path.Combine(dir, "config.json");
        const string v1Json = """
                              {
                                "schemaVersion": 1,
                                "autoStart": true,
                                "steamCoexistenceMode": "Manual",
                                "mouseSensitivity": 2345.5,
                                "mouseDeadzone": 0.003,
                                "scrollSensitivity": 17.25,
                                "invertVerticalScroll": true,
                                "invertHorizontalScroll": true,
                                "trackpadHapticsEnabled": false,
                                "trackpadHapticsStrength": "High",
                                "bindings": {
                                  "RightShoulder": "Key: F13",
                                  "LeftShoulder": "MouseButton: Middle",
                                  "South": "Key: Return",
                                  "L4": "Key: Backspace"
                                }
                              }
                              """;
        File.WriteAllText(path, v1Json);
        var store = new ConfigStore(path);
        var result = store.LoadWithResult();

        Assert(result.LoadedFromDisk && !result.RecoveredFromCorruptFile, "v1 配置应正常加载而不是回退默认");
        Assert(result.MigratedFromV1, "v1 配置应报告 MigratedFromV1=true");
        var migrated = result.Config;
        Equal(3, migrated.SchemaVersion, "v1 链式迁移后 schemaVersion=3");
        Equal(SteamCoexistenceMode.Manual, migrated.SteamCoexistenceMode, "无损保留 Steam 共存模式");
        Near(2345.5, migrated.MouseSensitivity, 0.0, "无损保留鼠标灵敏度");
        Near(0.003, migrated.MouseDeadzone, 0.0, "无损保留鼠标死区");
        Near(17.25, migrated.ScrollSensitivity, 0.0, "无损保留滚轮灵敏度");
        Equal(true, migrated.InvertVerticalScroll, "无损保留垂直反转");
        Equal(true, migrated.InvertHorizontalScroll, "无损保留水平反转");
        Equal(false, migrated.TrackpadHapticsEnabled, "无损保留触觉开关");
        Equal(TrackpadHapticStrength.High, migrated.TrackpadHapticsStrength, "无损保留触觉强度");
        Equal(true, migrated.AutoStart, "无损保留 autoStart");
        Equal(ActionBinding.Key(VirtualKeyCode.F13), migrated.Bindings["RightShoulder"], "既有 RightShoulder 绑定原样保留");
        Equal(ActionBinding.Mouse(MouseButtonKind.Middle), migrated.Bindings["LeftShoulder"], "既有 LeftShoulder 绑定原样保留");
        Equal(ActionBinding.Key(VirtualKeyCode.Return), migrated.Bindings["South"], "既有 South 绑定原样保留");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), migrated.Bindings["L4"], "既有 L4 绑定原样保留");
        Equal(6, migrated.Bindings.Count, "原有 4 条 + 自动补齐右触摸板按压 1 条 + 1 条 View");
        Equal(ActionBinding.Mouse(MouseButtonKind.Left), migrated.Bindings["RightTrackpadClick"], "自动补齐 RightTrackpadClick → 鼠标左键");
        Assert(!migrated.Bindings.ContainsKey("LeftTrackpadClick"), "迁移不再强加 LeftTrackpadClick");
        Equal(ActionBinding.System(SystemActionType.ToggleTouchKeyboard), migrated.Bindings["View"], "自动补齐 View → ToggleTouchKeyboard");
        Equal(true, migrated.LeftTriggerHold.Enabled, "v1 链式迁移到 v3 后默认启用 LeftTriggerHold");
        Equal(2, migrated.LeftTriggerHold.Bindings.Count, "v1 链式迁移到 v3 自动补齐默认 LT 组合键");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), migrated.LeftTriggerHold.Bindings["East"], "v1 迁移补齐 LT+B=Backspace");
        Equal(ActionBinding.Key(VirtualKeyCode.Space), migrated.LeftTriggerHold.Bindings["South"], "v1 迁移补齐 LT+A=Space");
        Equal(false, migrated.RightTriggerHold.Enabled, "迁移后 RightTriggerHold 默认关闭");
        Equal(true, migrated.LeftTriggerHold.FallthroughToBase, "迁移后 LeftTriggerHold 默认值完整");
        Near(0.35, migrated.RightTriggerHold.RadialMenu.InnerDeadzone, 0.0, "迁移后 RadialMenu 默认值完整");
        Equal(0, ConfigValidator.Validate(migrated).Count, "迁移后的配置应通过校验");

        var onDisk = File.ReadAllText(path);
        Assert(onDisk.Contains("\"schemaVersion\": 3", StringComparison.Ordinal), "迁移结果已原子写回磁盘为 v3");
        Assert(onDisk.Contains("\"RightTrackpadClick\"", StringComparison.Ordinal), "磁盘配置补齐了 RightTrackpadClick");
        Assert(onDisk.Contains("\"View\"", StringComparison.Ordinal), "磁盘配置补齐了 View");
        Assert(onDisk.Contains("\"leftTriggerHold\"", StringComparison.Ordinal), "磁盘配置含 leftTriggerHold");
        Assert(onDisk.Contains("\"rightTriggerHold\"", StringComparison.Ordinal), "磁盘配置含 rightTriggerHold");
        Assert(onDisk.Contains("\"radialMenu\"", StringComparison.Ordinal), "磁盘配置含 radialMenu");
        Assert(onDisk.Contains("\"innerDeadzone\": 0.35", StringComparison.Ordinal), "radialMenu 默认 innerDeadzone 写入 JSON");
        Assert(onDisk.Contains("\"mouseSensitivity\": 2345.5", StringComparison.Ordinal), "磁盘 JSON 保留原灵敏度");
        Assert(!File.Exists(path + ".tmp"), "迁移写回不残留 .tmp");

        var second = store.LoadWithResult();
        Assert(second.LoadedFromDisk && !second.MigratedFromV1 && !second.MigratedFromV2, "再次加载 v3 配置不再迁移");
        Near(2345.5, second.Config.MouseSensitivity, 0.0, "再次加载数值仍一致");
        Equal(6, second.Config.Bindings.Count, "再次加载绑定数量仍为 6");

        // 已有 LeftTrackpadClick 与 View 的 v1 配置不得被覆盖；缺的那一条才补齐。
        var path2 = Path.Combine(dir, "custom.json");
        File.WriteAllText(path2, """
                                 {
                                   "schemaVersion": 1,
                                   "bindings": { "LeftTrackpadClick": "Key: F14", "View": "Key: F15", "South": "None" }
                                 }
                                 """);
        var custom = new ConfigStore(path2).LoadWithResult();
        Assert(custom.MigratedFromV1, "自定义 v1 配置也应迁移");
        Equal(ActionBinding.Key(VirtualKeyCode.F14), custom.Config.Bindings["LeftTrackpadClick"], "已存在的 LeftTrackpadClick 保留用户绑定");
        Equal(ActionBinding.Key(VirtualKeyCode.F15), custom.Config.Bindings["View"], "已存在的 View 保留用户绑定，绝不强行覆盖");
        Equal(ActionBinding.Mouse(MouseButtonKind.Left), custom.Config.Bindings["RightTrackpadClick"], "缺失的 RightTrackpadClick 被补齐");
        Assert(custom.Config.Bindings["South"].IsNone, "显式 None 保留");

        // 显式把 View 设为 None 的 v1 配置也绝不覆盖。
        var pathViewNone = Path.Combine(dir, "custom-view-none.json");
        File.WriteAllText(pathViewNone, """
                                        {
                                          "schemaVersion": 1,
                                          "bindings": { "View": "None" }
                                        }
                                        """);
        var customViewNone = new ConfigStore(pathViewNone).LoadWithResult();
        Assert(customViewNone.Config.Bindings["View"].IsNone, "v1 显式 View=None 迁移后不被覆盖");

        // schemaVersion > 3 仍拒绝并回退默认（不能因为迁移逻辑被悄悄放行）。
        var path3 = Path.Combine(dir, "future.json");
        File.WriteAllText(path3, "{\"schemaVersion\": 4}");
        var future = new ConfigStore(path3).LoadWithResult();
        Assert(future.RecoveredFromCorruptFile, "schemaVersion=4 的未来配置仍被拒绝并回退");
        Assert((future.Error ?? string.Empty).Contains("schemaVersion", StringComparison.OrdinalIgnoreCase), "错误说明指出 schemaVersion");
        Equal(3, future.Config.SchemaVersion, "回退默认配置为当前 v3");
    }

    private static void TestV2ToV3Migration()
    {
        var dir = NewTempDirectory("v2-migration");

        // 1) 空白占位的 v2 配置：保留原有灵敏度、滚轮反转、Steam 模式、AudioHaptics 与基础 Bindings，同时补齐并启用默认 LT 组合键。
        var pathBlankLt = Path.Combine(dir, "v2-blank-lt.json");
        File.WriteAllText(pathBlankLt, """
                                       {
                                         "schemaVersion": 2,
                                         "steamCoexistenceMode": "OffOnlyInGame",
                                         "mouseSensitivity": 1850,
                                         "invertVerticalScroll": true,
                                         "audioHaptics": {
                                           "executablePath": "D:\\Tools\\MyAudioHaptics.exe",
                                           "disableLizardRescue": false
                                         },
                                         "bindings": {
                                           "RightShoulder": "Key: F14",
                                           "South": "Key: Return"
                                         },
                                         "leftTriggerHold": {
                                           "enabled": false,
                                           "enterThreshold": 0.65,
                                           "exitThreshold": 0.45,
                                           "fallthroughToBase": true,
                                           "bindings": {}
                                         }
                                       }
                                       """);
        var resBlank = new ConfigStore(pathBlankLt).LoadWithResult();
        Assert(resBlank.LoadedFromDisk && !resBlank.RecoveredFromCorruptFile, "v2 空白 LT 配置正常加载");
        Assert(!resBlank.MigratedFromV1 && resBlank.MigratedFromV2 && resBlank.Migrated, "v2 迁移应报告 MigratedFromV2=true");
        Equal(3, resBlank.Config.SchemaVersion, "v2 迁移后 schemaVersion=3");
        Near(1850.0, resBlank.Config.MouseSensitivity, 0.0, "保留鼠标灵敏度");
        Equal(true, resBlank.Config.InvertVerticalScroll, "保留垂直滚轮反转");
        Equal(SteamCoexistenceMode.OffOnlyInGame, resBlank.Config.SteamCoexistenceMode, "保留 Steam 模式");
        Equal(@"D:\Tools\MyAudioHaptics.exe", resBlank.Config.AudioHaptics.ExecutablePath, "保留 AudioHaptics 路径");
        Equal(false, resBlank.Config.AudioHaptics.DisableLizardRescue, "保留 AudioHaptics.DisableLizardRescue");
        Equal(ActionBinding.Key(VirtualKeyCode.F14), resBlank.Config.Bindings["RightShoulder"], "保留基础 Bindings");
        Equal(true, resBlank.Config.LeftTriggerHold.Enabled, "空白占位 LT 自动启用");
        Equal(2, resBlank.Config.LeftTriggerHold.Bindings.Count, "空白占位 LT 自动补齐 2 条默认预设");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), resBlank.Config.LeftTriggerHold.Bindings["East"], "自动补齐 LT+B=Backspace");
        Equal(ActionBinding.Key(VirtualKeyCode.Space), resBlank.Config.LeftTriggerHold.Bindings["South"], "自动补齐 LT+A=Space");
        Assert(File.ReadAllText(pathBlankLt).Contains("\"schemaVersion\": 3", StringComparison.Ordinal), "迁移结果写回磁盘为 v3");

        // 2) leftTriggerHold 为 null 的 v2 配置：同样自动补齐并启用默认 LT 组合键。
        var pathNullLt = Path.Combine(dir, "v2-null-lt.json");
        File.WriteAllText(pathNullLt, """
                                      {
                                        "schemaVersion": 2,
                                        "bindings": { "RightShoulder": "MouseButton: Left" },
                                        "leftTriggerHold": null
                                      }
                                      """);
        var resNull = new ConfigStore(pathNullLt).LoadWithResult();
        Assert(resNull.MigratedFromV2 && resNull.Config.LeftTriggerHold.Enabled, "leftTriggerHold=null 自动补齐并启用");
        Equal(ActionBinding.Key(VirtualKeyCode.Backspace), resNull.Config.LeftTriggerHold.Bindings["East"], "null LT 补齐 LT+B=Backspace");
        Equal(ActionBinding.Key(VirtualKeyCode.Space), resNull.Config.LeftTriggerHold.Bindings["South"], "null LT 补齐 LT+A=Space");

        // 3) 用户已启用并自定义过 LeftTriggerHold：原样保留，绝不覆盖。
        var pathCustomEnabled = Path.Combine(dir, "v2-custom-enabled.json");
        File.WriteAllText(pathCustomEnabled, """
                                             {
                                               "schemaVersion": 2,
                                               "bindings": { "RightShoulder": "MouseButton: Left" },
                                               "leftTriggerHold": {
                                                 "enabled": true,
                                                 "enterThreshold": 0.75,
                                                 "exitThreshold": 0.50,
                                                 "fallthroughToBase": false,
                                                 "bindings": {
                                                   "RightShoulder": "Key: F13"
                                                 }
                                               }
                                             }
                                             """);
        var resCustomEnabled = new ConfigStore(pathCustomEnabled).LoadWithResult();
        Assert(resCustomEnabled.MigratedFromV2, "已自定义 LT 的 v2 配置升级版本号为 v3");
        Equal(3, resCustomEnabled.Config.SchemaVersion, "自定义 LT 迁移后 schemaVersion=3");
        Equal(true, resCustomEnabled.Config.LeftTriggerHold.Enabled, "保留用户开启状态");
        Near(0.75, resCustomEnabled.Config.LeftTriggerHold.EnterThreshold, 0.0, "保留自定义 EnterThreshold");
        Equal(false, resCustomEnabled.Config.LeftTriggerHold.FallthroughToBase, "保留自定义 FallthroughToBase");
        Equal(1, resCustomEnabled.Config.LeftTriggerHold.Bindings.Count, "绝不强行注入默认 East/South 覆盖自定义绑定");
        Equal(ActionBinding.Key(VirtualKeyCode.F13), resCustomEnabled.Config.LeftTriggerHold.Bindings["RightShoulder"], "保留自定义 RightShoulder=F13");

        // 4) 用户未开启但已配置过 LeftTriggerHold.Bindings（Bindings.Count > 0）：原样保留，绝不强行开启或覆盖。
        var pathCustomDisabled = Path.Combine(dir, "v2-custom-disabled.json");
        File.WriteAllText(pathCustomDisabled, """
                                              {
                                                "schemaVersion": 2,
                                                "bindings": { "RightShoulder": "MouseButton: Left" },
                                                "leftTriggerHold": {
                                                  "enabled": false,
                                                  "bindings": {
                                                    "West": "Key: Tab"
                                                  }
                                                }
                                              }
                                              """);
        var resCustomDisabled = new ConfigStore(pathCustomDisabled).LoadWithResult();
        Equal(false, resCustomDisabled.Config.LeftTriggerHold.Enabled, "未开启但有自定义绑定的 LT 保持关闭状态");
        Equal(1, resCustomDisabled.Config.LeftTriggerHold.Bindings.Count, "未开启但有自定义绑定的 LT 保持原有绑定数量");
        Equal(ActionBinding.Key(VirtualKeyCode.Tab), resCustomDisabled.Config.LeftTriggerHold.Bindings["West"], "保留 West=Tab");
    }

    private static void TestAudioHapticsConfig()
    {
        var defaults = DefaultConfig.Create();
        Equal(AudioHapticsConfig.DefaultExecutablePath, defaults.AudioHaptics.ExecutablePath, "AudioHaptics 默认路径正确");
        Equal(true, defaults.AudioHaptics.DisableLizardRescue, "AudioHaptics.DisableLizardRescue 默认 true");

        // Clone 深拷贝：修改副本不影响原对象。
        var cloned = defaults.Clone();
        Assert(!ReferenceEquals(defaults.AudioHaptics, cloned.AudioHaptics), "AppConfig.Clone 应深拷贝 AudioHaptics");
        cloned.AudioHaptics.ExecutablePath = @"D:\Custom\音频转震动.exe";
        cloned.AudioHaptics.DisableLizardRescue = false;
        Equal(AudioHapticsConfig.DefaultExecutablePath, defaults.AudioHaptics.ExecutablePath, "修改克隆路径不影响原配置");
        Equal(true, defaults.AudioHaptics.DisableLizardRescue, "修改克隆开关不影响原配置");

        // 旧版 v3 config.json 缺省 audioHaptics 时向后兼容，自动补全默认值。
        const string legacyV2Json = """
                                    {
                                      "schemaVersion": 3,
                                      "mouseSensitivity": 1400,
                                      "bindings": { "RightShoulder": "MouseButton: Left" }
                                    }
                                    """;
        var loaded = ConfigJson.DeserializeConfig(legacyV2Json);
        Assert(loaded is not null && loaded.AudioHaptics is not null, "缺少 audioHaptics 的 v2 JSON 正常反序列化");
        Equal(AudioHapticsConfig.DefaultExecutablePath, loaded!.AudioHaptics!.ExecutablePath, "缺省 audioHaptics 自动取默认路径");
        Equal(true, loaded.AudioHaptics!.DisableLizardRescue, "缺省 audioHaptics.disableLizardRescue 自动取 true");
        Equal(0, ConfigValidator.Validate(loaded).Count, "缺省 audioHaptics 的 v2 配置校验通过");

        // 往返序列化。
        var json = ConfigJson.SerializeConfig(cloned);
        Assert(json.Contains("\"audioHaptics\"", StringComparison.Ordinal), "JSON 序列化含 camelCase audioHaptics");
        var roundTrip = ConfigJson.DeserializeConfig(json);
        Assert(roundTrip is not null, "含 audioHaptics 的配置往返解析成功");
        Equal(@"D:\Custom\音频转震动.exe", roundTrip!.AudioHaptics.ExecutablePath, "往返保留 ExecutablePath");
        Equal(false, roundTrip.AudioHaptics.DisableLizardRescue, "往返保留 DisableLizardRescue");

        // ConfigValidator 校验：允许空字符串，拒绝控制字符/非法路径字符或 null。
        var emptyPath = DefaultConfig.Create();
        emptyPath.AudioHaptics.ExecutablePath = string.Empty;
        Equal(0, ConfigValidator.Validate(emptyPath).Count, "允许 AudioHaptics.ExecutablePath 为空字符串");

        var badControl = DefaultConfig.Create();
        badControl.AudioHaptics.ExecutablePath = "C:\\Tools\\bad\npath.exe";
        var controlErrors = ConfigValidator.Validate(badControl);
        Assert(controlErrors.Count > 0 && controlErrors.Any(e => e.Contains("audioHaptics", StringComparison.OrdinalIgnoreCase)),
            "含换行控制字符的 ExecutablePath 被 ConfigValidator 拒绝");

        var badNull = DefaultConfig.Create();
        badNull.AudioHaptics = null!;
        var nullErrors = ConfigValidator.Validate(badNull);
        Assert(nullErrors.Count > 0 && nullErrors.Any(e => e.Contains("audioHaptics", StringComparison.OrdinalIgnoreCase)),
            "AudioHaptics 为 null 被 ConfigValidator 拒绝");
    }

    private static void TestAudioHapticsManager()
    {
        const string exePath = @"D:\MockApps\AudioHaptics\音频转震动.exe";
        var ops = new FakeAudioHapticsProcessOps();
        ops.ExistingFiles.Add(Path.GetFullPath(exePath));
        ops.MatchingDirectories.Add(Path.GetDirectoryName(Path.GetFullPath(exePath))!);

        var manager = new AudioHapticsManager(ops);
        var config = new AudioHapticsConfig { ExecutablePath = exePath, DisableLizardRescue = true };

        // 1) 未运行状态 + USBPcapSetup 温和提示检测。
        var status1 = manager.GetStatus(config);
        Equal(false, status1.IsRunning, "初始状态 IsRunning=false");
        Equal(null, status1.Pid, "初始状态 Pid=null");
        Equal(true, status1.FileExists, "文件存在标记为 true");
        Equal(true, status1.HasAutoInstallUsbpcapWarning, "同目录存在 USBPcapSetup-*.exe 时提示 HasAutoInstallUsbpcapWarning=true");

        // 2) 启动：检查 WorkingDirectory、SC_LIZARD_RESCUE=0 注入与存活确认。
        ops.NextStartedPid = 4321;
        ops.NextProcessAliveAfterStart = true;
        var started = manager.Start(config);
        Equal(true, started.IsRunning, "Start 后 IsRunning=true");
        Equal(4321, started.Pid, "Start 返回新进程 PID 4321");
        Equal(1, ops.StartedInfos.Count, "应精确调用一次 StartProcess");
        Equal(Path.GetFullPath(exePath), ops.StartedInfos[0].FileName, "StartInfo.FileName 为规范化路径");
        Equal(Path.GetDirectoryName(Path.GetFullPath(exePath)), ops.StartedInfos[0].WorkingDirectory, "WorkingDirectory 设为 exe 所在目录");
        Equal(false, ops.StartedInfos[0].UseShellExecute, "修改环境变量必须 UseShellExecute=false");
        Equal("0", ops.StartedInfos[0].Environment["SC_LIZARD_RESCUE"], "DisableLizardRescue=true 时自动注入 SC_LIZARD_RESCUE=0");

        // 3) 防双开：已在运行时再次 Start 直接幂等返回，绝不二次拉起。
        var doubleStart = manager.Start(config);
        Equal(true, doubleStart.IsRunning, "防双开再次 Start 返回 IsRunning=true");
        Equal(4321, doubleStart.Pid, "防双开返回已有 PID 4321");
        Equal(1, ops.StartedInfos.Count, "防双开不得再次调用 StartProcess");

        // 4) 优雅关闭：优先 CloseMainWindow() 并等 1500ms 退出，不调用 KillProcessTree。
        ops.CloseMainWindowResult = true;
        ops.WaitForExitOnStopResult = true;
        var stoppedGraceful = manager.Stop(config);
        Equal(false, stoppedGraceful.IsRunning, "优雅关闭后 IsRunning=false");
        Equal(null, stoppedGraceful.Pid, "优雅关闭后 Pid=null");
        Equal(1, ops.CloseWindowPids.Count, "优雅关闭调用了 TryCloseMainWindow");
        Assert(ops.WaitForExitTimeouts.Contains(AudioHapticsManager.GracefulStopTimeoutMs), "优雅关闭等待 1500ms");
        Equal(0, ops.KilledPids.Count, "1500ms 内退出时不强杀进程树");

        // 5) 幂等关闭：未运行时再次 Stop 直接返回已停止。
        var stopAgain = manager.Stop(config);
        Equal(false, stopAgain.IsRunning, "未运行时 Stop 幂等返回 IsRunning=false");
        Equal(0, ops.KilledPids.Count, "未运行时 Stop 不调用 Kill");

        // 6) 关闭 DisableLizardRescue=false 启动，且超时后走 Kill(entireProcessTree: true) 兜底。
        var configNoEnv = new AudioHapticsConfig { ExecutablePath = exePath, DisableLizardRescue = false };
        ops.NextStartedPid = 5678;
        ops.NextProcessAliveAfterStart = true;
        var started2 = manager.Start(configNoEnv);
        Equal(true, started2.IsRunning, "第二次启动成功");
        Assert(!ops.StartedInfos[1].Environment.ContainsKey("SC_LIZARD_RESCUE"), "DisableLizardRescue=false 时不注入 SC_LIZARD_RESCUE");

        ops.CloseMainWindowResult = true;
        ops.WaitForExitOnStopResult = false;
        var stoppedForced = manager.Stop(configNoEnv);
        Equal(false, stoppedForced.IsRunning, "超时强杀后 IsRunning=false");
        Assert(ops.KilledPids.Contains(5678), "优雅关闭超时后调用 KillProcessTree(5678)");
        Assert(stoppedForced.Message.Contains("1500ms", StringComparison.Ordinal), "超时兜底消息提到 1500ms");

        // 7) 路径缺失 / 空路径校验：不调用 StartProcess。
        var startCountBefore = ops.StartedInfos.Count;
        var missingStatus = manager.Start(new AudioHapticsConfig { ExecutablePath = @"D:\NotFound\音频转震动.exe" });
        Equal(false, missingStatus.IsRunning, "路径不存在时 Start 返回 IsRunning=false");
        Equal(false, missingStatus.FileExists, "路径不存在时 FileExists=false");
        Equal(startCountBefore, ops.StartedInfos.Count, "路径不存在时不得拉起进程");

        var emptyStatus = manager.GetStatus(new AudioHapticsConfig { ExecutablePath = string.Empty });
        Equal(false, emptyStatus.IsRunning, "空路径 GetStatus IsRunning=false");
        Equal(false, emptyStatus.FileExists, "空路径 FileExists=false");
        Equal(false, emptyStatus.HasAutoInstallUsbpcapWarning, "空路径不报 USBPcap 警告");

        // 8) 启动后立即退出：返回未运行。
        ops.NextStartedPid = 9999;
        ops.NextProcessAliveAfterStart = false;
        var crashed = manager.Start(config);
        Equal(false, crashed.IsRunning, "启动后立即退出时返回 IsRunning=false");
    }

    private static void TestEngineReleaseReasons()
    {
        using var rig = new EngineRig(TimeSpan.FromMilliseconds(80));
        rig.Backend.State = Connected();
        rig.Engine.Start();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "引擎应进入 Active");

        // 暂停且 Steam 未运行 → PauseOrSuspend + restore=true。
        rig.Engine.Pause();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Paused, "Pause 应进入 Paused");
        WaitUntil(() => rig.Backend.Releases.Count > 0, "Pause 应记录释放原因");
        Equal(ControllerReleaseReason.PauseOrSuspend, rig.Backend.Releases[^1].Reason, "暂停释放原因 = PauseOrSuspend");
        Equal(true, rig.Backend.Releases[^1].RestoreLizardMode, "Steam 未运行暂停 → restoreLizardMode=true");
        rig.Engine.Resume();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "Resume 回到 Active");

        // Steam 出现（SteamIdle）→ 礼让：YieldToSteam + restore=false。
        rig.Probe.Set(steam: true, game: false);
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.YieldedToSteam, "Steam 运行应进入 YieldedToSteam");
        WaitUntil(() => rig.Backend.Releases.Count > 0, "礼让应记录释放原因");
        Equal(ControllerReleaseReason.YieldToSteam, rig.Backend.Releases[^1].Reason, "礼让释放原因 = YieldToSteam");
        Equal(false, rig.Backend.Releases[^1].RestoreLizardMode, "礼让 Steam 绝不传 restoreLizardMode=true");

        // Steam 退出 → 恢复；此时 Steam 未运行，暂停仍恢复 Lizard Mode。
        rig.Probe.Set(steam: false, game: false);
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "Steam 退出后回到 Active");
        var releasesBeforeSuspend = rig.Backend.Releases.Count;
        rig.Engine.NotifyPowerSuspend();
        WaitUntil(() => rig.Backend.Releases.Count > releasesBeforeSuspend, "休眠挂起应释放后端");
        Equal(ControllerReleaseReason.PauseOrSuspend, rig.Backend.Releases[^1].Reason, "休眠释放原因 = PauseOrSuspend");
        Equal(true, rig.Backend.Releases[^1].RestoreLizardMode, "Steam 未运行休眠 → restoreLizardMode=true");
        rig.Engine.NotifyPowerResume();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "唤醒回到 Active");

        // 断连 → DisconnectOrError + restore=false。
        rig.Backend.State = ControllerState.Disconnected;
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.NoController, "断连进入 NoController");
        WaitUntil(() => rig.Backend.Releases.Count > 0
                        && rig.Backend.Releases[^1].Reason == ControllerReleaseReason.DisconnectOrError,
            "断连以 DisconnectOrError 释放");
        Equal(false, rig.Backend.Releases[^1].RestoreLizardMode, "断连不恢复 Lizard Mode");

        // 重新连接后 Stop（Steam 未运行）→ ProcessExit + restore=true。
        rig.Backend.State = Connected();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "重新连接回到 Active");
        rig.Engine.Stop();
        WaitUntil(() => rig.Backend.Releases.Count > 0
                        && rig.Backend.Releases[^1].Reason == ControllerReleaseReason.ProcessExit,
            "Stop 以 ProcessExit 释放");
        Equal(true, rig.Backend.Releases[^1].RestoreLizardMode, "Steam 未运行时退出 → restoreLizardMode=true");

        // 再次 Start 并在 Steam 运行时退出 → ProcessExit 但 restore=false。
        rig.Engine.Start();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "再次 Start 进入 Active");
        rig.Probe.Set(steam: true, game: true);
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.YieldedToSteam, "InGame 礼让");
        WaitUntil(() => rig.Backend.Releases.Count > 0
                        && rig.Backend.Releases[^1].Reason == ControllerReleaseReason.YieldToSteam,
            "InGame 礼让释放原因 YieldToSteam");
        Equal(false, rig.Backend.Releases[^1].RestoreLizardMode, "InGame 交权绝不恢复 Lizard Mode");
        rig.Engine.Stop();
        WaitUntil(() => rig.Backend.Releases.Count > 0
                        && rig.Backend.Releases[^1].Reason == ControllerReleaseReason.ProcessExit,
            "退出以 ProcessExit 释放");
        Equal(false, rig.Backend.Releases[^1].RestoreLizardMode, "Steam 在运行（InGame）时退出不得恢复 Lizard Mode");
    }

    // ------------------------------------------------------------------
    // 11. ConfigStore 保存与恢复
    // ------------------------------------------------------------------

    private static void TestConfigStoreSave()
    {
        var directory = NewTempDirectory("config-save");
        var path = Path.Combine(directory, "config.json");
        var store = new ConfigStore(path);

        Assert(!File.Exists(path), "测试前不应存在配置文件");

        var first = store.LoadWithResult();
        Assert(first.CreatedDefaultFile, "首次加载应写出默认配置");
        Assert(!first.LoadedFromDisk, "首次加载不是从磁盘读到合法配置");
        Assert(!first.RecoveredFromCorruptFile, "首次加载不算坏文件恢复");
        Assert(File.Exists(path), "首次加载后配置文件应已生成");
        Equal(1200.0, first.Config.MouseSensitivity, "默认配置灵敏度应为 1200");
        Equal(12, first.Config.Bindings.Count, "写出的默认配置有 12 条键位");
        Assert(!File.Exists(path + ".tmp"), "保存后不应残留 .tmp");

        var text = File.ReadAllText(path);
        Assert(text.Contains("\"schemaVersion\": 3", StringComparison.Ordinal), "写出的 JSON 有 schemaVersion 3");
        Assert(text.Contains("\"mouseSensitivity\": 1200", StringComparison.Ordinal), "写出的 JSON 属性为 camelCase");
        Assert(text.Contains("\"RightShoulder\": \"MouseButton: Left\"", StringComparison.Ordinal), "写出的绑定是规范的表达式字符串");

        var second = store.LoadWithResult();
        Assert(second.LoadedFromDisk && !second.RecoveredFromCorruptFile, "再次加载应直接读到合法配置");
        Equal(12, second.Config.Bindings.Count, "读回的绑定数量一致");

        // 自定义配置 → 原子覆盖旧文件 → 读回一致。
        var custom = DefaultConfig.Create();
        custom.MouseSensitivity = 777.5;
        custom.MouseDeadzone = 0.002;
        custom.ScrollSensitivity = 20.0;
        custom.InvertVerticalScroll = true;
        custom.AutoStart = true;
        custom.SteamCoexistenceMode = SteamCoexistenceMode.Manual;
        custom.Bindings.Remove("North");
        custom.Bindings["South"] = ActionBinding.Key(VirtualKeyCode.F5);
        store.Save(custom);

        Assert(!File.Exists(path + ".tmp"), "覆盖保存后不应残留 .tmp");
        var reloaded = store.LoadWithResult();
        Assert(reloaded.LoadedFromDisk && !reloaded.RecoveredFromCorruptFile, "自定义配置应可正常读回");
        Near(777.5, reloaded.Config.MouseSensitivity, 0.0, "自定义 MouseSensitivity 读回");
        Near(0.002, reloaded.Config.MouseDeadzone, 0.0, "自定义 MouseDeadzone 读回");
        Near(20.0, reloaded.Config.ScrollSensitivity, 0.0, "自定义 ScrollSensitivity 读回");
        Equal(true, reloaded.Config.InvertVerticalScroll, "自定义 InvertVerticalScroll 读回");
        Equal(true, reloaded.Config.AutoStart, "自定义 AutoStart 读回");
        Equal(SteamCoexistenceMode.Manual, reloaded.Config.SteamCoexistenceMode, "自定义 SteamCoexistenceMode 读回");
        Equal(11, reloaded.Config.Bindings.Count, "移除一条绑定后应读回 11 条");
        Assert(reloaded.Config.Bindings.TryGetValue("South", out var south) && south == ActionBinding.Key(VirtualKeyCode.F5), "改写的 South 绑定读回 F5");

        // 第三次覆盖（回到默认）验证重复原子替换仍正常。
        store.Save(DefaultConfig.Create());
        var third = store.LoadWithResult();
        Near(1200.0, third.Config.MouseSensitivity, 0.0, "再次覆盖保存读回默认灵敏度");
        Equal(12, third.Config.Bindings.Count, "再次覆盖保存读回 12 条默认键位");
        Assert(!File.Exists(path + ".tmp"), "多次覆盖后仍无 .tmp 残留");
    }

    private static void TestConfigStoreCorruptRecovery()
    {
        var directory = NewTempDirectory("config-corrupt");
        var path = Path.Combine(directory, "config.json");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero));
        var store = new ConfigStore(path, clock);

        // 1) 非法 JSON → 备份坏文件 → 回退默认配置并重写主配置。
        const string badJson = "{ 这不是合法的 JSON，只是一段坏文件。";
        File.WriteAllText(path, badJson);

        var result = store.LoadWithResult();
        Assert(result.RecoveredFromCorruptFile, "非法 JSON 应触发坏文件恢复");
        Assert(result.CreatedDefaultFile, "恢复后应写出默认配置");
        Assert(!string.IsNullOrEmpty(result.Error), "恢复结果应包含错误描述");
        Assert(result.BackupPath is not null && File.Exists(result.BackupPath), "坏文件应被备份");
        Equal(badJson, File.ReadAllText(result.BackupPath!), "备份内容应与坏文件逐字节一致");
        Assert(result.BackupPath!.Contains(".bad-", StringComparison.Ordinal), "备份名应带 .bad- 标记");
        Near(1200.0, result.Config.MouseSensitivity, 0.0, "回退配置应为默认配置");
        Equal(12, result.Config.Bindings.Count, "回退默认配置键位数 12");
        Assert(File.ReadAllText(path).Contains("\"schemaVersion\": 3", StringComparison.Ordinal), "主配置文件已被默认配置覆盖");

        var afterRecover = store.LoadWithResult();
        Assert(afterRecover.LoadedFromDisk && !afterRecover.RecoveredFromCorruptFile, "回退后再次加载应正常");

        // 2) JSON 语法合法但语义非法（键名不存在）→ 同样备份并回退。
        const string badKeyJson = """
                                  {
                                    "schemaVersion": 1,
                                    "bindings": { "South": "Key: DefinitelyNotAKey" }
                                  }
                                  """;
        File.WriteAllText(path, badKeyJson);
        var sem = store.LoadWithResult();
        Assert(sem.RecoveredFromCorruptFile, "非法键名（语义错误）应触发恢复");
        Assert(sem.BackupPath is not null && File.Exists(sem.BackupPath), "语义非法文件也应备份");
        Equal(badKeyJson, File.ReadAllText(sem.BackupPath!), "语义非法文件备份内容一致");
        Assert(sem.Error is not null && sem.Error.Contains("DefinitelyNotAKey", StringComparison.Ordinal), "错误描述指出非法键名");
        Equal(12, sem.Config.Bindings.Count, "语义非法后回退默认键位");
        Equal(2, Directory.GetFiles(directory, "config.bad-*.json").Length, "两次恢复应产生两个不同的备份文件名");

        // 3) 版本号高于当前版本 → 校验拒绝并恢复默认。
        File.WriteAllText(path, "{\"schemaVersion\": 99}");
        var versionResult = store.LoadWithResult();
        Assert(versionResult.RecoveredFromCorruptFile, "不支持的 schemaVersion 应触发恢复");
        Equal(3, versionResult.Config.SchemaVersion, "回退配置版本号应为 3");
    }

    private static void TestConfigValidationRejects()
    {
        var valid = DefaultConfig.Create();
        Equal(0, ConfigValidator.Validate(valid).Count, "默认配置应校验通过");

        var badKey = valid.Clone();
        badKey.Bindings["NotAButton"] = ActionBinding.Key(VirtualKeyCode.Return);
        var keyErrors = ConfigValidator.Validate(badKey);
        Assert(keyErrors.Count > 0, "未知手柄按键名应使校验失败");
        Assert(keyErrors.Any(e => e.Contains("NotAButton", StringComparison.Ordinal)), "错误信息应指出未知键名");

        var badSensitivity = valid.Clone();
        badSensitivity.MouseSensitivity = 0;
        Assert(ConfigValidator.Validate(badSensitivity).Count > 0, "MouseSensitivity=0 应校验失败");
        badSensitivity.MouseSensitivity = double.NaN;
        Assert(ConfigValidator.Validate(badSensitivity).Count > 0, "MouseSensitivity=NaN 应校验失败");

        var badDeadzone = valid.Clone();
        badDeadzone.MouseDeadzone = -0.01;
        Assert(ConfigValidator.Validate(badDeadzone).Count > 0, "负的 MouseDeadzone 应校验失败");

        var badSchema = valid.Clone();
        badSchema.SchemaVersion = 4;
        Assert(ConfigValidator.Validate(badSchema).Count > 0, "高于当前版本的 schemaVersion 应校验失败");

        var duplicateAlias = valid.Clone();
        duplicateAlias.Bindings["R1"] = ActionBinding.Key(VirtualKeyCode.Return);
        Assert(ConfigValidator.Validate(duplicateAlias).Any(e => e.Contains("重复", StringComparison.Ordinal)), "R1 与 RightShoulder 重复应校验失败");

        var badEnum = valid.Clone();
        badEnum.SteamCoexistenceMode = (SteamCoexistenceMode)123;
        Assert(ConfigValidator.Validate(badEnum).Count > 0, "未知 SteamCoexistenceMode 应校验失败");

        var badHaptics = valid.Clone();
        badHaptics.TrackpadHapticsStrength = (TrackpadHapticStrength)99;
        var hapticErrors = ConfigValidator.Validate(badHaptics);
        Assert(hapticErrors.Count > 0, "未知 TrackpadHapticsStrength 应校验失败");
        Assert(hapticErrors.Any(e => e.Contains("trackpadHapticsStrength", StringComparison.Ordinal)), "错误信息应指出 trackpadHapticsStrength");

        // Clone 必须复制触觉字段，否则界面保存或热重载会把它们悄悄改回默认值。
        var hapticClone = DefaultConfig.Create();
        hapticClone.TrackpadHapticsEnabled = false;
        hapticClone.TrackpadHapticsStrength = TrackpadHapticStrength.High;
        var copied = hapticClone.Clone();
        Equal(false, copied.TrackpadHapticsEnabled, "Clone 应复制 trackpadHapticsEnabled");
        Equal(TrackpadHapticStrength.High, copied.TrackpadHapticsStrength, "Clone 应复制 trackpadHapticsStrength");

        // Save 遇到非法配置应抛 ConfigValidationException，且绝不能改动现有文件。
        var directory = NewTempDirectory("config-reject");
        var path = Path.Combine(directory, "config.json");
        var store = new ConfigStore(path);
        store.Save(DefaultConfig.Create());
        var before = File.ReadAllText(path);

        AssertThrows<ConfigValidationException>(() => store.Save(badKey), "保存未知手柄键名的配置应被拒绝");
        Equal(before, File.ReadAllText(path), "被拒绝的保存不得改写原配置文件");
        Assert(!File.Exists(path + ".tmp"), "被拒绝的保存不应留下 .tmp");

        AssertThrows<ConfigValidationException>(() => store.Save(badSensitivity), "保存非法灵敏度的配置应被拒绝");
        Equal(before, File.ReadAllText(path), "第二次被拒绝的保存也不得改写原文件");
    }

    // ------------------------------------------------------------------
    // 12. ConfigWatcher 防抖
    // ------------------------------------------------------------------

    private static void TestConfigWatcherDebounce()
    {
        var directory = NewTempDirectory("config-watcher");
        var path = Path.Combine(directory, "config.json");
        var store = new ConfigStore(path);
        store.Save(DefaultConfig.Create());

        var events = 0;
        ConfigLoadResult? last = null;
        using var watcher = new ConfigWatcher(store, TimeSpan.FromMilliseconds(250));
        watcher.Changed += (_, e) =>
        {
            last = e.Result;
            Interlocked.Increment(ref events);
        };

        var first = DefaultConfig.Create();
        first.MouseSensitivity = 1111.0;
        var second = DefaultConfig.Create();
        second.MouseSensitivity = 2222.0;

        store.Save(first);
        Thread.Sleep(60);
        store.Save(second);

        WaitUntil(() => Volatile.Read(ref events) >= 1, "配置文件保存后应在防抖结束后触发 Changed", 6000);
        Thread.Sleep(500);

        Equal(1, Volatile.Read(ref events), "防抖窗口内的连续两次保存应合并为一次 Changed");
        Assert(last is not null && last.LoadedFromDisk, "热重载事件应携带已从磁盘加载的结果");
        Near(2222.0, last!.Config.MouseSensitivity, 0.0, "热重载结果应是最后保存的配置");
    }

    // ------------------------------------------------------------------
    // 13. AutoStartManager
    // ------------------------------------------------------------------

    private static void TestAutoStart()
    {
        Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", AutoStartManager.DefaultRunKeyPath, "默认 Run 键路径");
        Equal("SteamControllerDesk", AutoStartManager.DefaultValueName, "默认值名");

        var registry = new InMemoryAutoStartRegistry();
        const string exePath = @"C:\Program Files\Desk Mouse\DeskMouse.exe";
        var manager = new AutoStartManager(exePath, registry);

        Equal(exePath, manager.ExePath, "ExePath 保留原绝对路径");
        Equal("\"C:\\Program Files\\Desk Mouse\\DeskMouse.exe\" --minimized", manager.CommandLine, "命令行格式为 \"<exePath>\" --minimized");
        Assert(!manager.IsEnabled, "初始未启用");
        Assert(registry.Values.Count == 0, "初始注册表为空");

        manager.Enable();
        Assert(registry.Values.ContainsKey("SteamControllerDesk"), "Enable 写入 SteamControllerDesk 值");
        Equal("\"C:\\Program Files\\Desk Mouse\\DeskMouse.exe\" --minimized", registry.Values["SteamControllerDesk"], "注册表值内容精确匹配");
        Assert(manager.IsEnabled, "Enable 后 IsEnabled 为 true");
        Equal(manager.CommandLine, manager.CurrentValue, "CurrentValue 即写入的命令行");

        // 其他 exe 路径的旧值不算已启用（便于 UI 提示修复）。
        var other = new AutoStartManager(@"C:\Other\DeskMouse.exe", registry);
        Assert(!other.IsEnabled, "注册表指向另一个 exe 时 IsEnabled 应为 false");

        manager.Disable();
        Assert(!manager.IsEnabled, "Disable 后 IsEnabled 为 false");
        Assert(!registry.Values.ContainsKey("SteamControllerDesk"), "Disable 删除注册表值");
        manager.Disable(); // 幂等
        manager.SetEnabled(true);
        Assert(manager.IsEnabled, "SetEnabled(true) 启用");
        manager.SetEnabled(false);
        Assert(!manager.IsEnabled, "SetEnabled(false) 禁用");

        // 带引号传入的路径也能规范化。
        var quoted = new AutoStartManager("\"" + exePath + "\"", registry);
        Equal(manager.CommandLine, quoted.CommandLine, "带引号的 exePath 应规范化");
    }

    // ------------------------------------------------------------------
    // 14. RuntimeStatusStore
    // ------------------------------------------------------------------

    private static void TestRuntimeStatusStore()
    {
        var directory = NewTempDirectory("runtime-status");
        var path = Path.Combine(directory, "runtime-status.json");
        var store = new RuntimeStatusStore(path);

        Assert(store.Read() is null, "状态文件不存在时 Read 返回 null");
        Assert(!store.TryRead(out var missing, out var missingError) && missing is null && !string.IsNullOrEmpty(missingError), "缺失时 TryRead 返回 false 与错误描述");

        var writtenAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var status = new RuntimeStatus
        {
            Pid = 4321,
            UpdatedAtUtc = writtenAt,
            State = RuntimeState.YieldedToSteam,
            SteamState = SteamState.InGame,
            ControllerName = "Steam Controller 2026",
            ForegroundElevated = true,
            ConfigPath = Path.Combine(directory, "config.json"),
            BindingsCount = 12,
            InputBackend = InputBackendKind.VhfVirtualHid,
            InputBackendName = "VHF 虚拟 HID（测试）",
            LastMessage = "检测到 Steam 运行，已让出控制权",
        };

        store.Write(status);
        Assert(!File.Exists(path + ".tmp"), "状态原子写入后不应残留 .tmp");
        Assert(File.Exists(path), "状态文件已生成");

        using (var document = JsonDocument.Parse(File.ReadAllText(path)))
        {
            var names = new HashSet<string>(document.RootElement.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal);
            foreach (var required in new[]
                     {
                         "pid", "updatedAtUtc", "state", "steamState", "controllerName",
                         "foregroundElevated", "configPath", "bindingsCount", "lastMessage",
                         "inputBackend", "inputBackendName",
                     })
            {
                Assert(names.Contains(required), "状态 JSON 必须包含字段 " + required);
            }

            Equal(4321, document.RootElement.GetProperty("pid").GetInt32(), "JSON pid");
            Equal("YieldedToSteam", document.RootElement.GetProperty("state").GetString(), "State 枚举写成字符串");
            Equal("InGame", document.RootElement.GetProperty("steamState").GetString(), "SteamState 枚举写成字符串");
            Equal(true, document.RootElement.GetProperty("foregroundElevated").GetBoolean(), "foregroundElevated JSON 布尔");
            Equal(12, document.RootElement.GetProperty("bindingsCount").GetInt32(), "bindingsCount");
            Equal("VhfVirtualHid", document.RootElement.GetProperty("inputBackend").GetString(), "inputBackend 枚举写成字符串");
            Equal("VHF 虚拟 HID（测试）", document.RootElement.GetProperty("inputBackendName").GetString(), "inputBackendName JSON 往返");
        }

        var read = store.Read();
        Assert(read is not null, "Write 后 Read 应返回状态");
        Equal(4321, read!.Pid, "读回 Pid");
        Equal(writtenAt, read.UpdatedAtUtc, "读回 UpdatedAtUtc（ISO 8601 往返）");
        Equal(RuntimeState.YieldedToSteam, read.State, "读回 State");
        Equal(SteamState.InGame, read.SteamState, "读回 SteamState");
        Equal("Steam Controller 2026", read.ControllerName, "读回 ControllerName");
        Equal(true, read.ForegroundElevated, "读回 ForegroundElevated");
        Equal(status.ConfigPath, read.ConfigPath, "读回 ConfigPath");
        Equal(12, read.BindingsCount, "读回 BindingsCount");
        Equal(InputBackendKind.VhfVirtualHid, read.InputBackend, "读回 InputBackend");
        Equal("VHF 虚拟 HID（测试）", read.InputBackendName, "读回 InputBackendName");
        Equal("检测到 Steam 运行，已让出控制权", read.LastMessage, "读回中文 LastMessage");
        Assert(store.TryRead(out var okRead, out var noError) && okRead!.Pid == 4321 && noError is null, "TryRead 成功时无错误");

        // 覆盖写入为新状态。
        var updated = status.Clone();
        updated.State = RuntimeState.Active;
        updated.SteamState = SteamState.NoSteam;
        updated.ControllerName = "Steam Controller";
        updated.ForegroundElevated = false;
        updated.LastMessage = null;
        updated.UpdatedAtUtc = writtenAt.AddSeconds(1);
        store.Write(updated);
        var read2 = store.Read();
        Assert(read2 is not null, "覆盖写入后可读");
        Equal(RuntimeState.Active, read2!.State, "读回覆盖后的 State");
        Equal(SteamState.NoSteam, read2.SteamState, "读回覆盖后的 SteamState");
        Equal<string?>(null, read2.LastMessage, "LastMessage 可序列化为 null 并读回");
        Assert(!File.Exists(path + ".tmp"), "多次写入也不应残留 .tmp");

        // 损坏的状态文件：Read 返回 null，TryRead 给出错误而不是抛异常。
        File.WriteAllText(path, "{ 状态文件截断");
        Assert(store.Read() is null, "损坏的状态文件 Read 返回 null");
        Assert(!store.TryRead(out _, out var corruptError) && !string.IsNullOrEmpty(corruptError), "损坏状态 TryRead 返回 false");

        // Delete 幂等。
        store.Write(updated);
        store.Delete();
        Assert(!File.Exists(path), "Delete 删除状态文件");
        store.Delete();
        Assert(store.Read() is null, "Delete 后 Read 返回 null");
    }

    // ------------------------------------------------------------------
    // 15. 引擎离线集成
    // ------------------------------------------------------------------

    private static void TestEngineIntegration()
    {
        using var rig = new EngineRig(TimeSpan.FromMilliseconds(250));
        rig.Backend.State = Connected();
        rig.Engine.Start();

        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "连接手柄后引擎应进入 Active");
        var initial = rig.Engine.Snapshot;
        Equal(Environment.ProcessId, initial.Pid, "状态 Pid 应为本进程");
        Equal(SteamState.NoSteam, initial.SteamState, "未运行 Steam 时 SteamState=NoSteam");
        Equal(rig.ConfigStore.ConfigPath, initial.ConfigPath, "状态 ConfigPath 应指向配置存储");
        Equal(12, initial.BindingsCount, "状态 BindingsCount=12");
        Equal("Steam Controller", initial.ControllerName, "状态 ControllerName 来自后端");
        Equal(InputBackendKind.Win32SendInput, initial.InputBackend, "v1.2.0 默认输入后端诊断字段 = Win32SendInput");
        Equal("Win32 SendInput", initial.InputBackendName, "默认输入后端名称 = Win32 SendInput");
        Assert(rig.Backend.PollCount > 0, "引擎应轮询手柄后端");
        Assert(rig.Injector.ElevatedCheckCount > 0, "引擎应检查前台窗口完整性级别");
        var fileStatus = rig.StatusStore.Read();
        Assert(fileStatus is not null, "引擎应写入 runtime-status.json");
        Equal(RuntimeState.Active, fileStatus!.State, "状态文件与内存状态一致");

        // 触觉接线：右触控板滑过阈值时，引擎应调用注入的 IHapticFeedback（默认走 SDL 后端的 Triton 实现）。
        var pollsBeforePad = rig.Backend.PollCount;
        rig.Backend.State = Connected(right: Pad(0.5, 0.5));
        WaitUntil(() => rig.Backend.PollCount >= pollsBeforePad + 3, "引擎应连续轮询到首次触控基准");
        Equal(0, rig.Haptic.Count, "仅触摸基准（未滑动）不应触发触觉");
        rig.Backend.State = Connected(right: Pad(0.6, 0.5));
        WaitUntil(() => rig.Haptic.Count > 0, "右触控板滑动应触发引擎注入的触觉反馈");
        Equal(TrackpadSide.Right, rig.Haptic.Pulses[0].Side, "引擎接通的触觉应寻址 Right 侧");
        var pollsBeforeLift = rig.Backend.PollCount;
        rig.Backend.State = Connected();
        WaitUntil(() => rig.Backend.PollCount >= pollsBeforeLift + 2, "引擎应处理触控板抬起并重置状态");

        // X → RightControl：长按不重复 down，松开有 up。
        rig.Backend.State = Connected(ControllerButton.West);
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "X 键应注入 RightControl");
        var downs = rig.Injector.KeyEvents.Count(e => e.Key == VirtualKeyCode.RightControl && e.Down);
        Equal(1, downs, "X 按下只应发一次 RightControl down");
        Thread.Sleep(45);
        Equal(downs, rig.Injector.KeyEvents.Count(e => e.Key == VirtualKeyCode.RightControl && e.Down), "引擎多帧轮询保持按住时不得重复 down");

        rig.Backend.State = Connected();
        WaitUntil(() => !rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "松开 X 后 RightControl 应抬起");

        // Steam 启动 → 立即礼让：释放按键、释放后端、停止轮询。
        rig.Backend.State = Connected(ControllerButton.West);
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "礼让前先按住 RightControl");
        var releaseBeforeYield = rig.Backend.ReleaseCount;
        rig.Probe.Set(steam: true, game: false);
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.YieldedToSteam, "Steam 启动后应立即 YieldedToSteam");
        Assert(rig.Injector.PressedKeys.Count == 0 && rig.Injector.PressedMouseButtons.Count == 0, "礼让时必须释放全部已按下的键");
        Assert(rig.Backend.ReleaseCount > releaseBeforeYield, "礼让时应释放手柄后端");
        Equal(SteamState.SteamIdle, rig.Engine.Snapshot.SteamState, "礼让状态应报告 SteamIdle");
        var pollsWhileYielded = rig.Backend.PollCount;
        Thread.Sleep(60);
        Equal(pollsWhileYielded, rig.Backend.PollCount, "礼让期间不得继续轮询手柄");

        // Steam 退出 → 250ms 去抖未满仍礼让，满了以后恢复 Active 并重新按住（手柄状态仍是 West）。
        rig.Probe.Set(steam: false, game: false);
        Thread.Sleep(60);
        Equal(RuntimeState.YieldedToSteam, rig.Engine.Snapshot.State, "Steam 退出未满去抖时仍应保持礼让");
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "Steam 退出满去抖后应恢复 Active");
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "恢复接管后当前按住的 X 应重新注入");
        rig.Backend.State = Connected();
        WaitUntil(() => !rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "恢复后松开 X 应正常抬起");

        // 断连 → NoController 并自动释放仍按住的键。
        rig.Backend.State = Connected(ControllerButton.West);
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "断连前先按住 RightControl");
        rig.Backend.State = ControllerState.Disconnected;
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.NoController, "断开手柄后应进入 NoController");
        Assert(rig.Injector.PressedKeys.Count == 0, "断连应自动释放仍按住的键盘键");
        Assert(rig.Injector.PressedMouseButtons.Count == 0, "断连应自动释放仍按住的鼠标键");

        // 暂停/恢复。
        rig.Backend.State = Connected(ControllerButton.West);
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "重新连接后回到 Active");
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "重新连接后 X 应再次注入");
        var releaseBeforePause = rig.Backend.ReleaseCount;
        rig.Engine.Pause();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Paused, "Pause 后应进入 Paused");
        Assert(rig.Injector.PressedKeys.Count == 0, "Pause 应释放全部按键");
        Assert(rig.Backend.ReleaseCount > releaseBeforePause, "Pause 应释放手柄后端");
        Assert((rig.Engine.Snapshot.LastMessage ?? string.Empty).Contains("暂停", StringComparison.Ordinal), "Paused 状态应有中文提示");
        rig.Engine.Resume();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "Resume 后应恢复 Active");
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "Resume 后当前按住的 X 应重新注入");
        rig.Backend.State = Connected();
        WaitUntil(() => !rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "Resume 后松开 X 应正常抬起");

        // 睡眠/唤醒。
        rig.Engine.NotifyPowerSuspend();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Paused
                        && (rig.Engine.Snapshot.LastMessage ?? string.Empty).Contains("休眠", StringComparison.Ordinal),
            "NotifyPowerSuspend 后应进入 Paused 且提示休眠");
        rig.Engine.NotifyPowerResume();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "NotifyPowerResume 后应恢复 Active");

        // 配置热重载：R1 正按住左键时切换到新绑定 F13 → 旧左键先抬起，再按下 F13。
        rig.Backend.State = Connected(ControllerButton.RightShoulder);
        WaitUntil(() => rig.Injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "默认 R1 应按住鼠标左键");
        var changed = DefaultConfig.Create();
        changed.MouseSensitivity = 2222.0;
        changed.Bindings.Remove("North");
        changed.Bindings["RightShoulder"] = ActionBinding.Key(VirtualKeyCode.F13);
        rig.ConfigStore.Save(changed);
        rig.Engine.ReloadConfig();

        WaitUntil(() => Math.Abs(rig.Engine.CurrentConfig.MouseSensitivity - 2222.0) < 0.001, "ReloadConfig 应加载新配置");
        WaitUntil(() => rig.Engine.Snapshot.BindingsCount == 11, "热重载后状态 BindingsCount 应更新为 11");
        WaitUntil(() => !rig.Injector.PressedMouseButtons.Contains(MouseButtonKind.Left), "切换配置应释放旧映射按住的鼠标左键");
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.F13), "同一 R1 按住应改用新绑定 F13");
        rig.Backend.State = Connected();
        WaitUntil(() => !rig.Injector.PressedKeys.Contains(VirtualKeyCode.F13), "松开 R1 后 F13 应抬起");

        // 优雅退出：Stop 释放所有键与后端，并删除状态文件。
        rig.Backend.State = Connected(ControllerButton.West);
        WaitUntil(() => rig.Injector.PressedKeys.Contains(VirtualKeyCode.RightControl), "Stop 前先按住 RightControl");
        var releaseCallsBeforeStop = rig.Injector.ReleaseAllCount;
        var backendReleasesBeforeStop = rig.Backend.ReleaseCount;
        rig.Engine.Stop();
        Assert(!rig.Engine.IsRunning, "Stop 返回后 IsRunning 应为 false");
        Assert(rig.Injector.PressedKeys.Count == 0 && rig.Injector.PressedMouseButtons.Count == 0, "Stop 应释放全部按键");
        Assert(rig.Injector.ReleaseAllCount > releaseCallsBeforeStop, "Stop 应调用 ReleaseAll 兜底");
        Assert(rig.Backend.ReleaseCount > backendReleasesBeforeStop, "Stop 应释放手柄后端");
        Assert(rig.StatusStore.Read() is null, "Stop 后应删除 runtime-status.json 表示引擎已停止");

        // 可以再次 Start（读取的是热重载后的配置）。
        rig.Engine.Start();
        WaitUntil(() => rig.Engine.Snapshot.State == RuntimeState.Active, "Stop 后重新 Start 应再次进入 Active");
        Near(2222.0, rig.Engine.CurrentConfig.MouseSensitivity, 0.0, "重新 Start 后读取的是热重载后的配置");
        rig.Engine.Stop();
    }

    private static void TestInputBackendAbstraction()
    {
        Equal(0, (int)InputBackendKind.Win32SendInput, "InputBackendKind.Win32SendInput = 0");
        Equal(1, (int)InputBackendKind.VhfVirtualHid, "InputBackendKind.VhfVirtualHid = 1（下一阶段预留）");
        using var injector = new Win32InputInjector();
        IInputBackendInfo info = injector;
        Equal(InputBackendKind.Win32SendInput, info.BackendKind, "Win32InputInjector.BackendKind = Win32SendInput");
        Assert(info.BackendName.Contains("Win32", StringComparison.Ordinal), "Win32InputInjector.BackendName 含 Win32");
        Assert(!string.IsNullOrWhiteSpace(info.BackendDescription), "Win32InputInjector.BackendDescription 非空");
        var status = new RuntimeStatus();
        Equal(InputBackendKind.Win32SendInput, status.InputBackend, "RuntimeStatus.InputBackend 默认 Win32SendInput");
        var clone = status.Clone();
        Equal(InputBackendKind.Win32SendInput, clone.InputBackend, "RuntimeStatus.Clone 复制 InputBackend");
        Equal(status.InputBackendName, clone.InputBackendName, "RuntimeStatus.Clone 复制 InputBackendName");
        var custom = new RuntimeStatus
        {
            InputBackend = InputBackendKind.VhfVirtualHid,
            InputBackendName = "VHF",
            VirtualHidReady = true,
            VirtualHidVersion = "1.3.0",
            FallbackReason = null,
        };
        var customClone = custom.Clone();
        Equal(InputBackendKind.VhfVirtualHid, customClone.InputBackend, "RuntimeStatus.Clone 复制 VHF 后端种类");
        Assert(customClone.VirtualHidReady, "RuntimeStatus.Clone 复制 VirtualHidReady");
        Equal("1.3.0", customClone.VirtualHidVersion, "RuntimeStatus.Clone 复制 VirtualHidVersion");
        Equal((string?)null, customClone.FallbackReason, "RuntimeStatus.Clone 复制 FallbackReason");
    }

    private static void TestHidUsageMap()
    {
        var allKeys = Enum.GetValues<VirtualKeyCode>();
        Assert(allKeys.Length >= 100, "VirtualKeyCode 枚举值应完整");

        foreach (var vk in allKeys)
        {
            Assert(HidUsageMap.IsKnownKey(vk), $"VirtualKeyCode.{vk} 必须被 HidUsageMap 显式覆盖");
            var isBoot = HidUsageMap.TryMap(vk, out var mapping);
            var isConsumer = HidUsageMap.IsConsumerOnlyKey(vk);
            Assert(isBoot ^ isConsumer, $"VirtualKeyCode.{vk} 只能属于 Boot 键盘或 Consumer-only 之一");
            if (isBoot)
            {
                Assert(mapping.IsBootKeyboardKey, $"VirtualKeyCode.{vk} 的 Boot 映射不能全为 0");
            }
        }

        // 左右修饰键精确位掩码断言（重点：RightControl = 0x10，LeftControl = 0x01）
        Assert(HidUsageMap.TryMap(VirtualKeyCode.LeftControl, out var lCtrl), "LeftControl 映射存在");
        Equal((byte)0x01, lCtrl.ModifierBit, "LeftControl ModifierBit = 0x01");
        Equal((byte)0x00, lCtrl.UsageId, "LeftControl UsageId = 0");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.LeftShift, out var lShift), "LeftShift 映射存在");
        Equal((byte)0x02, lShift.ModifierBit, "LeftShift ModifierBit = 0x02");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.LeftAlt, out var lAlt), "LeftAlt 映射存在");
        Equal((byte)0x04, lAlt.ModifierBit, "LeftAlt ModifierBit = 0x04");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.LeftWindows, out var lWin), "LeftWindows 映射存在");
        Equal((byte)0x08, lWin.ModifierBit, "LeftWindows ModifierBit = 0x08");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.RightControl, out var rCtrl), "RightControl 映射存在");
        Equal((byte)0x10, rCtrl.ModifierBit, "RightControl ModifierBit = 0x10");
        Equal((byte)0x00, rCtrl.UsageId, "RightControl UsageId = 0");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.RightShift, out var rShift), "RightShift 映射存在");
        Equal((byte)0x20, rShift.ModifierBit, "RightShift ModifierBit = 0x20");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.RightAlt, out var rAlt), "RightAlt 映射存在");
        Equal((byte)0x40, rAlt.ModifierBit, "RightAlt ModifierBit = 0x40");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.RightWindows, out var rWin), "RightWindows 映射存在");
        Equal((byte)0x80, rWin.ModifierBit, "RightWindows ModifierBit = 0x80");

        // 常见键、方向键、字母数字与 F1~F24 精准断言
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Return, out var ret), "Return 映射存在");
        Equal((byte)0x28, ret.UsageId, "Return -> HID 0x28");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Escape, out var esc), "Escape 映射存在");
        Equal((byte)0x29, esc.UsageId, "Escape -> HID 0x29");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Backspace, out var bs), "Backspace 映射存在");
        Equal((byte)0x2A, bs.UsageId, "Backspace -> HID 0x2A");
        Assert(KeyNameCatalog.TryGetKey("Back", out var backAliasKey) && backAliasKey == VirtualKeyCode.Backspace, "KeyNameCatalog Back 别名指向 Backspace (0x08)");
        Assert(HidUsageMap.TryMap(backAliasKey, out var backAliasHid) && backAliasHid.UsageId == 0x2A, "Back 别名对应 HID Usage 0x2A");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Tab, out var tab), "Tab 映射存在");
        Equal((byte)0x2B, tab.UsageId, "Tab -> HID 0x2B");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Space, out var sp), "Space 映射存在");
        Equal((byte)0x2C, sp.UsageId, "Space -> HID 0x2C");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.Right, out var right), "Right 映射存在");
        Equal((byte)0x4F, right.UsageId, "Right -> HID 0x4F");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Left, out var left), "Left 映射存在");
        Equal((byte)0x50, left.UsageId, "Left -> HID 0x50");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Down, out var down), "Down 映射存在");
        Equal((byte)0x51, down.UsageId, "Down -> HID 0x51");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Up, out var up), "Up 映射存在");
        Equal((byte)0x52, up.UsageId, "Up -> HID 0x52");

        Assert(HidUsageMap.TryMap(VirtualKeyCode.A, out var keyA), "A 映射存在");
        Equal((byte)0x04, keyA.UsageId, "A -> HID 0x04");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Z, out var keyZ), "Z 映射存在");
        Equal((byte)0x1D, keyZ.UsageId, "Z -> HID 0x1D");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Number1, out var key1), "1 映射存在");
        Equal((byte)0x1E, key1.UsageId, "1 -> HID 0x1E");
        Assert(HidUsageMap.TryMap(VirtualKeyCode.Number0, out var key0), "0 映射存在");
        Equal((byte)0x27, key0.UsageId, "0 -> HID 0x27");

        for (var i = 0; i < 12; i++)
        {
            Assert(HidUsageMap.TryMap((VirtualKeyCode)((int)VirtualKeyCode.F1 + i), out var fn), $"F{i + 1} 映射存在");
            Equal((byte)(0x3A + i), fn.UsageId, $"F{i + 1} -> HID 0x{0x3A + i:X2}");

            Assert(HidUsageMap.TryMap((VirtualKeyCode)((int)VirtualKeyCode.F13 + i), out var fn2), $"F{i + 13} 映射存在");
            Equal((byte)(0x68 + i), fn2.UsageId, $"F{i + 13} -> HID 0x{0x68 + i:X2}");
        }
    }

    private static void TestKeyboardStateTracker()
    {
        var tracker = new KeyboardStateTracker();
        var empty = tracker.ToReportBytes();
        Equal(9, empty.Length, "初始键盘报告长度 = 9");
        Equal((byte)0x01, empty[0], "Report ID = 0x01");
        for (var i = 1; i < 9; i++)
        {
            Equal((byte)0x00, empty[i], $"初始键盘报告 Byte[{i}] = 0");
        }

        // RightControl + LeftControl 幂等与组合
        Assert(tracker.KeyDown(VirtualKeyCode.RightControl), "按下 RightControl 状态变化");
        Assert(!tracker.KeyDown(VirtualKeyCode.RightControl), "重复按下 RightControl 保持幂等");
        Equal((byte)0x10, tracker.Modifiers, "RightControl 置 0x10");
        Assert(tracker.KeyDown(VirtualKeyCode.LeftControl), "同时按下 LeftControl 状态变化");
        Equal((byte)0x11, tracker.Modifiers, "LeftControl + RightControl = 0x11");
        Equal((byte)0x11, tracker.ToReportBytes()[1], "报告 Byte 1 = 0x11");
        Assert(tracker.KeyUp(VirtualKeyCode.RightControl), "松开 RightControl 状态变化");
        Equal((byte)0x01, tracker.Modifiers, "仅保留 LeftControl = 0x01");
        Assert(!tracker.KeyUp(VirtualKeyCode.RightControl), "重复松开 RightControl 返回 false");

        // 6KRO 槽位、第 7 键保留与释放补位
        var keys = new[]
        {
            VirtualKeyCode.A, VirtualKeyCode.B, VirtualKeyCode.C,
            VirtualKeyCode.D, VirtualKeyCode.E, VirtualKeyCode.F,
        };
        foreach (var k in keys)
        {
            Assert(tracker.KeyDown(k), $"按下 {k} 生效");
        }

        Assert(tracker.KeyDown(VirtualKeyCode.G), "第 7 键 G 按下记录进队列");
        Equal(7, tracker.ActiveKeyCount, "ActiveKeyCount = 7");
        var report6 = tracker.ToReportBytes();
        Equal((byte)0x04, report6[3], "6KRO 槽位 0 = A (0x04)");
        Equal((byte)0x09, report6[8], "6KRO 槽位 5 = F (0x09)");

        // 释放 A 后，G (0x0A) 应顺位进入第 6 个槽位
        Assert(tracker.KeyUp(VirtualKeyCode.A), "释放 A 生效");
        var reportAfterUp = tracker.ToReportBytes();
        Equal((byte)0x05, reportAfterUp[3], "释放 A 后槽位 0 = B (0x05)");
        Equal((byte)0x0A, reportAfterUp[8], "释放 A 后第 7 键 G (0x0A) 补位进入槽位 5");

        // ReleaseAll 清零一切
        tracker.ReleaseAll();
        Assert(!tracker.HasAnyPressed, "ReleaseAll 后无任何按下键");
        var cleared = tracker.ToReportBytes();
        Equal((byte)0x01, cleared[0], "ReleaseAll 报告仍保留 Report ID 0x01");
        for (var i = 1; i < 9; i++)
        {
            Equal((byte)0x00, cleared[i], $"ReleaseAll 报告 Byte[{i}] = 0");
        }
    }

    private static void TestVhfProtocol()
    {
        Equal(new Guid("7a4d8b92-3e1f-4c6a-9d52-8b1e4f7c2a10"), VhfProtocol.DeviceInterfaceGuid, "DeviceInterfaceGuid 与头文件一致");
        Equal(0x00226004u, VhfProtocol.IoctlGetVersion, "IOCTL_DESKMOUSE_VHF_GET_VERSION = 0x00226004");
        Equal(0x0022A008u, VhfProtocol.IoctlSubmitKeyboard, "IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD = 0x0022A008");
        Equal(0x0022A00Cu, VhfProtocol.IoctlSubmitMouse, "IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE = 0x0022A00C");
        Equal(0x0022A010u, VhfProtocol.IoctlReleaseAll, "IOCTL_DESKMOUSE_VHF_RELEASE_ALL = 0x0022A010");

        // 版本结构解析
        var verBytes = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(verBytes.AsSpan(0, 4), 16);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(verBytes.AsSpan(4, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(8, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(10, 2), 3);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(verBytes.AsSpan(12, 2), 0);
        Assert(VhfVersionInfo.TryParse(verBytes, out var parsedVer), "有效 16 字节版本结构解析成功");
        Equal("1.3.0", parsedVer.VersionText, "VersionText = 1.3.0");
        Assert(!VhfVersionInfo.TryParse(verBytes.AsSpan(0, 15), out _), "不足 16 字节拒绝解析");

        // 9 字节键盘帧
        var kbd = VhfProtocol.BuildKeyboardReport(0x10, new byte[] { 0x28, 0x04 });
        Equal(9, kbd.Length, "键盘报告 9 字节");
        Equal((byte)0x01, kbd[0], "Report ID 0x01");
        Equal((byte)0x10, kbd[1], "Modifiers = 0x10 (RightControl)");
        Equal((byte)0x00, kbd[2], "Reserved = 0x00");
        Equal((byte)0x28, kbd[3], "KeyCode[0] = 0x28");
        Equal((byte)0x04, kbd[4], "KeyCode[1] = 0x04");
        Equal((byte)0x00, kbd[5], "KeyCode[2] = 0x00");

        // 8 字节鼠标帧（负数 int16 相对位移 + 滚轮边界钳位）
        var mouse = VhfProtocol.BuildMouseReport(0x05, -1234, 25000, -2, 3);
        Equal(8, mouse.Length, "鼠标报告 8 字节");
        Equal((byte)0x02, mouse[0], "Report ID 0x02");
        Equal((byte)0x05, mouse[1], "Buttons = Left|Middle (0x05)");
        Equal((short)-1234, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(mouse.AsSpan(2, 2)), "DeltaX = -1234 小端");
        Equal((short)25000, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(mouse.AsSpan(4, 2)), "DeltaY = 25000 小端");
        Equal((sbyte)-2, unchecked((sbyte)mouse[6]), "VerticalWheel = -2");
        Equal((sbyte)3, unchecked((sbyte)mouse[7]), "HorizontalWheel = 3");

        var clamped = VhfProtocol.BuildMouseReport(0xFF, -40000, 40000, -200, 200);
        Equal((byte)0x1F, clamped[1], "Buttons 仅保留低 5 位");
        Equal((short)-32767, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clamped.AsSpan(2, 2)), "DeltaX 下界钳位 -32767");
        Equal((short)32767, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clamped.AsSpan(4, 2)), "DeltaY 上界钳位 32767");
        Equal((sbyte)-127, unchecked((sbyte)clamped[6]), "VerticalWheel 下界钳位 -127");
        Equal((sbyte)127, unchecked((sbyte)clamped[7]), "HorizontalWheel 上界钳位 127");
    }

    private static void TestCompositeInputInjector()
    {
        // 1. VHF 就绪时：所有标准键、鼠标移动、按键、滚轮走 VHF；ToggleTouchKeyboard 与 Consumer-only 走 Win32
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var transport = new FakeVhfTransport { CanConnect = true };
        var fallback = new RecordingInjector();
        using (var composite = new CompositeInputInjector(transport, fallback, time))
        {
            Equal(InputBackendKind.VhfVirtualHid, composite.BackendKind, "VHF 就绪时 BackendKind = VhfVirtualHid");
            Assert(composite.VirtualHidReady, "VirtualHidReady = true");
            Equal("1.3.0", composite.VirtualHidVersion, "VirtualHidVersion = 1.3.0");
            Equal((string?)null, composite.FallbackReason, "FallbackReason = null");

            composite.Key(VirtualKeyCode.RightControl, down: true);
            composite.MoveMouse(-300, 450);
            composite.MouseButton(MouseButtonKind.Left, down: true);
            composite.MouseWheel(2, -1);
            composite.MouseButton(MouseButtonKind.Left, down: false);
            composite.Key(VirtualKeyCode.RightControl, down: false);

            Equal(2, transport.KeyboardReports.Count, "VHF 收到 2 份键盘报告");
            Equal((byte)0x10, transport.KeyboardReports[0][1], "VHF 键盘报告 Byte 1 = 0x10 (RightControl)");
            Equal((byte)0x00, transport.KeyboardReports[1][1], "VHF 键盘抬起归零");
            Equal(4, transport.MouseReports.Count, "VHF 收到 4 份鼠标报告（移动+按下+滚轮+抬起）");
            Equal(0, fallback.KeyEvents.Count, "VHF 模式下 fallback 不应收到标准键");
            Equal(0, fallback.MouseEvents.Count, "VHF 模式下 fallback 不应收到鼠标按键");
            Equal(0, fallback.Moves.Count, "VHF 模式下 fallback 不应收到鼠标移动");
            Equal(0, fallback.Wheels.Count, "VHF 模式下 fallback 不应收到滚轮");

            // ToggleTouchKeyboard 始终走 Win32
            composite.SystemAction(SystemActionType.ToggleTouchKeyboard);
            Equal(1, fallback.SystemActions.Count, "ToggleTouchKeyboard 走 fallback");
            Equal(SystemActionType.ToggleTouchKeyboard, fallback.SystemActions[0], "SystemAction 为 ToggleTouchKeyboard");

            // Consumer-only 媒体键单独走 fallback 并配对 down/up
            composite.Key(VirtualKeyCode.MediaPlayPause, down: true);
            composite.Key(VirtualKeyCode.MediaPlayPause, down: false);
            Equal(2, fallback.KeyEvents.Count, "Consumer-only 键走 fallback（down + up）");
            Equal(2, transport.KeyboardReports.Count, "Consumer-only 键不发给 VHF");
        }

        // 2. 故障时按住键位期间不降级，绝不把半截 up 发给 fallback；全部松开后才完成降级
        var transport2 = new FakeVhfTransport { CanConnect = true };
        var fallback2 = new RecordingInjector();
        using (var composite2 = new CompositeInputInjector(transport2, fallback2, time))
        {
            composite2.Key(VirtualKeyCode.RightControl, down: true);
            Equal(1, transport2.KeyboardReports.Count, "RightControl 按下走 VHF");

            // 鼠标按下瞬间 VHF 故障
            transport2.FailMouseWrites = true;
            composite2.MouseButton(MouseButtonKind.Left, down: true);
            Assert(composite2.IsPendingFallback, "有按住键期间发生故障 → 进入等待归零降级过渡态");
            Assert(!composite2.VirtualHidReady, "故障后 VirtualHidReady 立即为 false");
            Assert(!string.IsNullOrWhiteSpace(composite2.FallbackReason), "故障后记录 FallbackReason");
            Equal(InputBackendKind.VhfVirtualHid, composite2.BackendKind, "未归零前 BackendKind 暂不切换到 Win32");

            // 先松开 RightControl，此时左键仍按住 → 不切换也不向 fallback 发 up
            composite2.Key(VirtualKeyCode.RightControl, down: false);
            Assert(composite2.IsPendingFallback, "左键仍按住时继续等待");
            Equal(0, fallback2.KeyEvents.Count, "绝不向 fallback 发送未配对的 RightControl up");
            Equal(0, fallback2.MouseEvents.Count, "左键未松开时 fallback 无任何事件");

            // 再松开左键 → 此时全部按住归零，安全完成降级，且 fallback 绝不收到半截 MouseUp
            composite2.MouseButton(MouseButtonKind.Left, down: false);
            Assert(!composite2.IsPendingFallback, "零按住后退出过渡态");
            Equal(InputBackendKind.Win32SendInput, composite2.BackendKind, "零按住后完成降级为 Win32SendInput");
            Equal(0, fallback2.MouseEvents.Count, "绝不向 fallback 发送未配对的 MouseLeft up");

            // 此后新按键完整走 fallback
            composite2.Key(VirtualKeyCode.A, down: true);
            composite2.Key(VirtualKeyCode.A, down: false);
            Equal(2, fallback2.KeyEvents.Count, "降级后的新按键完整走 fallback down+up");
        }

        // 3. 零按住时故障立即无缝降级并在后续动作直接使用 Win32
        var transport3 = new FakeVhfTransport { CanConnect = true };
        var fallback3 = new RecordingInjector();
        using (var composite3 = new CompositeInputInjector(transport3, fallback3, time))
        {
            transport3.FailMouseWrites = true;
            composite3.MoveMouse(15, -20);
            Equal(InputBackendKind.Win32SendInput, composite3.BackendKind, "零按住时 MoveMouse 故障立即降级");
            Equal(1, fallback3.Moves.Count, "零按住故障时本帧 MoveMouse 立即改由 fallback 补发");
            Equal((15, -20), fallback3.Moves[0], "补发的 MoveMouse 坐标一致");
        }

        // 4. ReleaseAll 在过渡期立即完成降级；空闲且过间隔后热恢复回 VHF
        var transport4 = new FakeVhfTransport { CanConnect = false, ConnectError = "尚未安装 VHF 驱动" };
        var fallback4 = new RecordingInjector();
        using (var composite4 = new CompositeInputInjector(transport4, fallback4, time, TimeSpan.FromSeconds(3)))
        {
            Equal(InputBackendKind.Win32SendInput, composite4.BackendKind, "驱动未安装时启动直接降级 Win32SendInput");
            Assert(!composite4.VirtualHidReady, "VirtualHidReady = false");
            Equal("尚未安装 VHF 驱动", composite4.FallbackReason, "记录初始降级原因");

            // 在 Win32 上按住一个键期间，即使 VHF 恢复上线也不半途切换
            composite4.Key(VirtualKeyCode.Space, down: true);
            transport4.CanConnect = true;
            time.Advance(TimeSpan.FromSeconds(5));
            composite4.RefreshBackendIfIdle();
            Equal(InputBackendKind.Win32SendInput, composite4.BackendKind, "Win32 按住键未松开时禁止热恢复切换后端");

            // 松开按键并达到重连周期后，空闲热恢复回 VHF
            composite4.Key(VirtualKeyCode.Space, down: false);
            Equal(2, fallback4.KeyEvents.Count, "Space 的 down/up 均在 Win32 配对完成");
            composite4.RefreshBackendIfIdle();
            Equal(InputBackendKind.VhfVirtualHid, composite4.BackendKind, "零按住且已过重连间隔 → 热恢复回 VHF");
            Assert(composite4.VirtualHidReady, "热恢复后 VirtualHidReady = true");
            Equal((string?)null, composite4.FallbackReason, "热恢复后 FallbackReason 清空");
        }
    }

    // ------------------------------------------------------------------
    // 测试替身
    // ------------------------------------------------------------------

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        private long _ticks;

        public ManualTimeProvider(DateTimeOffset start)
        {
            _now = start;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        // 触觉节流用单调时间戳：频率固定 1000（1 tick = 1ms），Advance 时与 UTC 同步前进。
        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            _ticks += (long)Math.Round(delta.TotalMilliseconds);
        }
    }

    private sealed class RecordingHapticFeedback : IHapticFeedback
    {
        private readonly object _gate = new();
        private readonly List<(TrackpadSide Side, TrackpadHapticStrength Strength)> _pulses = new();
        private readonly List<(TrackpadSide Side, TrackpadHapticStrength Strength)> _clicks = new();
        private readonly List<TrackpadHapticStrength> _radialSelections = new();

        public IReadOnlyList<(TrackpadSide Side, TrackpadHapticStrength Strength)> Pulses
        {
            get
            {
                lock (_gate)
                {
                    return _pulses.ToArray();
                }
            }
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _pulses.Count;
                }
            }
        }

        public IReadOnlyList<(TrackpadSide Side, TrackpadHapticStrength Strength)> Clicks
        {
            get
            {
                lock (_gate)
                {
                    return _clicks.ToArray();
                }
            }
        }

        public IReadOnlyList<TrackpadHapticStrength> RadialSelections
        {
            get
            {
                lock (_gate)
                {
                    return _radialSelections.ToArray();
                }
            }
        }

        public void PulseTrackpadTick(TrackpadSide side, TrackpadHapticStrength strength)
        {
            lock (_gate)
            {
                _pulses.Add((side, strength));
            }
        }

        public void PulseTrackpadClick(TrackpadSide side, TrackpadHapticStrength strength)
        {
            lock (_gate)
            {
                _clicks.Add((side, strength));
            }
        }

        public void PulseRadialSelectionChanged(TrackpadHapticStrength strength)
        {
            lock (_gate)
            {
                _radialSelections.Add(strength);
            }
        }
    }

    private sealed class RecordingInjector : IInputInjector
    {
        private readonly object _gate = new();
        private readonly List<KeyEvent> _keyEvents = new();
        private readonly List<MouseEvent> _mouseEvents = new();
        private readonly List<(int Dx, int Dy)> _moves = new();
        private readonly List<(int Vertical, int Horizontal)> _wheels = new();
        private readonly List<SystemActionType> _systemActions = new();
        private readonly HashSet<VirtualKeyCode> _pressedKeys = new();
        private readonly HashSet<MouseButtonKind> _pressedMouseButtons = new();
        private int _releaseAllCount;
        private int _elevatedCheckCount;
        private bool _elevated;

        public bool Elevated
        {
            get
            {
                lock (_gate)
                {
                    return _elevated;
                }
            }
            set
            {
                lock (_gate)
                {
                    _elevated = value;
                }
            }
        }

        public int ReleaseAllCount
        {
            get
            {
                lock (_gate)
                {
                    return _releaseAllCount;
                }
            }
        }

        public int ElevatedCheckCount
        {
            get
            {
                lock (_gate)
                {
                    return _elevatedCheckCount;
                }
            }
        }

        public IReadOnlyList<KeyEvent> KeyEvents
        {
            get
            {
                lock (_gate)
                {
                    return _keyEvents.ToArray();
                }
            }
        }

        public IReadOnlyList<MouseEvent> MouseEvents
        {
            get
            {
                lock (_gate)
                {
                    return _mouseEvents.ToArray();
                }
            }
        }

        public IReadOnlyList<(int Dx, int Dy)> Moves
        {
            get
            {
                lock (_gate)
                {
                    return _moves.ToArray();
                }
            }
        }

        public IReadOnlyList<(int Vertical, int Horizontal)> Wheels
        {
            get
            {
                lock (_gate)
                {
                    return _wheels.ToArray();
                }
            }
        }

        public IReadOnlyList<SystemActionType> SystemActions
        {
            get
            {
                lock (_gate)
                {
                    return _systemActions.ToArray();
                }
            }
        }

        public IReadOnlyCollection<VirtualKeyCode> PressedKeys
        {
            get
            {
                lock (_gate)
                {
                    return new HashSet<VirtualKeyCode>(_pressedKeys);
                }
            }
        }

        public IReadOnlyCollection<MouseButtonKind> PressedMouseButtons
        {
            get
            {
                lock (_gate)
                {
                    return new HashSet<MouseButtonKind>(_pressedMouseButtons);
                }
            }
        }

        public void MoveMouse(int dx, int dy)
        {
            lock (_gate)
            {
                _moves.Add((dx, dy));
            }
        }

        public void MouseButton(MouseButtonKind btn, bool down)
        {
            lock (_gate)
            {
                _mouseEvents.Add(new MouseEvent(btn, down));
                if (down)
                {
                    _pressedMouseButtons.Add(btn);
                }
                else
                {
                    _pressedMouseButtons.Remove(btn);
                }
            }
        }

        public void MouseWheel(int verticalDelta, int horizontalDelta)
        {
            lock (_gate)
            {
                _wheels.Add((verticalDelta, horizontalDelta));
            }
        }

        public void Key(VirtualKeyCode key, bool down)
        {
            lock (_gate)
            {
                _keyEvents.Add(new KeyEvent(key, down));
                if (down)
                {
                    _pressedKeys.Add(key);
                }
                else
                {
                    _pressedKeys.Remove(key);
                }
            }
        }

        public void SystemAction(SystemActionType action)
        {
            lock (_gate)
            {
                _systemActions.Add(action);
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _releaseAllCount++;
                _pressedKeys.Clear();
                _pressedMouseButtons.Clear();
            }
        }

        public bool IsForegroundElevated()
        {
            lock (_gate)
            {
                _elevatedCheckCount++;
                return _elevated;
            }
        }

        /// <summary>只清空观测日志与计数，不清 pressed 集合（调用方应已确认释放完毕）。</summary>
        public void ClearLog()
        {
            lock (_gate)
            {
                _keyEvents.Clear();
                _mouseEvents.Clear();
                _moves.Clear();
                _wheels.Clear();
                _systemActions.Clear();
                _releaseAllCount = 0;
            }
        }

        internal readonly record struct KeyEvent(VirtualKeyCode Key, bool Down);

        internal readonly record struct MouseEvent(MouseButtonKind Button, bool Down);
    }

    private sealed class FakeBackend : IControllerBackend
    {
        private readonly object _gate = new();
        private ControllerState _state = ControllerState.Disconnected;
        private int _pollCount;
        private int _releaseCount;
        private int _disposeCount;
        private readonly List<(ControllerReleaseReason Reason, bool RestoreLizardMode)> _releases = new();

        public string? LastError { get; set; }

        public ControllerState State
        {
            get
            {
                lock (_gate)
                {
                    return _state;
                }
            }
            set
            {
                lock (_gate)
                {
                    _state = value;
                }
            }
        }

        public int PollCount
        {
            get
            {
                lock (_gate)
                {
                    return _pollCount;
                }
            }
        }

        public int ReleaseCount
        {
            get
            {
                lock (_gate)
                {
                    return _releaseCount;
                }
            }
        }

        public IReadOnlyList<(ControllerReleaseReason Reason, bool RestoreLizardMode)> Releases
        {
            get
            {
                lock (_gate)
                {
                    return _releases.ToArray();
                }
            }
        }

        public int DisposeCount
        {
            get
            {
                lock (_gate)
                {
                    return _disposeCount;
                }
            }
        }

        public ControllerState Poll()
        {
            lock (_gate)
            {
                _pollCount++;
                return _state;
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                _releaseCount++;
            }
        }

        public void Release(ControllerReleaseReason reason, bool restoreLizardMode)
        {
            lock (_gate)
            {
                _releaseCount++;
                _releases.Add((reason, restoreLizardMode));
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposeCount++;
            }
        }
    }

    private sealed class FakeVhfTransport : IVhfHidTransport
    {
        public bool CanConnect { get; set; } = true;
        public bool FailKeyboardWrites { get; set; }
        public bool FailMouseWrites { get; set; }
        public string ConnectError { get; set; } = "假 VHF 驱动未连接";
        public VhfVersionInfo Version { get; set; } = new(16, VhfProtocol.ProtocolVersion, 1, 3, 0, 0);

        public List<byte[]> KeyboardReports { get; } = new();
        public List<byte[]> MouseReports { get; } = new();
        public int ReleaseAllCount { get; private set; }
        public int DisconnectCount { get; private set; }

        public bool IsConnected { get; private set; }
        public VhfVersionInfo? DriverVersion => IsConnected ? Version : null;
        public string? LastError { get; private set; }
        public event Action<string>? Faulted;

        public bool TryEnsureConnected()
        {
            if (IsConnected)
            {
                return true;
            }

            if (!CanConnect)
            {
                LastError = ConnectError;
                return false;
            }

            IsConnected = true;
            LastError = null;
            return true;
        }

        public bool SubmitKeyboardReport(ReadOnlySpan<byte> report)
        {
            if (!IsConnected || FailKeyboardWrites)
            {
                LastError = "模拟 VHF 键盘写入故障";
                IsConnected = false;
                Faulted?.Invoke(LastError);
                return false;
            }

            KeyboardReports.Add(report.ToArray());
            return true;
        }

        public bool SubmitMouseReport(ReadOnlySpan<byte> report)
        {
            if (!IsConnected || FailMouseWrites)
            {
                LastError = "模拟 VHF 鼠标写入故障";
                IsConnected = false;
                Faulted?.Invoke(LastError);
                return false;
            }

            MouseReports.Add(report.ToArray());
            return true;
        }

        public bool ReleaseAll()
        {
            ReleaseAllCount++;
            return IsConnected;
        }

        public void Disconnect()
        {
            DisconnectCount++;
            IsConnected = false;
        }

        public void Dispose()
        {
            IsConnected = false;
        }
    }

    private sealed class SteamProbeSwitch
    {
        private int _flags;

        public void Set(bool steam, bool game)
        {
            Volatile.Write(ref _flags, (steam ? 1 : 0) | (game ? 2 : 0));
        }

        public SteamProbeResult Read()
        {
            var flags = Volatile.Read(ref _flags);
            return new SteamProbeResult((flags & 1) != 0, (flags & 2) != 0);
        }
    }

    private sealed class EngineRig : IDisposable
    {
        public string Directory { get; }
        public ConfigStore ConfigStore { get; }
        public RuntimeStatusStore StatusStore { get; }
        public RecordingInjector Injector { get; } = new();
        public RecordingHapticFeedback Haptic { get; } = new();
        public FakeBackend Backend { get; } = new();
        public SteamProbeSwitch Probe { get; } = new();
        public SteamWatcher Watcher { get; }
        public DeskMouseEngine Engine { get; }

        public EngineRig(TimeSpan? steamExitDebounce = null)
        {
            Directory = NewTempDirectory("engine");
            ConfigStore = new ConfigStore(Path.Combine(Directory, "config.json"));
            ConfigStore.Save(DefaultConfig.Create());
            StatusStore = new RuntimeStatusStore(Path.Combine(Directory, "runtime-status.json"));
            Watcher = new SteamWatcher(Probe.Read, resumeDebounce: steamExitDebounce ?? TimeSpan.FromMilliseconds(250));
            var options = new DeskMouseEngineOptions
            {
                EnableConfigWatcher = false,
                PollInterval = TimeSpan.FromMilliseconds(5),
                UseHighResolutionTimer = false,
                WriteRuntimeStatus = true,
            };
            Engine = new DeskMouseEngine(
                ConfigStore, Backend, Injector, Watcher, StatusStore, options, hapticFeedback: Haptic);
        }

        public void Dispose()
        {
            try
            {
                Engine.Dispose();
            }
            catch (Exception)
            {
                // 测试清理忽略。
            }
        }
    }

    private sealed class FakeAudioHapticsProcessOps : IAudioHapticsProcessOps
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> MatchingDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ProcessStartInfo> StartedInfos { get; } = new();
        public List<int> CloseWindowPids { get; } = new();
        public List<int> WaitForExitTimeouts { get; } = new();
        public List<int> KilledPids { get; } = new();

        public int NextStartedPid { get; set; } = 1001;
        public bool NextProcessAliveAfterStart { get; set; } = true;
        public bool CloseMainWindowResult { get; set; } = true;
        public bool WaitForExitOnStopResult { get; set; } = true;

        private readonly Dictionary<int, AudioHapticsProcessInfo> _running = new();
        private bool _justStarted;

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public bool HasMatchingFile(string directory, string searchPattern) => MatchingDirectories.Contains(directory);

        public IReadOnlyList<AudioHapticsProcessInfo> FindMatchingProcesses(
            string? normalizedExecutablePath, string defaultProcessName)
        {
            return _running.Values
                .Where(p => (!string.IsNullOrWhiteSpace(normalizedExecutablePath)
                             && string.Equals(p.ExecutablePath, normalizedExecutablePath, StringComparison.OrdinalIgnoreCase))
                            || string.Equals(p.ProcessName, defaultProcessName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Pid)
                .ToList();
        }

        public int StartProcess(ProcessStartInfo startInfo)
        {
            StartedInfos.Add(startInfo);
            var pid = NextStartedPid;
            _justStarted = true;
            if (NextProcessAliveAfterStart)
            {
                _running[pid] = new AudioHapticsProcessInfo(
                    pid,
                    Path.GetFileNameWithoutExtension(startInfo.FileName),
                    startInfo.FileName);
            }

            return pid;
        }

        public bool IsProcessAlive(int pid) => _running.ContainsKey(pid);

        public bool TryCloseMainWindow(int pid)
        {
            CloseWindowPids.Add(pid);
            return CloseMainWindowResult && _running.ContainsKey(pid);
        }

        public bool WaitForExit(int pid, int timeoutMs)
        {
            WaitForExitTimeouts.Add(timeoutMs);
            if (_justStarted && timeoutMs == AudioHapticsManager.StartupConfirmTimeoutMs)
            {
                _justStarted = false;
                return !NextProcessAliveAfterStart;
            }

            if (WaitForExitOnStopResult)
            {
                _running.Remove(pid);
                return true;
            }

            return !_running.ContainsKey(pid);
        }

        public void KillProcessTree(int pid)
        {
            KilledPids.Add(pid);
            _running.Remove(pid);
        }
    }
}

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DeskMouse.Cli;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Companion;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;
using DeskMouse.Core.Runtime;
using DeskMouse.SteamSync;

namespace DeskMouse.Cli.Tests;

/// <summary>
/// DeskMouse.Cli 离线自检程序（不依赖 xUnit，直接运行即可）。
/// 所有命令均通过 --config 指向临时目录；不触碰真实 %LOCALAPPDATA%、真实 Steam 目录或真实计划任务。
/// 覆盖 schema、config 全链路、status（无文件/活 PID/过期 PID/损坏文件）、ConfigSyncAdapter、
/// sync-steam dry-run/apply/inspect、autostart xml/status/on/off、probe 假后端与清理、help 与错误码。
/// </summary>
internal static class Program
{
    private static string _tempRoot = string.Empty;
    private static string _configPath = string.Empty;
    private static int _assertionNumber;
    private static int _passed;
    private static int _failed;
    private static readonly List<string> Failures = new();

    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _tempRoot = Path.Combine(ResolveTempBase(), "DeskMouse.Cli.Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        FreshConfig("bootstrap");
        var watch = Stopwatch.StartNew();

        Console.WriteLine("DeskMouse.Cli 离线自检程序（全部使用临时 --config，不触碰真实 LOCALAPPDATA / Steam / 计划任务）");

        try
        {
            RunSection("schema 自发现与 help", TestSchemaAndHelp);
            RunSection("全局选项 --config / --json", TestGlobalOptions);
            RunSection("config get 默认配置", TestConfigGetDefaults);
            RunSection("config set 类型、规范化与错误", TestConfigSet);
            RunSection("config bind 别名、大小写与错误", TestConfigBind);
            RunSection("config reset 回到默认一期", TestConfigReset);
            RunSection("status 无状态文件 / 活 PID / 过期 PID / 损坏状态", TestStatus);
            RunSection("ConfigSyncAdapter 默认映射与 warning", TestConfigSyncAdapter);
            RunSection("sync-steam dry-run / apply / inspect（临时 Steam 目录）", TestSyncSteamCli);
            RunSection("v1.2.0：schema、SystemAction、OffOnlyInGame、--mode blank", TestV12Features);
            RunSection("autostart xml / status / on / off 与权限提示", TestAutoStart);
            RunSection("v1.3.2：audio-haptics 与 config set audioHaptics.*", TestAudioHapticsCli);
            RunSection("v1.4.0：leftTriggerHold.enabled、config bind --layer 与 schema v3", TestLeftTriggerCli);
            RunSection("probe 假后端、时间上限、Release+Dispose 清理", TestProbe);
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add("未捕获异常：" + ex);
            Console.WriteLine("[失败] 未捕获异常：" + ex);
        }
        finally
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch (Exception)
            {
                // 临时目录清理失败不影响测试结论。
            }
        }

        Console.WriteLine();
        Console.WriteLine($"共执行 {_assertionNumber} 条断言：通过 {_passed}，失败 {_failed}；耗时 {watch.ElapsedMilliseconds} ms。");
        if (_failed > 0)
        {
            Console.WriteLine("失败列表：");
            foreach (var failure in Failures)
            {
                Console.WriteLine("  - " + failure);
            }
        }

        return _failed == 0 ? 0 : 1;
    }

    // ==================================================================
    // 1. schema 与 help
    // ==================================================================

    private static void TestSchemaAndHelp()
    {
        FreshConfig("schema");

        var schema = Exec("schema", "--json");
        Equal(0, schema.ExitCode, "schema --json 退出码为 0");
        Equal(string.Empty, schema.Stderr, "schema --json 成功时 stderr 为空");
        using var doc = ParseJson(schema);
        var root = doc.RootElement;

        Equal("DeskMouse.Cli", root.GetProperty("tool").GetString(), "schema.tool 为 DeskMouse.Cli");
        Equal("1.4.0", root.GetProperty("version").GetString(), "schema.version 为 1.4.0");
        var keyNames = StringArray(root.GetProperty("validKeyNames"));
        Check(keyNames.Contains("RightControl"), "schema.validKeyNames 包含 RightControl");
        Check(keyNames.Contains("Backspace"), "schema.validKeyNames 包含 Backspace");
        Check(keyNames.Contains("Return"), "schema.validKeyNames 包含 Return");

        var acceptedButtons = StringArray(root.GetProperty("controllerButtons"));
        Check(acceptedButtons.Contains("R1"), "schema.controllerButtons 包含别名 R1");
        Check(acceptedButtons.Contains("RightShoulder"), "schema.controllerButtons 包含规范名 RightShoulder");
        Check(acceptedButtons.Contains("X") && acceptedButtons.Contains("West"), "schema.controllerButtons 同时包含 X 与 West");

        var canonicalButtons = StringArray(root.GetProperty("validControllerButtonNames"));
        Equal(21, canonicalButtons.Count, "schema.validControllerButtonNames 为 21 个规范按钮");
        Check(!canonicalButtons.Contains("R1"), "schema.validControllerButtonNames 只列规范名（不含别名 R1）");
        Equal("RightShoulder", root.GetProperty("controllerButtonAliases").GetProperty("R1").GetString(), "schema.controllerButtonAliases.R1 → RightShoulder");
        Equal("West", root.GetProperty("controllerButtonAliases").GetProperty("X").GetString(), "schema.controllerButtonAliases.X → West");

        var fields = StringArray(root.GetProperty("configFieldNames"));
        var expectedFields = new[]
        {
            "mouseSensitivity", "mouseDeadzone", "scrollSensitivity", "invertVerticalScroll",
            "invertHorizontalScroll", "trackpadHapticsEnabled", "trackpadHapticsStrength",
            "steamCoexistenceMode", "autoStart",
            "audioHaptics.executablePath", "audioHaptics.disableLizardRescue",
            "leftTriggerHold.enabled"
        };
        Check(fields.SequenceEqual(expectedFields), "schema.configFieldNames 为 12 个可写配置字段（含 2 个触觉字段 + 2 个 audioHaptics 字段 + leftTriggerHold.enabled）");
        Equal(12, root.GetProperty("configFields").GetArrayLength(), "schema.configFields 元数据有 12 项");
        Check(root.GetProperty("configFields").EnumerateArray().Any(
            item => item.GetProperty("name").GetString() == "mouseSensitivity" &&
                    item.GetProperty("type").GetString() == "number"), "schema.configFields 含 mouseSensitivity 的 number 元数据");
        Check(root.GetProperty("configFields").EnumerateArray().Any(
            item => item.GetProperty("name").GetString() == "trackpadHapticsEnabled" &&
                    item.GetProperty("type").GetString() == "boolean" &&
                    item.GetProperty("defaultValue").GetBoolean()), "schema.configFields 含 trackpadHapticsEnabled 的 boolean 元数据与默认 true");
        Check(root.GetProperty("configFields").EnumerateArray().Any(
            item => item.GetProperty("name").GetString() == "trackpadHapticsStrength" &&
                    item.GetProperty("type").GetString() == "enum" &&
                    item.GetProperty("defaultValue").GetString() == "Medium" &&
                    StringArray(item.GetProperty("allowedValues")).SequenceEqual(new[] { "Low", "Medium", "High" })),
            "schema.configFields 含 trackpadHapticsStrength 的 enum 元数据（Low/Medium/High，默认 Medium）");

        var mouseButtons = StringArray(root.GetProperty("validMouseButtonNames"));
        Check(mouseButtons.Contains("Left") && mouseButtons.Contains("Right") && mouseButtons.Contains("Middle"), "schema.validMouseButtonNames 含 Left/Right/Middle");
        var actionNames = StringArray(root.GetProperty("validActionNames"));
        Check(actionNames.Contains("MouseButton") && actionNames.Contains("Key") && actionNames.Contains("None"), "schema.validActionNames 含 MouseButton/Key/None");

        var examples = StringArray(root.GetProperty("examples"));
        Check(examples.Count >= 10, "schema.examples 至少 10 条示例命令");
        Check(examples.Any(text => text.Contains("sync-steam --dry-run", StringComparison.Ordinal)), "schema.examples 含 sync-steam --dry-run 示例");
        Check(examples.Any(text => text.Contains("sync-steam --apply", StringComparison.Ordinal)), "schema.examples 含 sync-steam --apply 示例");
        Check(examples.Any(text => text.Contains("config bind R1", StringComparison.Ordinal)), "schema.examples 含 R1 绑定示例");
        Check(root.GetProperty("commands").EnumerateArray().Any(
            item => item.GetProperty("name").GetString() == "probe"), "schema.commands 含 probe 元数据");
        Check(root.GetProperty("steamSyncSlots").EnumerateArray().Any(
            item => item.GetProperty("slot").GetString() == "R1" &&
                    item.GetProperty("button").GetString() == "RightShoulder"), "schema.steamSyncSlots 含 R1 ← RightShoulder");
        Check(root.TryGetProperty("defaultConfig", out var defaultConfig) &&
              defaultConfig.GetProperty("mouseSensitivity").GetDouble() == 1200.0, "schema.defaultConfig 反映默认值");
        Contains(schema.Stdout, "\"RightControl\"", "schema --json 原始 stdout 含 RightControl（UTF-8 中文不转义）");
        Contains(schema.Stdout, "\"R1\"", "schema --json 原始 stdout 含 R1");
        Check(!File.Exists(_configPath), "schema --json 不创建配置文件");

        var humanSchema = Exec("schema");
        Equal(0, humanSchema.ExitCode, "schema（人类模式）退出码为 0");
        Contains(humanSchema.Stdout, "合法配置字段", "schema 人类输出含合法配置字段");
        Contains(humanSchema.Stdout, "RightControl", "schema 人类输出含 RightControl");
        Contains(humanSchema.Stdout, "R1→RightShoulder", "schema 人类输出含 R1→RightShoulder");
        Contains(humanSchema.Stdout, "示例命令", "schema 人类输出含示例命令");

        var help = Exec("help");
        Equal(0, help.ExitCode, "help 退出码为 0");
        Contains(help.Stdout, "用法：", "help 输出含中文用法");
        Contains(help.Stdout, "sync-steam", "help 输出含 sync-steam");
        Contains(help.Stdout, "autostart", "help 输出含 autostart");
        Contains(help.Stdout, "probe", "help 输出含 probe");
        Contains(help.Stdout, "配置", "help 输出为中文说明");
        Contains(help.Stdout, "退出码", "help 输出含退出码约定");

        var dashHelp = Exec("--help");
        Equal(0, dashHelp.ExitCode, "--help 退出码为 0");
        Contains(dashHelp.Stdout, "DeskMouse.Cli", "--help 输出工具名称");

        var configHelp = Exec("help", "config");
        Equal(0, configHelp.ExitCode, "help config 退出码为 0");
        Contains(configHelp.Stdout, "mouseSensitivity", "help config 列出合法字段");
        Contains(configHelp.Stdout, "config bind", "help config 列出 config bind");

        var unknown = Exec("nonexistent-command", "--json");
        Check(unknown.ExitCode != 0, "未知命令返回非 0 退出码");
        using var unknownDoc = ParseJson(unknown);
        Check(!unknownDoc.RootElement.GetProperty("ok").GetBoolean(), "未知命令 JSON ok=false");
        Contains(unknownDoc.RootElement.GetProperty("error").GetString() ?? string.Empty, "未知命令", "未知命令 JSON 错误为中文");
        Contains(unknown.Stderr, "未知命令", "未知命令 stderr 也输出中文原因");
    }

    // ==================================================================
    // 2. 全局选项
    // ==================================================================

    private static void TestGlobalOptions()
    {
        FreshConfig("global-options");

        var before = RawExec(null, "--config", _configPath, "config", "path");
        Equal(0, before.ExitCode, "--config 放在命令前也能解析");
        Equal(_configPath, before.Stdout.Trim(), "config path 输出绝对路径且与 --config 一致");
        Equal(string.Empty, before.Stderr, "config path 成功时 stderr 为空");
        Check(Path.IsPathFullyQualified(before.Stdout.Trim()), "config path 输出为绝对路径");
        Check(!File.Exists(_configPath), "config path 不创建配置文件");

        var equalsForm = RawExec(null, "config", "path", "--json", "--config=" + _configPath);
        Equal(0, equalsForm.ExitCode, "--config=<path> 与 --json 放末尾可用");
        using (var doc = ParseJson(equalsForm))
        {
            Equal(_configPath, doc.RootElement.GetProperty("configPath").GetString(), "--config= 覆盖路径进入 JSON configPath");
            Check(doc.RootElement.GetProperty("ok").GetBoolean(), "config path --json ok=true");
        }

        var jsonFirst = RawExec(null, "--json", "config", "get", "--config", _configPath);
        Equal(0, jsonFirst.ExitCode, "--json 放在命令前也可用");
        using (var doc = ParseJson(jsonFirst))
        {
            Equal(1200.0, doc.RootElement.GetProperty("mouseSensitivity").GetDouble(), "全局 --json 位于命令前时 config get 输出纯 JSON");
        }

        Check(File.Exists(_configPath), "config get 通过 --config 写入的是临时配置（不是真实 LOCALAPPDATA）");

        var missingValue = RawExec(null, "status", "--json", "--config");
        Check(missingValue.ExitCode != 0, "--config 缺少路径参数时返回非 0");
        using (var doc = ParseJson(missingValue))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "--config 缺值时 stdout 仍为合法 JSON 且 ok=false");
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "--config", "--config 缺值错误说明中文原因");
        }

        Contains(missingValue.Stderr, "错误：", "参数错误时 stderr 输出中文错误行");

        var emptyEquals = RawExec(null, "status", "--json", "--config=");
        Check(emptyEquals.ExitCode != 0, "--config= 空路径返回非 0");
        using (var doc = ParseJson(emptyEquals))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "不能为空", "--config= 空路径错误原因");
        }
    }

    // ==================================================================
    // 3. config get 默认值
    // ==================================================================

    private static void TestConfigGetDefaults()
    {
        FreshConfig("config-get");
        Check(!File.Exists(_configPath), "起始临时 config.json 不存在");

        var result = Exec("config", "get", "--json");
        Equal(0, result.ExitCode, "config get --json 退出码为 0");
        Equal(string.Empty, result.Stderr, "config get --json 成功时 stderr 为空");
        using var doc = ParseJson(result);
        var root = doc.RootElement;

        Equal(3, root.GetProperty("schemaVersion").GetInt32(), "默认 schemaVersion=3");
        Equal(1200.0, root.GetProperty("mouseSensitivity").GetDouble(), "默认 mouseSensitivity=1200");
        Equal(0.0005, root.GetProperty("mouseDeadzone").GetDouble(), "默认 mouseDeadzone=0.0005");
        Equal(32.0, root.GetProperty("scrollSensitivity").GetDouble(), "默认 scrollSensitivity=32");
        Check(!root.GetProperty("invertVerticalScroll").GetBoolean(), "默认 invertVerticalScroll=false");
        Check(!root.GetProperty("invertHorizontalScroll").GetBoolean(), "默认 invertHorizontalScroll=false");
        Check(root.GetProperty("trackpadHapticsEnabled").GetBoolean(), "默认 trackpadHapticsEnabled=true");
        Equal("Medium", root.GetProperty("trackpadHapticsStrength").GetString(), "默认 trackpadHapticsStrength=Medium");
        Check(!root.GetProperty("autoStart").GetBoolean(), "默认 autoStart=false");
        Equal("OffWhileSteam", root.GetProperty("steamCoexistenceMode").GetString(), "默认 steamCoexistenceMode=OffWhileSteam");

        var bindings = root.GetProperty("bindings");
        Equal(12, bindings.EnumerateObject().Count(), "默认 bindings 共 12 条");
        Check(!bindings.TryGetProperty("LeftTrackpadClick", out _), "默认 bindings 不包含 LeftTrackpadClick");
        Equal("MouseButton: Left", bindings.GetProperty("RightShoulder").GetString(), "默认 RightShoulder → MouseButton: Left");
        Equal("MouseButton: Right", bindings.GetProperty("LeftShoulder").GetString(), "默认 LeftShoulder → MouseButton: Right");
        Equal("Key: Return", bindings.GetProperty("South").GetString(), "默认 South → Key: Return");
        Equal("Key: Escape", bindings.GetProperty("East").GetString(), "默认 East → Key: Escape");
        Equal("Key: RightControl", bindings.GetProperty("West").GetString(), "默认 West → Key: RightControl");
        Equal("MouseButton: Middle", bindings.GetProperty("North").GetString(), "默认 North → MouseButton: Middle");
        Equal("Key: Up", bindings.GetProperty("DPadUp").GetString(), "默认 DPadUp → Key: Up");
        Equal("Key: Down", bindings.GetProperty("DPadDown").GetString(), "默认 DPadDown → Key: Down");
        Equal("Key: Left", bindings.GetProperty("DPadLeft").GetString(), "默认 DPadLeft → Key: Left");
        Equal("Key: Right", bindings.GetProperty("DPadRight").GetString(), "默认 DPadRight → Key: Right");
        Equal("SystemAction: ToggleTouchKeyboard", bindings.GetProperty("View").GetString(), "默认 View → SystemAction: ToggleTouchKeyboard");

        Check(File.Exists(_configPath), "config get 首次运行写出默认 config.json");
        using (var fileDoc = JsonDocument.Parse(File.ReadAllText(_configPath)))
        {
            Equal(1200.0, fileDoc.RootElement.GetProperty("mouseSensitivity").GetDouble(), "落盘的 config.json 也是合法 JSON 且含默认值");
            Equal("MouseButton: Left", fileDoc.RootElement.GetProperty("bindings").GetProperty("RightShoulder").GetString(), "落盘配置的绑定为字符串形式 MouseButton: Left");
        }

        var again = Exec("config", "get");
        Equal(0, again.ExitCode, "config get 人类模式退出码为 0");
        Contains(again.Stdout, "mouseSensitivity", "人类摘要含 mouseSensitivity");
        Contains(again.Stdout, "RightShoulder", "人类摘要含 RightShoulder");
        Contains(again.Stdout, "trackpadHapticsEnabled", "人类摘要含 trackpadHapticsEnabled");
        Contains(again.Stdout, "trackpadHapticsStrength", "人类摘要含 trackpadHapticsStrength");
        Contains(again.Stdout, "有效绑定数：12", "人类摘要含有效绑定数 12");
        Contains(again.Stdout, "MouseButton: Left", "人类摘要含绑定文本");

        Check(!File.Exists(_configPath + ".tmp"), "原子保存后没有 .tmp 残留");
    }

    // ==================================================================
    // 4. config set
    // ==================================================================

    private static void TestConfigSet()
    {
        FreshConfig("config-set-invalid-empty");

        var badBeforeFile = Exec("config", "set", "noSuchField", "1", "--json");
        Check(badBeforeFile.ExitCode != 0, "非法配置字段在加载前被拒并返回非 0");
        Check(!File.Exists(_configPath), "非法配置字段不会创建 config.json");

        FreshConfig("config-set");

        var setSensitivity = Exec("config", "set", "mouseSensitivity", "1500.5", "--json");
        Equal(0, setSensitivity.ExitCode, "config set mouseSensitivity 退出码为 0");
        Equal(string.Empty, setSensitivity.Stderr, "config set 成功时 stderr 为空");
        using (var doc = ParseJson(setSensitivity))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "config set --json ok=true");
            Equal("config set", root.GetProperty("command").GetString(), "config set 结果 command 字段");
            Equal("mouseSensitivity", root.GetProperty("key").GetString(), "config set 结果 key=规范字段名");
            Equal(1500.5, root.GetProperty("value").GetDouble(), "config set 输出新值 value=1500.5");
            Equal(1200.0, root.GetProperty("previousValue").GetDouble(), "config set 输出 previousValue=1200");
            Equal(1500.5, root.GetProperty("config").GetProperty("mouseSensitivity").GetDouble(), "config set 结果含完整新配置");
            Equal(_configPath, root.GetProperty("configPath").GetString(), "config set 结果 configPath 为临时路径");
            Check(root.GetProperty("hotReload").GetBoolean(), "config set 结果 hotReload=true");
            Contains(root.GetProperty("message").GetString() ?? string.Empty, "ConfigWatcher", "config set 消息说明 ConfigWatcher 自动热重载");
        }

        using (var fileDoc = JsonDocument.Parse(File.ReadAllText(_configPath)))
        {
            Equal(1500.5, fileDoc.RootElement.GetProperty("mouseSensitivity").GetDouble(), "config set 已原子写入 config.json");
        }

        var getAfter = Exec("config", "get", "--json");
        using (var doc = ParseJson(getAfter))
        {
            Equal(1500.5, doc.RootElement.GetProperty("mouseSensitivity").GetDouble(), "config get 读回 mouseSensitivity=1500.5");
        }

        Equal(0, Exec("config", "set", "scrollSensitivity", "24", "--json").ExitCode, "config set scrollSensitivity 成功");
        Equal(0, Exec("config", "set", "mouseDeadzone", "0.001", "--json").ExitCode, "config set mouseDeadzone 成功");

        using (var doc = ParseJson(Exec("config", "set", "invertVerticalScroll", "true", "--json")))
        {
            Check(doc.RootElement.GetProperty("value").GetBoolean(), "config set invertVerticalScroll 输出布尔新值 true");
            Check(doc.RootElement.GetProperty("config").GetProperty("invertVerticalScroll").GetBoolean(), "config set 后配置中 invertVerticalScroll=true");
        }

        using (var doc = ParseJson(Exec("config", "set", "invertHorizontalScroll", "TRUE", "--json")))
        {
            Check(doc.RootElement.GetProperty("value").GetBoolean(), "config set 布尔值大小写不敏感（TRUE）");
        }

        using (var doc = ParseJson(Exec("config", "set", "steamCoexistenceMode", "manual", "--json")))
        {
            Equal("Manual", doc.RootElement.GetProperty("value").GetString(), "config set steamCoexistenceMode manual 规范化为 Manual");
            Equal("Manual", doc.RootElement.GetProperty("config").GetProperty("steamCoexistenceMode").GetString(), "配置中 steamCoexistenceMode 序列化为字符串 Manual");
            Equal("OffWhileSteam", doc.RootElement.GetProperty("previousValue").GetString(), "config set 输出 previousValue=OffWhileSteam");
        }

        using (var doc = ParseJson(Exec("config", "set", "autoStart", "true", "--json")))
        {
            Check(doc.RootElement.GetProperty("value").GetBoolean(), "config set autoStart true 成功");
            Check(doc.RootElement.GetProperty("config").GetProperty("autoStart").GetBoolean(), "config autoStart 字段=true");
        }

        using (var doc = ParseJson(Exec("config", "set", "trackpadHapticsEnabled", "false", "--json")))
        {
            Check(!doc.RootElement.GetProperty("value").GetBoolean(), "config set trackpadHapticsEnabled false 输出布尔新值 false");
            Check(doc.RootElement.GetProperty("previousValue").GetBoolean(), "config set trackpadHapticsEnabled 的 previousValue=true");
            Check(!doc.RootElement.GetProperty("config").GetProperty("trackpadHapticsEnabled").GetBoolean(), "config 中 trackpadHapticsEnabled=false");
        }

        using (var doc = ParseJson(Exec("config", "set", "trackpadHapticsStrength", "high", "--json")))
        {
            Equal("High", doc.RootElement.GetProperty("value").GetString(), "config set trackpadHapticsStrength high 规范化为 High");
            Equal("Medium", doc.RootElement.GetProperty("previousValue").GetString(), "trackpadHapticsStrength 的 previousValue=Medium");
            Equal("High", doc.RootElement.GetProperty("config").GetProperty("trackpadHapticsStrength").GetString(), "config 中 trackpadHapticsStrength 序列化为字符串 High");
        }

        using (var doc = ParseJson(Exec("config", "set", "MOUSESENSITIVITY", "1600", "--json")))
        {
            Equal("mouseSensitivity", doc.RootElement.GetProperty("key").GetString(), "config set 字段名大小写不敏感并输出规范名");
            Equal(1600.0, doc.RootElement.GetProperty("value").GetDouble(), "config set MOUSESENSITIVITY=1600");
        }

        using (var doc = ParseJson(Exec("config", "get", "--json")))
        {
            var root = doc.RootElement;
            Equal(1600.0, root.GetProperty("mouseSensitivity").GetDouble(), "最终 mouseSensitivity=1600");
            Equal(24.0, root.GetProperty("scrollSensitivity").GetDouble(), "最终 scrollSensitivity=24");
            Equal(0.001, root.GetProperty("mouseDeadzone").GetDouble(), "最终 mouseDeadzone=0.001");
            Check(root.GetProperty("invertVerticalScroll").GetBoolean(), "最终 invertVerticalScroll=true");
            Check(root.GetProperty("invertHorizontalScroll").GetBoolean(), "最终 invertHorizontalScroll=true");
            Equal("Manual", root.GetProperty("steamCoexistenceMode").GetString(), "最终 steamCoexistenceMode=Manual");
            Check(root.GetProperty("autoStart").GetBoolean(), "最终 autoStart=true");
            Check(!root.GetProperty("trackpadHapticsEnabled").GetBoolean(), "最终 trackpadHapticsEnabled=false");
            Equal("High", root.GetProperty("trackpadHapticsStrength").GetString(), "最终 trackpadHapticsStrength=High");
        }

        var snapshot = File.ReadAllText(_configPath);

        var unknownKey = Exec("config", "set", "noSuchField", "1", "--json");
        Check(unknownKey.ExitCode != 0, "非法配置字段返回非 0 退出码");
        using (var doc = ParseJson(unknownKey))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "非法字段 JSON ok=false");
            var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "未知的配置字段", "非法字段错误为中文");
            Contains(error, "mouseSensitivity", "非法字段错误列出合法字段");
            Equal("unknown_config_key", doc.RootElement.GetProperty("errorCode").GetString(), "非法字段 errorCode=unknown_config_key");
        }

        Contains(unknownKey.Stderr, "未知的配置字段", "非法字段 stderr 也有中文错误");
        Equal(snapshot, File.ReadAllText(_configPath), "非法字段不会修改配置文件");

        var badNumber = Exec("config", "set", "mouseSensitivity", "abc", "--json");
        Check(badNumber.ExitCode != 0, "非数字 mouseSensitivity 返回非 0");
        using (var doc = ParseJson(badNumber))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "有限数字", "非数字错误说明需要有限数字");
        }

        Equal(snapshot, File.ReadAllText(_configPath), "非数字失败后配置保持不变");

        var negative = Exec("config", "set", "mouseSensitivity", "-5", "--json");
        Check(negative.ExitCode != 0, "负 mouseSensitivity 被 ConfigValidator 拒绝");
        using (var doc = ParseJson(negative))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "大于 0", "负灵敏度错误说明必须大于 0");
        }

        var badDeadzone = Exec("config", "set", "mouseDeadzone", "1.5", "--json");
        Check(badDeadzone.ExitCode != 0, "mouseDeadzone=1.5 超出 [0,1) 被拒绝");
        using (var doc = ParseJson(badDeadzone))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "mouseDeadzone", "死区错误信息指明字段");
        }

        var badBool = Exec("config", "set", "autoStart", "maybe", "--json");
        Check(badBool.ExitCode != 0, "autoStart=maybe 被拒绝");
        using (var doc = ParseJson(badBool))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "true 或 false", "布尔错误说明只接受 true/false");
        }

        var numericEnum = Exec("config", "set", "steamCoexistenceMode", "0", "--json");
        Check(numericEnum.ExitCode != 0, "steamCoexistenceMode 不接受数字 0");

        var badEnum = Exec("config", "set", "steamCoexistenceMode", "Bogus", "--json");
        Check(badEnum.ExitCode != 0, "steamCoexistenceMode=Bogus 被拒绝");
        using (var doc = ParseJson(badEnum))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "OffWhileSteam", "枚举错误列出 OffWhileSteam 与 Manual");
        }

        var badHapticsBool = Exec("config", "set", "trackpadHapticsEnabled", "maybe", "--json");
        Check(badHapticsBool.ExitCode != 0, "trackpadHapticsEnabled=maybe 被拒绝");
        using (var doc = ParseJson(badHapticsBool))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "true 或 false", "触觉布尔错误说明只接受 true/false");
        }

        var numericHapticsStrength = Exec("config", "set", "trackpadHapticsStrength", "1", "--json");
        Check(numericHapticsStrength.ExitCode != 0, "trackpadHapticsStrength 不接受数字 1");

        var badHapticsStrength = Exec("config", "set", "trackpadHapticsStrength", "Bogus", "--json");
        Check(badHapticsStrength.ExitCode != 0, "trackpadHapticsStrength=Bogus 被拒绝");
        using (var doc = ParseJson(badHapticsStrength))
        {
            var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "Low", "触觉强度错误列出 Low");
            Contains(error, "High", "触觉强度错误列出 High");
            Equal("invalid_config_value", doc.RootElement.GetProperty("errorCode").GetString(), "非法触觉强度 errorCode=invalid_config_value");
        }

        Equal(snapshot, File.ReadAllText(_configPath), "所有非法 set 后配置仍保持最后一次合法值");
        Check(!File.Exists(_configPath + ".tmp"), "config set 后没有 .tmp 残留");

        var plainError = Exec("config", "set", "mouseSensitivity", "abc");
        Check(plainError.ExitCode != 0, "无 --json 的错误也返回非 0");
        Equal(string.Empty, plainError.Stdout, "无 --json 的错误 stdout 为空");
        Contains(plainError.Stderr, "错误：", "无 --json 的错误在 stderr 输出中文错误");
    }

    // ==================================================================
    // 5. config bind
    // ==================================================================

    private static void TestConfigBind()
    {
        FreshConfig("config-bind");

        var aliasCase = Exec("config", "bind", "R1", "Key: rctrl", "--json");
        Equal(0, aliasCase.ExitCode, "config bind R1 \"Key: rctrl\" 退出码为 0");
        Equal(string.Empty, aliasCase.Stderr, "config bind 成功时 stderr 为空");
        using (var doc = ParseJson(aliasCase))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "config bind --json ok=true");
            Equal("RightShoulder", root.GetProperty("button").GetString(), "R1 规范化为 RightShoulder");
            Equal("R1", root.GetProperty("requestedButton").GetString(), "config bind 保留 requestedButton=R1");
            Equal("Key: RightControl", root.GetProperty("action").GetString(), "Key: rctrl 规范化为 Key: RightControl");
            Equal("Key: RightControl", root.GetProperty("binding").GetString(), "binding 字段为规范化动作文本");
            Check(!root.GetProperty("isNone").GetBoolean(), "isNone=false");
            Equal("Key: RightControl", root.GetProperty("config").GetProperty("bindings").GetProperty("RightShoulder").GetString(), "配置的 RightShoulder 已改为 Key: RightControl");
            Check(!root.GetProperty("config").GetProperty("bindings").TryGetProperty("R1", out _), "配置中不再出现别名键 R1（避免重复绑定）");
        Equal(12, root.GetProperty("bindingsCount").GetInt32(), "替换绑定后有效绑定数仍为 12");
            Check(root.GetProperty("hotReload").GetBoolean(), "config bind 结果 hotReload=true");
        }

        using (var doc = ParseJson(Exec("config", "get", "--json")))
        {
            var bindings = doc.RootElement.GetProperty("bindings");
            Equal("Key: RightControl", bindings.GetProperty("RightShoulder").GetString(), "config get 读回 RightShoulder=Key: RightControl");
            Check(!bindings.TryGetProperty("R1", out _), "config get 的 bindings 只有规范键 RightShoulder");
        Equal(12, bindings.EnumerateObject().Count(), "config bind 后 bindings 条目仍为 12");
        }

        using (var doc = ParseJson(Exec("config", "bind", "x", "key: backspace", "--json")))
        {
            Equal("West", doc.RootElement.GetProperty("button").GetString(), "小写别名 x 规范化为 West");
            Equal("Key: Backspace", doc.RootElement.GetProperty("action").GetString(), "key: backspace 规范化为 Key: Backspace");
            Equal("Key: Backspace", doc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("West").GetString(), "配置的 West 已改为 Key: Backspace");
        }

        using (var doc = ParseJson(Exec("config", "bind", "West", "mousebutton: left", "--json")))
        {
            Equal("MouseButton: Left", doc.RootElement.GetProperty("action").GetString(), "动作种类与鼠标按键大小写不敏感并规范化为 MouseButton: Left");
            Equal("MouseButton: Left", doc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("West").GetString(), "配置的 West 已改为 MouseButton: Left");
        }

        using (var doc = ParseJson(Exec("config", "bind", "r1", "Key: RightControl", "--json")))
        {
            Equal("RightShoulder", doc.RootElement.GetProperty("button").GetString(), "再次以小写 r1 绑定仍归一到 RightShoulder");
            var bindings = doc.RootElement.GetProperty("config").GetProperty("bindings");
            Equal(12, bindings.EnumerateObject().Count(), "重复绑定不会产生重复别名条目");
            Equal("Key: RightControl", bindings.GetProperty("RightShoulder").GetString(), "再次绑定 R1 的值正确");
        }

        using (var doc = ParseJson(Exec("config", "bind", "L4", "None", "--json")))
        {
            Check(doc.RootElement.GetProperty("isNone").GetBoolean(), "config bind L4 None 的 isNone=true");
            Equal("None", doc.RootElement.GetProperty("action").GetString(), "config bind L4 None 规范化为 None");
            Equal("None", doc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("L4").GetString(), "配置的 L4 写入 \"None\"");
        Equal(12, doc.RootElement.GetProperty("bindingsCount").GetInt32(), "绑定到 None 不计入有效绑定数（仍为 12）");
        }

        using (var doc = ParseJson(Exec("config", "get", "--json")))
        {
            Equal("None", doc.RootElement.GetProperty("bindings").GetProperty("L4").GetString(), "config get 读回 L4=None");
        }

        using (var doc = ParseJson(Exec("config", "bind", "l4", "Key: F13", "--json")))
        {
            Equal("L4", doc.RootElement.GetProperty("button").GetString(), "L4 小写仍规范化为 L4");
            Equal("Key: F13", doc.RootElement.GetProperty("action").GetString(), "L4 可绑定到合法键盘键 F13");
        Equal(13, doc.RootElement.GetProperty("bindingsCount").GetInt32(), "L4 绑定有效动作后有效绑定数变为 13");
        }

        var snapshot = File.ReadAllText(_configPath);

        var badButton = Exec("config", "bind", "NOPE", "Key: A", "--json");
        Check(badButton.ExitCode != 0, "未知手柄按钮返回非 0 退出码");
        using (var doc = ParseJson(badButton))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "未知按钮 JSON ok=false");
            var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "未知的手柄按键", "未知按钮中文错误");
            Contains(error, "RightShoulder", "未知按钮错误列出合法按钮");
            Equal("invalid_button", doc.RootElement.GetProperty("errorCode").GetString(), "未知按钮 errorCode=invalid_button");
        }

        var badAction = Exec("config", "bind", "R1", "Key: NotARealKey", "--json");
        Check(badAction.ExitCode != 0, "非法按键名动作返回非 0 退出码");
        using (var doc = ParseJson(badAction))
        {
            var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "无法解析动作绑定", "非法动作中文错误");
            Contains(error, "RightControl", "非法动作错误给出合法动作示例");
            Equal("invalid_action_binding", doc.RootElement.GetProperty("errorCode").GetString(), "非法动作 errorCode=invalid_action_binding");
        }

        var bareAction = Exec("config", "bind", "R1", "Left", "--json");
        Check(bareAction.ExitCode != 0, "缺少 \"MouseButton:\" 前缀的裸动作被拒绝");

        var missingAction = Exec("config", "bind", "R1", "--json");
        Check(missingAction.ExitCode != 0, "config bind 缺少 action 参数返回非 0");
        using (var doc = ParseJson(missingAction))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "用法：config bind", "缺少 action 时给出用法提示");
        }

        Equal(snapshot, File.ReadAllText(_configPath), "所有非法 bind 之后配置保持不变");

        // 旧配置使用别名键时，config bind 应替换别名条目而不是叠加成重复绑定。
        FreshConfig("config-bind-alias-key");
        var store = new ConfigStore(_configPath);
        var seeded = DefaultConfig.Create();
        var seededValue = seeded.Bindings["RightShoulder"];
        seeded.Bindings.Remove("RightShoulder");
        seeded.Bindings["R1"] = seededValue;
        store.Save(seeded);
        var replaced = Exec("config", "bind", "RightShoulder", "MouseButton: Right", "--json");
        Equal(0, replaced.ExitCode, "旧别名键配置上 config bind 成功");
        using (var doc = ParseJson(replaced))
        {
            var bindings = doc.RootElement.GetProperty("config").GetProperty("bindings");
            Check(!bindings.TryGetProperty("R1", out _), "旧别名键 R1 已被移除");
            Equal("MouseButton: Right", bindings.GetProperty("RightShoulder").GetString(), "规范键 RightShoulder 已更新为新动作");
        Equal(12, bindings.EnumerateObject().Count(), "替换旧别名后绑定总数仍为 12（无重复）");
        }

        var human = Exec("config", "bind", "L1", "Key: LeftControl");
        Equal(0, human.ExitCode, "config bind 人类模式退出码为 0");
        Contains(human.Stdout, "已绑定", "config bind 人类输出含已绑定提示");
        Contains(human.Stdout, "LeftControl", "config bind 人类输出含规范动作");
        Contains(human.Stdout, "ConfigWatcher", "config bind 人类输出提示自动热重载");
        Check(!File.Exists(_configPath + ".tmp"), "config bind 后没有 .tmp 残留");
    }

    // ==================================================================
    // 6. config reset
    // ==================================================================

    private static void TestConfigReset()
    {
        FreshConfig("config-reset");

        Equal(0, Exec("config", "set", "mouseSensitivity", "2222", "--json").ExitCode, "重置前设置 mouseSensitivity=2222");
        Equal(0, Exec("config", "set", "invertVerticalScroll", "true", "--json").ExitCode, "重置前设置 invertVerticalScroll=true");
        Equal(0, Exec("config", "set", "trackpadHapticsEnabled", "false", "--json").ExitCode, "重置前设置 trackpadHapticsEnabled=false");
        Equal(0, Exec("config", "set", "trackpadHapticsStrength", "High", "--json").ExitCode, "重置前设置 trackpadHapticsStrength=High");
        Equal(0, Exec("config", "bind", "R1", "Key: F13", "--json").ExitCode, "重置前把 R1 改为 Key: F13");

        var reset = Exec("config", "reset", "--json");
        Equal(0, reset.ExitCode, "config reset --json 退出码为 0");
        Equal(string.Empty, reset.Stderr, "config reset 成功时 stderr 为空");
        using (var doc = ParseJson(reset))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "config reset --json ok=true");
            Equal("config reset", root.GetProperty("command").GetString(), "config reset 结果 command");
            Equal(_configPath, root.GetProperty("configPath").GetString(), "config reset 结果 configPath 为临时路径");
        Equal(12, root.GetProperty("bindingsCount").GetInt32(), "config reset 后有效绑定数为 12");
            Check(root.GetProperty("hotReload").GetBoolean(), "config reset 结果 hotReload=true");
            var config = root.GetProperty("config");
            Equal(1200.0, config.GetProperty("mouseSensitivity").GetDouble(), "重置后 mouseSensitivity=1200");
            Check(!config.GetProperty("invertVerticalScroll").GetBoolean(), "重置后 invertVerticalScroll=false");
            Check(config.GetProperty("trackpadHapticsEnabled").GetBoolean(), "重置后 trackpadHapticsEnabled=true");
            Equal("Medium", config.GetProperty("trackpadHapticsStrength").GetString(), "重置后 trackpadHapticsStrength=Medium");
            Equal("OffWhileSteam", config.GetProperty("steamCoexistenceMode").GetString(), "重置后 steamCoexistenceMode=OffWhileSteam");
            Equal("MouseButton: Left", config.GetProperty("bindings").GetProperty("RightShoulder").GetString(), "重置后 RightShoulder=MouseButton: Left");
            Equal("Key: RightControl", config.GetProperty("bindings").GetProperty("West").GetString(), "重置后 West=Key: RightControl");
            Check(!config.GetProperty("bindings").TryGetProperty("L4", out _), "重置后不含之前新增的 L4 绑定");
        Equal(12, config.GetProperty("bindings").EnumerateObject().Count(), "重置后 bindings 恰为 12 条默认绑定");
        }

        using (var doc = ParseJson(Exec("config", "get", "--json")))
        {
            Equal(1200.0, doc.RootElement.GetProperty("mouseSensitivity").GetDouble(), "config reset 后 config get 读回默认 mouseSensitivity");
            Equal("MouseButton: Left", doc.RootElement.GetProperty("bindings").GetProperty("RightShoulder").GetString(), "config reset 后 config get 读回默认 R1 绑定");
        }

        var human = Exec("config", "reset");
        Equal(0, human.ExitCode, "config reset 人类模式退出码为 0");
        Contains(human.Stdout, "默认一期配置", "config reset 人类输出说明默认一期配置");
        Contains(human.Stdout, "ConfigWatcher", "config reset 人类输出提示自动热重载");
        Check(!File.Exists(_configPath + ".tmp"), "config reset 后没有 .tmp 残留");
    }

    // ==================================================================
    // 7. status
    // ==================================================================

    private static void TestStatus()
    {
        FreshConfig("status-no-config");
        var noConfig = ExecWith(OfflineDeps(), "status", "--json");
        Equal(0, noConfig.ExitCode, "无配置文件的 status --json 退出码为 0");
        using (var doc = ParseJson(noConfig))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("engineRunning").GetBoolean(), "无运行态文件时 engineRunning=false");
            Check(!root.GetProperty("staleStatusFile").GetBoolean(), "无运行态文件时 staleStatusFile=false");
            Check(!root.GetProperty("statusFileExists").GetBoolean(), "无运行态文件时 statusFileExists=false");
            Equal(JsonValueKind.Null, root.GetProperty("runtimeStatus").ValueKind, "无运行态文件时 runtimeStatus=null");
            Check(!root.GetProperty("configExists").GetBoolean(), "无配置时 configExists=false");
        Equal(12, root.GetProperty("bindingsCount").GetInt32(), "无配置时按默认配置统计 bindingsCount=12");
            Equal(_configPath, root.GetProperty("configPath").GetString(), "status.configPath 等于 --config 临时路径");
        }

        Check(!File.Exists(_configPath), "status 不会创建缺失的 config.json");
        var noConfigStatusPath = Path.Combine(Path.GetDirectoryName(_configPath)!, "runtime-status.json");
        Check(!File.Exists(noConfigStatusPath), "status 不会创建缺失的 runtime-status.json");

        FreshConfig("status");
        Equal(0, Exec("config", "get", "--json").ExitCode, "准备 status 测试的临时默认配置");
        var statusPath = Path.Combine(Path.GetDirectoryName(_configPath)!, RuntimeStatusStore.DefaultFileName);

        var deps = OfflineDeps();
        deps.ProbeSteam = () => SteamProbeResult.None;
        deps.IsAutoStartEnabled = _ => false;

        var noStatus = ExecWith(deps, "status", "--json");
        Equal(0, noStatus.ExitCode, "无运行态文件时 status --json 退出码为 0");
        using (var doc = ParseJson(noStatus))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("engineRunning").GetBoolean(), "status 无文件 engineRunning=false");
            Check(!root.GetProperty("staleStatusFile").GetBoolean(), "status 无文件 staleStatusFile=false");
            Check(!root.GetProperty("statusFileExists").GetBoolean(), "status 无文件 statusFileExists=false");
            Check(!root.GetProperty("statusFileReadable").GetBoolean(), "status 无文件 statusFileReadable=false");
            Equal(statusPath, root.GetProperty("statusPath").GetString(), "status.statusPath 为配置同目录 runtime-status.json");
            Equal(JsonValueKind.Null, root.GetProperty("runtimeStatus").ValueKind, "status 无文件 runtimeStatus=null");
            Equal(JsonValueKind.Null, root.GetProperty("statusError").ValueKind, "status 无文件 statusError=null");
            Check(!root.GetProperty("steam").GetProperty("running").GetBoolean(), "status 注入的实时 Steam 探测 running=false");
            Check(!root.GetProperty("steam").GetProperty("gameRunning").GetBoolean(), "status 注入的实时 Steam 探测 gameRunning=false");
            Equal("NoSteam", root.GetProperty("steam").GetProperty("state").GetString(), "status steam.state=NoSteam");
            Equal("NoSteam", root.GetProperty("steamState").GetString(), "status steamState=NoSteam");
            Check(!root.GetProperty("steamRunning").GetBoolean(), "status steamRunning=false");
            Check(root.GetProperty("configExists").GetBoolean(), "status configExists=true（临时配置已创建）");
            Check(root.GetProperty("configValid").GetBoolean(), "status configValid=true");
        Equal(12, root.GetProperty("bindingsCount").GetInt32(), "status bindingsCount=12");
            Check(!root.GetProperty("autoStartEnabled").GetBoolean(), "status autoStartEnabled 使用注入的 false");
            Equal(@"\SteamControllerDesk\AutoStart", root.GetProperty("autoStartTaskName").GetString(), "status 报告计划任务名 \\SteamControllerDesk\\AutoStart");
            Equal("Win32SendInput", root.GetProperty("inputBackend").GetString(), "无 VHF 驱动时 status inputBackend=Win32SendInput");
            Check(!root.GetProperty("virtualHidReady").GetBoolean(), "无 VHF 驱动时 virtualHidReady=false");
            Equal(JsonValueKind.Null, root.GetProperty("virtualHidVersion").ValueKind, "无 VHF 驱动时 virtualHidVersion=null");
            Check(!string.IsNullOrWhiteSpace(root.GetProperty("fallbackReason").GetString()), "无 VHF 驱动时给出 fallbackReason");
        }

        // 未运行引擎但检测到 VHF 驱动就绪
        var vhfReadyDeps = OfflineDeps();
        vhfReadyDeps.ProbeVirtualHid = () => new VhfInterfaceProbeResult(
            true,
            @"\\?\root#deskmouse_vhf_hid#0000",
            true,
            false,
            new VhfVersionInfo(16, 1, 1, 3, 0, 0),
            null);
        using (var doc = ParseJson(ExecWith(vhfReadyDeps, "status", "--json")))
        {
            var root = doc.RootElement;
            Equal("VhfVirtualHid", root.GetProperty("inputBackend").GetString(), "离线探测 VHF 就绪时 inputBackend=VhfVirtualHid");
            Check(root.GetProperty("virtualHidReady").GetBoolean(), "离线探测 VHF 就绪时 virtualHidReady=true");
            Equal("1.3.0", root.GetProperty("virtualHidVersion").GetString(), "离线探测 VHF 版本为 1.3.0");
            Equal(JsonValueKind.Null, root.GetProperty("fallbackReason").ValueKind, "离线探测 VHF 就绪时 fallbackReason=null");
        }

        Check(!File.Exists(statusPath), "status 不创建运行态文件");

        var humanNoStatus = ExecWith(deps, "status");
        Equal(0, humanNoStatus.ExitCode, "status 人类模式退出码为 0");
        Contains(humanNoStatus.Stdout, "DeskMouse 运行状态", "status 人类输出标题");
        Contains(humanNoStatus.Stdout, "没有运行态文件", "status 人类输出说明无运行态文件");
        Contains(humanNoStatus.Stdout, "实时 Steam 探测", "status 人类输出含实时 Steam 探测");
        Contains(humanNoStatus.Stdout, "有效绑定数 12", "status 人类输出含有效绑定数 12");
        Contains(humanNoStatus.Stdout, "计划任务自启", "status 人类输出含计划任务自启状态");
        Contains(humanNoStatus.Stdout, "未启用", "status 人类输出自启未启用");

        // 存活 PID（当前测试进程）：engineRunning=true，且不标记 stale。
        var liveStore = new RuntimeStatusStore(statusPath);
        liveStore.Write(new RuntimeStatus
        {
            Pid = Environment.ProcessId,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            State = RuntimeState.Active,
            SteamState = SteamState.SteamIdle,
            ControllerName = "Steam Controller (Test Fake)",
            ForegroundElevated = true,
            ConfigPath = _configPath,
            BindingsCount = 10,
            InputBackend = InputBackendKind.VhfVirtualHid,
            InputBackendName = "VHF 虚拟 HID（穿透豆包 & UAC）",
            VirtualHidReady = true,
            VirtualHidVersion = "1.3.0",
            FallbackReason = null,
            LastMessage = "正在注入（测试）",
        });

        var liveDeps = OfflineDeps();
        liveDeps.ProbeSteam = () => new SteamProbeResult(true, false);
        liveDeps.IsAutoStartEnabled = _ => true;

        var live = ExecWith(liveDeps, "status", "--json");
        Equal(0, live.ExitCode, "存活 PID 的 status --json 退出码为 0");
        using (var doc = ParseJson(live))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("engineRunning").GetBoolean(), "当前进程 PID 存活 → engineRunning=true");
            Check(!root.GetProperty("staleStatusFile").GetBoolean(), "存活 PID → staleStatusFile=false");
            Check(root.GetProperty("statusFileExists").GetBoolean(), "存活 PID → statusFileExists=true");
            Check(root.GetProperty("statusFileReadable").GetBoolean(), "存活 PID → statusFileReadable=true");
            Equal(Environment.ProcessId, root.GetProperty("runtimeStatus").GetProperty("pid").GetInt32(), "runtimeStatus.pid 等于写入的存活 PID");
            Equal("Active", root.GetProperty("runtimeStatus").GetProperty("state").GetString(), "runtimeStatus.state 反序列化为 Active");
            Equal("Steam Controller (Test Fake)", root.GetProperty("runtimeStatus").GetProperty("controllerName").GetString(), "runtimeStatus.controllerName 正确");
            Equal("正在注入（测试）", root.GetProperty("runtimeStatus").GetProperty("lastMessage").GetString(), "runtimeStatus.lastMessage 正确");
            Equal("VhfVirtualHid", root.GetProperty("inputBackend").GetString(), "存活引擎报告 inputBackend=VhfVirtualHid");
            Check(root.GetProperty("virtualHidReady").GetBoolean(), "存活引擎报告 virtualHidReady=true");
            Equal("1.3.0", root.GetProperty("virtualHidVersion").GetString(), "存活引擎报告 virtualHidVersion=1.3.0");
            Equal(JsonValueKind.Null, root.GetProperty("fallbackReason").ValueKind, "存活引擎报告 fallbackReason=null");
            Check(root.GetProperty("steam").GetProperty("running").GetBoolean(), "实时 Steam 探测注入 running=true");
            Check(!root.GetProperty("steam").GetProperty("gameRunning").GetBoolean(), "实时 Steam 探测注入 gameRunning=false");
            Equal("SteamIdle", root.GetProperty("steam").GetProperty("state").GetString(), "Steam 在运行未进游戏 → state=SteamIdle");
            Check(root.GetProperty("autoStartEnabled").GetBoolean(), "status 使用注入的 autoStartEnabled=true");
        Equal(12, root.GetProperty("bindingsCount").GetInt32(), "status 报告的有效绑定数来自当前配置（12）");
        }

        var liveDeps2 = OfflineDeps();
        liveDeps2.ProbeSteam = () => new SteamProbeResult(true, true);
        using (var doc = ParseJson(ExecWith(liveDeps2, "status", "--json")))
        {
            Equal("InGame", doc.RootElement.GetProperty("steamState").GetString(), "Steam 在运行游戏 → steamState=InGame");
            Check(doc.RootElement.GetProperty("steamGameRunning").GetBoolean(), "Steam 在运行游戏 → steamGameRunning=true");
        }

        // 已退出进程的 PID：残留状态文件应标记 staleStatusFile=true 且 engineRunning=false。
        var deadPid = StartAndExitProcessId();
        Check(!CliDependencies.DefaultIsProcessAlive(deadPid), "已退出进程的 PID 被 DefaultIsProcessAlive 判定为不存活");
        liveStore.Write(new RuntimeStatus
        {
            Pid = deadPid,
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            State = RuntimeState.Active,
            SteamState = SteamState.NoSteam,
            ControllerName = "Steam Controller (Stale)",
            ConfigPath = _configPath,
            BindingsCount = 10,
            LastMessage = "过期测试",
        });

        var stale = ExecWith(deps, "status", "--json");
        Equal(0, stale.ExitCode, "过期 PID 的 status --json 仍正常退出 0");
        using (var doc = ParseJson(stale))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("engineRunning").GetBoolean(), "过期 PID → engineRunning=false");
            Check(root.GetProperty("staleStatusFile").GetBoolean(), "过期 PID → staleStatusFile=true");
            Check(root.GetProperty("statusFileExists").GetBoolean(), "过期 PID → statusFileExists=true");
            Check(root.GetProperty("statusFileReadable").GetBoolean(), "过期 PID → 状态文件仍可读");
            Equal(deadPid, root.GetProperty("runtimeStatus").GetProperty("pid").GetInt32(), "过期状态仍保留原 PID 以便诊断");
            Equal(deadPid, root.GetProperty("runtimeStatus").GetProperty("pid").GetInt32(), "过期状态 runtimeStatus.pid 等于已退出 PID");
        }

        var humanStale = ExecWith(deps, "status");
        Equal(0, humanStale.ExitCode, "过期状态人类模式退出码为 0");
        Contains(humanStale.Stdout, "已过期", "过期状态人类输出提示已过期");
        Contains(humanStale.Stdout, "staleStatusFile=true", "过期状态人类输出标记 staleStatusFile=true");

        // 损坏的状态文件：不可读、非空残留，视为 stale，命令本身仍成功报告。
        File.WriteAllText(statusPath, "{ this is not json");
        var corrupt = ExecWith(deps, "status", "--json");
        Equal(0, corrupt.ExitCode, "损坏的状态文件仍返回 0（可诊断）");
        using (var doc = ParseJson(corrupt))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("engineRunning").GetBoolean(), "损坏状态文件 engineRunning=false");
            Check(root.GetProperty("staleStatusFile").GetBoolean(), "损坏状态文件标记 staleStatusFile=true");
            Check(root.GetProperty("statusFileExists").GetBoolean(), "损坏状态文件 statusFileExists=true");
            Check(!root.GetProperty("statusFileReadable").GetBoolean(), "损坏状态文件 statusFileReadable=false");
            Equal(JsonValueKind.Null, root.GetProperty("runtimeStatus").ValueKind, "损坏状态文件 runtimeStatus=null");
            Check(!string.IsNullOrWhiteSpace(root.GetProperty("statusError").GetString()), "损坏状态文件给出 statusError 中文原因");
            Contains(root.GetProperty("statusError").GetString() ?? string.Empty, "读取运行时状态失败", "损坏状态 statusError 含中文错误");
        }

        // status 的 bindingsCount 随 --config 配置变化：绑定 L4 后从 10 变 11。
        FreshConfig("status-bindings");
        Equal(0, Exec("config", "get", "--json").ExitCode, "status-bindings 准备默认配置");
        Equal(0, Exec("config", "bind", "L4", "Key: F13", "--json").ExitCode, "status-bindings 增加 L4 绑定");
        var changed = ExecWith(OfflineDeps(), "status", "--json");
        using (var doc = ParseJson(changed))
        {
        Equal(13, doc.RootElement.GetProperty("bindingsCount").GetInt32(), "status 的有效绑定数随当前配置变为 13");
        }
    }

    private static int StartAndExitProcessId()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("无法启动短命 cmd.exe 以取得已退出 PID。");
        if (!process.WaitForExit(10_000))
        {
            throw new InvalidOperationException("短命 cmd.exe 未在 10 秒内退出。");
        }

        return process.Id;
    }

    // ==================================================================
    // 8. ConfigSyncAdapter
    // ==================================================================

    private static void TestConfigSyncAdapter()
    {
        var defaults = DefaultConfig.Create();
        var adaptation = ConfigSyncAdapter.Adapt(defaults);

        Equal(0, adaptation.Warnings.Count, "默认 AppConfig 适配为 SteamSyncProfile 无 warning");
        Equal(10, adaptation.Slots.Count, "适配结果恰好 10 个 Steam 槽位");
        Equal(10, adaptation.MappedCount, "默认 10 个槽位全部直接映射");
        Check(!adaptation.HasWarnings, "默认适配 HasWarnings=false");

        var profile = adaptation.Profile;
        Equal(SteamSyncProfile.TritonControllerType, profile.ControllerType, "适配后 controllerType=controller_triton");
        Equal(SteamSyncProfile.DefaultTemplateTitle, profile.TemplateTitle, "适配后 TemplateTitle 为默认模板标题");
        Equal(SteamTrackpadMode.ScrollWheel2D, profile.LeftTrackpadMode, "适配后左触控板 ScrollWheel2D");
        Equal(SteamTrackpadMode.Mouse, profile.RightTrackpadMode, "适配后右触控板 Mouse");
        Equal(10, profile.Bindings.Count, "适配后 profile.Bindings 有 10 个槽位");

        var expected = new Dictionary<string, string>
        {
            ["R1"] = "MouseButton:Left",
            ["L1"] = "MouseButton:Right",
            ["A"] = "Key:Return",
            ["B"] = "Key:Escape",
            ["X"] = "Key:RightControl",
            ["Y"] = "MouseButton:Middle",
            ["DPadUp"] = "Key:Up",
            ["DPadDown"] = "Key:Down",
            ["DPadLeft"] = "Key:Left",
            ["DPadRight"] = "Key:Right",
        };
        foreach (var pair in expected)
        {
            Equal(pair.Value, profile.Bindings[pair.Key], $"默认映射 {pair.Key} → {pair.Value}");
        }

        Check(profile.Bindings.Values.All(value => SteamKeyTokenMap.TryMapAction(value, out _)), "默认映射的所有值均可被 SteamKeyTokenMap 精确映射（无空格规范格式）");
        Check(adaptation.Slots.All(slot => slot.Mapped && !slot.Fallback && slot.Warning is null), "默认映射 slots 全部 Mapped=true 且无 Warning");
        Check(adaptation.Slots.Any(slot => slot.Slot == "R1" && slot.Button == "RightShoulder" && slot.Action == "MouseButton:Left"), "slots 含 R1 ← RightShoulder ← MouseButton:Left");
        Check(adaptation.Slots.Any(slot => slot.Slot == "X" && slot.Button == "West" && slot.Action == "Key:RightControl"), "slots 含 X ← West ← Key:RightControl");

        // 别名键（R1 / X / A ...）与规范键等价。
        var aliasConfig = new AppConfig
        {
            Bindings = new Dictionary<string, ActionBinding>(StringComparer.Ordinal)
            {
                ["R1"] = ActionBinding.Mouse(MouseButtonKind.Left),
                ["L1"] = ActionBinding.Mouse(MouseButtonKind.Right),
                ["A"] = ActionBinding.Key(VirtualKeyCode.Return),
                ["B"] = ActionBinding.Key(VirtualKeyCode.Escape),
                ["X"] = ActionBinding.Key(VirtualKeyCode.RightControl),
                ["Y"] = ActionBinding.Mouse(MouseButtonKind.Middle),
                ["DPadUp"] = ActionBinding.Key(VirtualKeyCode.Up),
                ["DPadDown"] = ActionBinding.Key(VirtualKeyCode.Down),
                ["DPadLeft"] = ActionBinding.Key(VirtualKeyCode.Left),
                ["DPadRight"] = ActionBinding.Key(VirtualKeyCode.Right),
            },
        };
        var aliasAdaptation = ConfigSyncAdapter.Adapt(aliasConfig);
        Equal(0, aliasAdaptation.Warnings.Count, "别名键配置适配无 warning");
        Equal("MouseButton:Left", aliasAdaptation.Profile.Bindings["R1"], "别名键 R1 映射到 R1=MouseButton:Left");
        Equal("Key:RightControl", aliasAdaptation.Profile.Bindings["X"], "别名键 X 映射到 X=Key:RightControl");

        // None、Steam 不支持的 Key:Pause、额外 L4 背键 → warning 且回退，不崩溃。
        var edge = DefaultConfig.Create();
        edge.Bindings["RightShoulder"] = ActionBinding.None;
        edge.Bindings["West"] = ActionBinding.Key(VirtualKeyCode.Pause);
        edge.Bindings["L4"] = ActionBinding.Key(VirtualKeyCode.F13);

        var edgeAdaptation = ConfigSyncAdapter.Adapt(edge);
        Check(edgeAdaptation.Warnings.Count >= 3, "None / Pause / L4 至少产生 3 条清晰 warning");
        Check(edgeAdaptation.Warnings.Any(text => text.Contains("RightShoulder", StringComparison.Ordinal) && text.Contains("None", StringComparison.Ordinal)), "None 警告提到 RightShoulder 与 None");
        Check(edgeAdaptation.Warnings.Any(text => text.Contains("Pause", StringComparison.Ordinal)), "Steam 不支持动作的警告提到 Pause");
        Check(edgeAdaptation.Warnings.Any(text => text.Contains("L4", StringComparison.Ordinal) && text.Contains("F13", StringComparison.Ordinal)), "额外背键 L4 的警告提到 L4 与 F13");
        Equal("MouseButton:Left", edgeAdaptation.Profile.Bindings["R1"], "None 回退到 R1 的 Steam 默认动作 MouseButton:Left");
        Equal("Key:RightControl", edgeAdaptation.Profile.Bindings["X"], "Key:Pause 回退到 X 的 Steam 默认动作 Key:RightControl");
        Equal(8, edgeAdaptation.MappedCount, "None 与 Pause 回退后仅 8 个槽位直接映射");
        Check(edgeAdaptation.HasWarnings, "有回退时 HasWarnings=true");
        Check(edgeAdaptation.Slots.Single(slot => slot.Slot == "R1").Fallback, "slots 中 R1 标记 Fallback=true");
        Check(edgeAdaptation.Slots.Single(slot => slot.Slot == "X").Fallback, "slots 中 X 标记 Fallback=true");
        Check(edgeAdaptation.Profile.Bindings.Values.All(value => SteamKeyTokenMap.TryMapAction(value, out _)), "回退后 profile 所有值仍可被 Steam 精确映射（模板不会崩溃）");
        Check(edge.Bindings["RightShoulder"].IsNone, "Adapt 不修改传入的 AppConfig");

        // 缺失槽位等价 None：也产生 warning 并回退。
        var missing = DefaultConfig.Create();
        missing.Bindings.Remove("RightShoulder");
        var missingAdaptation = ConfigSyncAdapter.Adapt(missing);
        Check(missingAdaptation.Warnings.Any(text => text.Contains("未绑定", StringComparison.Ordinal)), "缺失绑定产生未绑定 warning");
        Equal("MouseButton:Left", missingAdaptation.Profile.Bindings["R1"], "缺失槽位回退为默认动作");
        Equal(9, missingAdaptation.MappedCount, "缺失 RightShoulder 时其余 9 个槽位直接映射");

        var convenienceProfile = ConfigSyncAdapter.ToProfile(DefaultConfig.Create());
        Equal("MouseButton:Left", convenienceProfile.Bindings["R1"], "ToProfile 便捷入口返回同一默认映射");

        // 不需要 adapter 也能确认派生类：默认 profile 的 10 个槽位都非空。
        Check(SteamSyncProfile.BindingInputNames.All(name => profile.Bindings.ContainsKey(name)), "profile.Bindings 覆盖全部 10 个 BindingInputNames");
    }

    // ==================================================================
    // 9. sync-steam CLI（临时 Steam 目录）
    // ==================================================================

    private static void TestSyncSteamCli()
    {
        FreshConfig("sync");
        Equal(0, Exec("config", "get", "--json").ExitCode, "sync-steam 准备临时默认配置");

        var steamRoot = Path.Combine(_tempRoot, "steam-fake");
        Directory.CreateDirectory(steamRoot);
        var targetPath = Path.Combine(steamRoot, "controller_base", "templates", SteamVdfSyncService.DefaultTemplateFileName);

        var dry = Exec("sync-steam", "--dry-run", "--json", "--steam-dir", steamRoot);
        Equal(0, dry.ExitCode, "sync-steam --dry-run --json 退出码为 0");
        Equal(string.Empty, dry.Stderr, "sync-steam --dry-run 成功时 stderr 为空");
        using (var doc = ParseJson(dry))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "sync-steam --dry-run ok=true");
            Equal("dry-run", root.GetProperty("mode").GetString(), "sync-steam --dry-run mode=dry-run");
            Check(root.GetProperty("dryRun").GetBoolean(), "sync-steam --dry-run dryRun=true");
            Check(!root.GetProperty("written").GetBoolean(), "sync-steam --dry-run written=false");
            Check(root.GetProperty("verified").GetBoolean(), "sync-steam --dry-run verified=true（内存校验通过）");
            Equal(Path.GetFullPath(steamRoot), root.GetProperty("steamDir").GetString(), "sync-steam steamDir 为临时 Steam 目录绝对路径");
            Equal(targetPath, root.GetProperty("targetPath").GetString(), "sync-steam targetPath 为 <Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf");
            Equal(_configPath, root.GetProperty("configPath").GetString(), "sync-steam 使用 --config 的临时配置");
            Equal(10, root.GetProperty("mappedBindingCount").GetInt32(), "默认配置映射 10 个槽位");
            Equal("controller_triton", root.GetProperty("profile").GetProperty("controllerType").GetString(), "JSON profile.controllerType=controller_triton");
            Equal("MouseButton:Left", root.GetProperty("profile").GetProperty("bindings").GetProperty("R1").GetString(), "JSON profile.bindings.R1=MouseButton:Left");
            Equal("Key:RightControl", root.GetProperty("profile").GetProperty("bindings").GetProperty("X").GetString(), "JSON profile.bindings.X=Key:RightControl");
            Check(root.GetProperty("warnings").GetArrayLength() >= 1, "临时 Steam 目录无基线时给出内置基线 warning");
            Check(StringArray(root.GetProperty("warnings")).Any(text => text.Contains("内置最小合法基线", StringComparison.Ordinal)), "warnings 说明使用内置最小合法基线");
            var generated = root.GetProperty("generatedVdf").GetString() ?? string.Empty;
            Contains(generated, "controller_triton", "generatedVdf 含 controller_triton");
            Contains(generated, "RIGHT_CONTROL", "generatedVdf 含 key_press RIGHT_CONTROL");
            Check(root.GetProperty("appliedBindings").GetArrayLength() >= 10, "appliedBindings 至少 10 条");
            Check(root.GetProperty("nextStepGuide").GetArrayLength() > 0, "nextStepGuide 非空");
            Equal(10, root.GetProperty("mapping").GetArrayLength(), "mapping 含 10 个槽位");
        }

        Check(!File.Exists(targetPath), "sync-steam --dry-run 不落盘目标模板文件");
        Check(!Directory.Exists(Path.Combine(steamRoot, "controller_base")), "sync-steam --dry-run 不创建 controller_base 目录");
        Equal(0, Directory.GetFileSystemEntries(steamRoot).Length, "sync-steam --dry-run 后临时 Steam 目录为空（纯只读）");

        // 不带 --apply/--dry-run 的默认行为必须是 dryRun=true，绝不误写。
        var defaultRun = Exec("sync-steam", "--json", "--steam-dir", steamRoot);
        Equal(0, defaultRun.ExitCode, "sync-steam 默认（未传 --apply）退出码为 0");
        using (var doc = ParseJson(defaultRun))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("dryRun").GetBoolean(), "sync-steam 默认 dryRun=true（安全默认）");
            Check(!root.GetProperty("written").GetBoolean(), "sync-steam 默认 written=false");
            Check(root.GetProperty("verified").GetBoolean(), "sync-steam 默认 verified=true");
            Equal("dry-run", root.GetProperty("mode").GetString(), "sync-steam 默认 mode=dry-run");
        }

        Check(!File.Exists(targetPath), "sync-steam 默认行为不落盘");
        Equal(0, Directory.GetFileSystemEntries(steamRoot).Length, "sync-steam 默认行为后临时 Steam 目录仍为空");

        // --inspect 单独使用：只读巡检报告。
        var inspect = Exec("sync-steam", "--inspect", "--json", "--steam-dir", steamRoot);
        Equal(0, inspect.ExitCode, "sync-steam --inspect --json 退出码为 0");
        using (var doc = ParseJson(inspect))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "sync-steam --inspect ok=true");
            Equal("inspect", root.GetProperty("mode").GetString(), "sync-steam --inspect mode=inspect");
            Check(root.GetProperty("readOnly").GetBoolean(), "sync-steam --inspect readOnly=true");
            Check(root.GetProperty("steamDirectoryExists").GetBoolean(), "sync-steam --inspect steamDirectoryExists=true");
            var inspection = root.GetProperty("inspection");
            Check(inspection.GetProperty("steamDirectoryExists").GetBoolean(), "inspection.steamDirectoryExists=true");
            Equal(Path.GetFullPath(steamRoot), Path.GetFullPath(inspection.GetProperty("steamDirectory").GetString() ?? string.Empty), "inspection.steamDirectory 为临时 Steam 目录");
            Check(inspection.GetProperty("warnings").GetArrayLength() > 0, "临时 Steam 巡检报告含 warning");
            Check(!inspection.TryGetProperty("ok", out _), "inspection 保留 SteamDesktopLayoutReport 原始结构（不含 ok 字段）");
        }

        Check(!File.Exists(targetPath), "sync-steam --inspect 不落盘");
        Equal(0, Directory.GetFileSystemEntries(steamRoot).Length, "sync-steam --inspect 不创建目录/文件");

        var missingSteamDir = Path.Combine(_tempRoot, "steam-missing");
        var inspectMissing = Exec("sync-steam", "--inspect", "--json", "--steam-dir", missingSteamDir);
        Equal(0, inspectMissing.ExitCode, "sync-steam --inspect 对不存在的 Steam 目录也返回 0 并输出报告");
        using (var doc = ParseJson(inspectMissing))
        {
            Check(!doc.RootElement.GetProperty("inspection").GetProperty("steamDirectoryExists").GetBoolean(), "不存在的 Steam 目录 inspection.steamDirectoryExists=false");
            Check(doc.RootElement.GetProperty("inspection").GetProperty("warnings").GetArrayLength() > 0, "不存在的 Steam 目录巡检报告给出 warning");
        }

        var inspectPlusDry = Exec("sync-steam", "--inspect", "--dry-run", "--json", "--steam-dir", steamRoot);
        Equal(0, inspectPlusDry.ExitCode, "sync-steam --inspect --dry-run 退出码为 0");
        using (var doc = ParseJson(inspectPlusDry))
        {
            Equal("inspect+dry-run", doc.RootElement.GetProperty("mode").GetString(), "inspect+dry-run 组合 mode");
            Check(doc.RootElement.GetProperty("dryRun").GetBoolean(), "inspect+dry-run dryRun=true");
            Check(doc.RootElement.TryGetProperty("inspection", out _), "inspect+dry-run 同时含 inspection 报告");
        }

        Check(!File.Exists(targetPath), "inspect+dry-run 不落盘");

        var conflict = Exec("sync-steam", "--dry-run", "--apply", "--json", "--steam-dir", steamRoot);
        Check(conflict.ExitCode != 0, "--dry-run 与 --apply 冲突返回非 0");
        using (var doc = ParseJson(conflict))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "冲突选项 JSON ok=false");
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "不能同时使用", "--dry-run 与 --apply 冲突给出中文错误");
        }

        Check(!File.Exists(targetPath), "冲突选项不会写盘");

        // 真正 --apply：写入并验证。
        var apply = Exec("sync-steam", "--apply", "--json", "--steam-dir", steamRoot);
        Equal(0, apply.ExitCode, "sync-steam --apply --json 退出码为 0");
        Equal(string.Empty, apply.Stderr, "sync-steam --apply 成功时 stderr 为空");
        string appliedGeneratedVdf;
        using (var doc = ParseJson(apply))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "sync-steam --apply ok=true");
            Equal("apply", root.GetProperty("mode").GetString(), "sync-steam --apply mode=apply");
            Check(!root.GetProperty("dryRun").GetBoolean(), "sync-steam --apply dryRun=false");
            Check(root.GetProperty("written").GetBoolean(), "sync-steam --apply written=true");
            Check(root.GetProperty("verified").GetBoolean(), "sync-steam --apply verified=true");
            Equal(targetPath, root.GetProperty("targetPath").GetString(), "sync-steam --apply targetPath 正确");
            appliedGeneratedVdf = root.GetProperty("generatedVdf").GetString() ?? string.Empty;
            Check(root.GetProperty("warnings").GetArrayLength() >= 1, "sync-steam --apply 保留内置基线 warning");
        }

        Check(File.Exists(targetPath), "sync-steam --apply 真正写出 controller_triton_desk_mouse.vdf");
        var writtenText = File.ReadAllText(targetPath);
        Contains(writtenText, "controller_triton", "落盘模板含 controller_triton");
        Contains(writtenText, SteamSyncProfile.DefaultTemplateTitle, "落盘模板含默认模板标题");
        Contains(writtenText, "key_press RIGHT_CONTROL", "落盘模板含 X→RightControl 的 key_press RIGHT_CONTROL");
        Contains(writtenText, "mouse_button LEFT", "落盘模板含 R1→Left 的 mouse_button LEFT");
        Equal(NormalizeNewlines(appliedGeneratedVdf), NormalizeNewlines(writtenText), "落盘模板与 JSON generatedVdf 一致");
        var templatesDir = Path.GetDirectoryName(targetPath)!;
        Check(!Directory.GetFiles(templatesDir).Any(file => file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)), "sync-steam --apply 后没有临时 .tmp 残留");

        // dry-run 在已存在文件时仍不修改内容。
        var beforeDryAgain = File.ReadAllText(targetPath);
        var dryAgain = Exec("sync-steam", "--dry-run", "--json", "--steam-dir", steamRoot);
        Equal(0, dryAgain.ExitCode, "apply 之后再次 dry-run 退出码为 0");
        using (var doc = ParseJson(dryAgain))
        {
            Check(doc.RootElement.GetProperty("dryRun").GetBoolean(), "再次 dry-run dryRun=true");
            Check(!doc.RootElement.GetProperty("written").GetBoolean(), "再次 dry-run written=false");
        }

        Equal(beforeDryAgain, File.ReadAllText(targetPath), "dry-run 不会修改已存在的 Steam 模板");

        // None / 不支持动作的 warning 在 CLI JSON 中可见，且 apply 仍然成功（回退默认动作，不崩溃）。
        FreshConfig("sync-edge");
        Equal(0, Exec("config", "get", "--json").ExitCode, "sync-edge 准备临时默认配置");
        Equal(0, Exec("config", "bind", "R1", "None", "--json").ExitCode, "sync-edge 将 R1 绑定为 None");
        Equal(0, Exec("config", "bind", "X", "Key: Pause", "--json").ExitCode, "sync-edge 将 X 绑定为 Steam 不支持的 Key: Pause");
        Equal(0, Exec("config", "bind", "L4", "Key: F13", "--json").ExitCode, "sync-edge 将 L4 绑定为额外背键动作");

        var edgeSteamRoot = Path.Combine(_tempRoot, "steam-edge");
        Directory.CreateDirectory(edgeSteamRoot);
        var edgeDry = Exec("sync-steam", "--dry-run", "--json", "--steam-dir", edgeSteamRoot);
        Equal(0, edgeDry.ExitCode, "含 None/不支持动作时 sync-steam --dry-run 仍返回 0");
        using (var doc = ParseJson(edgeDry))
        {
            var root = doc.RootElement;
            var warnings = StringArray(root.GetProperty("warnings"));
            Check(warnings.Any(text => text.Contains("RightShoulder", StringComparison.Ordinal) && text.Contains("None", StringComparison.Ordinal)), "sync-steam JSON warnings 含 None 回退警告");
            Check(warnings.Any(text => text.Contains("Pause", StringComparison.Ordinal)), "sync-steam JSON warnings 含 Steam 不支持动作警告");
            Check(warnings.Any(text => text.Contains("L4", StringComparison.Ordinal)), "sync-steam JSON warnings 含不受支持按钮 L4 警告");
            Equal("MouseButton:Left", root.GetProperty("profile").GetProperty("bindings").GetProperty("R1").GetString(), "CLI warning 后 profile.R1 回退为 MouseButton:Left");
            Equal("Key:RightControl", root.GetProperty("profile").GetProperty("bindings").GetProperty("X").GetString(), "CLI warning 后 profile.X 回退为 Key:RightControl");
            Equal(8, root.GetProperty("mappedBindingCount").GetInt32(), "None/Pause 回退后 mappedBindingCount=8");
            Check(root.GetProperty("verified").GetBoolean(), "含警告时模板仍通过验证");
        }

        var edgeApply = Exec("sync-steam", "--apply", "--json", "--steam-dir", edgeSteamRoot);
        Equal(0, edgeApply.ExitCode, "含 warning 的配置仍可 --apply 成功");
        using (var doc = ParseJson(edgeApply))
        {
            Check(doc.RootElement.GetProperty("written").GetBoolean(), "含 warning 的 --apply written=true");
            Check(doc.RootElement.GetProperty("verified").GetBoolean(), "含 warning 的 --apply verified=true");
        }

        Check(File.Exists(Path.Combine(edgeSteamRoot, "controller_base", "templates", SteamVdfSyncService.DefaultTemplateFileName)), "含 warning 的 --apply 仍写出模板文件");

        var nonexistentDir = Path.Combine(_tempRoot, "steam-does-not-exist");
        var badDir = Exec("sync-steam", "--dry-run", "--json", "--steam-dir", nonexistentDir);
        Check(badDir.ExitCode != 0, "不存在的 Steam 目录执行同步返回非 0（不误写）");
        using (var doc = ParseJson(badDir))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "不存在 Steam 目录 JSON ok=false");
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "Steam", "不存在 Steam 目录错误为中文并提到 Steam");
            Equal("steam_dir_not_found", doc.RootElement.GetProperty("errorCode").GetString(), "不存在 Steam 目录 errorCode=steam_dir_not_found");
        }

        Check(!Directory.Exists(nonexistentDir), "不存在的 Steam 目录同步失败后仍不存在（未创建）");

        // --inspect 单独使用不需要配置，也不创建配置文件。
        FreshConfig("sync-inspect-nofile");
        var inspectNoConfig = Exec("sync-steam", "--inspect", "--json", "--steam-dir", steamRoot);
        Equal(0, inspectNoConfig.ExitCode, "仅 --inspect 时不依赖配置且退出码为 0");
        Check(!File.Exists(_configPath), "仅 --inspect 不创建 config.json");
    }

    private static string NormalizeNewlines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
    }

    // ==================================================================
    // 9b. v1.2.0：schema / SystemAction / OffOnlyInGame / --mode blank
    // ==================================================================

    private static void TestV12Features()
    {
        FreshConfig("v12-schema");
        using (var schemaDoc = ParseJson(Exec("schema", "--json")))
        {
            var root = schemaDoc.RootElement;
            var acceptedButtons = StringArray(root.GetProperty("controllerButtons"));
            Check(acceptedButtons.Contains("LeftTrackpadClick"), "schema.controllerButtons 含 LeftTrackpadClick");
            Check(acceptedButtons.Contains("RightTrackpadClick"), "schema.controllerButtons 含 RightTrackpadClick");
            var canonical = StringArray(root.GetProperty("validControllerButtonNames"));
            Check(canonical.Contains("LeftTrackpadClick") && canonical.Contains("RightTrackpadClick"), "规范按钮列表含双触摸板按压");
            Check(StringArray(root.GetProperty("validActionNames")).Contains("SystemAction"), "schema.validActionNames 含 SystemAction");
            Check(StringArray(root.GetProperty("validSystemActionNames")).Contains("ToggleTouchKeyboard"), "schema.validSystemActionNames 含 ToggleTouchKeyboard");
            Check(StringArray(root.GetProperty("actionBindingExamples")).Contains("SystemAction: ToggleTouchKeyboard"), "schema.actionBindingExamples 含 SystemAction 示例");
            Contains(root.GetProperty("actionBindingFormat").GetString() ?? string.Empty, "SystemAction", "schema.actionBindingFormat 提到 SystemAction");
            Check(root.GetProperty("steamSyncBlankTarget").GetString()?.EndsWith(SteamVdfSyncService.BlankTemplateFileName, StringComparison.Ordinal) == true,
                "schema.steamSyncBlankTarget 指向清零模板");
            Check(StringArray(root.GetProperty("steamSyncModes")).SequenceEqual(new[] { "mapped", "blank" }), "schema.steamSyncModes=mapped|blank");
            Check(root.GetProperty("commands").EnumerateArray().Any(command =>
                    command.GetProperty("name").GetString() == "sync-steam" &&
                    command.GetProperty("usage").GetString()!.Contains("--mode mapped|blank", StringComparison.Ordinal)),
                "schema.commands 的 sync-steam usage 含 --mode mapped|blank");
            var buttonDetails = root.GetProperty("controllerButtonDetails").EnumerateArray().ToList();
            Check(buttonDetails.Any(item => item.GetProperty("name").GetString() == "RightTrackpadClick" &&
                                            item.GetProperty("friendlyName").GetString() == "右板按压"), "controllerButtonDetails 含右板按压实名");
            var steamModeField = root.GetProperty("configFields").EnumerateArray().First(item =>
                item.GetProperty("name").GetString() == "steamCoexistenceMode");
            Check(StringArray(steamModeField.GetProperty("allowedValues")).Contains("OffOnlyInGame"), "schema.configFields.steamCoexistenceMode 允许 OffOnlyInGame");
            var defaultConfig = root.GetProperty("defaultConfig");
            Equal(3, defaultConfig.GetProperty("schemaVersion").GetInt32(), "schema.defaultConfig.schemaVersion=3");
            Equal("MouseButton: Left", defaultConfig.GetProperty("bindings").GetProperty("RightTrackpadClick").GetString(), "schema.defaultConfig 右板按压默认左键");
            Check(!defaultConfig.GetProperty("bindings").TryGetProperty("LeftTrackpadClick", out _), "schema.defaultConfig 默认不绑定 LeftTrackpadClick");
            Check(defaultConfig.TryGetProperty("audioHaptics", out var audioHapticsDefault)
                  && audioHapticsDefault.GetProperty("executablePath").GetString() == AudioHapticsConfig.DefaultExecutablePath
                  && audioHapticsDefault.GetProperty("disableLizardRescue").GetBoolean(),
                "schema.defaultConfig.audioHaptics 默认值完整");
            Check(defaultConfig.TryGetProperty("leftTriggerHold", out var leftHold)
                  && leftHold.GetProperty("enabled").GetBoolean()
                  && leftHold.GetProperty("bindings").GetProperty("East").GetString() == "Key: Backspace"
                  && leftHold.GetProperty("bindings").GetProperty("South").GetString() == "Key: Space",
                "schema.defaultConfig.leftTriggerHold 默认开启并预设 LT+B=Backspace、LT+A=Space");
            Check(defaultConfig.TryGetProperty("rightTriggerHold", out var rightHold) && !rightHold.GetProperty("enabled").GetBoolean(), "schema.defaultConfig.rightTriggerHold 默认关闭");
            Check(rightHold.GetProperty("radialMenu").GetProperty("innerDeadzone").GetDouble() == 0.35, "schema.defaultConfig.radialMenu.innerDeadzone=0.35");
        }

        Check(!File.Exists(_configPath), "schema 不创建配置文件");

        using (var getDoc = ParseJson(Exec("config", "get", "--json")))
        {
            var root = getDoc.RootElement;
            var bindings = root.GetProperty("bindings");
            Equal("MouseButton: Left", bindings.GetProperty("RightTrackpadClick").GetString(), "config get 默认 RightTrackpadClick=MouseButton: Left");
            Check(!bindings.TryGetProperty("LeftTrackpadClick", out _), "config get 默认不含 LeftTrackpadClick");
            Equal(12, bindings.EnumerateObject().Count(), "config get 默认 bindings 12 条");
            Check(root.TryGetProperty("leftTriggerHold", out var leftHold) &&
                  leftHold.GetProperty("enabled").GetBoolean() &&
                  leftHold.GetProperty("enterThreshold").GetDouble() == 0.65 &&
                  leftHold.GetProperty("exitThreshold").GetDouble() == 0.45 &&
                  leftHold.GetProperty("fallthroughToBase").GetBoolean() &&
                  leftHold.GetProperty("bindings").GetProperty("East").GetString() == "Key: Backspace" &&
                  leftHold.GetProperty("bindings").GetProperty("South").GetString() == "Key: Space", "config get 包含默认启用的 leftTriggerHold 完整默认值");
            Check(root.TryGetProperty("rightTriggerHold", out var rightHold) &&
                  rightHold.GetProperty("enabled").GetBoolean() == false &&
                  rightHold.GetProperty("radialMenu").GetProperty("angularHysteresisDegrees").GetDouble() == 6.0 &&
                  rightHold.GetProperty("radialMenu").GetProperty("deadzoneHysteresis").GetDouble() == 0.05 &&
                  rightHold.GetProperty("radialMenu").GetProperty("rotationOffsetDegrees").GetDouble() == 0.0 &&
                  rightHold.GetProperty("radialMenu").GetProperty("items").GetArrayLength() == 0, "config get 包含 rightTriggerHold + radialMenu 默认值");
        }

        // steamCoexistenceMode 支持 OffOnlyInGame 并序列化为字符串。
        var setOnlyInGame = Exec("config", "set", "steamCoexistenceMode", "offonlyingame", "--json");
        Equal(0, setOnlyInGame.ExitCode, "config set steamCoexistenceMode OffOnlyInGame 成功（忽略大小写）");
        using (var setDoc = ParseJson(setOnlyInGame))
        {
            Equal("OffOnlyInGame", setDoc.RootElement.GetProperty("value").GetString(), "config set 规范化为 OffOnlyInGame");
            Equal("OffWhileSteam", setDoc.RootElement.GetProperty("previousValue").GetString(), "config set 报告 previousValue=OffWhileSteam");
            Equal("OffOnlyInGame", setDoc.RootElement.GetProperty("config").GetProperty("steamCoexistenceMode").GetString(), "配置中 steamCoexistenceMode 序列化为字符串 OffOnlyInGame");
        }

        var badMode = Exec("config", "set", "steamCoexistenceMode", "Bogus", "--json");
        Check(badMode.ExitCode != 0, "非法 steamCoexistenceMode 仍被拒绝");
        using (var badModeDoc = ParseJson(badMode))
        {
            var error = badModeDoc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "OffOnlyInGame", "枚举错误信息列出新增的 OffOnlyInGame");
            Contains(error, "OffWhileSteam", "枚举错误信息仍列出 OffWhileSteam");
        }

        // SystemAction 绑定：config bind 解析并规范化为可读字符串。
        var bindSystem = Exec("config", "bind", "West", "SystemAction: ToggleTouchKeyboard", "--json");
        Equal(0, bindSystem.ExitCode, "config bind West SystemAction: ToggleTouchKeyboard 成功");
        using (var bindDoc = ParseJson(bindSystem))
        {
            Equal("SystemAction: ToggleTouchKeyboard", bindDoc.RootElement.GetProperty("binding").GetString(), "config bind 回显 SystemAction 规范文本");
            Equal("SystemAction: ToggleTouchKeyboard", bindDoc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("West").GetString(), "配置中 West 写入 SystemAction 字符串");
            Check(!bindDoc.RootElement.GetProperty("isNone").GetBoolean(), "SystemAction 绑定 isNone=false");
        }

        var bindSmall = Exec("config", "bind", "West", "systemaction = toggletouchkeyboard", "--json");
        Equal(0, bindSmall.ExitCode, "config bind 的 SystemAction 大小写不敏感、可用等号");
        using (var smallDoc = ParseJson(bindSmall))
        {
            Equal("SystemAction: ToggleTouchKeyboard", smallDoc.RootElement.GetProperty("binding").GetString(), "小写 SystemAction 规范化为标准文本");
        }

        var bindTouchpad = Exec("config", "bind", "LeftTrackpadClick", "Key: F14", "--json");
        Equal(0, bindTouchpad.ExitCode, "config bind LeftTrackpadClick 成功");
        using (var touchpadDoc = ParseJson(bindTouchpad))
        {
            Equal("LeftTrackpadClick", touchpadDoc.RootElement.GetProperty("button").GetString(), "新按钮 LeftTrackpadClick 规范名正确");
            Equal("Key: F14", touchpadDoc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("LeftTrackpadClick").GetString(), "新按钮 LeftTrackpadClick 可改绑 F14");
        }

        using (var getAgain = ParseJson(Exec("config", "get", "--json")))
        {
            Equal("SystemAction: ToggleTouchKeyboard", getAgain.RootElement.GetProperty("bindings").GetProperty("West").GetString(), "config get 读回 SystemAction 绑定");
            Equal("OffOnlyInGame", getAgain.RootElement.GetProperty("steamCoexistenceMode").GetString(), "config get 读回 OffOnlyInGame");
        }

        // ConfigSyncAdapter：新增双触摸板按压与 View 默认触摸键盘不属于 Steam 10 槽位，必须安静忽略不报警告。
        var adapted = ConfigSyncAdapter.Adapt(DefaultConfig.Create());
        Equal(0, adapted.Warnings.Count, "含双触摸板按压与 View 触摸键盘的默认配置适配 Steam 模板仍零 warning");
        Check(!adapted.Warnings.Any(warning => warning.Contains("TrackpadClick", StringComparison.Ordinal)), "适配器不针对 RightTrackpadClick / LeftTrackpadClick 报警告");
        Check(!adapted.Warnings.Any(warning => warning.Contains("View", StringComparison.Ordinal)), "适配器不针对默认 View 系统动作报警告");
        Equal(10, adapted.Slots.Count, "适配结果仍是 10 个 Steam 槽位");

        // status / dry-run 的只读配置加载也要能识别 schemaVersion=1；config get 会无损迁移并写回 v2。
        FreshConfig("v12-status-v1");
        File.WriteAllText(_configPath, """
                                        {
                                          "schemaVersion": 1,
                                          "mouseSensitivity": 1800,
                                          "bindings": { "South": "Key: Return", "RightShoulder": "MouseButton: Left" }
                                        }
                                        """);
        using (var statusDoc = ParseJson(Exec("status", "--json")))
        {
            Check(statusDoc.RootElement.GetProperty("configValid").GetBoolean(), "status 认为 schemaVersion=1 的旧配置合法");
            Equal(4, statusDoc.RootElement.GetProperty("bindingsCount").GetInt32(), "status 统计旧配置 2 条 + 迁移补齐 2 条（右板按压 + View）= 4");
        }

        Contains(File.ReadAllText(_configPath), "\"schemaVersion\": 1", "status 是只读的：旧配置在磁盘上仍是 schemaVersion 1");
        using (var migratedGet = ParseJson(Exec("config", "get", "--json")))
        {
            Equal(3, migratedGet.RootElement.GetProperty("schemaVersion").GetInt32(), "config get 把 v1 配置链式无损迁移为 v3");
            Equal(1800.0, migratedGet.RootElement.GetProperty("mouseSensitivity").GetDouble(), "迁移保留旧灵敏度 1800");
            Equal(4, migratedGet.RootElement.GetProperty("bindings").EnumerateObject().Count(), "config get 返回补齐右触摸板按压与 View 后的 4 条绑定");
            Equal("MouseButton: Left", migratedGet.RootElement.GetProperty("bindings").GetProperty("RightTrackpadClick").GetString(), "迁移补齐 RightTrackpadClick");
            Check(!migratedGet.RootElement.GetProperty("bindings").TryGetProperty("LeftTrackpadClick", out _), "迁移不强加 LeftTrackpadClick");
            Equal("SystemAction: ToggleTouchKeyboard", migratedGet.RootElement.GetProperty("bindings").GetProperty("View").GetString(), "迁移补齐 View");
            Check(migratedGet.RootElement.GetProperty("leftTriggerHold").GetProperty("enabled").GetBoolean(), "v1 链式迁移后启用默认 LT 层");
        }

        Contains(File.ReadAllText(_configPath), "\"schemaVersion\": 3", "config get 后磁盘上的旧配置已升为 v3");

        // sync-steam --mode blank：需要真实 desktop_neptune.vdf 基线。
        var steamRoot = SteamVdfSyncService.DetectSteamInstallDir();
        var realBaseline = steamRoot is null
            ? null
            : Path.Combine(steamRoot, "controller_base", "desktop_neptune.vdf");
        if (realBaseline is not null && File.Exists(realBaseline))
        {
            var blankSteam = Path.Combine(_tempRoot, "steam-v12-blank");
            Directory.CreateDirectory(Path.Combine(blankSteam, "controller_base"));
            File.Copy(realBaseline, Path.Combine(blankSteam, "controller_base", "desktop_neptune.vdf"));
            FreshConfig("v12-blank");
            Equal(0, Exec("config", "get", "--json").ExitCode, "v12-blank 准备临时默认配置");
            var blankTarget = Path.Combine(blankSteam, "controller_base", "templates", SteamVdfSyncService.BlankTemplateFileName);

            var dry = Exec("sync-steam", "--dry-run", "--mode", "blank", "--json", "--steam-dir", blankSteam);
            Equal(0, dry.ExitCode, "sync-steam --dry-run --mode blank 退出码为 0");
            Equal(string.Empty, dry.Stderr, "sync-steam --mode blank 成功时 stderr 为空");
            using (var doc = ParseJson(dry))
            {
                var root = doc.RootElement;
                Check(root.GetProperty("ok").GetBoolean(), "blank dry-run ok=true");
                Equal("dry-run", root.GetProperty("mode").GetString(), "blank dry-run 原有 mode 字段仍为 dry-run");
                Equal("BlankPassthrough", root.GetProperty("templateMode").GetString(), "blank dry-run templateMode=BlankPassthrough");
                Check(root.GetProperty("dryRun").GetBoolean() && !root.GetProperty("written").GetBoolean(), "blank dry-run dryRun=true / written=false");
                Check(root.GetProperty("verified").GetBoolean(), "blank dry-run verified=true");
                Equal(Path.GetFullPath(blankTarget), root.GetProperty("targetPath").GetString(), "blank targetPath 使用 controller_triton_desk_mouse_blank.vdf");
                var generated = root.GetProperty("generatedVdf").GetString() ?? string.Empty;
                Contains(generated, SteamVdfSyncService.BlankTemplateTitle, "blank generatedVdf 含清零标题");
                Check(!generated.Contains("key_press", StringComparison.OrdinalIgnoreCase), "blank generatedVdf 不含 key_press");
                Check(root.GetProperty("warnings").GetArrayLength() == 0, "blank 模式有真实基线时 warnings 为空");
                Equal(0, root.GetProperty("appliedBindings").GetArrayLength(), "blank appliedBindings 为空");
                Equal(0, root.GetProperty("appliedTrackpadModes").GetArrayLength(), "blank appliedTrackpadModes 为空");
                Check(root.TryGetProperty("profile", out _) && root.TryGetProperty("mapping", out _), "blank JSON 仍保留 profile / mapping 既有字段");
                Equal(10, root.GetProperty("mapping").GetArrayLength(), "blank JSON mapping 仍为 10 个槽位");
            }

            Check(!File.Exists(blankTarget), "blank dry-run 不写盘");

            var apply = Exec("sync-steam", "--apply", "--mode=blank", "--json", "--steam-dir", blankSteam);
            Equal(0, apply.ExitCode, "sync-steam --apply --mode=blank 退出码为 0");
            using (var doc = ParseJson(apply))
            {
                var root = doc.RootElement;
                Equal("BlankPassthrough", root.GetProperty("templateMode").GetString(), "--mode=blank 写法也生效");
                Check(root.GetProperty("written").GetBoolean() && root.GetProperty("verified").GetBoolean(), "blank apply written=true / verified=true");
                Equal(Path.GetFullPath(blankTarget), root.GetProperty("targetPath").GetString(), "blank apply targetPath 正确");
            }

            Check(File.Exists(blankTarget), "blank apply 写出 controller_triton_desk_mouse_blank.vdf");
            var blankRoot = VdfParser.ParseFile(blankTarget);
            var blankGroups = blankRoot.FindAll("group").Where(node => node.IsBlock).ToList();
            Equal(27, blankGroups.Count, "CLI 清零模板保留 27 个 group");
            Check(blankGroups.All(group => group.GetScalar("mode") == "disabled"), "CLI 清零模板 27 个 group 全 disabled");
            var blankText = File.ReadAllText(blankTarget);
            Check(!blankRoot.Descendants().Any(node => node.Key == "binding"), "CLI 清零模板全树不含 binding 产出节点");
            Check(!blankText.Contains("\"binding\"", StringComparison.OrdinalIgnoreCase), "CLI 清零模板文本不含 binding 节点");

            // 默认 mapped 行为与旧版兼容（目标仍是旧文件名、生成同步布局）。
            var mappedDry = Exec("sync-steam", "--dry-run", "--json", "--steam-dir", blankSteam);
            Equal(0, mappedDry.ExitCode, "未传 --mode 的 sync-steam 仍成功");
            using (var doc = ParseJson(mappedDry))
            {
                Equal("Mapped", doc.RootElement.GetProperty("templateMode").GetString(), "未传 --mode 时 templateMode=Mapped");
                Equal(Path.GetFullPath(Path.Combine(blankSteam, "controller_base", "templates", SteamVdfSyncService.DefaultTemplateFileName)),
                    doc.RootElement.GetProperty("targetPath").GetString(), "默认 mapped 目标路径不变");
                Contains(doc.RootElement.GetProperty("generatedVdf").GetString() ?? string.Empty, "key_press RIGHT_CONTROL", "默认 mapped 仍生成同步布局");
            }

            // --mode 非法 / 缺值。
            var invalidMode = Exec("sync-steam", "--mode", "bogus", "--json", "--steam-dir", blankSteam);
            Check(invalidMode.ExitCode != 0, "--mode bogus 返回非 0");
            using (var doc = ParseJson(invalidMode))
            {
                Equal("invalid_config_value", doc.RootElement.GetProperty("errorCode").GetString(), "--mode 非法 errorCode=invalid_config_value");
                Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "mapped", "--mode 错误信息说明合法值 mapped/blank");
            }

            var missingMode = Exec("sync-steam", "--mode", "--json");
            Check(missingMode.ExitCode != 0, "--mode 缺值返回非 0");
            using (var doc = ParseJson(missingMode))
            {
                Equal("missing_option_value", doc.RootElement.GetProperty("errorCode").GetString(), "--mode 缺值 errorCode=missing_option_value");
            }

            // 无真实基线的 Steam 目录：blank 模式必须报错，绝不回退内置骨架。
            var noBaselineRoot = Path.Combine(_tempRoot, "steam-v12-nobase");
            Directory.CreateDirectory(noBaselineRoot);
            var noBaseline = Exec("sync-steam", "--dry-run", "--mode", "blank", "--json", "--steam-dir", noBaselineRoot);
            Check(noBaseline.ExitCode != 0, "无 desktop_neptune.vdf 时 --mode blank 返回非 0");
            using (var doc = ParseJson(noBaseline))
            {
                Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "无基线 blank JSON ok=false");
                Equal("steam_sync_failed", doc.RootElement.GetProperty("errorCode").GetString(), "无基线 blank errorCode=steam_sync_failed");
                var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
                Contains(error, "desktop_neptune.vdf", "无基线 blank 错误指出 desktop_neptune.vdf");
                Contains(error, "内置", "无基线 blank 错误说明不回退内置骨架");
            }

            Equal(0, Directory.GetFileSystemEntries(noBaselineRoot).Length, "无基线 blank 失败后没有写出任何文件");

            // blank 模式不使用适配后的配置，因此适配 warning 不应混进 warnings。
            FreshConfig("v12-blank-warn");
            Equal(0, Exec("config", "bind", "R1", "None", "--json").ExitCode, "v12-blank-warn 将 R1 设为 None");
            var blankWarn = Exec("sync-steam", "--dry-run", "--mode", "blank", "--json", "--steam-dir", blankSteam);
            Equal(0, blankWarn.ExitCode, "含 None 槽位时 blank 模式仍成功（不依赖键位）");
            using (var doc = ParseJson(blankWarn))
            {
                Equal(0, doc.RootElement.GetProperty("warnings").GetArrayLength(), "blank 模式不混入 mapped 适配 warning");
            }
        }
        else
        {
            Check(false, "本机缺少真实 desktop_neptune.vdf，无法验证 sync-steam --mode blank");
        }
    }

    // ==================================================================
    // 10. autostart
    // ==================================================================

    private static void TestAutoStart()
    {
        FreshConfig("autostart");
        const string exePath = @"C:\Fake Install\DeskMouse\DeskMouse.exe";

        var xml = Exec("autostart", "xml", "--exe", exePath);
        Equal(0, xml.ExitCode, "autostart xml 退出码为 0");
        Equal(string.Empty, xml.Stderr, "autostart xml 成功时 stderr 为空");
        Contains(xml.Stdout, "S-1-5-32-544", "autostart xml 含 SID S-1-5-32-544");
        Contains(xml.Stdout, "HighestAvailable", "autostart xml 含 HighestAvailable");
        Contains(xml.Stdout, "LogonTrigger", "autostart xml 含 LogonTrigger");
        Contains(xml.Stdout, "--minimized", "autostart xml 含 --minimized");
        Contains(xml.Stdout, "<Command>" + exePath + "</Command>", "autostart xml 的 Command 为 --exe 指定路径");
        Check(xml.Stdout.TrimStart().StartsWith("<?xml", StringComparison.Ordinal), "autostart xml 人类模式 stdout 为原始 XML 文本");
        Check(!xml.Stdout.TrimStart().StartsWith('{'), "autostart xml 无 --json 时不输出 JSON 包装");

        var xmlJson = Exec("autostart", "xml", "--json", "--exe", exePath);
        Equal(0, xmlJson.ExitCode, "autostart xml --json 退出码为 0");
        using (var doc = ParseJson(xmlJson))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "autostart xml --json ok=true");
            Equal("autostart xml", root.GetProperty("command").GetString(), "autostart xml command 字段");
            Equal(@"\SteamControllerDesk\AutoStart", root.GetProperty("taskName").GetString(), "autostart xml taskName");
            Equal(exePath, root.GetProperty("exePath").GetString(), "autostart xml exePath 为 --exe 指定路径");
            var embedded = root.GetProperty("xml").GetString() ?? string.Empty;
            Contains(embedded, "S-1-5-32-544", "JSON xml 字段含 S-1-5-32-544");
            Contains(embedded, "HighestAvailable", "JSON xml 字段含 HighestAvailable");
            Contains(embedded, "LogonTrigger", "JSON xml 字段含 LogonTrigger");
            Contains(embedded, "--minimized", "JSON xml 字段含 --minimized");
        }

        var defaultExeXml = Exec("autostart", "xml", "--json");
        Equal(0, defaultExeXml.ExitCode, "autostart xml 不传 --exe 也能生成 XML");
        using (var doc = ParseJson(defaultExeXml))
        {
            Equal("DeskMouse.exe", Path.GetFileName(doc.RootElement.GetProperty("exePath").GetString() ?? string.Empty), "缺省 --exe 为同目录 DeskMouse.exe");
        }

        string? seenExe = null;
        var enabledDeps = OfflineDeps();
        enabledDeps.IsAutoStartEnabled = exe =>
        {
            seenExe = exe;
            return true;
        };

        var statusEnabled = ExecWith(enabledDeps, "autostart", "status", "--json", "--exe", exePath);
        Equal(0, statusEnabled.ExitCode, "autostart status --json 退出码为 0");
        using (var doc = ParseJson(statusEnabled))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "autostart status ok=true");
            Check(root.GetProperty("enabled").GetBoolean(), "autostart status 反映注入的 enabled=true");
            Equal(@"\SteamControllerDesk\AutoStart", root.GetProperty("taskName").GetString(), "autostart status taskName");
            Equal(exePath, root.GetProperty("exePath").GetString(), "autostart status 的 exePath 为 --exe 指定路径");
        }

        Equal(exePath, seenExe, "autostart status 把 --exe 路径传给 IsAutoStartEnabled");

        var disabledDeps = OfflineDeps();
        disabledDeps.IsAutoStartEnabled = _ => false;
        using (var doc = ParseJson(ExecWith(disabledDeps, "autostart", "status", "--json", "--exe", exePath)))
        {
            Check(!doc.RootElement.GetProperty("enabled").GetBoolean(), "autostart status 反映注入的 enabled=false");
        }

        var statusHuman = ExecWith(disabledDeps, "autostart", "status", "--exe", exePath);
        Equal(0, statusHuman.ExitCode, "autostart status 人类模式退出码为 0");
        Contains(statusHuman.Stdout, "未启用", "autostart status 人类输出未启用");
        Contains(statusHuman.Stdout, @"\SteamControllerDesk\AutoStart", "autostart status 人类输出计划任务名");

        // 非管理员：on/off 都必须返回清晰中文权限提示与非零退出码，且不调用任何变更委托。
        var nonAdmin = OfflineDeps();
        nonAdmin.IsAdministrator = false;
        var actionCalls = 0;
        string? actionExe = null;
        nonAdmin.EnableAutoStart = exe =>
        {
            actionCalls++;
            actionExe = exe;
        };
        nonAdmin.DisableAutoStart = exe =>
        {
            actionCalls++;
            actionExe = exe;
        };

        var deniedOn = ExecWith(nonAdmin, "autostart", "on", "--json", "--exe", exePath);
        Check(deniedOn.ExitCode != 0, "非管理员 autostart on 返回非 0 退出码");
        using (var doc = ParseJson(deniedOn))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "非管理员 autostart on JSON ok=false");
            var error = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
            Contains(error, "管理员权限", "非管理员 autostart on 错误含管理员权限提示");
            Contains(error, "autostart on", "非管理员 autostart on 给出管理员重试命令");
            Equal("permission_denied", doc.RootElement.GetProperty("errorCode").GetString(), "非管理员 autostart on errorCode=permission_denied");
        }

        Contains(deniedOn.Stderr, "管理员权限", "非管理员 autostart on stderr 中文提示");
        Equal(0, actionCalls, "非管理员被拒绝时不调用 EnableAutoStart");

        var deniedOff = ExecWith(nonAdmin, "autostart", "off", "--json", "--exe", exePath);
        Check(deniedOff.ExitCode != 0, "非管理员 autostart off 返回非 0 退出码");
        using (var doc = ParseJson(deniedOff))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "管理员权限", "非管理员 autostart off 错误含管理员权限提示");
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "autostart off", "非管理员 autostart off 给出管理员重试命令");
            Equal("permission_denied", doc.RootElement.GetProperty("errorCode").GetString(), "非管理员 autostart off errorCode=permission_denied");
        }

        Equal(0, actionCalls, "非管理员被拒绝时不调用 DisableAutoStart");
        Check(actionExe is null, "非管理员被拒绝时变更委托未收到任何 exe 参数");

        // 管理员路径用注入委托验证调用顺序，绝不触碰真实计划任务。
        var admin = OfflineDeps();
        admin.IsAdministrator = true;
        var calls = new List<string>();
        string? capturedExe = null;
        admin.EnableAutoStart = exe =>
        {
            calls.Add("enable");
            capturedExe = exe;
        };
        admin.DisableAutoStart = exe =>
        {
            calls.Add("disable");
            capturedExe = exe;
        };

        var adminOn = ExecWith(admin, "autostart", "on", "--json", "--exe", exePath);
        Equal(0, adminOn.ExitCode, "管理员 autostart on 退出码为 0");
        using (var doc = ParseJson(adminOn))
        {
            Check(doc.RootElement.GetProperty("ok").GetBoolean(), "管理员 autostart on ok=true");
            Check(doc.RootElement.GetProperty("enabled").GetBoolean(), "管理员 autostart on enabled=true");
            Equal("autostart on", doc.RootElement.GetProperty("command").GetString(), "管理员 autostart on command 字段");
            Equal(exePath, doc.RootElement.GetProperty("exePath").GetString(), "管理员 autostart on exePath 为 --exe");
        }

        Check(calls.SequenceEqual(new[] { "enable" }), "管理员 autostart on 恰好调用一次 EnableAutoStart");
        Equal(exePath, capturedExe, "EnableAutoStart 收到 --exe 指定路径");

        var adminOff = ExecWith(admin, "autostart", "off", "--json", "--exe", exePath);
        Equal(0, adminOff.ExitCode, "管理员 autostart off 退出码为 0");
        using (var doc = ParseJson(adminOff))
        {
            Check(doc.RootElement.GetProperty("ok").GetBoolean(), "管理员 autostart off ok=true");
            Check(!doc.RootElement.GetProperty("enabled").GetBoolean(), "管理员 autostart off enabled=false");
            Equal("autostart off", doc.RootElement.GetProperty("command").GetString(), "管理员 autostart off command 字段");
        }

        Check(calls.SequenceEqual(new[] { "enable", "disable" }), "管理员 autostart off 在 on 之后调用一次 DisableAutoStart");
        Equal(exePath, capturedExe, "DisableAutoStart 收到 --exe 指定路径");

        var badSub = Exec("autostart", "bogus");
        Check(badSub.ExitCode != 0, "未知 autostart 子命令返回非 0");
        Contains(badSub.Stderr, "未知的 autostart 子命令", "未知 autostart 子命令中文错误");

        var missingSub = Exec("autostart");
        Check(missingSub.ExitCode != 0, "autostart 缺少子命令返回非 0");
        Contains(missingSub.Stderr, "需要子命令", "autostart 缺子命令给出用法提示");
    }

    // ==================================================================
    // 11. probe
    // ==================================================================

    private static void TestProbe()
    {
        FreshConfig("probe");

        var leftA = new TouchpadState(true, 0.25, 0.5, 0.7);
        var leftB = new TouchpadState(true, 0.3, 0.4, 0.5);
        var rightB = new TouchpadState(true, 0.8, 0.9, 0.4);
        var stateA = new ControllerState(
            true,
            "Steam Controller (Fake)",
            ControllerButton.South,
            leftA,
            TouchpadState.Up)
        {
            RawSdlButtonMask = 1u << 0,
        };
        var stateB = new ControllerState(
            true,
            "Steam Controller (Fake)",
            ControllerButton.RightShoulder | ControllerButton.West,
            leftB,
            rightB)
        {
            RawSdlButtonMask = (1u << 10) | (1u << 2) | (1u << 20),
        };

        // 0.1 秒 + 50ms 间隔：轮询 3 次（t=0、t=50ms、t=100ms）。第 3 次断开。
        var clock = new FakeClock();
        var backend = new FakeControllerBackend(new[] { stateA, stateB, ControllerState.Disconnected });
        var deps = ProbeDeps(clock, backend);

        var result = ExecWith(deps, "probe", "--seconds", "0.1", "--json");
        Equal(0, result.ExitCode, "probe 假后端 --json 退出码为 0");
        Equal(string.Empty, result.Stderr, "probe 成功时 stderr 为空");
        using (var doc = ParseJson(result))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "probe ok=true");
            Equal("probe", root.GetProperty("command").GetString(), "probe command 字段");
            Equal(0.1, root.GetProperty("seconds").GetDouble(), "probe 回显 seconds=0.1");
            Equal(3, root.GetProperty("pollCount").GetInt32(), "probe 按 50ms 间隔在 0.1 秒内轮询 3 次");
            Check(root.GetProperty("connected").GetBoolean(), "probe connected=true（采样期间识别到手柄）");
            Equal("Steam Controller (Fake)", root.GetProperty("deviceName").GetString(), "probe 输出设备名");
            var buttons = StringArray(root.GetProperty("buttons"));
            Equal(3, buttons.Count, "probe 汇总采样期间按下的 3 个按钮（并集去重）");
            Check(buttons.Contains("South") && buttons.Contains("RightShoulder") && buttons.Contains("West"), "probe buttons 含 South/RightShoulder/West（含早期采样中的 South）");
            var rawButtons = root.GetProperty("rawSdlButtons").EnumerateArray().Select(item => item.GetInt32()).ToArray();
            Check(rawButtons.SequenceEqual(new[] { 0, 2, 10, 20 }), "probe rawSdlButtons 汇总原始 SDL_GamepadButton 编号并集");
            var left = root.GetProperty("leftTouchpad");
            Check(left.GetProperty("down").GetBoolean(), "probe leftTouchpad.down=true");
            Equal(0.3, left.GetProperty("x").GetDouble(), "probe leftTouchpad.x=最近连接样本 0.3");
            Equal(0.4, left.GetProperty("y").GetDouble(), "probe leftTouchpad.y=最近连接样本 0.4");
            Equal(0.5, left.GetProperty("pressure").GetDouble(), "probe leftTouchpad.pressure=0.5");
            Equal(0.7, root.GetProperty("leftTouchpadMaxPressure").GetDouble(), "probe leftTouchpadMaxPressure 取采样期间最大 pressure 0.7");
            var right = root.GetProperty("rightTouchpad");
            Check(right.GetProperty("down").GetBoolean(), "probe rightTouchpad.down=true");
            Equal(0.8, right.GetProperty("x").GetDouble(), "probe rightTouchpad.x=0.8");
            Equal(0.9, right.GetProperty("y").GetDouble(), "probe rightTouchpad.y=0.9");
            Equal(0.4, right.GetProperty("pressure").GetDouble(), "probe rightTouchpad.pressure=0.4");
            Equal(0.4, root.GetProperty("rightTouchpadMaxPressure").GetDouble(), "probe rightTouchpadMaxPressure 取采样期间最大 pressure 0.4");
            Equal(JsonValueKind.Null, root.GetProperty("lastError").ValueKind, "probe 成功时 lastError=null");
        }

        Equal(3, backend.PollCount, "假后端实际 Poll 3 次");
        Equal(1, backend.ReleaseCount, "probe 结束后恰好调用一次 Release()");
        Equal(1, backend.DisposeCount, "probe 结束后恰好调用一次 Dispose()");

        // 人类可读输出
        var clockHuman = new FakeClock();
        var humanBackend = new FakeControllerBackend(new[] { stateB, stateA, stateA });
        var human = ExecWith(ProbeDeps(clockHuman, humanBackend), "probe", "--seconds", "0.1");
        Equal(0, human.ExitCode, "probe 人类模式退出码为 0");
        Contains(human.Stdout, "是否识别到手柄：是", "probe 人类输出识别到手柄");
        Contains(human.Stdout, "Steam Controller (Fake)", "probe 人类输出设备名");
        Contains(human.Stdout, "South", "probe 人类输出检测到的按钮");
        Contains(human.Stdout, "检测到的原始 SDL_GamepadButton 编号（0..25）：0、2、10、20", "probe 人类输出原始 SDL 按钮编号");
        Contains(human.Stdout, "左触控板", "probe 人类输出左触控板坐标");
        Contains(human.Stdout, "左触控板最大 pressure：0.7", "probe 人类输出左触控板最大 pressure");
        Contains(human.Stdout, "右触控板", "probe 人类输出右触控板坐标");
        Contains(human.Stdout, "右触控板最大 pressure：0.4", "probe 人类输出右触控板最大 pressure");
        Equal(1, humanBackend.ReleaseCount, "probe 人类模式 Release 一次");
        Equal(1, humanBackend.DisposeCount, "probe 人类模式 Dispose 一次");

        // 未识别到手柄但没有 LastError：退出 0，connected=false。
        var clockNone = new FakeClock();
        var noneBackend = new FakeControllerBackend(Array.Empty<ControllerState>(), ControllerState.Disconnected);
        var none = ExecWith(ProbeDeps(clockNone, noneBackend), "probe", "--seconds", "0.05", "--json");
        Equal(0, none.ExitCode, "未识别到手柄（无错误）退出码为 0");
        using (var doc = ParseJson(none))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "未识别到手柄 ok=true（报告 connected=false）");
            Check(!root.GetProperty("connected").GetBoolean(), "未识别到手柄 connected=false");
            Equal(string.Empty, root.GetProperty("deviceName").GetString(), "未识别到手柄 deviceName 为空字符串");
            Equal(0, root.GetProperty("buttons").GetArrayLength(), "未识别到手柄 buttons 为空数组");
            Equal(0, root.GetProperty("rawSdlButtons").GetArrayLength(), "未识别到手柄 rawSdlButtons 为空数组");
            Equal(0.0, root.GetProperty("leftTouchpadMaxPressure").GetDouble(), "未识别到手柄 leftTouchpadMaxPressure=0");
            Equal(0.0, root.GetProperty("rightTouchpadMaxPressure").GetDouble(), "未识别到手柄 rightTouchpadMaxPressure=0");
            Check(!root.GetProperty("leftTouchpad").GetProperty("down").GetBoolean(), "未识别到手柄 leftTouchpad.down=false");
            Check(!root.GetProperty("rightTouchpad").GetProperty("down").GetBoolean(), "未识别到手柄 rightTouchpad.down=false");
            Check(root.GetProperty("pollCount").GetInt32() >= 1, "未识别到手柄仍进行了轮询");
        }

        Equal(1, noneBackend.ReleaseCount, "未识别到手柄也 Release 一次");
        Equal(1, noneBackend.DisposeCount, "未识别到手柄也 Dispose 一次");

        // LastError（例如 SDL3.dll 缺失）：退出 1，JSON 仍输出探测详情与中文原因，并完成清理。
        var clockError = new FakeClock();
        var errorBackend = new FakeControllerBackend(
            new[] { ControllerState.Disconnected },
            ControllerState.Disconnected,
            "无法加载 SDL3.dll（测试模拟）");
        var errorResult = ExecWith(ProbeDeps(clockError, errorBackend), "probe", "--seconds", "0.05", "--json");
        Equal(1, errorResult.ExitCode, "LastError 非空时 probe 返回退出码 1");
        using (var doc = ParseJson(errorResult))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("ok").GetBoolean(), "LastError 时 ok=false");
            Check(!root.GetProperty("connected").GetBoolean(), "LastError 时 connected=false");
            Equal("无法加载 SDL3.dll（测试模拟）", root.GetProperty("lastError").GetString(), "probe JSON 保留 lastError");
            Equal("无法加载 SDL3.dll（测试模拟）", root.GetProperty("error").GetString(), "probe JSON error 为 lastError 中文原因");
            Equal("probe_failed", root.GetProperty("errorCode").GetString(), "probe failure errorCode=probe_failed");
        }

        Contains(errorResult.Stderr, "无法加载 SDL3.dll", "LastError 时 stderr 也输出中文错误");
        Equal(1, errorBackend.ReleaseCount, "LastError 时仍 Release 一次");
        Equal(1, errorBackend.DisposeCount, "LastError 时仍 Dispose 一次");

        // Poll 抛异常：finally 仍 Release + Dispose，退出非 0。
        var clockThrow = new FakeClock();
        var throwingBackend = new FakeControllerBackend(new[] { stateA, stateA, stateA })
        {
            ThrowOnPollNumber = 2,
            ThrowMessage = "模拟 Poll 抛出异常",
        };
        var throwing = ExecWith(ProbeDeps(clockThrow, throwingBackend), "probe", "--seconds", "0.1", "--json");
        Check(throwing.ExitCode != 0, "Poll 抛异常时 probe 返回非 0");
        using (var doc = ParseJson(throwing))
        {
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), "Poll 抛异常 JSON ok=false");
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "模拟 Poll 抛出异常", "Poll 异常原因进入 JSON error");
        }

        Equal(1, throwingBackend.ReleaseCount, "Poll 抛异常时 still Release 一次");
        Equal(1, throwingBackend.DisposeCount, "Poll 抛异常时 still Dispose 一次");

        // --seconds 校验：非数字、0、负数、超过 30 都在创建后端口前失败（不调用 Poll）。
        var invalidBackend = new FakeControllerBackend(Array.Empty<ControllerState>());
        var invalidDeps = ProbeDeps(new FakeClock(), invalidBackend);
        foreach (var badSeconds in new[] { "31", "0", "-1", "abc" })
        {
            var invalid = ExecWith(invalidDeps, "probe", "--seconds", badSeconds, "--json");
            Check(invalid.ExitCode == 2, $"probe --seconds {badSeconds} 返回参数错误退出码 2");
            using var doc = ParseJson(invalid);
            Check(!doc.RootElement.GetProperty("ok").GetBoolean(), $"probe --seconds {badSeconds} JSON ok=false");
            Check(!string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()), $"probe --seconds {badSeconds} 给出中文错误");
        }

        Equal(0, invalidBackend.PollCount, "--seconds 非法时不创建/不轮询后端");
        Equal(0, invalidBackend.ReleaseCount, "--seconds 非法时不调用 Release");
        Equal(0, invalidBackend.DisposeCount, "--seconds 非法时不调用 Dispose");

        var overLimit = ExecWith(invalidDeps, "probe", "--seconds", "31", "--json");
        using (var doc = ParseJson(overLimit))
        {
            Contains(doc.RootElement.GetProperty("error").GetString() ?? string.Empty, "30", "--seconds 超上限错误提到 30 秒上限");
        }

        // 默认 2 秒：假时钟使 Sleep 立即推进，验证默认时长 2 秒共 41 次轮询。
        var defaultClock = new FakeClock();
        var defaultBackend = new FakeControllerBackend(new[] { stateA });
        var defaultProbe = ExecWith(ProbeDeps(defaultClock, defaultBackend), "probe", "--json");
        Equal(0, defaultProbe.ExitCode, "probe 不传 --seconds 默认 2 秒退出码为 0");
        using (var doc = ParseJson(defaultProbe))
        {
            Equal(2.0, doc.RootElement.GetProperty("seconds").GetDouble(), "probe 默认 seconds=2");
            Equal(41, doc.RootElement.GetProperty("pollCount").GetInt32(), "probe 默认 2 秒按 50ms 间隔轮询 41 次");
        }

        Equal(1, defaultBackend.ReleaseCount, "probe 默认时长也 Release 一次");
        Equal(1, defaultBackend.DisposeCount, "probe 默认时长也 Dispose 一次");
    }

    private static CliDependencies ProbeDeps(FakeClock clock, FakeControllerBackend backend)
    {
        return new CliDependencies
        {
            ProbeSteam = () => SteamProbeResult.None,
            ProbeVirtualHid = () => new VhfInterfaceProbeResult(false, null, false, false, null, "离线测试未安装 VHF 驱动"),
            IsAutoStartEnabled = _ => false,
            IsAdministrator = false,
            EnableAutoStart = _ => throw new InvalidOperationException("测试不允许触碰真实计划任务"),
            DisableAutoStart = _ => throw new InvalidOperationException("测试不允许触碰真实计划任务"),
            CreateControllerBackend = () => backend,
            TimeProvider = clock,
            Sleep = time => clock.Advance(time),
        };
    }

    // ==================================================================
    // 公共断言与执行辅助
    // ==================================================================

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    /// 选择可写的临时根目录：优先 DESKMOUSE_CLI_TEST_TEMP，然后系统临时目录；
    /// 某些受限沙箱会拒绝系统临时目录，此时回退到测试程序集同目录下的 .deskmouse-cli-tests（仍为临时目录且测试结束清理）。
    /// </summary>
    private static string ResolveTempBase()
    {
        var candidates = new List<string>();
        var overrideTemp = Environment.GetEnvironmentVariable("DESKMOUSE_CLI_TEST_TEMP");
        if (!string.IsNullOrWhiteSpace(overrideTemp))
        {
            candidates.Add(overrideTemp);
        }

        candidates.Add(Path.GetTempPath());
        candidates.Add(Path.Combine(AppContext.BaseDirectory, ".deskmouse-cli-tests"));

        foreach (var candidate in candidates)
        {
            try
            {
                Directory.CreateDirectory(candidate);
                var probe = Path.Combine(candidate, "write-probe-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(probe);
                Directory.Delete(probe);
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 尝试下一个候选临时目录。
            }
        }

        throw new InvalidOperationException("找不到可写的临时目录；请设置 DESKMOUSE_CLI_TEST_TEMP 指向一个可写目录。");
    }

    private static CliDependencies OfflineDeps()
    {
        return new CliDependencies
        {
            ProbeSteam = () => SteamProbeResult.None,
            ProbeVirtualHid = () => new VhfInterfaceProbeResult(false, null, false, false, null, "离线测试未安装 VHF 驱动"),
            IsAutoStartEnabled = _ => false,
            IsAdministrator = false,
            EnableAutoStart = _ => throw new InvalidOperationException("测试未授权调用真实 EnableAutoStart"),
            DisableAutoStart = _ => throw new InvalidOperationException("测试未授权调用真实 DisableAutoStart"),
            CreateControllerBackend = () => throw new InvalidOperationException("测试没有注入假手柄后端"),
            GetAudioHapticsStatus = _ => throw new InvalidOperationException("测试未授权调用真实 GetAudioHapticsStatus"),
            StartAudioHaptics = _ => throw new InvalidOperationException("测试未授权调用真实 StartAudioHaptics"),
            StopAudioHaptics = _ => throw new InvalidOperationException("测试未授权调用真实 StopAudioHaptics"),
        };
    }

    private static void FreshConfig(string name)
    {
        var directory = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(directory);
        _configPath = Path.Combine(directory, "config.json");
    }

    private static CliResult Exec(params string[] args)
    {
        return ExecWith(null, args);
    }

    private static CliResult ExecWith(CliDependencies? dependencies, params string[] args)
    {
        var full = new List<string>(args);
        var hasConfig = full.Any(argument =>
            argument.Equals("--config", StringComparison.OrdinalIgnoreCase) ||
            argument.StartsWith("--config=", StringComparison.OrdinalIgnoreCase));
        if (!hasConfig)
        {
            full.Add("--config");
            full.Add(_configPath);
        }

        return RawExec(dependencies, full.ToArray());
    }

    private static CliResult RawExec(CliDependencies? dependencies, params string[] fullArgs)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliCommandRunner(stdout, stderr, dependencies ?? OfflineDeps());
        var exitCode = runner.Run(fullArgs);
        return new CliResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    // ==================================================================
    // 11b. v1.3.2：audio-haptics 与 config set audioHaptics.*
    // ==================================================================

    private static void TestAudioHapticsCli()
    {
        FreshConfig("audio-haptics-cli");

        // 1) schema 含 audio-haptics 命令与两个 config 字段。
        using (var schemaDoc = ParseJson(Exec("schema", "--json")))
        {
            var commands = schemaDoc.RootElement.GetProperty("commands").EnumerateArray()
                .Select(c => c.GetProperty("name").GetString())
                .ToList();
            Check(commands.Contains("audio-haptics status"), "schema.commands 含 audio-haptics status");
            Check(commands.Contains("audio-haptics start"), "schema.commands 含 audio-haptics start");
            Check(commands.Contains("audio-haptics stop"), "schema.commands 含 audio-haptics stop");
        }

        // 2) config set audioHaptics.executablePath 与 audioHaptics.disableLizardRescue。
        const string mockExe = @"D:\MockAudio\音频转震动.exe";
        var setPath = Exec("config", "set", "audioHaptics.executablePath", mockExe, "--json");
        Equal(0, setPath.ExitCode, "config set audioHaptics.executablePath 退出码 0");
        using (var doc = ParseJson(setPath))
        {
            Equal("audioHaptics.executablePath", doc.RootElement.GetProperty("key").GetString(), "返回规范键名 audioHaptics.executablePath");
            Equal(mockExe, doc.RootElement.GetProperty("value").GetString(), "返回新路径");
            Equal(mockExe, doc.RootElement.GetProperty("config").GetProperty("audioHaptics").GetProperty("executablePath").GetString(), "config.audioHaptics.executablePath 已更新");
        }

        var setDisable = Exec("config", "set", "audioHaptics.disableLizardRescue", "false", "--json");
        Equal(0, setDisable.ExitCode, "config set audioHaptics.disableLizardRescue false 退出码 0");
        using (var doc = ParseJson(setDisable))
        {
            Equal(false, doc.RootElement.GetProperty("value").GetBoolean(), "audioHaptics.disableLizardRescue 新值为 false");
            Equal(false, doc.RootElement.GetProperty("config").GetProperty("audioHaptics").GetProperty("disableLizardRescue").GetBoolean(), "config.audioHaptics.disableLizardRescue 已更新");
        }

        // 允许空字符串表示未配置；拒绝含控制字符的非法路径。
        var clearPath = Exec("config", "set", "audioHaptics.executablePath", "", "--json");
        Equal(0, clearPath.ExitCode, "允许把 audioHaptics.executablePath 设为空字符串");
        using (var doc = ParseJson(clearPath))
        {
            Equal(string.Empty, doc.RootElement.GetProperty("value").GetString(), "空路径保存成功");
        }

        var badControl = Exec("config", "set", "audioHaptics.executablePath", "C:\\bad\npath.exe", "--json");
        Equal(2, badControl.ExitCode, "含控制字符的路径返回退出码 2");
        using (var doc = ParseJson(badControl))
        {
            Equal("config_validation_failed", doc.RootElement.GetProperty("errorCode").GetString(), "非法路径 errorCode=config_validation_failed");
        }

        // 恢复有效 mock 路径 + disableLizardRescue=true，使用假进程操作测试 audio-haptics status|start|stop。
        Equal(0, Exec("config", "set", "audioHaptics.executablePath", mockExe, "--json").ExitCode, "设回 mockExe");
        Equal(0, Exec("config", "set", "audioHaptics.disableLizardRescue", "true", "--json").ExitCode, "设回 disableLizardRescue=true");

        var fakeOps = new FakeCliAudioHapticsProcessOps();
        fakeOps.ExistingFiles.Add(Path.GetFullPath(mockExe));
        fakeOps.UsbpcapDirs.Add(Path.GetDirectoryName(Path.GetFullPath(mockExe))!);
        var manager = new AudioHapticsManager(fakeOps);

        var deps = OfflineDeps();
        deps.GetAudioHapticsStatus = cfg => manager.GetStatus(cfg);
        deps.StartAudioHaptics = cfg => manager.Start(cfg);
        deps.StopAudioHaptics = cfg => manager.Stop(cfg);

        var statusStopped = ExecWith(deps, "audio-haptics", "status", "--json");
        Equal(0, statusStopped.ExitCode, "audio-haptics status 退出码 0");
        using (var doc = ParseJson(statusStopped))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "status ok=true");
            Equal("audio-haptics status", root.GetProperty("command").GetString(), "command=audio-haptics status");
            Check(!root.GetProperty("isRunning").GetBoolean(), "初始未运行 isRunning=false");
            Check(root.GetProperty("fileExists").GetBoolean(), "fileExists=true");
            Check(root.GetProperty("hasAutoInstallUsbpcapWarning").GetBoolean(), "检测到 USBPcapSetup-*.exe 提示");
            Check(root.GetProperty("disableLizardRescue").GetBoolean(), "disableLizardRescue=true");
        }

        var startRes = ExecWith(deps, "audio-haptics", "start", "--json");
        Equal(0, startRes.ExitCode, "audio-haptics start 退出码 0");
        using (var doc = ParseJson(startRes))
        {
            var root = doc.RootElement;
            Check(root.GetProperty("ok").GetBoolean(), "start ok=true");
            Check(root.GetProperty("isRunning").GetBoolean(), "start 后 isRunning=true");
            Equal(2468, root.GetProperty("pid").GetInt32(), "start 返回模拟 PID 2468");
        }
        Equal("0", fakeOps.LastStartInfo?.Environment["SC_LIZARD_RESCUE"], "CLI start 也注入 SC_LIZARD_RESCUE=0");

        var startHuman = ExecWith(deps, "audio-haptics", "start");
        Equal(0, startHuman.ExitCode, "防双开再次 audio-haptics start（人类模式）退出码 0");
        Contains(startHuman.Stdout, "运行中", "人类输出提示运行中");
        Equal(1, fakeOps.StartCount, "防双开只启动一次");

        var stopRes = ExecWith(deps, "audio-haptics", "stop", "--json");
        Equal(0, stopRes.ExitCode, "audio-haptics stop 退出码 0");
        using (var doc = ParseJson(stopRes))
        {
            Check(doc.RootElement.GetProperty("ok").GetBoolean(), "stop ok=true");
            Check(!doc.RootElement.GetProperty("isRunning").GetBoolean(), "stop 后 isRunning=false");
        }

        // 文件不存在时 start 返回退出码 1。
        Equal(0, Exec("config", "set", "audioHaptics.executablePath", @"D:\Missing\nope.exe", "--json").ExitCode, "设置为不存在路径");
        var missingStart = ExecWith(deps, "audio-haptics", "start", "--json");
        Equal(1, missingStart.ExitCode, "文件不存在时 audio-haptics start 返回退出码 1");
        using (var doc = ParseJson(missingStart))
        {
            Equal("audio_haptics_not_found", doc.RootElement.GetProperty("errorCode").GetString(), "缺失文件 errorCode=audio_haptics_not_found");
        }

        // 用法错误。
        Equal(2, ExecWith(deps, "audio-haptics", "--json").ExitCode, "缺少子命令返回 2");
        Equal(2, ExecWith(deps, "audio-haptics", "bogus", "--json").ExitCode, "未知子命令返回 2");
        Equal(2, ExecWith(deps, "audio-haptics", "status", "extra", "--json").ExitCode, "多余参数返回 2");
        Equal(0, ExecWith(deps, "help", "audio-haptics").ExitCode, "help audio-haptics 退出码 0");
    }

    // ==================================================================
    // 11c. v1.4.0：leftTriggerHold.enabled / config bind --layer / schema v3
    // ==================================================================

    private static void TestLeftTriggerCli()
    {
        FreshConfig("v14-left-trigger");

        // 1) schema 描述 1.4.0、--layer 与 leftTriggerHold.enabled。
        using (var schemaDoc = ParseJson(Exec("schema", "--json")))
        {
            var root = schemaDoc.RootElement;
            Equal("1.4.0", root.GetProperty("version").GetString(), "schema.version == 1.4.0");
            Check(StringArray(root.GetProperty("configBindLayers")).SequenceEqual(new[] { "base", "leftTrigger" }),
                "schema.configBindLayers 为 base / leftTrigger");
            Check(root.GetProperty("commands").EnumerateArray().Any(c =>
                    c.GetProperty("name").GetString() == "config bind" &&
                    (c.GetProperty("usage").GetString() ?? string.Empty).Contains("--layer base|leftTrigger", StringComparison.Ordinal)),
                "schema.commands config bind usage 包含 --layer base|leftTrigger");
            Check(root.GetProperty("configFields").EnumerateArray().Any(f =>
                    f.GetProperty("name").GetString() == "leftTriggerHold.enabled" &&
                    f.GetProperty("type").GetString() == "boolean" &&
                    f.GetProperty("defaultValue").GetBoolean()),
                "schema.configFields 包含 leftTriggerHold.enabled（默认 true）");
        }

        // 2) config set leftTriggerHold.enabled false / true。
        var setOff = Exec("config", "set", "leftTriggerHold.enabled", "false", "--json");
        Equal(0, setOff.ExitCode, "config set leftTriggerHold.enabled false 成功");
        using (var doc = ParseJson(setOff))
        {
            Equal("leftTriggerHold.enabled", doc.RootElement.GetProperty("key").GetString(), "返回规范 key");
            Equal(false, doc.RootElement.GetProperty("value").GetBoolean(), "新值为 false");
            Equal(true, doc.RootElement.GetProperty("previousValue").GetBoolean(), "旧值为 true");
            Equal(false, doc.RootElement.GetProperty("config").GetProperty("leftTriggerHold").GetProperty("enabled").GetBoolean(), "config.leftTriggerHold.enabled=false");
        }

        var setOn = Exec("config", "set", "leftTriggerHold.enabled", "true", "--json");
        Equal(0, setOn.ExitCode, "config set leftTriggerHold.enabled true 成功");
        using (var doc = ParseJson(setOn))
        {
            Equal(true, doc.RootElement.GetProperty("value").GetBoolean(), "新值为 true");
            Equal(false, doc.RootElement.GetProperty("previousValue").GetBoolean(), "旧值为 false");
            Equal(true, doc.RootElement.GetProperty("config").GetProperty("leftTriggerHold").GetProperty("enabled").GetBoolean(), "config.leftTriggerHold.enabled=true");
        }

        var badBool = Exec("config", "set", "leftTriggerHold.enabled", "maybe", "--json");
        Equal(2, badBool.ExitCode, "非法 leftTriggerHold.enabled 值返回退出码 2");

        // 3) config bind 不传 --layer 默认 base，回显 layer="base"，不干扰 leftTriggerHold。
        var baseBind = Exec("config", "bind", "West", "Key: F15", "--json");
        Equal(0, baseBind.ExitCode, "默认 --layer base 绑定成功");
        using (var doc = ParseJson(baseBind))
        {
            Equal("base", doc.RootElement.GetProperty("layer").GetString(), "未传 --layer 时回显 layer=base");
            Equal("Key: F15", doc.RootElement.GetProperty("config").GetProperty("bindings").GetProperty("West").GetString(), "base 层 West 写入 F15");
            Equal("Key: Backspace", doc.RootElement.GetProperty("config").GetProperty("leftTriggerHold").GetProperty("bindings").GetProperty("East").GetString(), "base 层修改不影响 LT 默认绑定");
        }

        // 4) config bind --layer leftTrigger 写入与别名规范化。
        var ltBind = Exec("config", "bind", "B", "Key: Delete", "--layer", "leftTrigger", "--json");
        Equal(0, ltBind.ExitCode, "config bind B Key: Delete --layer leftTrigger 成功");
        using (var doc = ParseJson(ltBind))
        {
            var root = doc.RootElement;
            Equal("leftTrigger", root.GetProperty("layer").GetString(), "JSON 回显 layer=leftTrigger");
            Equal("East", root.GetProperty("button").GetString(), "别名 B 规范化为 East");
            Equal("Key: Delete", root.GetProperty("binding").GetString(), "binding=Key: Delete");
            var ltBindings = root.GetProperty("config").GetProperty("leftTriggerHold").GetProperty("bindings");
            Equal("Key: Delete", ltBindings.GetProperty("East").GetString(), "leftTriggerHold.bindings.East 已更新为 Delete");
            Check(!ltBindings.TryGetProperty("B", out _), "leftTriggerHold.bindings 不残留别名键 B");
            Equal("Key: Escape", root.GetProperty("config").GetProperty("bindings").GetProperty("East").GetString(), "基础层 East 保持 Key: Escape 不变");
        }

        var ltBindEq = Exec("config", "bind", "--layer=leftTrigger", "West", "SystemAction: ToggleTouchKeyboard", "--json");
        Equal(0, ltBindEq.ExitCode, "--layer=leftTrigger 放在参数前也支持");
        using (var doc = ParseJson(ltBindEq))
        {
            Equal("leftTrigger", doc.RootElement.GetProperty("layer").GetString(), "--layer=leftTrigger 回显 layer=leftTrigger");
            Equal(3, doc.RootElement.GetProperty("leftTriggerBindingsCount").GetInt32(), "LT 层有效绑定数增至 3");
        }

        // 5) --layer leftTrigger 绑定 None：移除条目（回落基础层），不写 "None" 占位。
        var ltUnbind = Exec("config", "bind", "East", "None", "--layer", "leftTrigger", "--json");
        Equal(0, ltUnbind.ExitCode, "config bind East None --layer leftTrigger 成功");
        using (var doc = ParseJson(ltUnbind))
        {
            var root = doc.RootElement;
            Equal("leftTrigger", root.GetProperty("layer").GetString(), "解绑仍回显 layer=leftTrigger");
            Check(root.GetProperty("isNone").GetBoolean(), "isNone=true");
            var ltBindings = root.GetProperty("config").GetProperty("leftTriggerHold").GetProperty("bindings");
            Check(!ltBindings.TryGetProperty("East", out _), "leftTrigger 层设为 None 后移除 East 条目（回落基础层）");
            Equal("Key: Escape", root.GetProperty("config").GetProperty("bindings").GetProperty("East").GetString(), "基础层 East 仍完整保留");
            Equal(2, root.GetProperty("leftTriggerBindingsCount").GetInt32(), "LT 层有效绑定数降回 2");
        }

        // 6) --layer 错误用法不改动配置。
        var snapshot = File.ReadAllText(_configPath);
        var badLayer = Exec("config", "bind", "East", "Key: Back", "--layer", "bogus", "--json");
        Equal(2, badLayer.ExitCode, "非法 --layer 返回退出码 2");
        using (var doc = ParseJson(badLayer))
        {
            Equal("invalid_option_value", doc.RootElement.GetProperty("errorCode").GetString(), "非法 --layer errorCode=invalid_option_value");
        }
        var missingLayer = Exec("config", "bind", "East", "Key: Back", "--layer", "--json");
        Equal(2, missingLayer.ExitCode, "缺少 --layer 参数值返回退出码 2");
        Equal(snapshot, File.ReadAllText(_configPath), "错误参数不得改写配置文件");

        // 7) config reset 恢复 v3 默认 LT 组合键。
        using (var resetDoc = ParseJson(Exec("config", "reset", "--json")))
        {
            var lt = resetDoc.RootElement.GetProperty("config").GetProperty("leftTriggerHold");
            Equal(true, lt.GetProperty("enabled").GetBoolean(), "config reset 后 leftTriggerHold.enabled=true");
            Equal("Key: Backspace", lt.GetProperty("bindings").GetProperty("East").GetString(), "config reset 恢复 LT+B=Backspace");
            Equal("Key: Space", lt.GetProperty("bindings").GetProperty("South").GetString(), "config reset 恢复 LT+A=Space");
        }

        // 8) v2 只读 status 与 config get 无损迁移 v2 -> v3。
        FreshConfig("v14-status-v2");
        File.WriteAllText(_configPath, """
                                        {
                                          "schemaVersion": 2,
                                          "mouseSensitivity": 1650,
                                          "bindings": { "RightShoulder": "MouseButton: Left" },
                                          "leftTriggerHold": {
                                            "enabled": false,
                                            "bindings": {}
                                          }
                                        }
                                        """);
        using (var statusDoc = ParseJson(Exec("status", "--json")))
        {
            Check(statusDoc.RootElement.GetProperty("configValid").GetBoolean(), "status 认为 schemaVersion=2 的配置合法");
        }
        Contains(File.ReadAllText(_configPath), "\"schemaVersion\": 2", "status 只读不改写磁盘 v2 配置");
        using (var getMigrated = ParseJson(Exec("config", "get", "--json")))
        {
            Equal(3, getMigrated.RootElement.GetProperty("schemaVersion").GetInt32(), "config get 把 v2 配置迁移为 v3");
            Equal(1650.0, getMigrated.RootElement.GetProperty("mouseSensitivity").GetDouble(), "迁移保留灵敏度 1650");
            Equal(true, getMigrated.RootElement.GetProperty("leftTriggerHold").GetProperty("enabled").GetBoolean(), "空白 v2 LT 自动启用");
            Equal("Key: Backspace", getMigrated.RootElement.GetProperty("leftTriggerHold").GetProperty("bindings").GetProperty("East").GetString(), "补齐 LT+B=Backspace");
            Equal("Key: Space", getMigrated.RootElement.GetProperty("leftTriggerHold").GetProperty("bindings").GetProperty("South").GetString(), "补齐 LT+A=Space");
        }
    }

    private sealed class FakeCliAudioHapticsProcessOps : IAudioHapticsProcessOps
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsbpcapDirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ProcessStartInfo? LastStartInfo { get; private set; }
        public int StartCount { get; private set; }
        private int? _runningPid;
        private string? _runningPath;

        public bool FileExists(string path) => ExistingFiles.Contains(path);
        public bool HasMatchingFile(string directory, string searchPattern) => UsbpcapDirs.Contains(directory);

        public IReadOnlyList<AudioHapticsProcessInfo> FindMatchingProcesses(
            string? normalizedExecutablePath, string defaultProcessName)
        {
            if (_runningPid is int pid)
            {
                return new[] { new AudioHapticsProcessInfo(pid, "音频转震动", _runningPath) };
            }

            return Array.Empty<AudioHapticsProcessInfo>();
        }

        public int StartProcess(ProcessStartInfo startInfo)
        {
            LastStartInfo = startInfo;
            StartCount++;
            _runningPid = 2468;
            _runningPath = startInfo.FileName;
            return 2468;
        }

        public bool IsProcessAlive(int pid) => _runningPid == pid;

        public bool TryCloseMainWindow(int pid) => _runningPid == pid;

        public bool WaitForExit(int pid, int timeoutMs)
        {
            if (timeoutMs == AudioHapticsManager.StartupConfirmTimeoutMs)
            {
                return false;
            }

            _runningPid = null;
            return true;
        }

        public void KillProcessTree(int pid)
        {
            if (_runningPid == pid)
            {
                _runningPid = null;
            }
        }
    }

    private static JsonDocument ParseJson(CliResult result)
    {
        try
        {
            return JsonDocument.Parse(result.Stdout);
        }
        catch (JsonException ex)
        {
            var preview = result.Stdout.Length > 1000 ? result.Stdout[..1000] : result.Stdout;
            throw new InvalidOperationException(
                $"stdout 不是合法 JSON：{ex.Message}；退出码 {result.ExitCode}；stdout 预览：{preview}");
        }
    }

    private static List<string> StringArray(JsonElement element)
    {
        return element.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList();
    }

    private static void RunSection(string name, Action body)
    {
        Console.WriteLine();
        Console.WriteLine("=== " + name + " ===");
        try
        {
            body();
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}：{ex.Message}");
            Console.WriteLine($"[异常] {name}：{ex}");
        }
    }

    private static void Check(bool condition, string description)
    {
        _assertionNumber++;
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  [通过 {_assertionNumber:D3}] {description}");
        }
        else
        {
            _failed++;
            Failures.Add($"#{_assertionNumber:D3} {description}");
            Console.WriteLine($"  [失败 {_assertionNumber:D3}] {description}");
        }
    }

    private static void Equal<T>(T expected, T actual, string description)
    {
        if (EqualityComparer<T>.Default.Equals(expected, actual))
        {
            Check(true, description);
        }
        else
        {
            Check(false, $"{description}（期望：{Format(expected)}；实际：{Format(actual)}）");
        }
    }

    private static void Contains(string haystack, string needle, string description)
    {
        Check(haystack.Contains(needle, StringComparison.Ordinal), $"{description}（应包含「{needle}」）");
    }

    private static string Format<T>(T value)
    {
        return value switch
        {
            null => "null",
            string text => "\"" + text + "\"",
            _ => value.ToString() ?? string.Empty,
        };
    }

    // ==================================================================
    // 测试替身
    // ==================================================================

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }

        public void Advance(TimeSpan delta)
        {
            _now += delta;
        }
    }

    private sealed class FakeControllerBackend : IControllerBackend
    {
        private readonly Queue<ControllerState> _states;
        private readonly ControllerState _fallback;

        public FakeControllerBackend(
            IEnumerable<ControllerState> states,
            ControllerState? fallback = null,
            string? lastError = null)
        {
            _states = new Queue<ControllerState>(states);
            _fallback = fallback ?? ControllerState.Disconnected;
            LastError = lastError;
        }

        public int PollCount { get; private set; }

        public int ReleaseCount { get; private set; }

        public int DisposeCount { get; private set; }

        public int ThrowOnPollNumber { get; init; } = -1;

        public string ThrowMessage { get; init; } = "模拟 Poll 异常";

        public string? LastError { get; set; }

        public ControllerState Poll()
        {
            PollCount++;
            if (PollCount == ThrowOnPollNumber)
            {
                throw new InvalidOperationException(ThrowMessage);
            }

            return _states.Count > 0 ? _states.Dequeue() : _fallback;
        }

        public void Release()
        {
            ReleaseCount++;
        }

        public void Release(ControllerReleaseReason reason, bool restoreLizardMode)
        {
            ReleaseCount++;
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }
}

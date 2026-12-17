using System.Globalization;
using System.Text;
using System.Text.Json;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Companion;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;
using DeskMouse.Core.Runtime;
using DeskMouse.SteamSync;

namespace DeskMouse.Cli;

/// <summary>
/// DeskMouse 命令行伴随工具的全部参数解析与业务逻辑。
/// 通过构造函数注入 stdout / stderr 与 <see cref="CliDependencies"/>，离线单元测试可直接调用
/// <see cref="Run(string[])"/> 并断言退出码与输出，完全不依赖真实 %LOCALAPPDATA% 或 Steam 目录。
/// </summary>
public sealed class CliCommandRunner
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(50);

    private static readonly ConfigFieldInfo[] ConfigFields =
    {
        new(
            "mouseSensitivity",
            "number",
            "右触控板相对鼠标灵敏度（像素/整块触控板归一化位移）。",
            1200.0,
            "必须是大于 0 的有限数字。",
            null,
            "DeskMouse.Cli.exe config set mouseSensitivity 1500 --json"),
        new(
            "mouseDeadzone",
            "number",
            "右触控板逐次采样的最小位移阈值（归一化坐标），低于此值视为手抖。",
            0.0005,
            "必须在 [0, 1) 范围内。",
            null,
            "DeskMouse.Cli.exe config set mouseDeadzone 0.001 --json"),
        new(
            "scrollSensitivity",
            "number",
            "左触控板 2D 滚轮灵敏度（滚轮格数/整块触控板归一化位移）。",
            32.0,
            "必须是大于 0 的有限数字。",
            null,
            "DeskMouse.Cli.exe config set scrollSensitivity 24 --json"),
        new(
            "invertVerticalScroll",
            "boolean",
            "是否反转左触控板的垂直滚动方向。",
            false,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set invertVerticalScroll true --json"),
        new(
            "invertHorizontalScroll",
            "boolean",
            "是否反转左触控板的水平滚动方向。",
            false,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set invertHorizontalScroll true --json"),
        new(
            "trackpadHapticsEnabled",
            "boolean",
            "是否启用左右触控板的 LRA 触觉反馈（震动）。",
            true,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set trackpadHapticsEnabled false --json"),
        new(
            "trackpadHapticsStrength",
            "enum",
            "触控板触觉反馈强度：Low=轻柔，Medium=适中（默认），High=明显。",
            "Medium",
            "只能是 Low、Medium 或 High（忽略大小写）。",
            new[] { "Low", "Medium", "High" },
            "DeskMouse.Cli.exe config set trackpadHapticsStrength High --json"),
        new(
            "steamCoexistenceMode",
            "enum",
            "Steam 共存策略：OffWhileSteam=检测到 Steam 自动礼让，退出后去抖恢复；OffOnlyInGame=仅游戏时礼让（推荐配 Steam 桌面清零）；Manual=不自动礼让，由用户手动控制。",
            "OffWhileSteam",
            "只能是 OffWhileSteam、OffOnlyInGame 或 Manual（忽略大小写）。",
            new[] { "OffWhileSteam", "OffOnlyInGame", "Manual" },
            "DeskMouse.Cli.exe config set steamCoexistenceMode OffOnlyInGame --json"),
        new(
            "autoStart",
            "boolean",
            "配置中的开机自启标记；真实的计划任务请用 autostart on/off 管理（需要管理员权限）。",
            false,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set autoStart true --json"),
        new(
            "audioHaptics.executablePath",
            "string",
            "音频转震动驱动（音频转震动.exe）可执行文件路径；允许为空字符串表示未配置。",
            AudioHapticsConfig.DefaultExecutablePath,
            "不含控制字符或非法路径字符，允许为空字符串。",
            null,
            "DeskMouse.Cli.exe config set audioHaptics.executablePath \"C:\\\\User Apps\\\\Apps\\\\steam controller 音频控制驱动\\\\音频转震动.exe\" --json"),
        new(
            "audioHaptics.disableLizardRescue",
            "boolean",
            "启动音频转震动子进程时是否自动注入环境变量 SC_LIZARD_RESCUE=0，避免 8 秒兜底 0x81 干扰 Steam Input。",
            true,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set audioHaptics.disableLizardRescue true --json"),
        new(
            "leftTriggerHold.enabled",
            "boolean",
            "是否启用左扳机（LT）组合键修饰层（默认开启；含 LT+B=Backspace、LT+A=Space）。",
            true,
            "true 或 false。",
            new[] { "true", "false" },
            "DeskMouse.Cli.exe config set leftTriggerHold.enabled false --json"),
    };

    private static readonly string[] ConfigFieldNames = ConfigFields.Select(field => field.Name).ToArray();

    private static readonly CommandInfo[] CommandInfos =
    {
        new(
            "status",
            "status [--json]",
            "读取运行态文件并校验 PID 是否存活（PID 已死的残留文件会标记 staleStatusFile=true）；同时实时探测 Steam、读取当前配置有效绑定数并查询计划任务自启状态。"),
        new("config path", "config path [--json]", "输出 config.json 的绝对路径。"),
        new("config get", "config get [--json]", "读取当前配置（缺失时按默认一期配置创建）；JSON 输出与 config.json 同结构，人类模式输出摘要表。"),
        new("config set", "config set <key> <value> [--json]", "设置单个配置字段；校验通过后原子保存并输出新值。可用 schema --json 查询全部字段。"),
        new("config bind", "config bind <button> <action> [--layer base|leftTrigger] [--json]", "按按钮规范名或别名绑定动作；--layer 默认 base，传 leftTrigger 时写入/清除左扳机组合键层（设为 None 会移除该条目回落基础层）；键名自动规范化。"),
        new("config reset", "config reset [--json]", "重置为默认配置（12 条基础绑定 + 启用 LT 组合键层，含 LT+B=Backspace、LT+A=Space）。"),
        new("schema", "schema [--json]", "输出全部合法按钮名、按键名、鼠标按键名、配置字段名与示例命令，供 AI Agent 自发现。"),
        new(
            "sync-steam",
            "sync-steam [--dry-run | --apply] [--inspect] [--steam-dir <path>] [--mode mapped|blank] [--json]",
            "把当前 AppConfig.Bindings 映射为 Steam 桌面布局模板（默认 mapped）；--mode blank 生成全清零透传布局（配仅游戏时礼让）。默认 dry-run 只预览不写盘；只有 --apply 才写入 Steam 目录；--inspect 输出只读巡检报告。"),
        new("autostart status", "autostart status [--exe <path>] [--json]", "查询计划任务 \\SteamControllerDesk\\AutoStart 是否已启用。"),
        new("autostart xml", "autostart xml [--exe <path>] [--json]", "打印 ScheduledTaskAutoStart.BuildTaskXml() 生成的 Task Scheduler XML。"),
        new("autostart on", "autostart on [--exe <path>] [--json]", "注册/启用提权开机自启计划任务（需要管理员权限）。"),
        new("autostart off", "autostart off [--exe <path>] [--json]", "删除/关闭开机自启计划任务（需要管理员权限）。"),
        new("audio-haptics status", "audio-haptics status [--json]", "查询音频转震动驱动（音频转震动.exe）运行状态、文件存在性与同目录 USBPcapSetup 安装包提醒。"),
        new("audio-haptics start", "audio-haptics start [--json]", "防双开启动音频转震动驱动，并按配置注入 SC_LIZARD_RESCUE=0。"),
        new("audio-haptics stop", "audio-haptics stop [--json]", "优雅关闭音频转震动驱动（优先 CloseMainWindow 等 1500ms，超时再强制结束进程树）。"),
        new("probe", "probe [--seconds <n>] [--json]", "加载 SDL3 后端采样手柄（默认 2 秒，上限 30 秒），报告设备名、按下的按钮、原始 SDL 按钮编号（0..25）与左右触控板坐标/最大 pressure；结束后 Release + Dispose。"),
        new("help", "help [命令] | --help", "显示清晰的中文帮助。"),
    };

    private static readonly string[] ExampleCommands =
    {
        "DeskMouse.Cli.exe status --json",
        "DeskMouse.Cli.exe config path",
        "DeskMouse.Cli.exe config get --json",
        "DeskMouse.Cli.exe config set mouseSensitivity 1500 --json",
        "DeskMouse.Cli.exe config set steamCoexistenceMode Manual --json",
        "DeskMouse.Cli.exe config set trackpadHapticsEnabled false --json",
        "DeskMouse.Cli.exe config set trackpadHapticsStrength High --json",
        "DeskMouse.Cli.exe config bind R1 \"MouseButton: Left\" --json",
        "DeskMouse.Cli.exe config bind X \"Key: RightControl\" --json",
        "DeskMouse.Cli.exe config bind X \"Key: rctrl\" --json",
        "DeskMouse.Cli.exe config bind L4 \"Key: Backspace\" --json",
        "DeskMouse.Cli.exe config reset --json",
        "DeskMouse.Cli.exe schema --json",
        "DeskMouse.Cli.exe sync-steam --inspect --steam-dir \"C:\\Program Files (x86)\\Steam\" --json",
        "DeskMouse.Cli.exe sync-steam --dry-run --json",
        "DeskMouse.Cli.exe sync-steam --apply --json",
        "DeskMouse.Cli.exe sync-steam --dry-run --mode blank --json",
        "DeskMouse.Cli.exe sync-steam --apply --mode blank --json",
        "DeskMouse.Cli.exe config bind RightTrackpadClick \"MouseButton: Left\" --json",
        "DeskMouse.Cli.exe config bind West \"SystemAction: ToggleTouchKeyboard\" --json",
        "DeskMouse.Cli.exe autostart status --json",
        "DeskMouse.Cli.exe autostart xml --exe \"C:\\Program Files\\DeskMouse\\DeskMouse.exe\" --json",
        "DeskMouse.Cli.exe autostart on --exe \"C:\\Program Files\\DeskMouse\\DeskMouse.exe\" --json",
        "DeskMouse.Cli.exe audio-haptics status --json",
        "DeskMouse.Cli.exe audio-haptics start --json",
        "DeskMouse.Cli.exe audio-haptics stop --json",
        "DeskMouse.Cli.exe config set audioHaptics.disableLizardRescue true --json",
        "DeskMouse.Cli.exe config set leftTriggerHold.enabled true --json",
        "DeskMouse.Cli.exe config bind East \"Key: Back\" --layer leftTrigger --json",
        "DeskMouse.Cli.exe config bind South \"Key: Space\" --layer leftTrigger --json",
        "DeskMouse.Cli.exe config bind East \"None\" --layer leftTrigger --json",
        "DeskMouse.Cli.exe probe --seconds 2 --json",
        "DeskMouse.Cli.exe help",
    };

    private static readonly (string Alias, string Canonical)[] ControllerButtonAliases =
    {
        ("A", "South"),
        ("B", "East"),
        ("X", "West"),
        ("Y", "North"),
        ("L1", "LeftShoulder"),
        ("R1", "RightShoulder"),
        ("L2Click", "LeftTriggerClick"),
        ("R2Click", "RightTriggerClick"),
    };

    private static readonly string[] AcceptedControllerButtonNames = ConfigStore.ValidControllerButtonNames
        .Concat(ControllerButtonAliases.Select(pair => pair.Alias))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly CliDependencies _deps;
    private bool _json;

    /// <summary>创建命令行执行器；<paramref name="dependencies"/> 为空时使用真实的 Windows 运行环境。</summary>
    public CliCommandRunner(TextWriter stdout, TextWriter stderr, CliDependencies? dependencies = null)
    {
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        _stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        _deps = dependencies ?? new CliDependencies();
    }

    /// <summary>执行一次 CLI 命令并返回进程退出码：0 成功，1 运行失败（含权限不足），2 参数或校验错误。</summary>
    public int Run(string[] args)
    {
        args ??= Array.Empty<string>();

        // 解析失败时也要知道是否要求 JSON 输出（例如 --config 后缺少路径）。
        _json = args.Any(arg => IsOption(arg, "--json"));

        try
        {
            var options = ParseGlobalOptions(args);
            _json = options.Json;

            if (options.HelpRequested)
            {
                _stdout.Write(BuildHelp(options.Tokens));
                return 0;
            }

            return Dispatch(options);
        }
        catch (CliUsageException ex)
        {
            return Fail(ex.ErrorCode, ex.Message, 2);
        }
        catch (CliOperationException ex)
        {
            return Fail(ex.ErrorCode, ex.Message, ex.ExitCode);
        }
        catch (ConfigValidationException ex)
        {
            return Fail("config_validation_failed", ex.Message, 2);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail("access_denied", "访问配置文件或目录被拒绝（请检查权限）：" + ex.Message, 1);
        }
        catch (IOException ex)
        {
            return Fail("io_error", "文件读写失败：" + ex.Message, 1);
        }
        catch (Exception ex)
        {
            return Fail("unexpected_error", "发生未预期的错误：" + ex.Message, 1);
        }
    }

    // ------------------------------------------------------------------
    // 全局选项解析与分发
    // ------------------------------------------------------------------

    private static GlobalOptions ParseGlobalOptions(string[] args)
    {
        var tokens = new List<string>();
        string? configPath = null;
        var json = false;
        var help = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (IsOption(arg, "--json"))
            {
                json = true;
            }
            else if (IsOption(arg, "-h") || IsOption(arg, "--help") || arg == "/?")
            {
                help = true;
            }
            else if (IsOption(arg, "--config"))
            {
                if (i + 1 >= args.Length)
                {
                    throw new CliUsageException("--config 需要一个配置文件路径参数。", "missing_option_value");
                }

                configPath = args[++i];
                if (string.IsNullOrWhiteSpace(configPath))
                {
                    throw new CliUsageException("--config 的路径不能为空。", "invalid_option_value");
                }
            }
            else if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                configPath = arg["--config=".Length..];
                if (string.IsNullOrWhiteSpace(configPath))
                {
                    throw new CliUsageException("--config 的路径不能为空。", "invalid_option_value");
                }
            }
            else
            {
                tokens.Add(arg);
            }
        }

        return new GlobalOptions(tokens, configPath, json, help);
    }

    private int Dispatch(GlobalOptions options)
    {
        if (options.Tokens.Count == 0)
        {
            _stdout.Write(BuildGeneralHelp());
            return 0;
        }

        var command = options.Tokens[0].ToLowerInvariant();
        var rest = options.Tokens.Skip(1).ToList();

        switch (command)
        {
            case "help":
                _stdout.Write(BuildHelp(rest));
                return 0;
            case "status":
                return RunStatus(rest, options);
            case "config":
                return RunConfig(rest, options);
            case "schema":
                return RunSchema(rest);
            case "sync-steam":
                return RunSyncSteam(rest, options);
            case "autostart":
                return RunAutoStart(rest, options);
            case "audio-haptics":
                return RunAudioHaptics(rest, options);
            case "probe":
                return RunProbe(rest, options);
            default:
                throw new CliUsageException(
                    $"未知命令“{options.Tokens[0]}”。运行 DeskMouse.Cli.exe help 查看全部命令与示例。",
                    "unknown_command");
        }
    }

    // ------------------------------------------------------------------
    // status
    // ------------------------------------------------------------------

    private int RunStatus(IReadOnlyList<string> rest, GlobalOptions options)
    {
        RejectExtraArguments(rest, "status");

        var store = new ConfigStore(options.ConfigPath);
        var statusStore = CreateStatusStore(store.ConfigPath);
        var statusFileExists = File.Exists(statusStore.StatusPath);

        RuntimeStatus? runtime = null;
        string? statusError = null;
        var statusFileReadable = false;
        if (statusFileExists)
        {
            if (statusStore.TryRead(out runtime, out var readError) && runtime is not null)
            {
                statusFileReadable = true;
            }
            else
            {
                runtime = null;
                statusError = readError ?? "运行时状态文件无法解析。";
            }
        }

        var engineRunning = runtime is not null && _deps.IsProcessAlive(runtime.Pid);
        var staleStatusFile = statusFileExists && !engineRunning;

        var steamProbeError = (string?)null;
        SteamProbeResult steamProbe;
        try
        {
            steamProbe = _deps.ProbeSteam();
        }
        catch (Exception ex)
        {
            steamProbe = SteamProbeResult.None;
            steamProbeError = "实时探测 Steam 失败：" + ex.Message;
        }

        var steamState = !steamProbe.SteamRunning
            ? nameof(SteamState.NoSteam)
            : steamProbe.GameRunning
                ? nameof(SteamState.InGame)
                : nameof(SteamState.SteamIdle);

        var config = LoadConfigForStatus(store.ConfigPath, out var configExists, out var configValid, out var configError);
        var bindingsCount = config.CountEffectiveBindings();

        var autoStartEnabled = false;
        string? autoStartError = null;
        string? defaultExePath = null;
        try
        {
            defaultExePath = Path.GetFullPath(_deps.GetDefaultExePath());
            autoStartEnabled = _deps.IsAutoStartEnabled(defaultExePath);
        }
        catch (Exception ex)
        {
            autoStartError = "查询计划任务自启状态失败：" + ex.Message;
        }

        string inputBackend;
        bool virtualHidReady;
        string? virtualHidVersion;
        string? fallbackReason;
        if (engineRunning && runtime is not null)
        {
            inputBackend = runtime.InputBackend.ToString();
            virtualHidReady = runtime.VirtualHidReady;
            virtualHidVersion = runtime.VirtualHidVersion;
            fallbackReason = runtime.FallbackReason;
        }
        else
        {
            VhfInterfaceProbeResult vhfProbe;
            try
            {
                vhfProbe = _deps.ProbeVirtualHid();
            }
            catch (Exception ex)
            {
                vhfProbe = new VhfInterfaceProbeResult(false, null, false, false, null, "探测 VHF 驱动失败：" + ex.Message);
            }

            if (vhfProbe.CanOpenControl && vhfProbe.Version is { } vhfVer)
            {
                inputBackend = nameof(InputBackendKind.VhfVirtualHid);
                virtualHidReady = true;
                virtualHidVersion = vhfVer.VersionText;
                fallbackReason = null;
            }
            else
            {
                inputBackend = nameof(InputBackendKind.Win32SendInput);
                virtualHidReady = false;
                virtualHidVersion = null;
                fallbackReason = vhfProbe.ErrorMessage ?? "未检测到 DeskMouse VHF 虚拟 HID 驱动设备接口。";
            }
        }

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "status",
                ["engineRunning"] = engineRunning,
                ["staleStatusFile"] = staleStatusFile,
                ["statusFileExists"] = statusFileExists,
                ["statusFileReadable"] = statusFileReadable,
                ["statusPath"] = statusStore.StatusPath,
                ["statusError"] = statusError,
                ["runtimeStatus"] = runtime,
                ["inputBackend"] = inputBackend,
                ["virtualHidReady"] = virtualHidReady,
                ["virtualHidVersion"] = virtualHidVersion,
                ["fallbackReason"] = fallbackReason,
                ["steam"] = new Dictionary<string, object?>
                {
                    ["running"] = steamProbe.SteamRunning,
                    ["gameRunning"] = steamProbe.GameRunning,
                    ["state"] = steamState,
                },
                ["steamRunning"] = steamProbe.SteamRunning,
                ["steamGameRunning"] = steamProbe.GameRunning,
                ["steamState"] = steamState,
                ["steamProbeError"] = steamProbeError,
                ["configPath"] = store.ConfigPath,
                ["configExists"] = configExists,
                ["configValid"] = configValid,
                ["configError"] = configError,
                ["bindingsCount"] = bindingsCount,
                ["autoStartEnabled"] = autoStartEnabled,
                ["autoStartTaskName"] = ScheduledTaskAutoStart.DefaultTaskName,
                ["autoStartExePath"] = defaultExePath,
                ["autoStartError"] = autoStartError,
            });
            return 0;
        }

        _stdout.WriteLine("DeskMouse 运行状态");
        _stdout.WriteLine("==================");

        if (runtime is null)
        {
            if (statusFileExists)
            {
                _stdout.WriteLine($"引擎进程：未运行（运行态文件损坏或无法读取：{statusError}）");
            }
            else
            {
                _stdout.WriteLine("引擎进程：未运行（没有运行态文件）");
            }
        }
        else if (engineRunning)
        {
            _stdout.WriteLine($"引擎进程：运行中（PID {runtime.Pid}，状态 {runtime.State}）");
            _stdout.WriteLine($"状态更新时间（UTC）：{runtime.UpdatedAtUtc:O}");
            _stdout.WriteLine($"引擎报告的 Steam 状态：{runtime.SteamState}");
            _stdout.WriteLine($"引擎报告的手柄：{(string.IsNullOrWhiteSpace(runtime.ControllerName) ? "（未连接）" : runtime.ControllerName)}");
            _stdout.WriteLine($"引擎报告的有效绑定数：{runtime.BindingsCount}");
            _stdout.WriteLine($"前台窗口是否提权（可能被 UIPI 拦截）：{(runtime.ForegroundElevated ? "是" : "否")}");
            if (!string.IsNullOrWhiteSpace(runtime.LastMessage))
            {
                _stdout.WriteLine($"引擎提示：{runtime.LastMessage}");
            }
        }
        else
        {
            _stdout.WriteLine($"引擎进程：未运行（状态文件已过期：PID {runtime.Pid} 已退出，staleStatusFile=true）");
            _stdout.WriteLine($"过期状态文件最后更新（UTC）：{runtime.UpdatedAtUtc:O}");
            _stdout.WriteLine($"过期状态记录的引擎状态：{runtime.State} / Steam：{runtime.SteamState}");
            if (!string.IsNullOrWhiteSpace(runtime.LastMessage))
            {
                _stdout.WriteLine($"过期状态中的引擎提示：{runtime.LastMessage}");
            }
        }

        _stdout.WriteLine($"运行态文件：{statusStore.StatusPath}（{(statusFileExists ? "存在" : "不存在")}）");
        _stdout.WriteLine(
            $"输入后端：{inputBackend}（VHF 就绪：{(virtualHidReady ? "是" : "否")}"
            + (string.IsNullOrWhiteSpace(virtualHidVersion) ? string.Empty : $"，驱动 v{virtualHidVersion}")
            + "）");
        if (!string.IsNullOrWhiteSpace(fallbackReason))
        {
            _stdout.WriteLine($"降级/探测说明：{fallbackReason}");
        }
        if (!string.IsNullOrWhiteSpace(steamProbeError))
        {
            _stdout.WriteLine($"实时 Steam 探测警告：{steamProbeError}");
        }

        _stdout.WriteLine(
            $"实时 Steam 探测：{FormatSteamProbe(steamProbe)}（state={steamState}）");
        _stdout.WriteLine(
            $"配置：{store.ConfigPath}（{(configExists ? "存在" : "不存在，按默认一期配置统计")}；有效绑定数 {bindingsCount}）");
        if (!configValid)
        {
            _stdout.WriteLine($"配置校验：失败（{configError}）");
        }

        _stdout.WriteLine(
            $"计划任务自启（{ScheduledTaskAutoStart.DefaultTaskName}）：{(autoStartEnabled ? "已启用" : "未启用")}");
        if (!string.IsNullOrWhiteSpace(defaultExePath))
        {
            _stdout.WriteLine($"计划任务主程序路径：{defaultExePath}");
        }

        if (!string.IsNullOrWhiteSpace(autoStartError))
        {
            _stdout.WriteLine($"计划任务查询警告：{autoStartError}");
        }

        return 0;
    }

    private static string FormatSteamProbe(SteamProbeResult probe)
    {
        if (!probe.SteamRunning)
        {
            return "Steam 未运行";
        }

        return probe.GameRunning ? "Steam 正在运行游戏" : "Steam 客户端在运行（未进入游戏）";
    }

    private RuntimeStatusStore CreateStatusStore(string configPath)
    {
        var directory = Path.GetDirectoryName(configPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = Path.GetDirectoryName(ConfigStore.DefaultPath) ?? ".";
        }

        return new RuntimeStatusStore(Path.Combine(directory, RuntimeStatusStore.DefaultFileName));
    }

    /// <summary>status 读取配置时保持只读：不创建默认文件，不备份/改写损坏文件。</summary>
    private static AppConfig LoadConfigForStatus(string configPath, out bool exists, out bool valid, out string? error)
    {
        exists = File.Exists(configPath);
        valid = true;
        error = null;

        if (!exists)
        {
            return DefaultConfig.Create();
        }

        try
        {
            var text = File.ReadAllText(configPath);
            var parsed = ConfigJson.DeserializeConfig(text);
            if (parsed is null)
            {
                valid = false;
                error = "配置文件内容为空（JSON null）。";
                return DefaultConfig.Create();
            }

            // status / dry-run 的只读加载同样要能理解 schemaVersion=1/2 的旧配置：
            // 这里只在内存里做无损迁移，不回写磁盘（回写由 ConfigStore.LoadWithResult 负责）。
            if (parsed.SchemaVersion == 1)
            {
                ConfigMigrations.V1ToV2(parsed);
                ConfigMigrations.V2ToV3(parsed);
            }
            else if (parsed.SchemaVersion == 2)
            {
                ConfigMigrations.V2ToV3(parsed);
            }

            var errors = ConfigStore.Validate(parsed);
            if (errors.Count > 0)
            {
                valid = false;
                error = string.Join("；", errors);
                return DefaultConfig.Create();
            }

            return parsed;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or JsonException
                                   or NotSupportedException
                                   or ArgumentException
                                   or InvalidOperationException)
        {
            valid = false;
            error = "读取或解析配置文件失败：" + ex.Message;
            return DefaultConfig.Create();
        }
    }

    // ------------------------------------------------------------------
    // config
    // ------------------------------------------------------------------

    private int RunConfig(IReadOnlyList<string> rest, GlobalOptions options)
    {
        if (rest.Count == 0)
        {
            throw new CliUsageException(
                "config 需要子命令：path、get、set、bind、reset。运行 DeskMouse.Cli.exe help config 查看用法。",
                "missing_subcommand");
        }

        var subcommand = rest[0].ToLowerInvariant();
        var arguments = rest.Skip(1).ToList();

        switch (subcommand)
        {
            case "help":
                _stdout.Write(BuildConfigHelp());
                return 0;
            case "path":
                return RunConfigPath(arguments, options);
            case "get":
                return RunConfigGet(arguments, options);
            case "set":
                return RunConfigSet(arguments, options);
            case "bind":
                return RunConfigBind(arguments, options);
            case "reset":
                return RunConfigReset(arguments, options);
            default:
                throw new CliUsageException(
                    $"未知的 config 子命令“{rest[0]}”。合法子命令：path、get、set、bind、reset。",
                    "unknown_command");
        }
    }

    private int RunConfigPath(IReadOnlyList<string> args, GlobalOptions options)
    {
        RejectExtraArguments(args, "config path");
        var store = new ConfigStore(options.ConfigPath);
        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "config path",
                ["configPath"] = store.ConfigPath,
            });
        }
        else
        {
            _stdout.WriteLine(store.ConfigPath);
        }

        return 0;
    }

    private int RunConfigGet(IReadOnlyList<string> args, GlobalOptions options)
    {
        RejectExtraArguments(args, "config get");
        var store = new ConfigStore(options.ConfigPath);
        var load = store.LoadWithResult();

        if (load.RecoveredFromCorruptFile)
        {
            _stderr.WriteLine(
                $"警告：原配置文件损坏，已备份到 {load.BackupPath ?? "（未知路径）"}，并回退默认一期配置。原因：{load.Error}");
        }

        if (_json)
        {
            _stdout.WriteLine(JsonSerializer.Serialize(load.Config, ConfigJson.Options));
        }
        else
        {
            WriteConfigSummary(load.Config, store.ConfigPath);
        }

        return 0;
    }

    private int RunConfigSet(IReadOnlyList<string> args, GlobalOptions options)
    {
        if (args.Count != 2)
        {
            throw new CliUsageException(
                "用法：config set <key> <value> [--json]。合法字段：" + string.Join("、", ConfigFieldNames) + "。",
                "invalid_arguments");
        }

        var inputKey = args[0].Trim();
        var canonicalKey = ConfigFieldNames.FirstOrDefault(
            name => name.Equals(inputKey, StringComparison.OrdinalIgnoreCase));
        if (canonicalKey is null)
        {
            throw new CliUsageException(
                $"未知的配置字段“{inputKey}”。合法字段：{string.Join("、", ConfigFieldNames)}。",
                "unknown_config_key");
        }

        var rawValue = args[1].Trim();
        if (rawValue.Length == 0 && !string.Equals(canonicalKey, "audioHaptics.executablePath", StringComparison.Ordinal))
        {
            throw new CliUsageException($"配置字段 {canonicalKey} 的值不能为空。", "invalid_config_value");
        }

        Func<AppConfig, object> apply;
        object newValue;

        switch (canonicalKey)
        {
            case "mouseSensitivity":
            {
                var parsed = ParseFiniteDouble(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.MouseSensitivity;
                    config.MouseSensitivity = parsed;
                    return previous;
                };
                break;
            }
            case "mouseDeadzone":
            {
                var parsed = ParseFiniteDouble(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.MouseDeadzone;
                    config.MouseDeadzone = parsed;
                    return previous;
                };
                break;
            }
            case "scrollSensitivity":
            {
                var parsed = ParseFiniteDouble(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.ScrollSensitivity;
                    config.ScrollSensitivity = parsed;
                    return previous;
                };
                break;
            }
            case "invertVerticalScroll":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.InvertVerticalScroll;
                    config.InvertVerticalScroll = parsed;
                    return previous;
                };
                break;
            }
            case "invertHorizontalScroll":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.InvertHorizontalScroll;
                    config.InvertHorizontalScroll = parsed;
                    return previous;
                };
                break;
            }
            case "trackpadHapticsEnabled":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.TrackpadHapticsEnabled;
                    config.TrackpadHapticsEnabled = parsed;
                    return previous;
                };
                break;
            }
            case "trackpadHapticsStrength":
            {
                var parsed = ParseTrackpadHapticsStrength(rawValue);
                newValue = parsed.ToString();
                apply = config =>
                {
                    var previous = config.TrackpadHapticsStrength;
                    config.TrackpadHapticsStrength = parsed;
                    return previous.ToString();
                };
                break;
            }
            case "steamCoexistenceMode":
            {
                var parsed = ParseCoexistenceMode(rawValue);
                newValue = parsed.ToString();
                apply = config =>
                {
                    var previous = config.SteamCoexistenceMode;
                    config.SteamCoexistenceMode = parsed;
                    return previous.ToString();
                };
                break;
            }
            case "autoStart":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    var previous = config.AutoStart;
                    config.AutoStart = parsed;
                    return previous;
                };
                break;
            }
            case "audioHaptics.executablePath":
            {
                newValue = rawValue;
                apply = config =>
                {
                    config.AudioHaptics ??= new AudioHapticsConfig();
                    var previous = config.AudioHaptics.ExecutablePath;
                    config.AudioHaptics.ExecutablePath = rawValue;
                    return previous;
                };
                break;
            }
            case "audioHaptics.disableLizardRescue":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    config.AudioHaptics ??= new AudioHapticsConfig();
                    var previous = config.AudioHaptics.DisableLizardRescue;
                    config.AudioHaptics.DisableLizardRescue = parsed;
                    return previous;
                };
                break;
            }
            case "leftTriggerHold.enabled":
            {
                var parsed = ParseBool(rawValue, canonicalKey);
                newValue = parsed;
                apply = config =>
                {
                    config.LeftTriggerHold ??= new TriggerHoldLayerConfig();
                    var previous = config.LeftTriggerHold.Enabled;
                    config.LeftTriggerHold.Enabled = parsed;
                    return previous;
                };
                break;
            }
            default:
                // 理论上不可达：canonicalKey 来自 ConfigFieldNames。
                throw new CliUsageException($"未知的配置字段“{inputKey}”。", "unknown_config_key");
        }

        var store = new ConfigStore(options.ConfigPath);
        var config = store.Load();
        var previousValue = apply(config);

        var errors = ConfigStore.Validate(config);
        if (errors.Count > 0)
        {
            throw new CliUsageException("配置校验失败：" + string.Join("；", errors), "config_validation_failed");
        }

        store.Save(config);

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "config set",
                ["key"] = canonicalKey,
                ["value"] = newValue,
                ["previousValue"] = previousValue,
                ["configPath"] = store.ConfigPath,
                ["config"] = config,
                ["hotReload"] = true,
                ["message"] = "已保存；运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。",
            });
        }
        else
        {
            _stdout.WriteLine(
                $"已设置 {canonicalKey}：{FormatScalar(previousValue)} → {FormatScalar(newValue)}。");
            _stdout.WriteLine($"配置已原子保存：{store.ConfigPath}");
            _stdout.WriteLine("运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。");
        }

        return 0;
    }

    private int RunConfigBind(IReadOnlyList<string> args, GlobalOptions options)
    {
        var positional = new List<string>();
        var layer = "base";

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (IsOption(arg, "--layer"))
            {
                if (i + 1 >= args.Count)
                {
                    throw new CliUsageException("--layer 需要一个层名称：base 或 leftTrigger。", "missing_option_value");
                }

                layer = ParseBindLayer(args[++i]);
            }
            else if (arg.StartsWith("--layer=", StringComparison.OrdinalIgnoreCase))
            {
                layer = ParseBindLayer(arg["--layer=".Length..]);
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                throw new CliUsageException(
                    $"未知的 config bind 选项“{arg}”。可用：--layer base|leftTrigger、--json。",
                    "unknown_option");
            }
            else
            {
                positional.Add(arg);
            }
        }

        if (positional.Count < 2)
        {
            throw new CliUsageException(
                "用法：config bind <button> <action> [--layer base|leftTrigger] [--json]。示例：config bind R1 \"MouseButton: Left\" --json。",
                "invalid_arguments");
        }

        var requestedButton = positional[0].Trim();
        var actionText = string.Join(" ", positional.Skip(1)).Trim();

        if (!ControllerButtonCatalog.TryParseName(requestedButton, out var button))
        {
            throw new CliUsageException(
                $"未知的手柄按键“{requestedButton}”。合法按钮（规范名或别名）：{string.Join("、", ConfigStore.ValidControllerButtonNames)}；" +
                "常用别名：R1→RightShoulder、L1→LeftShoulder、X→West、A→South。",
                "invalid_button");
        }

        if (!ActionBinding.TryParse(actionText, out var binding) || !binding.IsValid)
        {
            throw new CliUsageException(
                $"无法解析动作绑定“{actionText}”。合法格式：\"MouseButton: Left\"、\"Key: RightControl\"、\"Key: Backspace\"、\"None\"；" +
                "键名支持忽略大小写的别名（例如 Key: rctrl → Key: RightControl）。",
                "invalid_action_binding");
        }

        var canonicalButton = ControllerButtonCatalog.GetCanonicalName(button);
        var store = new ConfigStore(options.ConfigPath);
        var config = store.Load();
        var isLeftTriggerLayer = string.Equals(layer, "leftTrigger", StringComparison.Ordinal);

        if (isLeftTriggerLayer)
        {
            config.LeftTriggerHold ??= new TriggerHoldLayerConfig();
            var newLayerBindings = new Dictionary<string, ActionBinding>(StringComparer.Ordinal);
            foreach (var pair in config.LeftTriggerHold.Bindings)
            {
                if (ControllerButtonCatalog.TryParseName(pair.Key, out var existingButton) && existingButton == button)
                {
                    continue;
                }

                newLayerBindings[pair.Key] = pair.Value;
            }

            // leftTrigger 层设为 None 时移除条目，使其按 fallthroughToBase 回落基础层。
            if (!binding.IsNone)
            {
                newLayerBindings[canonicalButton] = binding;
            }

            config.LeftTriggerHold.Bindings = newLayerBindings;
        }
        else
        {
            // 兼容旧配置里的别名键（如 "R1"）：先把指向同一按钮的条目全部移除，再写入规范键，避免重复绑定。
            var newBindings = new Dictionary<string, ActionBinding>(StringComparer.Ordinal);
            foreach (var pair in config.Bindings)
            {
                if (ControllerButtonCatalog.TryParseName(pair.Key, out var existingButton) && existingButton == button)
                {
                    continue;
                }

                newBindings[pair.Key] = pair.Value;
            }

            newBindings[canonicalButton] = binding;
            config.Bindings = newBindings;
        }

        var errors = ConfigStore.Validate(config);
        if (errors.Count > 0)
        {
            throw new CliUsageException("配置校验失败：" + string.Join("；", errors), "config_validation_failed");
        }

        store.Save(config);

        var canonicalAction = binding.IsNone ? "None" : binding.ToString();
        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "config bind",
                ["layer"] = layer,
                ["button"] = canonicalButton,
                ["requestedButton"] = requestedButton,
                ["action"] = canonicalAction,
                ["binding"] = canonicalAction,
                ["isNone"] = binding.IsNone,
                ["bindingsCount"] = config.CountEffectiveBindings(),
                ["leftTriggerBindingsCount"] = config.CountEffectiveLeftTriggerBindings(),
                ["configPath"] = store.ConfigPath,
                ["config"] = config,
                ["hotReload"] = true,
                ["message"] = isLeftTriggerLayer && binding.IsNone
                    ? "已从 LT 组合键层移除该绑定（回落基础层）；运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。"
                    : "绑定已保存；运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。",
            });
        }
        else
        {
            var target = string.Equals(requestedButton, canonicalButton, StringComparison.OrdinalIgnoreCase)
                ? canonicalButton
                : $"{requestedButton}（{canonicalButton}）";
            if (isLeftTriggerLayer)
            {
                _stdout.WriteLine(binding.IsNone
                    ? $"已清除 LT 组合键层 {target} 的绑定（回落基础层；LT 层剩余 {config.CountEffectiveLeftTriggerBindings()} 条）。"
                    : $"已绑定 LT 组合键层 {target} → {canonicalAction}（LT 层有效绑定 {config.CountEffectiveLeftTriggerBindings()} 条）。");
            }
            else
            {
                _stdout.WriteLine($"已绑定 {target} → {canonicalAction}（有效绑定 {config.CountEffectiveBindings()} 条）。");
            }

            _stdout.WriteLine($"配置已原子保存：{store.ConfigPath}");
            _stdout.WriteLine("运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。");
        }

        return 0;
    }

    private static string ParseBindLayer(string raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.Equals(text, "base", StringComparison.OrdinalIgnoreCase))
        {
            return "base";
        }

        if (string.Equals(text, "leftTrigger", StringComparison.OrdinalIgnoreCase))
        {
            return "leftTrigger";
        }

        throw new CliUsageException(
            $"--layer 只接受 base 或 leftTrigger，实际为“{raw}”。",
            "invalid_option_value");
    }

    private int RunConfigReset(IReadOnlyList<string> args, GlobalOptions options)
    {
        RejectExtraArguments(args, "config reset");
        var store = new ConfigStore(options.ConfigPath);
        var defaults = store.ResetToDefault();

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "config reset",
                ["configPath"] = store.ConfigPath,
                ["config"] = defaults,
                ["bindingsCount"] = defaults.CountEffectiveBindings(),
                ["hotReload"] = true,
                ["message"] = "已重置为默认一期配置；运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。",
            });
        }
        else
        {
            _stdout.WriteLine($"已重置为默认一期配置（有效绑定 {defaults.CountEffectiveBindings()} 条）。");
            _stdout.WriteLine($"配置已原子保存：{store.ConfigPath}");
            _stdout.WriteLine("运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。");
        }

        return 0;
    }

    private static double ParseFiniteDouble(string raw, string field)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
        {
            throw new CliUsageException(
                $"配置字段 {field} 需要有限数字（小数点使用 .），实际为“{raw}”。",
                "invalid_config_value");
        }

        return value;
    }

    private static bool ParseBool(string raw, string field)
    {
        if (!bool.TryParse(raw, out var value))
        {
            throw new CliUsageException(
                $"配置字段 {field} 只接受 true 或 false，实际为“{raw}”。",
                "invalid_config_value");
        }

        return value;
    }

    private static SteamCoexistenceMode ParseCoexistenceMode(string raw)
    {
        if (!Enum.TryParse<SteamCoexistenceMode>(raw, ignoreCase: true, out var mode)
            || !Enum.IsDefined(mode)
            || int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            throw new CliUsageException(
                $"steamCoexistenceMode 只接受 OffWhileSteam、OffOnlyInGame 或 Manual，实际为“{raw}”。",
                "invalid_config_value");
        }

        return mode;
    }

    private static TrackpadHapticStrength ParseTrackpadHapticsStrength(string raw)
    {
        if (!Enum.TryParse<TrackpadHapticStrength>(raw, ignoreCase: true, out var strength)
            || !Enum.IsDefined(strength)
            || int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            throw new CliUsageException(
                $"trackpadHapticsStrength 只接受 Low、Medium 或 High，实际为“{raw}”。",
                "invalid_config_value");
        }

        return strength;
    }

    private static SteamTemplateMode ParseSteamTemplateMode(string raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (string.Equals(text, "mapped", StringComparison.OrdinalIgnoreCase))
        {
            return SteamTemplateMode.Mapped;
        }

        if (string.Equals(text, "blank", StringComparison.OrdinalIgnoreCase))
        {
            return SteamTemplateMode.BlankPassthrough;
        }

        throw new CliUsageException(
            $"sync-steam --mode 只接受 mapped 或 blank，实际为“{raw}”。",
            "invalid_config_value");
    }

    private static string FormatScalar(object? value)
    {
        return value switch
        {
            null => string.Empty,
            bool boolean => boolean ? "true" : "false",
            double number => number.ToString("G17", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }

    private void WriteConfigSummary(AppConfig config, string configPath)
    {
        _stdout.WriteLine($"配置路径：{configPath}");
        _stdout.WriteLine($"配置版本（schemaVersion）：{config.SchemaVersion}");
        _stdout.WriteLine($"开机自启标记（autoStart）：{FormatScalar(config.AutoStart)}");
        _stdout.WriteLine($"Steam 共存模式（steamCoexistenceMode）：{config.SteamCoexistenceMode}");
        _stdout.WriteLine($"鼠标灵敏度（mouseSensitivity）：{FormatScalar(config.MouseSensitivity)}");
        _stdout.WriteLine($"鼠标死区（mouseDeadzone）：{FormatScalar(config.MouseDeadzone)}");
        _stdout.WriteLine($"滚轮灵敏度（scrollSensitivity）：{FormatScalar(config.ScrollSensitivity)}");
        _stdout.WriteLine($"反转垂直滚动（invertVerticalScroll）：{FormatScalar(config.InvertVerticalScroll)}");
        _stdout.WriteLine($"反转水平滚动（invertHorizontalScroll）：{FormatScalar(config.InvertHorizontalScroll)}");
        _stdout.WriteLine($"触控板震动反馈（trackpadHapticsEnabled）：{FormatScalar(config.TrackpadHapticsEnabled)}");
        _stdout.WriteLine($"触控板震动强度（trackpadHapticsStrength）：{config.TrackpadHapticsStrength}");
        var audioHaptics = config.AudioHaptics ?? new AudioHapticsConfig();
        _stdout.WriteLine($"音频转震动路径（audioHaptics.executablePath）：{(string.IsNullOrEmpty(audioHaptics.ExecutablePath) ? "（未配置）" : audioHaptics.ExecutablePath)}");
        _stdout.WriteLine($"音频转震动禁止 Lizard 兜底（audioHaptics.disableLizardRescue）：{FormatScalar(audioHaptics.DisableLizardRescue)}");
        var leftLayer = config.LeftTriggerHold ?? new TriggerHoldLayerConfig();
        _stdout.WriteLine($"LT 组合键层（leftTriggerHold.enabled）：{FormatScalar(leftLayer.Enabled)}（有效绑定 {config.CountEffectiveLeftTriggerBindings()} 条）");
        _stdout.WriteLine($"有效绑定数：{config.CountEffectiveBindings()} / 总条目 {config.Bindings.Count}");

        _stdout.WriteLine("绑定：");
        if (config.Bindings.Count == 0)
        {
            _stdout.WriteLine("  （无）");
        }
        else
        {
            foreach (var pair in config.Bindings)
            {
                var label = pair.Key;
                if (ControllerButtonCatalog.TryParseName(pair.Key, out var parsedButton))
                {
                    label = $"{pair.Key}（{ControllerButtonCatalog.GetFriendlyName(parsedButton)}）";
                }

                _stdout.WriteLine($"  {label} -> {pair.Value}");
            }
        }

        _stdout.WriteLine("LT 组合键层绑定：");
        if (leftLayer.Bindings.Count == 0)
        {
            _stdout.WriteLine("  （无）");
            return;
        }

        foreach (var pair in leftLayer.Bindings)
        {
            var label = pair.Key;
            if (ControllerButtonCatalog.TryParseName(pair.Key, out var parsedButton))
            {
                label = $"{pair.Key}（{ControllerButtonCatalog.GetFriendlyName(parsedButton)}）";
            }

            _stdout.WriteLine($"  LT + {label} -> {pair.Value}");
        }
    }

    // ------------------------------------------------------------------
    // schema
    // ------------------------------------------------------------------

    private int RunSchema(IReadOnlyList<string> args)
    {
        RejectExtraArguments(args, "schema");
        if (_json)
        {
            WriteJson(BuildSchemaJson());
        }
        else
        {
            _stdout.Write(BuildSchemaHuman());
        }

        return 0;
    }

    private static Dictionary<string, object?> BuildSchemaJson()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in ControllerButtonAliases)
        {
            aliases[pair.Alias] = pair.Canonical;
        }

        var buttonDetails = new List<Dictionary<string, object?>>();
        foreach (var button in ControllerButtonCatalog.All)
        {
            var canonical = ControllerButtonCatalog.GetCanonicalName(button);
            buttonDetails.Add(new Dictionary<string, object?>
            {
                ["name"] = canonical,
                ["friendlyName"] = ControllerButtonCatalog.GetFriendlyName(button),
                ["aliases"] = ControllerButtonAliases.Where(pair => pair.Canonical == canonical).Select(pair => pair.Alias).ToArray(),
            });
        }

        var fields = new List<Dictionary<string, object?>>();
        foreach (var field in ConfigFields)
        {
            fields.Add(new Dictionary<string, object?>
            {
                ["name"] = field.Name,
                ["type"] = field.Type,
                ["description"] = field.Description,
                ["defaultValue"] = field.DefaultValue,
                ["constraint"] = field.Constraint,
                ["allowedValues"] = field.AllowedValues,
                ["exampleCommand"] = field.ExampleCommand,
            });
        }

        var commands = new List<Dictionary<string, object?>>();
        foreach (var command in CommandInfos)
        {
            commands.Add(new Dictionary<string, object?>
            {
                ["name"] = command.Name,
                ["usage"] = command.Usage,
                ["description"] = command.Description,
                ["requiresAdmin"] = command.RequiresAdmin,
            });
        }

        return new Dictionary<string, object?>
        {
            ["tool"] = "DeskMouse.Cli",
            ["version"] = "1.4.0",
            ["description"] = "Steam Controller 桌面鼠标命令行伴随工具（中权限、无需管理员权限的配置/状态/同步/探测命令）。",
            ["usage"] = "DeskMouse.Cli.exe <命令> [参数...] [--json] [--config <path>]",
            ["globalOptions"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = "--json",
                    ["description"] = "只向 stdout 输出干净的 UTF-8 JSON（camelCase、中文不转义）；失败时 stdout 也是 { ok:false, error, errorCode } 的 JSON，stderr 另附中文原因。",
                },
                new Dictionary<string, object?>
                {
                    ["name"] = "--config <path>",
                    ["description"] = "覆盖 config.json 路径（默认 %LOCALAPPDATA%\\SteamControllerDesk\\config.json）；指定后 status 使用同目录的 runtime-status.json，方便隔离测试。",
                },
                new Dictionary<string, object?>
                {
                    ["name"] = "--help / -h",
                    ["description"] = "显示中文帮助；help <命令> 可查看单条命令。",
                },
            },
            ["commands"] = commands,
            ["configFieldNames"] = ConfigFieldNames,
            ["configFields"] = fields,
            ["readOnlyConfigFields"] = new[] { "schemaVersion", "bindings" },
            ["bindingsHint"] = "bindings 与 leftTriggerHold.bindings 请勿用 config set 修改；请用 config bind <button> <action> [--layer base|leftTrigger]（leftTrigger 层设为 None 会移除条目以回落基础层）。",
            ["configBindLayers"] = new[] { "base", "leftTrigger" },
            ["controllerButtons"] = AcceptedControllerButtonNames,
            ["validControllerButtonNames"] = ConfigStore.ValidControllerButtonNames.ToArray(),
            ["controllerButtonAliases"] = aliases,
            ["controllerButtonDetails"] = buttonDetails,
            ["validKeyNames"] = ConfigStore.ValidKeyNames.ToArray(),
            ["validMouseButtonNames"] = ConfigStore.ValidMouseButtonNames.ToArray(),
            ["validActionNames"] = ConfigStore.ValidActionNames.ToArray(),
            ["actionBindingFormat"] = "<ActionKind>: <value>，例如 MouseButton: Left、Key: RightControl、SystemAction: ToggleTouchKeyboard、None。种类与键名忽略大小写，键名支持别名（rctrl→RightControl、enter→Return、esc→Escape、back→Backspace）。",
            ["actionBindingExamples"] = new[] { "MouseButton: Left", "MouseButton: Right", "MouseButton: Middle", "Key: RightControl", "Key: Backspace", "SystemAction: ToggleTouchKeyboard", "None" },
            ["validSystemActionNames"] = new[] { nameof(SystemActionType.ToggleTouchKeyboard) },
            ["steamSyncSlots"] = ConfigSyncAdapter.SupportedSlots
                .Select(slot => new Dictionary<string, object?> { ["slot"] = slot.Slot, ["button"] = slot.Button })
                .ToArray(),
            ["steamSyncTarget"] = "<Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf",
            ["steamSyncBlankTarget"] = "<Steam>\\controller_base\\templates\\controller_triton_desk_mouse_blank.vdf",
            ["steamSyncModes"] = new[] { "mapped", "blank" },
            ["examples"] = ExampleCommands,
            ["exitCodes"] = new Dictionary<string, string>
            {
                ["0"] = "成功",
                ["1"] = "运行失败（含权限不足、Steam 目录不可用、SDL3 加载失败等）",
                ["2"] = "参数错误、未知命令/字段或配置校验失败",
            },
            ["errorJsonShape"] = new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "中文错误原因",
                ["errorCode"] = "invalid_config_value",
            },
            ["notes"] = new[]
            {
                "所有修改 config.json 的命令都经 ConfigStore 原子保存；运行中的 DeskMouse.exe 会通过 ConfigWatcher 自动热重载，无需重启。",
                "v1.4.0 默认启用 leftTriggerHold（LT+B=Backspace、LT+A=Space），可通过 config set leftTriggerHold.enabled 与 config bind --layer leftTrigger 管理。",
                "sync-steam 默认 dry-run 只读；只有显式 --apply 才会写入 Steam 目录。",
                "sync-steam 把 DeskMouse 的 10 个按钮槽位映射为 R1/L1/A/B/X/Y/DPad*；None 或 Steam 不支持的动作会产生 warning 并回退默认动作，不会崩溃。",
                "sync-steam --mode blank 克隆真实 desktop_neptune.vdf，把全部 group 设为 disabled 并删除 inputs/settings/gameactions，生成配 OffOnlyInGame 的全清零布局；找不到真实基线会直接报错。",
                "右触摸板按压 RightTrackpadClick（默认鼠标左键）、手动绑定的 LeftTrackpadClick 与 View（默认 SystemAction: ToggleTouchKeyboard）由 DeskMouse 自己注入，不属于 Steam 10 槽位，适配时安静忽略。",
                "autostart on/off 需要管理员权限；xml 与 status 不需要。",
                "probe 默认采样 2 秒、上限 30 秒，结束时总会 Release() + Dispose()。",
            },
            ["defaultConfig"] = DefaultConfig.Create(),
        };
    }

    private static string BuildSchemaHuman()
    {
        var builder = new StringBuilder();
        builder.AppendLine("DeskMouse.Cli 自描述（schema） — Steam Controller 桌面鼠标命令行伴随工具");
        builder.AppendLine("用法：DeskMouse.Cli.exe <命令> [参数...] [--json] [--config <path>]");
        builder.AppendLine();
        builder.AppendLine("全局选项：");
        builder.AppendLine("  --json              仅向 stdout 输出干净的 UTF-8 JSON（失败时也是 JSON）");
        builder.AppendLine("  --config <path>     覆盖 config.json（并让 status 读取同目录 runtime-status.json）");
        builder.AppendLine("  --help / -h         中文帮助");
        builder.AppendLine();
        builder.AppendLine("合法配置字段（config set）：");
        foreach (var field in ConfigFields)
        {
            var allowed = field.AllowedValues is null ? string.Empty : $"；允许值：{string.Join(" / ", field.AllowedValues)}";
            builder.AppendLine($"  {field.Name}（{field.Type}，默认 {FormatScalar(field.DefaultValue)}）：{field.Description} {field.Constraint}{allowed}");
        }

        builder.AppendLine("  只读字段（不可 config set）：schemaVersion、bindings（请用 config bind）");
        builder.AppendLine();
        builder.AppendLine("合法手柄按钮（规范名 + 别名，config bind 忽略大小写）：");
        builder.AppendLine("  " + string.Join("、", ConfigStore.ValidControllerButtonNames));
        builder.AppendLine("  别名：" + string.Join("、", ControllerButtonAliases.Select(pair => $"{pair.Alias}→{pair.Canonical}")));
        builder.AppendLine();
        builder.AppendLine("合法键盘规范键名（" + ConfigStore.ValidKeyNames.Count + " 个）：");
        builder.AppendLine("  " + string.Join(", ", ConfigStore.ValidKeyNames));
        builder.AppendLine("  键名别名示例：rctrl→RightControl、lctrl→LeftControl、enter→Return、esc→Escape、back→Backspace、del→Delete");
        builder.AppendLine();
        builder.AppendLine("合法鼠标按键名：" + string.Join("、", ConfigStore.ValidMouseButtonNames));
        builder.AppendLine("合法动作种类：" + string.Join("、", ConfigStore.ValidActionNames));
        builder.AppendLine("动作绑定格式：" + "\"MouseButton: Left\" | \"Key: RightControl\" | \"Key: Backspace\" | \"None\"");
        builder.AppendLine();
        builder.AppendLine("Steam 同步槽位（DeskMouse 规范按钮 → Steam 模板逻辑输入）：");
        builder.AppendLine("  " + string.Join("、", ConfigSyncAdapter.SupportedSlots.Select(slot => $"{slot.Button}→{slot.Slot}")));
        builder.AppendLine("  Steam 模板目标：<Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf");
        builder.AppendLine();
        builder.AppendLine("命令：");
        foreach (var command in CommandInfos)
        {
            builder.AppendLine($"  {command.Usage}");
            builder.AppendLine($"      {command.Description}");
        }

        builder.AppendLine();
        builder.AppendLine("示例命令：");
        foreach (var example in ExampleCommands)
        {
            builder.AppendLine("  " + example);
        }

        builder.AppendLine();
        builder.AppendLine("退出码：0 成功；1 运行失败（含权限不足）；2 参数或校验错误。");
        builder.AppendLine("提示：所有修改 config.json 的命令都会原子保存并自动触发 DeskMouse.exe 的 ConfigWatcher 热重载。");
        return builder.ToString();
    }

    // ------------------------------------------------------------------
    // sync-steam
    // ------------------------------------------------------------------

    private int RunSyncSteam(IReadOnlyList<string> rest, GlobalOptions options)
    {
        var dryRunFlag = false;
        var applyFlag = false;
        var inspect = false;
        var templateMode = SteamTemplateMode.Mapped;
        string? steamDir = null;

        for (var i = 0; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (IsOption(arg, "--dry-run"))
            {
                dryRunFlag = true;
            }
            else if (IsOption(arg, "--apply"))
            {
                applyFlag = true;
            }
            else if (IsOption(arg, "--inspect"))
            {
                inspect = true;
            }
            else if (IsOption(arg, "--mode"))
            {
                if (i + 1 >= rest.Count)
                {
                    throw new CliUsageException("--mode 需要一个值：mapped 或 blank。", "missing_option_value");
                }

                templateMode = ParseSteamTemplateMode(rest[++i]);
            }
            else if (arg.StartsWith("--mode=", StringComparison.OrdinalIgnoreCase))
            {
                templateMode = ParseSteamTemplateMode(arg["--mode=".Length..]);
            }
            else if (IsOption(arg, "--steam-dir"))
            {
                if (i + 1 >= rest.Count)
                {
                    throw new CliUsageException("--steam-dir 需要一个 Steam 安装目录路径。", "missing_option_value");
                }

                steamDir = rest[++i];
                if (string.IsNullOrWhiteSpace(steamDir))
                {
                    throw new CliUsageException("--steam-dir 的路径不能为空。", "invalid_option_value");
                }
            }
            else if (arg.StartsWith("--steam-dir=", StringComparison.OrdinalIgnoreCase))
            {
                steamDir = arg["--steam-dir=".Length..];
                if (string.IsNullOrWhiteSpace(steamDir))
                {
                    throw new CliUsageException("--steam-dir 的路径不能为空。", "invalid_option_value");
                }
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                throw new CliUsageException(
                    $"未知的 sync-steam 选项“{arg}”。可用：--dry-run、--apply、--inspect、--steam-dir <path>、--mode mapped|blank、--json。",
                    "unknown_option");
            }
            else
            {
                throw new CliUsageException($"sync-steam 不接受多余参数“{arg}”。", "invalid_arguments");
            }
        }

        if (dryRunFlag && applyFlag)
        {
            throw new CliUsageException("--dry-run 与 --apply 不能同时使用。", "conflicting_options");
        }

        // 单独 --inspect = 只读巡检；与 --dry-run/--apply 同时出现或在没有任何同步开关时 = 执行同步预览/写入。
        var syncRequested = applyFlag || dryRunFlag || !inspect;

        if (!syncRequested)
        {
            SteamDesktopLayoutReport report;
            try
            {
                report = SteamVdfSyncService.InspectCurrentDesktopLayouts(steamDir);
            }
            catch (Exception ex)
            {
                throw new CliOperationException("读取 Steam 当前桌面布局失败：" + ex.Message, "steam_inspect_failed", 1);
            }

            if (_json)
            {
                WriteJson(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["command"] = "sync-steam",
                    ["mode"] = "inspect",
                    ["readOnly"] = true,
                    ["steamDir"] = report.SteamDirectory,
                    ["steamDirectory"] = report.SteamDirectory,
                    ["steamDirectoryExists"] = report.SteamDirectoryExists,
                    ["warnings"] = report.Warnings,
                    ["inspection"] = report,
                });
            }
            else
            {
                WriteInspectionReport(report);
            }

            return 0;
        }

        var dryRun = !applyFlag;
        var store = new ConfigStore(options.ConfigPath);
        AppConfig effectiveConfig;
        if (dryRun || !File.Exists(store.ConfigPath))
        {
            // dry-run 或尚未生成 config.json 时保持纯只读，避免在未初始化目录或受限环境下写盘失败。
            effectiveConfig = LoadConfigForStatus(store.ConfigPath, out _, out var valid, out var loadError);
            if (!valid && !string.IsNullOrWhiteSpace(loadError))
            {
                _stderr.WriteLine($"警告：当前配置文件校验未通过，同步预览回退默认一期配置。原因：{loadError}");
            }
        }
        else
        {
            var load = store.LoadWithResult();
            if (load.RecoveredFromCorruptFile)
            {
                _stderr.WriteLine(
                    $"警告：原配置文件损坏，已备份到 {load.BackupPath ?? "（未知路径）"}，并回退默认一期配置。原因：{load.Error}");
            }

            effectiveConfig = load.Config;
        }

        var adaptation = ConfigSyncAdapter.Adapt(effectiveConfig);
        SteamSyncResult result;
        try
        {
            result = SteamVdfSyncService.SyncTemplateToSteam(
                adaptation.Profile, dryRun, steamDir, null, templateMode);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new CliOperationException(ex.Message, "steam_dir_not_found", 1);
        }
        catch (InvalidOperationException ex)
        {
            throw new CliOperationException(ex.Message, "steam_sync_failed", 1);
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException(ex.Message, "steam_sync_failed", 1);
        }
        catch (IOException ex)
        {
            throw new CliOperationException("写入或读取 Steam 模板失败：" + ex.Message, "steam_sync_io_failed", 1);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new CliOperationException("访问 Steam 模板目录被拒绝：" + ex.Message, "steam_sync_access_denied", 1);
        }

        SteamDesktopLayoutReport? inspection = null;
        if (inspect)
        {
            inspection = SteamVdfSyncService.InspectCurrentDesktopLayouts(steamDir);
        }

        var resolvedSteamDir = ResolveSteamRootFromTarget(result.TargetPath);
        var warnings = (templateMode == SteamTemplateMode.BlankPassthrough
                ? Enumerable.Empty<string>()
                : adaptation.Warnings)
            .Concat(result.Warnings)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var mode = inspect
            ? (applyFlag ? "inspect+apply" : "inspect+dry-run")
            : (applyFlag ? "apply" : "dry-run");

        if (_json)
        {
            var payload = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "sync-steam",
                ["mode"] = mode,
                ["dryRun"] = result.DryRun,
                ["written"] = result.Written,
                ["verified"] = result.Verified,
                ["templateMode"] = result.TemplateMode.ToString(),
                ["steamDir"] = resolvedSteamDir,
                ["steamDirectory"] = resolvedSteamDir,
                ["targetPath"] = result.TargetPath,
                ["baselineSource"] = result.BaselineSource,
                ["diffSummary"] = result.DiffSummary,
                ["generatedVdf"] = result.GeneratedVdf,
                ["appliedBindings"] = result.AppliedBindings,
                ["appliedTrackpadModes"] = result.AppliedTrackpadModes,
                ["warnings"] = warnings,
                ["nextStepGuide"] = result.NextStepGuide,
                ["profile"] = adaptation.Profile,
                ["mapping"] = adaptation.Slots,
                ["mappedBindingCount"] = adaptation.MappedCount,
                ["configPath"] = store.ConfigPath,
            };
            if (inspection is not null)
            {
                payload["inspection"] = inspection;
            }

            WriteJson(payload);
        }
        else
        {
            WriteSyncHuman(result, adaptation, warnings, resolvedSteamDir, inspection);
        }

        return 0;
    }

    private static string ResolveSteamRootFromTarget(string targetPath)
    {
        var templatesDir = Path.GetDirectoryName(targetPath) ?? string.Empty;
        var controllerBaseDir = Path.GetDirectoryName(templatesDir) ?? string.Empty;
        var root = Path.GetDirectoryName(controllerBaseDir);
        return string.IsNullOrEmpty(root) ? controllerBaseDir : root;
    }

    private void WriteSyncHuman(
        SteamSyncResult result,
        ConfigSyncAdaptation adaptation,
        IReadOnlyList<string> warnings,
        string steamDir,
        SteamDesktopLayoutReport? inspection)
    {
        _stdout.WriteLine(result.DryRun
            ? "sync-steam：dry-run 预览（未写入任何文件）"
            : "sync-steam：已写入并校验 Steam 桌面模板");
        _stdout.WriteLine($"Steam 目录：{steamDir}");
        _stdout.WriteLine($"目标文件：{result.TargetPath}");
        _stdout.WriteLine($"基线来源：{result.BaselineSource}");
        _stdout.WriteLine("模板模式：" + (result.TemplateMode == SteamTemplateMode.BlankPassthrough
            ? "blank（全清零透传，配仅游戏时礼让）"
            : "mapped（同步布局，配开 Steam 即礼让）"));
        _stdout.WriteLine($"是否写入：{(result.Written ? "是" : "否")}；是否通过校验：{(result.Verified ? "是" : "否")}");
        _stdout.WriteLine($"槽位映射：{adaptation.MappedCount}/{adaptation.Slots.Count} 个槽位直接来自当前配置");
        if (warnings.Count > 0)
        {
            _stdout.WriteLine("警告：");
            foreach (var warning in warnings)
            {
                _stdout.WriteLine($"  - {warning}");
            }
        }

        _stdout.WriteLine("差异摘要：");
        _stdout.WriteLine(result.DiffSummary);
        _stdout.WriteLine("Steam 内后续步骤：");
        foreach (var step in result.NextStepGuide)
        {
            _stdout.WriteLine("  " + step);
        }

        if (inspection is not null)
        {
            _stdout.WriteLine();
            WriteInspectionReport(inspection);
        }

        if (result.DryRun)
        {
            _stdout.WriteLine("提示：dry-run 为安全默认，只读不落盘；确认无误后加 --apply 才会真正写入 Steam 模板目录。");
        }
    }

    private void WriteInspectionReport(SteamDesktopLayoutReport report)
    {
        _stdout.WriteLine("Steam 桌面布局只读巡检报告（未写入任何文件）");
        _stdout.WriteLine("==============================================");
        _stdout.WriteLine($"Steam 目录：{report.SteamDirectory ?? "（未确定）"}（{(report.SteamDirectoryExists ? "存在" : "不存在")}）");
        _stdout.WriteLine($"账号目录：{(report.AccountIds.Count == 0 ? "（无）" : string.Join("、", report.AccountIds))}");
        _stdout.WriteLine(
            $"当前账号：{(report.CurrentAccountId ?? "（无法确定）")}" +
            (string.IsNullOrWhiteSpace(report.CurrentAccountName) ? string.Empty : $"（{report.CurrentAccountName}）"));
        _stdout.WriteLine(
            $"configset_controller_triton.vdf：{(report.TritonConfigSetPresent ? "存在" : "不存在")}" +
            $"；条目数 {report.TritonConfigSetEntryCount}；含 413080 条目：{(report.TritonConfigSetHas413080Entry ? "是" : "否")}");
        _stdout.WriteLine($"生效桌面布局：{report.EffectiveLayoutPath ?? "（无）"}");
        _stdout.WriteLine($"实际 controller_type：{report.ActualControllerType ?? "（缺失）"}；是否 controller_triton：{(report.EffectiveLayoutIsTriton ? "是" : "否")}");

        if (report.KeySummaries.Count > 0)
        {
            _stdout.WriteLine("Default 预设键位摘要：");
            foreach (var summary in report.KeySummaries)
            {
                _stdout.WriteLine(
                    $"  {summary.Input}（{summary.VdfInput}）：{summary.BindingText}" +
                    (summary.CanonicalAction is null ? "（无法映射）" : $" → {summary.CanonicalAction}"));
            }
        }

        if (report.UnsupportedItems.Count > 0)
        {
            _stdout.WriteLine("不支持项：");
            foreach (var item in report.UnsupportedItems)
            {
                _stdout.WriteLine("  - " + item);
            }
        }

        if (report.Warnings.Count > 0)
        {
            _stdout.WriteLine("警告：");
            foreach (var warning in report.Warnings)
            {
                _stdout.WriteLine("  - " + warning);
            }
        }
    }

    // ------------------------------------------------------------------
    // autostart
    // ------------------------------------------------------------------

    private int RunAutoStart(IReadOnlyList<string> rest, GlobalOptions options)
    {
        if (rest.Count == 0)
        {
            throw new CliUsageException(
                "autostart 需要子命令：status、xml、on、off。运行 DeskMouse.Cli.exe help autostart 查看用法。",
                "missing_subcommand");
        }

        var subcommand = rest[0].ToLowerInvariant();
        var arguments = rest.Skip(1).ToList();

        if (subcommand == "help")
        {
            _stdout.Write(BuildAutoStartHelp());
            return 0;
        }

        if (subcommand is not ("status" or "xml" or "on" or "off"))
        {
            throw new CliUsageException(
                $"未知的 autostart 子命令“{rest[0]}”。合法子命令：status、xml、on、off。",
                "unknown_command");
        }

        var exePath = ParseExeOption(arguments);

        if (subcommand == "status")
        {
            bool enabled;
            try
            {
                enabled = _deps.IsAutoStartEnabled(exePath);
            }
            catch (Exception ex)
            {
                throw new CliOperationException("查询计划任务自启状态失败：" + ex.Message, "autostart_query_failed", 1);
            }

            if (_json)
            {
                WriteJson(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["command"] = "autostart status",
                    ["enabled"] = enabled,
                    ["taskName"] = ScheduledTaskAutoStart.DefaultTaskName,
                    ["exePath"] = exePath,
                });
            }
            else
            {
                _stdout.WriteLine($"计划任务：{ScheduledTaskAutoStart.DefaultTaskName}");
                _stdout.WriteLine($"是否启用：{(enabled ? "已启用" : "未启用")}");
                _stdout.WriteLine($"主程序路径：{exePath}");
            }

            return 0;
        }

        if (subcommand == "xml")
        {
            string xml;
            try
            {
                xml = _deps.BuildAutoStartXml(exePath);
            }
            catch (Exception ex)
            {
                throw new CliOperationException("生成计划任务 XML 失败：" + ex.Message, "autostart_xml_failed", 1);
            }

            if (_json)
            {
                WriteJson(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["command"] = "autostart xml",
                    ["taskName"] = ScheduledTaskAutoStart.DefaultTaskName,
                    ["exePath"] = exePath,
                    ["xml"] = xml,
                });
            }
            else
            {
                _stdout.Write(xml);
                if (!xml.EndsWith('\n'))
                {
                    _stdout.WriteLine();
                }
            }

            return 0;
        }

        return ChangeAutoStart(subcommand == "on", exePath);
    }

    private int ChangeAutoStart(bool enable, string exePath)
    {
        var verb = enable ? "启用" : "关闭";

        if (!_deps.IsAdministrator)
        {
            var command = $"DeskMouse.Cli.exe autostart {(enable ? "on" : "off")} --exe \"{exePath}\"";
            throw new CliOperationException(
                $"{verb}开机自启需要管理员权限：请以管理员身份打开 PowerShell 或终端后重试（{command}）。" +
                "当前进程不是管理员，未做任何更改。",
                "permission_denied",
                1);
        }

        try
        {
            if (enable)
            {
                _deps.EnableAutoStart(exePath);
            }
            else
            {
                _deps.DisableAutoStart(exePath);
            }
        }
        catch (Exception ex)
        {
            throw new CliOperationException(
                $"{verb}开机自启失败（该操作需要管理员权限，失败时不会做任何更改）：{ex.Message}",
                "autostart_failed",
                1);
        }

        var message = enable
            ? "已注册并启用开机登录后的提权计划任务自启。"
            : "已关闭并移除开机计划任务自启（若任务本来不存在则视为成功）。";

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "autostart " + (enable ? "on" : "off"),
                ["enabled"] = enable,
                ["taskName"] = ScheduledTaskAutoStart.DefaultTaskName,
                ["exePath"] = exePath,
                ["message"] = message,
            });
        }
        else
        {
            _stdout.WriteLine(message);
            _stdout.WriteLine($"计划任务：{ScheduledTaskAutoStart.DefaultTaskName}");
            _stdout.WriteLine($"主程序路径：{exePath}");
        }

        return 0;
    }

    private string ParseExeOption(IReadOnlyList<string> args)
    {
        string? exe = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (IsOption(arg, "--exe"))
            {
                if (i + 1 >= args.Count)
                {
                    throw new CliUsageException("--exe 需要一个 DeskMouse.exe 路径参数。", "missing_option_value");
                }

                exe = args[++i];
                if (string.IsNullOrWhiteSpace(exe))
                {
                    throw new CliUsageException("--exe 的路径不能为空。", "invalid_option_value");
                }
            }
            else if (arg.StartsWith("--exe=", StringComparison.OrdinalIgnoreCase))
            {
                exe = arg["--exe=".Length..];
                if (string.IsNullOrWhiteSpace(exe))
                {
                    throw new CliUsageException("--exe 的路径不能为空。", "invalid_option_value");
                }
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                throw new CliUsageException($"未知的 autostart 选项“{arg}”。可用：--exe <path>、--json。", "unknown_option");
            }
            else
            {
                throw new CliUsageException($"autostart 不接受多余参数“{arg}”。", "invalid_arguments");
            }
        }

        string rawPath;
        if (exe is null)
        {
            try
            {
                rawPath = _deps.GetDefaultExePath();
            }
            catch (Exception ex)
            {
                throw new CliOperationException("无法确定 DeskMouse.exe 的默认路径：" + ex.Message, "exe_path_error", 1);
            }
        }
        else
        {
            rawPath = exe;
        }

        try
        {
            return Path.GetFullPath(rawPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            throw new CliUsageException($"DeskMouse.exe 路径无效：“{rawPath}”。{ex.Message}", "invalid_exe_path");
        }
    }

    // ------------------------------------------------------------------
    // audio-haptics
    // ------------------------------------------------------------------

    private int RunAudioHaptics(IReadOnlyList<string> rest, GlobalOptions options)
    {
        if (rest.Count == 0)
        {
            throw new CliUsageException(
                "audio-haptics 需要子命令：status、start、stop。运行 DeskMouse.Cli.exe help audio-haptics 查看用法。",
                "missing_subcommand");
        }

        var subcommand = rest[0].ToLowerInvariant();
        var arguments = rest.Skip(1).ToList();

        if (subcommand == "help")
        {
            _stdout.Write(BuildAudioHapticsHelp());
            return 0;
        }

        if (subcommand is not ("status" or "start" or "stop"))
        {
            throw new CliUsageException(
                $"未知的 audio-haptics 子命令“{rest[0]}”。合法子命令：status、start、stop。",
                "unknown_command");
        }

        RejectExtraArguments(arguments, "audio-haptics " + subcommand);

        var store = new ConfigStore(options.ConfigPath);
        var config = LoadConfigForStatus(store.ConfigPath, out _, out var valid, out var loadError);
        if (!valid && !string.IsNullOrWhiteSpace(loadError))
        {
            _stderr.WriteLine($"警告：当前配置文件校验未通过，audio-haptics 将按默认配置执行。原因：{loadError}");
        }

        var audioConfig = (config.AudioHaptics ?? new AudioHapticsConfig()).Clone();
        AudioHapticsStatus status = subcommand switch
        {
            "status" => _deps.GetAudioHapticsStatus(audioConfig),
            "start" => _deps.StartAudioHaptics(audioConfig),
            _ => _deps.StopAudioHaptics(audioConfig),
        };

        if (subcommand == "start" && !status.IsRunning)
        {
            var errorCode = status.FileExists ? "audio_haptics_start_failed" : "audio_haptics_not_found";
            throw new CliOperationException(status.Message, errorCode, 1);
        }

        if (subcommand == "stop" && status.IsRunning)
        {
            throw new CliOperationException(status.Message, "audio_haptics_stop_failed", 1);
        }

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "audio-haptics " + subcommand,
                ["isRunning"] = status.IsRunning,
                ["pid"] = status.Pid,
                ["executablePath"] = status.ExecutablePath,
                ["fileExists"] = status.FileExists,
                ["hasAutoInstallUsbpcapWarning"] = status.HasAutoInstallUsbpcapWarning,
                ["disableLizardRescue"] = audioConfig.DisableLizardRescue,
                ["message"] = status.Message,
                ["configPath"] = store.ConfigPath,
            });
        }
        else
        {
            var stateText = status.IsRunning
                ? (status.Pid is int pid ? $"运行中（PID {pid}）" : "运行中")
                : (status.FileExists ? "已停止" : "未找到程序");
            _stdout.WriteLine($"音频转震动状态：{stateText}");
            _stdout.WriteLine($"可执行文件路径：{(string.IsNullOrEmpty(status.ExecutablePath) ? "（未配置）" : status.ExecutablePath)}");
            _stdout.WriteLine($"文件存在：{(status.FileExists ? "是" : "否")}");
            _stdout.WriteLine($"注入 SC_LIZARD_RESCUE=0：{(audioConfig.DisableLizardRescue ? "是" : "否")}");
            if (status.HasAutoInstallUsbpcapWarning)
            {
                _stdout.WriteLine("提示：同目录存在 USBPcapSetup-*.exe；若无需原生 USB 接管建议移走，并推荐使用「SC触觉反馈纯净模式」预设。");
            }

            _stdout.WriteLine($"说明：{status.Message}");
        }

        return 0;
    }

    // ------------------------------------------------------------------
    // probe
    // ------------------------------------------------------------------

    private int RunProbe(IReadOnlyList<string> rest, GlobalOptions options)
    {
        var seconds = 2.0;

        for (var i = 0; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (IsOption(arg, "--seconds"))
            {
                if (i + 1 >= rest.Count)
                {
                    throw new CliUsageException("--seconds 需要一个秒数（默认 2，上限 30）。", "missing_option_value");
                }

                seconds = ParseProbeSeconds(rest[++i]);
            }
            else if (arg.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase))
            {
                seconds = ParseProbeSeconds(arg["--seconds=".Length..]);
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                throw new CliUsageException($"未知的 probe 选项“{arg}”。可用：--seconds <n>、--json。", "unknown_option");
            }
            else
            {
                throw new CliUsageException($"probe 不接受多余参数“{arg}”。", "invalid_arguments");
            }
        }

        var clock = _deps.TimeProvider;
        var duration = TimeSpan.FromSeconds(seconds);
        var pollCount = 0;
        var connected = false;
        var deviceName = string.Empty;
        var pressedUnion = ControllerButton.None;
        uint rawSdlButtonMaskUnion = 0;
        var lastLeft = default(TouchpadState);
        var lastRight = default(TouchpadState);
        var leftMaxPressure = 0.0;
        var rightMaxPressure = 0.0;
        string? lastError = null;

        var backend = _deps.CreateControllerBackend();
        try
        {
            // 使用可在测试中替换的 GetUtcNow 计算采样时长（TimeProvider.GetElapsedTime 在 .NET 8 中不可重写）。
            var started = clock.GetUtcNow();

            while (true)
            {
                var state = backend.Poll();
                pollCount++;

                if (state.Connected)
                {
                    connected = true;
                    if (!string.IsNullOrWhiteSpace(state.DeviceName))
                    {
                        deviceName = state.DeviceName;
                    }

                    pressedUnion |= state.Buttons;
                    rawSdlButtonMaskUnion |= state.RawSdlButtonMask;
                    lastLeft = state.LeftTouchpad;
                    lastRight = state.RightTouchpad;
                    if (state.LeftTouchpad.Pressure > leftMaxPressure)
                    {
                        leftMaxPressure = state.LeftTouchpad.Pressure;
                    }

                    if (state.RightTouchpad.Pressure > rightMaxPressure)
                    {
                        rightMaxPressure = state.RightTouchpad.Pressure;
                    }
                }

                var elapsed = clock.GetUtcNow() - started;
                if (elapsed >= duration)
                {
                    break;
                }

                var remaining = duration - elapsed;
                var wait = remaining < ProbeInterval ? remaining : ProbeInterval;
                _deps.Sleep(wait);

                var after = clock.GetUtcNow() - started;
                if (after <= elapsed)
                {
                    // 时钟未推进（例如测试时钟没有随 Sleep 前进）时避免死循环。
                    break;
                }
            }

            lastError = backend.LastError;
        }
        finally
        {
            try
            {
                backend.Release();
            }
            finally
            {
                backend.Dispose();
            }
        }

        var buttons = new List<string>();
        foreach (var button in ControllerButtonCatalog.All)
        {
            if ((pressedUnion & button) != 0)
            {
                buttons.Add(ControllerButtonCatalog.GetCanonicalName(button));
            }
        }

        var rawSdlButtons = new List<int>();
        for (var i = 0; i < ControllerState.RawSdlButtonCount; i++)
        {
            if ((rawSdlButtonMaskUnion & (1u << i)) != 0)
            {
                rawSdlButtons.Add(i);
            }
        }

        var ok = string.IsNullOrWhiteSpace(lastError);

        if (_json)
        {
            var payload = new Dictionary<string, object?>
            {
                ["ok"] = ok,
                ["command"] = "probe",
                ["seconds"] = seconds,
                ["pollCount"] = pollCount,
                ["connected"] = connected,
                ["deviceName"] = deviceName,
                ["buttons"] = buttons,
                ["rawSdlButtons"] = rawSdlButtons,
                ["leftTouchpad"] = TouchpadPayload(lastLeft),
                ["rightTouchpad"] = TouchpadPayload(lastRight),
                ["leftTouchpadMaxPressure"] = leftMaxPressure,
                ["rightTouchpadMaxPressure"] = rightMaxPressure,
                ["lastError"] = lastError,
            };
            if (!ok)
            {
                payload["error"] = lastError;
                payload["errorCode"] = "probe_failed";
            }

            WriteJson(payload);
        }
        else
        {
            _stdout.WriteLine(
                $"手柄探测结果（采样 {seconds.ToString("0.###", CultureInfo.InvariantCulture)} 秒，共轮询 {pollCount} 次）");
            _stdout.WriteLine($"是否识别到手柄：{(connected ? "是" : "否")}");
            _stdout.WriteLine($"设备名称：{(deviceName.Length > 0 ? deviceName : "（无）")}");
            _stdout.WriteLine($"检测到的按下按钮：{(buttons.Count > 0 ? string.Join("、", buttons) : "（无）")}");
            _stdout.WriteLine($"检测到的原始 SDL_GamepadButton 编号（0..25）：{(rawSdlButtons.Count > 0 ? string.Join("、", rawSdlButtons) : "（无）")}");
            _stdout.WriteLine(FormatTouchpad("左触控板", lastLeft));
            _stdout.WriteLine($"左触控板最大 pressure：{leftMaxPressure.ToString("0.###", CultureInfo.InvariantCulture)}");
            _stdout.WriteLine(FormatTouchpad("右触控板", lastRight));
            _stdout.WriteLine($"右触控板最大 pressure：{rightMaxPressure.ToString("0.###", CultureInfo.InvariantCulture)}");
            if (!ok)
            {
                _stdout.WriteLine($"最后错误：{lastError}");
            }
        }

        if (!ok)
        {
            _stderr.WriteLine("错误：" + lastError);
            return 1;
        }

        return 0;
    }

    private static double ParseProbeSeconds(string raw)
    {
        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds))
        {
            throw new CliUsageException("--seconds 需要一个数字（秒），例如 --seconds 2。", "invalid_seconds");
        }

        if (seconds <= 0)
        {
            throw new CliUsageException("--seconds 必须大于 0。", "invalid_seconds");
        }

        if (seconds > 30)
        {
            throw new CliUsageException("--seconds 上限为 30 秒。", "invalid_seconds");
        }

        return seconds;
    }

    private static Dictionary<string, object?> TouchpadPayload(TouchpadState touchpad)
    {
        return new Dictionary<string, object?>
        {
            ["down"] = touchpad.Down,
            ["x"] = touchpad.X,
            ["y"] = touchpad.Y,
            ["pressure"] = touchpad.Pressure,
        };
    }

    private static string FormatTouchpad(string label, TouchpadState touchpad)
    {
        if (!touchpad.Down)
        {
            return label + "：未触摸";
        }

        return label + "：按下 x=" + touchpad.X.ToString("0.####", CultureInfo.InvariantCulture) +
               " y=" + touchpad.Y.ToString("0.####", CultureInfo.InvariantCulture) +
               " pressure=" + touchpad.Pressure.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------
    // 帮助
    // ------------------------------------------------------------------

    private static string BuildHelp(IReadOnlyList<string> topics)
    {
        if (topics.Count == 0)
        {
            return BuildGeneralHelp();
        }

        var first = topics[0].ToLowerInvariant();

        if (first == "help")
        {
            return BuildGeneralHelp();
        }

        if (topics.Count >= 2)
        {
            var candidateName = first + " " + topics[1].ToLowerInvariant();
            var matched = CommandInfos.FirstOrDefault(info => info.Name.Equals(candidateName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return BuildCommandHelp(matched);
            }
        }

        if (first == "config")
        {
            return BuildConfigHelp();
        }

        if (first == "autostart")
        {
            return BuildAutoStartHelp();
        }

        if (first == "audio-haptics")
        {
            return BuildAudioHapticsHelp();
        }

        var single = CommandInfos.FirstOrDefault(info => info.Name.Equals(topics[0], StringComparison.OrdinalIgnoreCase));
        if (single is not null)
        {
            return BuildCommandHelp(single);
        }

        return BuildGeneralHelp() + Environment.NewLine + $"未知帮助主题：{string.Join(" ", topics)}";
    }

    private static string BuildGeneralHelp()
    {
        var builder = new StringBuilder();
        builder.AppendLine("DeskMouse.Cli — Steam Controller 桌面鼠标命令行伴随工具（中权限，运行本身无需管理员权限）");
        builder.AppendLine();
        builder.AppendLine("用法：");
        builder.AppendLine("  DeskMouse.Cli.exe <命令> [参数...] [--json] [--config <path>]");
        builder.AppendLine();
        builder.AppendLine("全局选项（可放在命令任意位置）：");
        builder.AppendLine("  --json                 只向 stdout 输出干净的 UTF-8 JSON；出错时 stdout 也是 ok=false 的 JSON，stderr 另附中文原因");
        builder.AppendLine("  --config <path>        覆盖 config.json 路径（默认 %LOCALAPPDATA%\\SteamControllerDesk\\config.json）");
        builder.AppendLine("                         指定后 status 读取同目录的 runtime-status.json，便于隔离测试");
        builder.AppendLine("  -h, --help             显示中文帮助（help <命令> 查看单条命令）");
        builder.AppendLine();
        builder.AppendLine("退出码：0 成功；1 运行失败（含权限不足）；2 参数错误或配置校验失败。");
        builder.AppendLine();
        builder.AppendLine("命令：");
        foreach (var command in CommandInfos)
        {
            builder.AppendLine("  " + command.Usage);
            builder.AppendLine("      " + command.Description + (command.RequiresAdmin ? "（需要管理员权限）" : string.Empty));
        }

        builder.AppendLine();
        builder.AppendLine("config set 合法字段：");
        builder.AppendLine("  " + string.Join(" | ", ConfigFieldNames));
        builder.AppendLine("config bind 示例：R1→RightShoulder、L1→LeftShoulder、X→West、A→South、L4→L4；");
        builder.AppendLine("  动作示例：\"MouseButton: Left\"、\"Key: RightControl\"、\"Key: Backspace\"、\"SystemAction: ToggleTouchKeyboard\"、\"None\"（Key: rctrl 会规范化为 Key: RightControl）。");
        builder.AppendLine();
        builder.AppendLine("安全默认：");
        builder.AppendLine("  sync-steam 默认执行 dry-run，只预览不写盘；只有显式 --apply 才会写入 <Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf。");
        builder.AppendLine("  sync-steam --mode blank 生成 controller_triton_desk_mouse_blank.vdf（全清零透传布局，配 OffOnlyInGame 使用）。");
        builder.AppendLine("  config.json 的修改由 ConfigStore 原子保存，并自动触发运行中 DeskMouse.exe 的 ConfigWatcher 热重载（无需重启）。");
        builder.AppendLine("  autostart on/off 需要管理员权限；其他命令均以调用者权限运行（asInvoker，零 UAC）。");
        builder.AppendLine();
        builder.AppendLine("示例：");
        foreach (var example in ExampleCommands)
        {
            builder.AppendLine("  " + example);
        }

        builder.AppendLine();
        builder.AppendLine("自发现：运行 DeskMouse.Cli.exe schema --json 可获得全部合法按钮名、按键名、鼠标按键名、配置字段与示例。");
        return builder.ToString();
    }

    private static string BuildCommandHelp(CommandInfo info)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"命令：{info.Name}");
        builder.AppendLine($"用法：{info.Usage}");
        builder.AppendLine();
        builder.AppendLine(info.Description);
        if (info.RequiresAdmin)
        {
            builder.AppendLine("注意：该子命令需要管理员权限，请以管理员身份打开 PowerShell 或终端后重试。");
        }

        if (info.Name == "config set")
        {
            builder.AppendLine();
            AppendConfigFields(builder);
        }
        else if (info.Name == "config bind")
        {
            builder.AppendLine();
            AppendBindHelp(builder);
        }
        else if (info.Name == "sync-steam")
        {
            builder.AppendLine();
            builder.AppendLine("行为说明：");
            builder.AppendLine("  默认（未传 --apply）执行 dryRun=true，只返回预览，不创建目录、不写任何文件。");
            builder.AppendLine("  --apply 才写入 <Steam>\\controller_base\\templates\\controller_triton_desk_mouse.vdf 并重新读取校验。");
            builder.AppendLine("  --inspect 单独使用只输出 SteamVdfSyncService.InspectCurrentDesktopLayouts 的只读巡检报告；与 --dry-run/--apply 同用则同时巡检。");
            builder.AppendLine("  --steam-dir <path> 指定临时或自定义 Steam 安装目录；缺省时探测注册表与默认安装路径。");
            builder.AppendLine("  10 个 Steam 槽位：R1←RightShoulder、L1←LeftShoulder、A←South、B←East、X←West、Y←North、DPad*←十字键。");
            builder.AppendLine("  None 或 Steam 不支持的动作不会导致崩溃，会输出 warning 并回退为对应槽位的 Steam 默认动作。");
        }
        else if (info.Name == "probe")
        {
            builder.AppendLine();
            builder.AppendLine("说明：--seconds 默认 2 秒，必须是 (0, 30] 内的数字；结束时无论成功失败都会清理 Release() + Dispose()。");
        }

        builder.AppendLine();
        builder.AppendLine("全局选项：--json（UTF-8 JSON）、--config <path>（覆盖配置路径）、--help。");
        return builder.ToString();
    }

    private static string BuildConfigHelp()
    {
        var builder = new StringBuilder();
        builder.AppendLine("config 子命令（修改后自动热重载；配置路径可用 --config 覆盖）：");
        builder.AppendLine();
        foreach (var info in CommandInfos.Where(info => info.Name.StartsWith("config ", StringComparison.Ordinal)))
        {
            builder.AppendLine($"  {info.Usage}");
            builder.AppendLine($"      {info.Description}");
        }

        builder.AppendLine();
        AppendConfigFields(builder);
        builder.AppendLine();
        AppendBindHelp(builder);
        builder.AppendLine();
        builder.AppendLine("JSON 输出：config get 直接输出与 config.json 同结构的 AppConfig 对象；set/bind/reset 输出包含 ok、configPath、config、新值以及 hotReload=true 的结果对象。");
        return builder.ToString();
    }

    private static string BuildAutoStartHelp()
    {
        var builder = new StringBuilder();
        builder.AppendLine("autostart 子命令（计划任务 \\SteamControllerDesk\\AutoStart）：");
        builder.AppendLine();
        foreach (var info in CommandInfos.Where(info => info.Name.StartsWith("autostart ", StringComparison.Ordinal)))
        {
            builder.AppendLine($"  {info.Usage}");
            builder.AppendLine($"      {info.Description}");
        }

        builder.AppendLine();
        builder.AppendLine("说明：--exe 省略时默认使用与 DeskMouse.Cli.exe 同目录的 DeskMouse.exe。");
        builder.AppendLine("      status 与 xml 只读、不需要管理员权限；on/off 需要管理员权限，非管理员会得到中文权限提示并以非零退出码结束，不会做任何更改。");
        builder.AppendLine("      xml 输出包含 LogonTrigger、HighestAvailable、Administrators 组 SID S-1-5-32-544 与 --minimized 参数。");
        return builder.ToString();
    }

    private static string BuildAudioHapticsHelp()
    {
        var builder = new StringBuilder();
        builder.AppendLine("audio-haptics 子命令（音频转震动.exe 联动管理）：");
        builder.AppendLine();
        foreach (var info in CommandInfos.Where(info => info.Name.StartsWith("audio-haptics ", StringComparison.Ordinal)))
        {
            builder.AppendLine($"  {info.Usage}");
            builder.AppendLine($"      {info.Description}");
        }

        builder.AppendLine();
        builder.AppendLine("相关配置字段（config set）：");
        builder.AppendLine("  audioHaptics.executablePath      可执行文件路径（允许为空字符串表示未配置）");
        builder.AppendLine("  audioHaptics.disableLizardRescue 启动子进程时注入 SC_LIZARD_RESCUE=0（默认 true）");
        return builder.ToString();
    }

    private static void AppendConfigFields(StringBuilder builder)
    {
        builder.AppendLine("合法配置字段（config set <key> <value>）：");
        foreach (var field in ConfigFields)
        {
            builder.AppendLine($"  {field.Name}（{field.Type}，默认 {FormatScalar(field.DefaultValue)}）：{field.Description} {field.Constraint}");
            if (field.AllowedValues is not null)
            {
                builder.AppendLine($"      允许值：{string.Join(" / ", field.AllowedValues)}；示例：{field.ExampleCommand}");
            }
        }

        builder.AppendLine("只读字段：schemaVersion、bindings（bindings 请用 config bind 修改）。");
    }

    private static void AppendBindHelp(StringBuilder builder)
    {
        builder.AppendLine("config bind 说明：");
        builder.AppendLine("  按钮名忽略大小写并接受别名：" + string.Join("、", ConfigStore.ValidControllerButtonNames));
        builder.AppendLine("  别名：" + string.Join("、", ControllerButtonAliases.Select(pair => $"{pair.Alias}→{pair.Canonical}")) + "（及大小写变体，如 r1、x）");
        builder.AppendLine("  action 合法格式：\"MouseButton: Left\"、\"MouseButton: Right\"、\"MouseButton: Middle\"、\"Key: RightControl\"、\"Key: Backspace\"、\"SystemAction: ToggleTouchKeyboard\"、\"None\"");
        builder.AppendLine("  --layer base|leftTrigger：默认 base；leftTrigger 操作左扳机组合键层（None 会移除条目回落基础层）。");
        builder.AppendLine("  键名忽略大小写并接受别名：Key: rctrl → Key: RightControl，Key: back / Key: backspace → Key: Backspace。");
        builder.AppendLine("  保存时按钮键会规范化为规范名（R1 → RightShoulder），并替换同一按钮的旧别名条目；base 层 None 写为 \"None\"，leftTrigger 层 None 移除条目。");
    }

    // ------------------------------------------------------------------
    // 输出与异常辅助
    // ------------------------------------------------------------------

    private void WriteJson(object? value)
    {
        // ConfigJson.Options：camelCase、字符串枚举、ActionBinding 字符串、中文不转义、缩进输出。
        _stdout.WriteLine(JsonSerializer.Serialize(value, ConfigJson.Options));
    }

    private int Fail(string errorCode, string message, int exitCode)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "命令执行失败。" : message.Trim();

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = text,
                ["errorCode"] = errorCode,
            });
        }

        _stderr.WriteLine("错误：" + text);
        return exitCode;
    }

    private static void RejectExtraArguments(IReadOnlyList<string> args, string commandName)
    {
        if (args.Count > 0)
        {
            throw new CliUsageException(
                $"{commandName} 不接受额外参数：{string.Join(" ", args)}。运行 DeskMouse.Cli.exe help 查看用法。",
                "invalid_arguments");
        }
    }

    private static bool IsOption(string value, string option)
    {
        return string.Equals(value, option, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // 内部数据结构与异常
    // ------------------------------------------------------------------

    private sealed record GlobalOptions(List<string> Tokens, string? ConfigPath, bool Json, bool HelpRequested);

    private sealed record CommandInfo(string Name, string Usage, string Description)
    {
        public bool RequiresAdmin => Name is "autostart on" or "autostart off";
    }

    private sealed record ConfigFieldInfo(
        string Name,
        string Type,
        string Description,
        object? DefaultValue,
        string Constraint,
        string[]? AllowedValues,
        string ExampleCommand);

    private sealed class CliUsageException : Exception
    {
        public CliUsageException(string message, string errorCode)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public string ErrorCode { get; }
    }

    private sealed class CliOperationException : Exception
    {
        public CliOperationException(string message, string errorCode, int exitCode)
            : base(message)
        {
            ErrorCode = errorCode;
            ExitCode = exitCode;
        }

        public string ErrorCode { get; }

        public int ExitCode { get; }
    }
}

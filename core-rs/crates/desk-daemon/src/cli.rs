//! `desk-daemon` 完整命令行解析与子命令执行器（对齐 C# `CliCommandRunner.cs` 契约 + 原生 `daemon` 入口）。

use std::collections::BTreeMap;
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use desk_core::coexistence::{SteamProbe, SteamProbeResult, SteamState};
use desk_core::config::{
    ActionBinding, ActionKind, AppConfig, AudioHapticsConfig, ConfigMigrations, ConfigStore,
    ConfigStoreError, ConfigValidator, DefaultConfig, SteamCoexistenceMode, SystemActionType,
    TrackpadHapticStrength,
};
use desk_core::input::{
    ControllerButtonCatalog, InputBackendKind, KeyNameCatalog, MouseButtonKind, TouchpadState,
};
use desk_core::runtime::{RuntimeStatus, RuntimeStatusStore};
use desk_platform_win::audio_haptics::{AudioHapticsManager, AudioHapticsStatus};
use desk_platform_win::autostart::ScheduledTaskAutoStart;
use desk_platform_win::paths::{
    default_config_path, default_executable_path, default_status_path, normalize_absolute_path,
    status_path_for_config,
};
use desk_platform_win::process::{is_current_process_administrator, is_pid_alive};
use desk_platform_win::sdl3::{probe_controllers, ControllerProbeResult};
use desk_platform_win::steam_probe::{read_steam_registry_hint, WinSteamProcessProbe};
use desk_platform_win::vhf_client::{probe_vhf_interface, VhfInterfaceProbeResult};
use desk_steamsync::{
    detect_steam_install_dir_with, inspect_current_desktop_layouts, sync_template_to_steam,
    SteamDesktopLayoutReport, SteamRegistryHint, SteamSyncError, SteamTemplateMode,
};
use serde::Serialize;
use serde_json::{json, Map, Value};

use crate::config_sync_adapter::{adapt_config, SUPPORTED_SLOTS};
use crate::daemon::{run_daemon, DaemonOptions};

/// 二进制名称与版本常数。
pub const TOOL_NAME: &str = "desk-daemon";
pub const TOOL_VERSION: &str = env!("CARGO_PKG_VERSION");

/// 运行环境依赖抽象：生产使用真实 Windows API，离线集成测试可按需注入 Mock。
pub trait CliEnv {
    fn probe_steam(&self) -> Result<SteamProbeResult, String>;
    fn read_steam_registry_hint(&self) -> SteamRegistryHint;
    fn probe_virtual_hid(&self) -> Result<VhfInterfaceProbeResult, String>;
    fn is_pid_alive(&self, pid: u32) -> bool;
    fn is_autostart_enabled(&self, exe_path: &Path) -> Result<bool, String>;
    fn build_autostart_xml(&self, exe_path: &Path) -> Result<String, String>;
    fn enable_autostart(&self, exe_path: &Path) -> Result<(), String>;
    fn disable_autostart(&self, exe_path: &Path) -> Result<(), String>;
    fn is_administrator(&self) -> bool;
    fn default_exe_path(&self) -> Result<PathBuf, String>;
    fn get_audio_haptics_status(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus;
    fn start_audio_haptics(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus;
    fn stop_audio_haptics(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus;
    fn probe_controllers(&self, seconds: f64) -> ControllerProbeResult;
    fn run_daemon(&self, options: DaemonOptions) -> Result<(), String>;
}

/// 真实的 Windows 运行环境实现。
#[derive(Debug, Default, Clone, Copy)]
pub struct RealCliEnv;

impl CliEnv for RealCliEnv {
    fn probe_steam(&self) -> Result<SteamProbeResult, String> {
        let mut probe = WinSteamProcessProbe;
        Ok(probe.probe())
    }

    fn read_steam_registry_hint(&self) -> SteamRegistryHint {
        read_steam_registry_hint()
    }

    fn probe_virtual_hid(&self) -> Result<VhfInterfaceProbeResult, String> {
        Ok(probe_vhf_interface())
    }

    fn is_pid_alive(&self, pid: u32) -> bool {
        is_pid_alive(pid)
    }

    fn is_autostart_enabled(&self, exe_path: &Path) -> Result<bool, String> {
        ScheduledTaskAutoStart::new(exe_path)?.is_enabled()
    }

    fn build_autostart_xml(&self, exe_path: &Path) -> Result<String, String> {
        Ok(ScheduledTaskAutoStart::new(exe_path)?.build_task_xml())
    }

    fn enable_autostart(&self, exe_path: &Path) -> Result<(), String> {
        ScheduledTaskAutoStart::new(exe_path)?.enable()
    }

    fn disable_autostart(&self, exe_path: &Path) -> Result<(), String> {
        ScheduledTaskAutoStart::new(exe_path)?.disable()
    }

    fn is_administrator(&self) -> bool {
        is_current_process_administrator()
    }

    fn default_exe_path(&self) -> Result<PathBuf, String> {
        default_executable_path().map_err(|e| format!("无法获取当前程序路径：{e}"))
    }

    fn get_audio_haptics_status(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        AudioHapticsManager::new().get_status(config)
    }

    fn start_audio_haptics(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        AudioHapticsManager::new().start(config)
    }

    fn stop_audio_haptics(&self, config: &AudioHapticsConfig) -> AudioHapticsStatus {
        AudioHapticsManager::new().stop(config)
    }

    fn probe_controllers(&self, seconds: f64) -> ControllerProbeResult {
        probe_controllers(seconds)
    }

    fn run_daemon(&self, options: DaemonOptions) -> Result<(), String> {
        run_daemon(options)
    }
}

struct CliErr {
    error_code: &'static str,
    message: String,
    exit_code: i32,
}

impl CliErr {
    fn usage(error_code: &'static str, message: impl Into<String>) -> Self {
        Self {
            error_code,
            message: message.into(),
            exit_code: 2,
        }
    }

    fn op(error_code: &'static str, message: impl Into<String>) -> Self {
        Self {
            error_code,
            message: message.into(),
            exit_code: 1,
        }
    }
}

struct GlobalOptions {
    tokens: Vec<String>,
    config_path: Option<String>,
    status_path: Option<String>,
    json: bool,
    help: bool,
    version: bool,
}

struct ConfigFieldInfo {
    name: &'static str,
    field_type: &'static str,
    description: &'static str,
    default_value: fn() -> Value,
    constraint: &'static str,
    allowed_values: Option<&'static [&'static str]>,
    example_command: &'static str,
}

const CONFIG_FIELDS: &[ConfigFieldInfo] = &[
    ConfigFieldInfo {
        name: "mouseSensitivity",
        field_type: "number",
        description: "右触控板相对鼠标灵敏度（像素/整块触控板归一化位移）。",
        default_value: || json!(1200.0),
        constraint: "必须是大于 0 的有限数字。",
        allowed_values: None,
        example_command: "desk-daemon.exe config set mouseSensitivity 1500 --json",
    },
    ConfigFieldInfo {
        name: "mouseDeadzone",
        field_type: "number",
        description: "右触控板逐次采样的最小位移阈值（归一化坐标），低于此值视为手抖。",
        default_value: || json!(0.0005),
        constraint: "必须在 [0, 1) 范围内。",
        allowed_values: None,
        example_command: "desk-daemon.exe config set mouseDeadzone 0.001 --json",
    },
    ConfigFieldInfo {
        name: "scrollSensitivity",
        field_type: "number",
        description: "左触控板 2D 滚轮灵敏度（滚轮格数/整块触控板归一化位移）。",
        default_value: || json!(32.0),
        constraint: "必须是大于 0 的有限数字。",
        allowed_values: None,
        example_command: "desk-daemon.exe config set scrollSensitivity 24 --json",
    },
    ConfigFieldInfo {
        name: "invertVerticalScroll",
        field_type: "boolean",
        description: "是否反转左触控板的垂直滚动方向。",
        default_value: || json!(false),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set invertVerticalScroll true --json",
    },
    ConfigFieldInfo {
        name: "invertHorizontalScroll",
        field_type: "boolean",
        description: "是否反转左触控板的水平滚动方向。",
        default_value: || json!(false),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set invertHorizontalScroll true --json",
    },
    ConfigFieldInfo {
        name: "trackpadHapticsEnabled",
        field_type: "boolean",
        description: "是否启用左右触控板的 LRA 触觉反馈（震动）。",
        default_value: || json!(true),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set trackpadHapticsEnabled false --json",
    },
    ConfigFieldInfo {
        name: "trackpadHapticsStrength",
        field_type: "enum",
        description: "触控板触觉反馈强度：Low=轻柔，Medium=适中（默认），High=明显。",
        default_value: || json!("Medium"),
        constraint: "只能是 Low、Medium 或 High（忽略大小写）。",
        allowed_values: Some(&["Low", "Medium", "High"]),
        example_command: "desk-daemon.exe config set trackpadHapticsStrength High --json",
    },
    ConfigFieldInfo {
        name: "steamCoexistenceMode",
        field_type: "enum",
        description: "Steam 共存策略：OffWhileSteam=检测到 Steam 自动礼让，退出后去抖恢复；OffOnlyInGame=仅游戏时礼让（推荐配 Steam 桌面清零）；Manual=不自动礼让，由用户手动控制。",
        default_value: || json!("OffWhileSteam"),
        constraint: "只能是 OffWhileSteam、OffOnlyInGame 或 Manual（忽略大小写）。",
        allowed_values: Some(&["OffWhileSteam", "OffOnlyInGame", "Manual"]),
        example_command: "desk-daemon.exe config set steamCoexistenceMode OffOnlyInGame --json",
    },
    ConfigFieldInfo {
        name: "autoStart",
        field_type: "boolean",
        description: "配置中的开机自启标记；真实的计划任务请用 autostart on/off 管理（需要管理员权限）。",
        default_value: || json!(false),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set autoStart true --json",
    },
    ConfigFieldInfo {
        name: "audioHaptics.executablePath",
        field_type: "string",
        description: "音频转震动驱动（音频转震动.exe）可执行文件路径；允许为空字符串表示未配置。",
        default_value: || json!(AudioHapticsConfig::DEFAULT_EXECUTABLE_PATH),
        constraint: "不含控制字符或非法路径字符，允许为空字符串。",
        allowed_values: None,
        example_command: r#"desk-daemon.exe config set audioHaptics.executablePath "C:\\User Apps\\Apps\\steam controller 音频控制驱动\\音频转震动.exe" --json"#,
    },
    ConfigFieldInfo {
        name: "audioHaptics.disableLizardRescue",
        field_type: "boolean",
        description: "启动音频转震动子进程时是否自动注入环境变量 SC_LIZARD_RESCUE=0，避免 8 秒兜底 0x81 干扰 Steam Input。",
        default_value: || json!(true),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set audioHaptics.disableLizardRescue true --json",
    },
    ConfigFieldInfo {
        name: "leftTriggerHold.enabled",
        field_type: "boolean",
        description: "是否启用左扳机（LT）组合键修饰层（默认开启；含 LT+B=Backspace、LT+A=Space）。",
        default_value: || json!(true),
        constraint: "true 或 false。",
        allowed_values: Some(&["true", "false"]),
        example_command: "desk-daemon.exe config set leftTriggerHold.enabled false --json",
    },
];

struct CommandInfo {
    name: &'static str,
    usage: &'static str,
    description: &'static str,
    requires_admin: bool,
}

const COMMAND_INFOS: &[CommandInfo] = &[
    CommandInfo {
        name: "daemon",
        usage: "daemon [--control-stdin] [--config <path>] [--status <path>]",
        description: "启动 DeskMouse 125Hz 原生守护引擎（可选 --control-stdin 启用零 FFI 双向 NDJSON 控制协议，遇 EOF 立即优雅退出）。",
        requires_admin: false,
    },
    CommandInfo {
        name: "status",
        usage: "status [--json]",
        description: "读取运行态文件并校验 PID 是否存活（PID 已死的残留文件会标记 staleStatusFile=true）；同时实时探测 Steam、VHF 驱动、读取当前配置有效绑定数并查询计划任务自启状态。",
        requires_admin: false,
    },
    CommandInfo {
        name: "config path",
        usage: "config path [--json]",
        description: "输出 config.json 的绝对路径。",
        requires_admin: false,
    },
    CommandInfo {
        name: "config get",
        usage: "config get [--json]",
        description: "读取当前配置（缺失时按默认一期配置创建）；JSON 输出与 config.json 同结构，人类模式输出摘要表。",
        requires_admin: false,
    },
    CommandInfo {
        name: "config set",
        usage: "config set <key> <value> [--json]",
        description: "设置单个配置字段；校验通过后原子保存并输出新值。可用 schema --json 查询全部字段。",
        requires_admin: false,
    },
    CommandInfo {
        name: "config bind",
        usage: "config bind <button> <action> [--layer base|leftTrigger|lt] [--json]",
        description: "按按钮规范名或别名绑定动作；--layer 默认 base，传 leftTrigger/lt 时写入/清除左扳机组合键层（设为 None 会移除该条目回落基础层）；键名自动规范化。",
        requires_admin: false,
    },
    CommandInfo {
        name: "config reset",
        usage: "config reset [--json]",
        description: "重置为默认配置（12 条基础绑定 + 启用 LT 组合键层，含 LT+B=Backspace、LT+A=Space）。",
        requires_admin: false,
    },
    CommandInfo {
        name: "schema",
        usage: "schema [--json]",
        description: "输出全部合法按钮名、按键名、鼠标按键名、配置字段名、NDJSON 控制协议与示例命令，供 AI Agent 自发现。",
        requires_admin: false,
    },
    CommandInfo {
        name: "sync-steam",
        usage: "sync-steam [--dry-run | --apply] [--inspect] [--steam-dir <path>] [--mode mapped|blank] [--json]",
        description: "把当前 AppConfig.Bindings 映射为 Steam 桌面布局模板（默认 mapped）；--mode blank 生成全清零透传布局（配仅游戏时礼让）。默认 dry-run 只预览不写盘；只有 --apply 才写入 Steam 目录；--inspect 输出只读巡检报告。",
        requires_admin: false,
    },
    CommandInfo {
        name: "autostart status",
        usage: "autostart status [--exe <path>] [--json]",
        description: r"查询计划任务 \SteamControllerDesk\AutoStart 是否已启用。",
        requires_admin: false,
    },
    CommandInfo {
        name: "autostart xml",
        usage: "autostart xml [--exe <path>] [--json]",
        description: "打印 ScheduledTaskAutoStart 生成的 Task Scheduler XML。",
        requires_admin: false,
    },
    CommandInfo {
        name: "autostart on",
        usage: "autostart on [--exe <path>] [--json]",
        description: "注册/启用提权开机自启计划任务（需要管理员权限）。",
        requires_admin: true,
    },
    CommandInfo {
        name: "autostart off",
        usage: "autostart off [--exe <path>] [--json]",
        description: "删除/关闭开机自启计划任务（需要管理员权限）。",
        requires_admin: true,
    },
    CommandInfo {
        name: "audio-haptics status",
        usage: "audio-haptics status [--json]",
        description: "查询音频转震动驱动（音频转震动.exe）运行状态、文件存在性与同目录 USBPcapSetup 安装包提醒。",
        requires_admin: false,
    },
    CommandInfo {
        name: "audio-haptics start",
        usage: "audio-haptics start [--json]",
        description: "防双开启动音频转震动驱动，并按配置注入 SC_LIZARD_RESCUE=0。",
        requires_admin: false,
    },
    CommandInfo {
        name: "audio-haptics stop",
        usage: "audio-haptics stop [--json]",
        description: "优雅关闭音频转震动驱动（优先 WM_CLOSE 等 1500ms，超时再强制结束进程树）。",
        requires_admin: false,
    },
    CommandInfo {
        name: "probe",
        usage: "probe [--seconds <n>] [--json]",
        description: "加载 SDL3 后端采样手柄（默认 2 秒，上限 30 秒），报告设备名、按下的按钮、原始 SDL 按钮编号（0..25）与左右触控板坐标/最大 pressure；结束后安全释放。",
        requires_admin: false,
    },
    CommandInfo {
        name: "help",
        usage: "help [命令] | --help | --version",
        description: "显示清晰的中文帮助或版本信息。",
        requires_admin: false,
    },
];

const EXAMPLE_COMMANDS: &[&str] = &[
    "desk-daemon.exe daemon",
    "desk-daemon.exe daemon --control-stdin",
    "desk-daemon.exe status --json",
    "desk-daemon.exe config path",
    "desk-daemon.exe config get --json",
    "desk-daemon.exe config set mouseSensitivity 1500 --json",
    "desk-daemon.exe config set steamCoexistenceMode Manual --json",
    "desk-daemon.exe config set trackpadHapticsEnabled false --json",
    "desk-daemon.exe config set trackpadHapticsStrength High --json",
    r#"desk-daemon.exe config bind R1 "MouseButton: Left" --json"#,
    r#"desk-daemon.exe config bind X "Key: RightControl" --json"#,
    r#"desk-daemon.exe config bind X "Key: rctrl" --json"#,
    r#"desk-daemon.exe config bind L4 "Key: Backspace" --json"#,
    "desk-daemon.exe config reset --json",
    "desk-daemon.exe schema --json",
    r#"desk-daemon.exe sync-steam --inspect --steam-dir "C:\Program Files (x86)\Steam" --json"#,
    "desk-daemon.exe sync-steam --dry-run --json",
    "desk-daemon.exe sync-steam --apply --json",
    "desk-daemon.exe sync-steam --dry-run --mode blank --json",
    "desk-daemon.exe sync-steam --apply --mode blank --json",
    r#"desk-daemon.exe config bind RightTrackpadClick "MouseButton: Left" --json"#,
    r#"desk-daemon.exe config bind West "SystemAction: ToggleTouchKeyboard" --json"#,
    "desk-daemon.exe autostart status --json",
    r#"desk-daemon.exe autostart xml --exe "C:\Program Files\DeskMouse\desk-daemon.exe" --json"#,
    r#"desk-daemon.exe autostart on --exe "C:\Program Files\DeskMouse\desk-daemon.exe" --json"#,
    "desk-daemon.exe audio-haptics status --json",
    "desk-daemon.exe audio-haptics start --json",
    "desk-daemon.exe audio-haptics stop --json",
    "desk-daemon.exe config set audioHaptics.disableLizardRescue true --json",
    "desk-daemon.exe config set leftTriggerHold.enabled true --json",
    r#"desk-daemon.exe config bind East "Key: Back" --layer leftTrigger --json"#,
    r#"desk-daemon.exe config bind South "Key: Space" --layer lt --json"#,
    r#"desk-daemon.exe config bind East "None" --layer leftTrigger --json"#,
    "desk-daemon.exe probe --seconds 2 --json",
    "desk-daemon.exe help",
];

const CONTROLLER_BUTTON_ALIASES: &[(&str, &str)] = &[
    ("A", "South"),
    ("B", "East"),
    ("X", "West"),
    ("Y", "North"),
    ("L1", "LeftShoulder"),
    ("R1", "RightShoulder"),
    ("L2Click", "LeftTriggerClick"),
    ("R2Click", "RightTriggerClick"),
];

/// 从真实命令行参数执行 `desk-daemon`，返回进程退出码。
pub fn run_process() -> i32 {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut stdout = std::io::stdout();
    let mut stderr = std::io::stderr();
    let env = RealCliEnv;
    let mut runner = CliRunner::new(&mut stdout, &mut stderr, &env);
    runner.run(&args)
}

/// CLI 与守护进程统一命令执行器（支持完全注入 stdout/stderr/环境，方便离线测试）。
pub struct CliRunner<'a, Out: Write, Err: Write, E: CliEnv> {
    stdout: &'a mut Out,
    stderr: &'a mut Err,
    env: &'a E,
    json: bool,
}

impl<'a, Out: Write, Err: Write, E: CliEnv> CliRunner<'a, Out, Err, E> {
    /// 创建命令执行器。
    pub fn new(stdout: &'a mut Out, stderr: &'a mut Err, env: &'a E) -> Self {
        Self {
            stdout,
            stderr,
            env,
            json: false,
        }
    }

    /// 执行一次命令并返回退出码：`0` 成功，`1` 运行失败，`2` 参数或校验错误。
    pub fn run(&mut self, args: &[String]) -> i32 {
        self.json = args.iter().any(|a| is_option(a, "--json"));

        let options = match parse_global_options(args) {
            Ok(opts) => opts,
            Err(err) => return self.fail(err.error_code, &err.message, err.exit_code),
        };
        self.json = options.json;

        if options.version {
            if self.json {
                self.write_json(&json!({
                    "ok": true,
                    "tool": TOOL_NAME,
                    "version": TOOL_VERSION,
                }));
            } else {
                let _ = writeln!(self.stdout, "{TOOL_NAME} {TOOL_VERSION}");
            }
            return 0;
        }

        if options.help {
            let _ = write!(self.stdout, "{}", build_help(&options.tokens));
            return 0;
        }

        match self.dispatch(&options) {
            Ok(code) => code,
            Err(err) => self.fail(err.error_code, &err.message, err.exit_code),
        }
    }

    fn dispatch(&mut self, options: &GlobalOptions) -> Result<i32, CliErr> {
        if options.tokens.is_empty() {
            let _ = write!(self.stdout, "{}", build_general_help());
            return Ok(0);
        }

        let cmd = options.tokens[0].to_ascii_lowercase();
        let rest = &options.tokens[1..];

        match cmd.as_str() {
            "help" => {
                let _ = write!(self.stdout, "{}", build_help(rest));
                Ok(0)
            }
            "daemon" => self.run_daemon_cmd(rest, options),
            "status" => self.run_status(rest, options),
            "config" => self.run_config(rest, options),
            "schema" => self.run_schema(rest),
            "sync-steam" => self.run_sync_steam(rest, options),
            "autostart" => self.run_autostart(rest),
            "audio-haptics" => self.run_audio_haptics(rest, options),
            "probe" => self.run_probe(rest),
            _ => Err(CliErr::usage(
                "unknown_command",
                format!(
                    "未知命令“{}”。运行 desk-daemon.exe help 查看全部命令与示例。",
                    options.tokens[0]
                ),
            )),
        }
    }

    fn resolve_paths(&self, options: &GlobalOptions) -> (PathBuf, PathBuf) {
        let config_path = match &options.config_path {
            Some(p) => normalize_absolute_path(Path::new(p.trim())),
            None => default_config_path(),
        };
        let status_path = match &options.status_path {
            Some(p) => normalize_absolute_path(Path::new(p.trim())),
            None => {
                if options.config_path.is_some() {
                    status_path_for_config(&config_path)
                } else {
                    default_status_path()
                }
            }
        };
        (config_path, status_path)
    }

    // ------------------------------------------------------------------
    // daemon
    // ------------------------------------------------------------------

    fn run_daemon_cmd(&mut self, rest: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        let mut control_stdin = false;
        for arg in rest {
            if is_option(arg, "--control-stdin") {
                control_stdin = true;
            } else if arg.starts_with('-') {
                return Err(CliErr::usage(
                    "unknown_option",
                    format!("未知的 daemon 选项“{arg}”。可用：--control-stdin、--config <path>、--status <path>。"),
                ));
            } else {
                return Err(CliErr::usage(
                    "invalid_arguments",
                    format!("daemon 不接受多余参数“{arg}”。"),
                ));
            }
        }

        let (config_path, status_path) = self.resolve_paths(options);
        self.env
            .run_daemon(DaemonOptions {
                config_path,
                status_path,
                control_stdin,
            })
            .map_err(|e| CliErr::op("daemon_failed", e))?;
        Ok(0)
    }

    // ------------------------------------------------------------------
    // status
    // ------------------------------------------------------------------

    fn run_status(&mut self, rest: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        reject_extra_arguments(rest, "status")?;

        let (config_path, status_path) = self.resolve_paths(options);
        let status_store = RuntimeStatusStore::new(&status_path);
        let status_file_exists = status_path.exists();

        let mut runtime: Option<RuntimeStatus> = None;
        let mut status_error: Option<String> = None;
        let mut status_file_readable = false;
        if status_file_exists {
            match status_store.try_read() {
                Ok(parsed) => {
                    runtime = Some(parsed);
                    status_file_readable = true;
                }
                Err(err) => {
                    status_error = Some(err);
                }
            }
        }

        let engine_running = runtime
            .as_ref()
            .is_some_and(|r| self.env.is_pid_alive(r.pid));
        let stale_status_file = status_file_exists && !engine_running;

        let mut steam_probe_error: Option<String> = None;
        let steam_probe = match self.env.probe_steam() {
            Ok(p) => p,
            Err(err) => {
                steam_probe_error = Some(format!("实时探测 Steam 失败：{err}"));
                SteamProbeResult::NONE
            }
        };

        let steam_state = if !steam_probe.steam_running {
            SteamState::NoSteam
        } else if steam_probe.game_running {
            SteamState::InGame
        } else {
            SteamState::SteamIdle
        };
        let steam_state_text = format!("{steam_state:?}");

        let (config, config_exists, config_valid, config_error) =
            load_config_for_status(&config_path);
        let bindings_count = config.count_effective_bindings();

        let mut auto_start_enabled = false;
        let mut auto_start_error: Option<String> = None;
        let mut default_exe_path: Option<String> = None;
        match self.env.default_exe_path() {
            Ok(exe_path) => {
                let exe_str = exe_path.to_string_lossy().into_owned();
                default_exe_path = Some(exe_str);
                match self.env.is_autostart_enabled(&exe_path) {
                    Ok(enabled) => auto_start_enabled = enabled,
                    Err(err) => auto_start_error = Some(format!("查询计划任务自启状态失败：{err}")),
                }
            }
            Err(err) => {
                auto_start_error = Some(format!("查询计划任务自启状态失败：{err}"));
            }
        }

        let (input_backend, virtual_hid_ready, virtual_hid_version, fallback_reason) =
            if engine_running {
                if let Some(ref rt) = runtime {
                    (
                        format!("{:?}", rt.input_backend),
                        rt.virtual_hid_ready,
                        rt.virtual_hid_version.clone(),
                        rt.fallback_reason.clone(),
                    )
                } else {
                    (
                        format!("{:?}", InputBackendKind::Win32SendInput),
                        false,
                        None,
                        None,
                    )
                }
            } else {
                let vhf_probe = match self.env.probe_virtual_hid() {
                    Ok(res) => res,
                    Err(err) => VhfInterfaceProbeResult {
                        interface_present: false,
                        device_path: None,
                        can_open_control: false,
                        access_denied: false,
                        version: None,
                        error_message: Some(format!("探测 VHF 驱动失败：{err}")),
                    },
                };

                if vhf_probe.can_open_control {
                    if let Some(ver) = vhf_probe.version {
                        (
                            format!("{:?}", InputBackendKind::VhfVirtualHid),
                            true,
                            Some(ver.version_text()),
                            None,
                        )
                    } else {
                        (
                            format!("{:?}", InputBackendKind::Win32SendInput),
                            false,
                            None,
                            vhf_probe.error_message,
                        )
                    }
                } else {
                    (
                        format!("{:?}", InputBackendKind::Win32SendInput),
                        false,
                        None,
                        Some(
                            vhf_probe.error_message.unwrap_or_else(|| {
                                "未检测到 DeskMouse VHF 虚拟 HID 驱动设备接口。".to_string()
                            }),
                        ),
                    )
                }
            };

        let status_path_str = status_path.to_string_lossy().into_owned();
        let config_path_str = config_path.to_string_lossy().into_owned();

        if self.json {
            self.write_json(&json!({
                "ok": true,
                "command": "status",
                "engineRunning": engine_running,
                "staleStatusFile": stale_status_file,
                "statusFileExists": status_file_exists,
                "statusFileReadable": status_file_readable,
                "statusPath": status_path_str,
                "statusError": status_error,
                "runtimeStatus": runtime,
                "inputBackend": input_backend,
                "virtualHidReady": virtual_hid_ready,
                "virtualHidVersion": virtual_hid_version,
                "fallbackReason": fallback_reason,
                "steam": {
                    "running": steam_probe.steam_running,
                    "gameRunning": steam_probe.game_running,
                    "state": steam_state_text,
                },
                "steamRunning": steam_probe.steam_running,
                "steamGameRunning": steam_probe.game_running,
                "steamState": steam_state_text,
                "steamProbeError": steam_probe_error,
                "configPath": config_path_str,
                "configExists": config_exists,
                "configValid": config_valid,
                "configError": config_error,
                "bindingsCount": bindings_count,
                "autoStartEnabled": auto_start_enabled,
                "autoStartTaskName": ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
                "autoStartExePath": default_exe_path,
                "autoStartError": auto_start_error,
            }));
            return Ok(0);
        }

        let _ = writeln!(self.stdout, "DeskMouse 运行状态");
        let _ = writeln!(self.stdout, "==================");

        match &runtime {
            None => {
                if status_file_exists {
                    let _ = writeln!(
                        self.stdout,
                        "引擎进程：未运行（运行态文件损坏或无法读取：{}）",
                        status_error.as_deref().unwrap_or("")
                    );
                } else {
                    let _ = writeln!(self.stdout, "引擎进程：未运行（没有运行态文件）");
                }
            }
            Some(rt) if engine_running => {
                let _ = writeln!(
                    self.stdout,
                    "引擎进程：运行中（PID {}，状态 {:?}）",
                    rt.pid, rt.state
                );
                let _ = writeln!(self.stdout, "状态更新时间（UTC）：{}", rt.updated_at_utc);
                let _ = writeln!(self.stdout, "引擎报告的 Steam 状态：{:?}", rt.steam_state);
                let _ = writeln!(
                    self.stdout,
                    "引擎报告的手柄：{}",
                    if rt.controller_name.trim().is_empty() {
                        "（未连接）"
                    } else {
                        &rt.controller_name
                    }
                );
                let _ = writeln!(self.stdout, "引擎报告的有效绑定数：{}", rt.bindings_count);
                let _ = writeln!(
                    self.stdout,
                    "前台窗口是否提权（可能被 UIPI 拦截）：{}",
                    if rt.foreground_elevated { "是" } else { "否" }
                );
                if let Some(ref msg) = rt.last_message {
                    if !msg.trim().is_empty() {
                        let _ = writeln!(self.stdout, "引擎提示：{msg}");
                    }
                }
            }
            Some(rt) => {
                let _ = writeln!(
                    self.stdout,
                    "引擎进程：未运行（状态文件已过期：PID {} 已退出，staleStatusFile=true）",
                    rt.pid
                );
                let _ = writeln!(self.stdout, "过期状态文件最后更新（UTC）：{}", rt.updated_at_utc);
                let _ = writeln!(
                    self.stdout,
                    "过期状态记录的引擎状态：{:?} / Steam：{:?}",
                    rt.state, rt.steam_state
                );
                if let Some(ref msg) = rt.last_message {
                    if !msg.trim().is_empty() {
                        let _ = writeln!(self.stdout, "过期状态中的引擎提示：{msg}");
                    }
                }
            }
        }

        let _ = writeln!(
            self.stdout,
            "运行态文件：{status_path_str}（{}）",
            if status_file_exists { "存在" } else { "不存在" }
        );
        let ver_suffix = virtual_hid_version
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .map(|v| format!("，驱动 v{v}"))
            .unwrap_or_default();
        let _ = writeln!(
            self.stdout,
            "输入后端：{input_backend}（VHF 就绪：{}{}）",
            if virtual_hid_ready { "是" } else { "否" },
            ver_suffix
        );
        if let Some(ref reason) = fallback_reason {
            if !reason.trim().is_empty() {
                let _ = writeln!(self.stdout, "降级/探测说明：{reason}");
            }
        }
        if let Some(ref err) = steam_probe_error {
            let _ = writeln!(self.stdout, "实时 Steam 探测警告：{err}");
        }
        let _ = writeln!(
            self.stdout,
            "实时 Steam 探测：{}（state={steam_state_text}）",
            format_steam_probe(steam_probe)
        );
        let _ = writeln!(
            self.stdout,
            "配置：{config_path_str}（{}；有效绑定数 {bindings_count}）",
            if config_exists {
                "存在"
            } else {
                "不存在，按默认一期配置统计"
            }
        );
        if !config_valid {
            let _ = writeln!(
                self.stdout,
                "配置校验：失败（{}）",
                config_error.as_deref().unwrap_or("")
            );
        }
        let _ = writeln!(
            self.stdout,
            "计划任务自启（{}）：{}",
            ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
            if auto_start_enabled { "已启用" } else { "未启用" }
        );
        if let Some(ref exe) = default_exe_path {
            let _ = writeln!(self.stdout, "计划任务主程序路径：{exe}");
        }
        if let Some(ref err) = auto_start_error {
            let _ = writeln!(self.stdout, "计划任务查询警告：{err}");
        }

        Ok(0)
    }

    // ------------------------------------------------------------------
    // config
    // ------------------------------------------------------------------

    fn run_config(&mut self, rest: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        let Some((sub, args)) = rest.split_first() else {
            return Err(CliErr::usage(
                "missing_subcommand",
                "config 需要子命令：path、get、set、bind、reset。运行 desk-daemon.exe help config 查看用法。",
            ));
        };

        match sub.to_ascii_lowercase().as_str() {
            "help" => {
                let _ = write!(self.stdout, "{}", build_config_help());
                Ok(0)
            }
            "path" => self.run_config_path(args, options),
            "get" => self.run_config_get(args, options),
            "set" => self.run_config_set(args, options),
            "bind" => self.run_config_bind(args, options),
            "reset" => self.run_config_reset(args, options),
            _ => Err(CliErr::usage(
                "unknown_command",
                format!("未知的 config 子命令“{sub}”。合法子命令：path、get、set、bind、reset。"),
            )),
        }
    }

    fn run_config_path(&mut self, args: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        reject_extra_arguments(args, "config path")?;
        let (config_path, _) = self.resolve_paths(options);
        let path_str = config_path.to_string_lossy().into_owned();
        if self.json {
            self.write_json(&json!({
                "ok": true,
                "command": "config path",
                "configPath": path_str,
            }));
        } else {
            let _ = writeln!(self.stdout, "{path_str}");
        }
        Ok(0)
    }

    fn run_config_get(&mut self, args: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        reject_extra_arguments(args, "config get")?;
        let (config_path, _) = self.resolve_paths(options);
        let store = ConfigStore::new(&config_path);
        let load = store.load_with_result().map_err(map_store_err)?;

        if load.recovered_from_corrupt_file {
            let backup_text = load
                .backup_path
                .as_ref()
                .map(|p| p.to_string_lossy().into_owned())
                .unwrap_or_else(|| "（未知路径）".to_string());
            let _ = writeln!(
                self.stderr,
                "警告：原配置文件损坏，已备份到 {backup_text}，并回退默认一期配置。原因：{}",
                load.error.as_deref().unwrap_or("")
            );
        }

        if self.json {
            self.write_json(&load.config);
        } else {
            self.write_config_summary(&load.config, &config_path);
        }
        Ok(0)
    }

    fn run_config_set(&mut self, args: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        if args.len() != 2 {
            let names: Vec<&str> = CONFIG_FIELDS.iter().map(|f| f.name).collect();
            return Err(CliErr::usage(
                "invalid_arguments",
                format!(
                    "用法：config set <key> <value> [--json]。合法字段：{}。",
                    names.join("、")
                ),
            ));
        }

        let input_key = args[0].trim();
        let Some(field) = CONFIG_FIELDS
            .iter()
            .find(|f| f.name.eq_ignore_ascii_case(input_key))
        else {
            let names: Vec<&str> = CONFIG_FIELDS.iter().map(|f| f.name).collect();
            return Err(CliErr::usage(
                "unknown_config_key",
                format!(
                    "未知的配置字段“{input_key}”。合法字段：{}。",
                    names.join("、")
                ),
            ));
        };

        let canonical_key = field.name;
        let raw_value = args[1].trim();
        if raw_value.is_empty() && canonical_key != "audioHaptics.executablePath" {
            return Err(CliErr::usage(
                "invalid_config_value",
                format!("配置字段 {canonical_key} 的值不能为空。"),
            ));
        }

        let (config_path, _) = self.resolve_paths(options);
        let store = ConfigStore::new(&config_path);
        let mut config = store.load().map_err(map_store_err)?;

        let (previous_value, new_value) = apply_config_field(&mut config, canonical_key, raw_value)?;

        let errors = ConfigValidator::validate(&config);
        if !errors.is_empty() {
            return Err(CliErr::usage(
                "config_validation_failed",
                format!("配置校验失败：{}", errors.join("；")),
            ));
        }

        store.save(&config).map_err(map_store_err)?;

        let path_str = config_path.to_string_lossy().into_owned();
        if self.json {
            self.write_json(&json!({
                "ok": true,
                "command": "config set",
                "key": canonical_key,
                "value": new_value,
                "previousValue": previous_value,
                "configPath": path_str,
                "config": config,
                "hotReload": true,
                "message": "已保存；运行中的 desk-daemon 会自动热重载，无需重启。",
            }));
        } else {
            let _ = writeln!(
                self.stdout,
                "已设置 {canonical_key}：{} → {}。",
                format_json_scalar(&previous_value),
                format_json_scalar(&new_value)
            );
            let _ = writeln!(self.stdout, "配置已原子保存：{path_str}");
            let _ = writeln!(self.stdout, "运行中的 desk-daemon 会自动热重载，无需重启。");
        }

        Ok(0)
    }

    fn run_config_bind(&mut self, args: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        let mut positional = Vec::new();
        let mut layer = "base";

        let mut i = 0;
        while i < args.len() {
            let arg = &args[i];
            if is_option(arg, "--layer") {
                if i + 1 >= args.len() {
                    return Err(CliErr::usage(
                        "missing_option_value",
                        "--layer 需要一个层名称：base、leftTrigger 或 lt。",
                    ));
                }
                i += 1;
                layer = parse_bind_layer(&args[i])?;
            } else if let Some(rest_val) = strip_prefix_ignore_ascii_case(arg, "--layer=") {
                layer = parse_bind_layer(rest_val)?;
            } else if arg.starts_with('-') {
                return Err(CliErr::usage(
                    "unknown_option",
                    format!("未知的 config bind 选项“{arg}”。可用：--layer base|leftTrigger|lt、--json。"),
                ));
            } else {
                positional.push(arg.clone());
            }
            i += 1;
        }

        if positional.len() < 2 {
            return Err(CliErr::usage(
                "invalid_arguments",
                r#"用法：config bind <button> <action> [--layer base|leftTrigger|lt] [--json]。示例：config bind R1 "MouseButton: Left" --json。"#,
            ));
        }

        let requested_button = positional[0].trim().to_string();
        let action_text = positional[1..].join(" ").trim().to_string();

        let Some(button) = ControllerButtonCatalog::try_parse_name(&requested_button) else {
            return Err(CliErr::usage(
                "invalid_button",
                format!(
                    "未知的手柄按键“{requested_button}”。合法按钮（规范名或别名）：{}；常用别名：R1→RightShoulder、L1→LeftShoulder、X→West、A→South。",
                    ControllerButtonCatalog::canonical_names().join("、")
                ),
            ));
        };

        let Some(binding) = ActionBinding::try_parse(&action_text).filter(|b| b.is_valid()) else {
            return Err(CliErr::usage(
                "invalid_action_binding",
                format!(
                    "无法解析动作绑定“{action_text}”。合法格式：\"MouseButton: Left\"、\"Key: RightControl\"、\"Key: Backspace\"、\"None\"；键名支持忽略大小写的别名（例如 Key: rctrl → Key: RightControl）。"
                ),
            ));
        };

        let canonical_button = ControllerButtonCatalog::get_canonical_name(button).to_string();
        let (config_path, _) = self.resolve_paths(options);
        let store = ConfigStore::new(&config_path);
        let mut config = store.load().map_err(map_store_err)?;
        let is_lt_layer = layer == "leftTrigger";

        if is_lt_layer {
            let mut next_bindings = BTreeMap::new();
            for (k, v) in &config.left_trigger_hold.bindings {
                if ControllerButtonCatalog::try_parse_name(k) == Some(button) {
                    continue;
                }
                next_bindings.insert(k.clone(), *v);
            }
            if !binding.is_none() {
                next_bindings.insert(canonical_button.clone(), binding);
            }
            config.left_trigger_hold.bindings = next_bindings;
        } else {
            let mut next_bindings = BTreeMap::new();
            for (k, v) in &config.bindings {
                if ControllerButtonCatalog::try_parse_name(k) == Some(button) {
                    continue;
                }
                next_bindings.insert(k.clone(), *v);
            }
            next_bindings.insert(canonical_button.clone(), binding);
            config.bindings = next_bindings;
        }

        let errors = ConfigValidator::validate(&config);
        if !errors.is_empty() {
            return Err(CliErr::usage(
                "config_validation_failed",
                format!("配置校验失败：{}", errors.join("；")),
            ));
        }

        store.save(&config).map_err(map_store_err)?;

        let canonical_action = if binding.is_none() {
            "None".to_string()
        } else {
            binding.to_string()
        };
        let path_str = config_path.to_string_lossy().into_owned();

        if self.json {
            let message = if is_lt_layer && binding.is_none() {
                "已从 LT 组合键层移除该绑定（回落基础层）；运行中的 desk-daemon 会自动热重载，无需重启。"
            } else {
                "绑定已保存；运行中的 desk-daemon 会自动热重载，无需重启。"
            };
            self.write_json(&json!({
                "ok": true,
                "command": "config bind",
                "layer": layer,
                "button": canonical_button,
                "requestedButton": requested_button,
                "action": canonical_action,
                "binding": canonical_action,
                "isNone": binding.is_none(),
                "bindingsCount": config.count_effective_bindings(),
                "leftTriggerBindingsCount": config.count_effective_left_trigger_bindings(),
                "configPath": path_str,
                "config": config,
                "hotReload": true,
                "message": message,
            }));
        } else {
            let target = if requested_button.eq_ignore_ascii_case(&canonical_button) {
                canonical_button.clone()
            } else {
                format!("{requested_button}（{canonical_button}）")
            };
            if is_lt_layer {
                if binding.is_none() {
                    let _ = writeln!(
                        self.stdout,
                        "已清除 LT 组合键层 {target} 的绑定（回落基础层；LT 层剩余 {} 条）。",
                        config.count_effective_left_trigger_bindings()
                    );
                } else {
                    let _ = writeln!(
                        self.stdout,
                        "已绑定 LT 组合键层 {target} → {canonical_action}（LT 层有效绑定 {} 条）。",
                        config.count_effective_left_trigger_bindings()
                    );
                }
            } else {
                let _ = writeln!(
                    self.stdout,
                    "已绑定 {target} → {canonical_action}（有效绑定 {} 条）。",
                    config.count_effective_bindings()
                );
            }
            let _ = writeln!(self.stdout, "配置已原子保存：{path_str}");
            let _ = writeln!(self.stdout, "运行中的 desk-daemon 会自动热重载，无需重启。");
        }

        Ok(0)
    }

    fn run_config_reset(&mut self, args: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        reject_extra_arguments(args, "config reset")?;
        let (config_path, _) = self.resolve_paths(options);
        let store = ConfigStore::new(&config_path);
        let defaults = store.reset_to_default().map_err(map_store_err)?;
        let path_str = config_path.to_string_lossy().into_owned();

        if self.json {
            self.write_json(&json!({
                "ok": true,
                "command": "config reset",
                "configPath": path_str,
                "config": defaults,
                "bindingsCount": defaults.count_effective_bindings(),
                "hotReload": true,
                "message": "已重置为默认一期配置；运行中的 desk-daemon 会自动热重载，无需重启。",
            }));
        } else {
            let _ = writeln!(
                self.stdout,
                "已重置为默认一期配置（有效绑定 {} 条）。",
                defaults.count_effective_bindings()
            );
            let _ = writeln!(self.stdout, "配置已原子保存：{path_str}");
            let _ = writeln!(self.stdout, "运行中的 desk-daemon 会自动热重载，无需重启。");
        }
        Ok(0)
    }

    fn write_config_summary(&mut self, config: &AppConfig, config_path: &Path) {
        let _ = writeln!(self.stdout, "配置路径：{}", config_path.display());
        let _ = writeln!(self.stdout, "配置版本（schemaVersion）：{}", config.schema_version);
        let _ = writeln!(self.stdout, "开机自启标记（autoStart）：{}", config.auto_start);
        let _ = writeln!(
            self.stdout,
            "Steam 共存模式（steamCoexistenceMode）：{:?}",
            config.steam_coexistence_mode
        );
        let _ = writeln!(self.stdout, "鼠标灵敏度（mouseSensitivity）：{}", config.mouse_sensitivity);
        let _ = writeln!(self.stdout, "鼠标死区（mouseDeadzone）：{}", config.mouse_deadzone);
        let _ = writeln!(self.stdout, "滚轮灵敏度（scrollSensitivity）：{}", config.scroll_sensitivity);
        let _ = writeln!(
            self.stdout,
            "反转垂直滚动（invertVerticalScroll）：{}",
            config.invert_vertical_scroll
        );
        let _ = writeln!(
            self.stdout,
            "反转水平滚动（invertHorizontalScroll）：{}",
            config.invert_horizontal_scroll
        );
        let _ = writeln!(
            self.stdout,
            "触控板震动反馈（trackpadHapticsEnabled）：{}",
            config.trackpad_haptics_enabled
        );
        let _ = writeln!(
            self.stdout,
            "触控板震动强度（trackpadHapticsStrength）：{:?}",
            config.trackpad_haptics_strength
        );
        let _ = writeln!(
            self.stdout,
            "音频转震动路径（audioHaptics.executablePath）：{}",
            if config.audio_haptics.executable_path.is_empty() {
                "（未配置）"
            } else {
                &config.audio_haptics.executable_path
            }
        );
        let _ = writeln!(
            self.stdout,
            "音频转震动禁止 Lizard 兜底（audioHaptics.disableLizardRescue）：{}",
            config.audio_haptics.disable_lizard_rescue
        );
        let _ = writeln!(
            self.stdout,
            "LT 组合键层（leftTriggerHold.enabled）：{}（有效绑定 {} 条）",
            config.left_trigger_hold.enabled,
            config.count_effective_left_trigger_bindings()
        );
        let _ = writeln!(
            self.stdout,
            "有效绑定数：{} / 总条目 {}",
            config.count_effective_bindings(),
            config.bindings.len()
        );

        let _ = writeln!(self.stdout, "绑定：");
        if config.bindings.is_empty() {
            let _ = writeln!(self.stdout, "  （无）");
        } else {
            for (k, v) in &config.bindings {
                let label = match ControllerButtonCatalog::try_parse_name(k) {
                    Some(btn) => format!("{k}（{}）", ControllerButtonCatalog::get_friendly_name(btn)),
                    None => k.clone(),
                };
                let _ = writeln!(self.stdout, "  {label} -> {v}");
            }
        }

        let _ = writeln!(self.stdout, "LT 组合键层绑定：");
        if config.left_trigger_hold.bindings.is_empty() {
            let _ = writeln!(self.stdout, "  （无）");
        } else {
            for (k, v) in &config.left_trigger_hold.bindings {
                let label = match ControllerButtonCatalog::try_parse_name(k) {
                    Some(btn) => format!("{k}（{}）", ControllerButtonCatalog::get_friendly_name(btn)),
                    None => k.clone(),
                };
                let _ = writeln!(self.stdout, "  LT + {label} -> {v}");
            }
        }
    }

    // ------------------------------------------------------------------
    // schema
    // ------------------------------------------------------------------

    fn run_schema(&mut self, rest: &[String]) -> Result<i32, CliErr> {
        reject_extra_arguments(rest, "schema")?;
        if self.json {
            self.write_json(&build_schema_json());
        } else {
            let _ = write!(self.stdout, "{}", build_schema_human());
        }
        Ok(0)
    }

    // ------------------------------------------------------------------
    // sync-steam
    // ------------------------------------------------------------------

    fn run_sync_steam(&mut self, rest: &[String], options: &GlobalOptions) -> Result<i32, CliErr> {
        let mut dry_run_flag = false;
        let mut apply_flag = false;
        let mut inspect = false;
        let mut template_mode = SteamTemplateMode::Mapped;
        let mut steam_dir: Option<String> = None;

        let mut i = 0;
        while i < rest.len() {
            let arg = &rest[i];
            if is_option(arg, "--dry-run") {
                dry_run_flag = true;
            } else if is_option(arg, "--apply") {
                apply_flag = true;
            } else if is_option(arg, "--inspect") {
                inspect = true;
            } else if is_option(arg, "--mode") {
                if i + 1 >= rest.len() {
                    return Err(CliErr::usage(
                        "missing_option_value",
                        "--mode 需要一个值：mapped 或 blank。",
                    ));
                }
                i += 1;
                template_mode = parse_steam_template_mode(&rest[i])?;
            } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--mode=") {
                template_mode = parse_steam_template_mode(val)?;
            } else if is_option(arg, "--steam-dir") {
                if i + 1 >= rest.len() {
                    return Err(CliErr::usage(
                        "missing_option_value",
                        "--steam-dir 需要一个 Steam 安装目录路径。",
                    ));
                }
                i += 1;
                if rest[i].trim().is_empty() {
                    return Err(CliErr::usage(
                        "invalid_option_value",
                        "--steam-dir 的路径不能为空。",
                    ));
                }
                steam_dir = Some(rest[i].clone());
            } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--steam-dir=") {
                if val.trim().is_empty() {
                    return Err(CliErr::usage(
                        "invalid_option_value",
                        "--steam-dir 的路径不能为空。",
                    ));
                }
                steam_dir = Some(val.to_string());
            } else if arg.starts_with('-') {
                return Err(CliErr::usage(
                    "unknown_option",
                    format!(
                        "未知的 sync-steam 选项“{arg}”。可用：--dry-run、--apply、--inspect、--steam-dir <path>、--mode mapped|blank、--json。"
                    ),
                ));
            } else {
                return Err(CliErr::usage(
                    "invalid_arguments",
                    format!("sync-steam 不接受多余参数“{arg}”。"),
                ));
            }
            i += 1;
        }

        if dry_run_flag && apply_flag {
            return Err(CliErr::usage(
                "conflicting_options",
                "--dry-run 与 --apply 不能同时使用。",
            ));
        }

        let resolved_steam_dir: Option<PathBuf> = match steam_dir {
            Some(ref s) => Some(PathBuf::from(s)),
            None => detect_steam_install_dir_with(|| self.env.read_steam_registry_hint()),
        };

        let sync_requested = apply_flag || dry_run_flag || !inspect;
        if !sync_requested {
            let report = inspect_current_desktop_layouts(resolved_steam_dir.as_deref());
            if self.json {
                self.write_json(&json!({
                    "ok": true,
                    "command": "sync-steam",
                    "mode": "inspect",
                    "readOnly": true,
                    "steamDir": report.steam_directory,
                    "steamDirectory": report.steam_directory,
                    "steamDirectoryExists": report.steam_directory_exists,
                    "warnings": report.warnings,
                    "inspection": report,
                }));
            } else {
                self.write_inspection_report(&report);
            }
            return Ok(0);
        }

        let dry_run = !apply_flag;
        let (config_path, _) = self.resolve_paths(options);
        let store = ConfigStore::new(&config_path);
        let effective_config = if dry_run || !config_path.exists() {
            let (cfg, _, valid, load_err) = load_config_for_status(&config_path);
            if !valid {
                if let Some(err) = load_err {
                    let _ = writeln!(
                        self.stderr,
                        "警告：当前配置文件校验未通过，同步预览回退默认一期配置。原因：{err}"
                    );
                }
            }
            cfg
        } else {
            let load = store.load_with_result().map_err(map_store_err)?;
            if load.recovered_from_corrupt_file {
                let backup = load
                    .backup_path
                    .as_ref()
                    .map(|p| p.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "（未知路径）".to_string());
                let _ = writeln!(
                    self.stderr,
                    "警告：原配置文件损坏，已备份到 {backup}，并回退默认一期配置。原因：{}",
                    load.error.as_deref().unwrap_or("")
                );
            }
            load.config
        };

        let adaptation = adapt_config(&effective_config);
        let result = sync_template_to_steam(
            &adaptation.profile,
            dry_run,
            resolved_steam_dir.as_deref(),
            None,
            template_mode,
        )
        .map_err(|err| match err {
            SteamSyncError::SteamDirNotFound(msg) => CliErr::op("steam_dir_not_found", msg),
            SteamSyncError::Io { path, source } => CliErr::op(
                "steam_sync_io_failed",
                format!("写入或读取 Steam 模板失败（{}）：{source}", path.display()),
            ),
            other => CliErr::op("steam_sync_failed", other.to_string()),
        })?;

        let inspection = if inspect {
            Some(inspect_current_desktop_layouts(
                resolved_steam_dir.as_deref(),
            ))
        } else {
            None
        };

        let resolved_root = resolve_steam_root_from_target(&result.target_path);
        let mut warnings = Vec::new();
        if template_mode != SteamTemplateMode::BlankPassthrough {
            for w in &adaptation.warnings {
                if !w.trim().is_empty() && !warnings.contains(w) {
                    warnings.push(w.clone());
                }
            }
        }
        for w in &result.warnings {
            if !w.trim().is_empty() && !warnings.contains(w) {
                warnings.push(w.clone());
            }
        }

        let mode = if inspect {
            if apply_flag {
                "inspect+apply"
            } else {
                "inspect+dry-run"
            }
        } else if apply_flag {
            "apply"
        } else {
            "dry-run"
        };

        let mapped_count = adaptation.mapped_count();

        if self.json {
            let mut map = Map::new();
            map.insert("ok".to_string(), json!(true));
            map.insert("command".to_string(), json!("sync-steam"));
            map.insert("mode".to_string(), json!(mode));
            map.insert("dryRun".to_string(), json!(result.dry_run));
            map.insert("written".to_string(), json!(result.written));
            map.insert("verified".to_string(), json!(result.verified));
            map.insert(
                "templateMode".to_string(),
                json!(format!("{:?}", result.template_mode)),
            );
            map.insert("steamDir".to_string(), json!(resolved_root));
            map.insert("steamDirectory".to_string(), json!(resolved_root));
            map.insert("targetPath".to_string(), json!(result.target_path));
            map.insert("baselineSource".to_string(), json!(result.baseline_source));
            map.insert("diffSummary".to_string(), json!(result.diff_summary));
            map.insert("generatedVdf".to_string(), json!(result.generated_vdf));
            map.insert(
                "appliedBindings".to_string(),
                json!(result.applied_bindings),
            );
            map.insert(
                "appliedTrackpadModes".to_string(),
                json!(result.applied_trackpad_modes),
            );
            map.insert("warnings".to_string(), json!(warnings));
            map.insert("nextStepGuide".to_string(), json!(result.next_step_guide));
            map.insert("profile".to_string(), json!(adaptation.profile));
            map.insert("mapping".to_string(), json!(adaptation.slots));
            map.insert("mappedBindingCount".to_string(), json!(mapped_count));
            map.insert(
                "configPath".to_string(),
                json!(config_path.to_string_lossy().into_owned()),
            );
            if let Some(ref insp) = inspection {
                map.insert("inspection".to_string(), json!(insp));
            }
            self.write_json(&Value::Object(map));
        } else {
            let _ = writeln!(
                self.stdout,
                "{}",
                if result.dry_run {
                    "sync-steam：dry-run 预览（未写入任何文件）"
                } else {
                    "sync-steam：已写入并校验 Steam 桌面模板"
                }
            );
            let _ = writeln!(self.stdout, "Steam 目录：{resolved_root}");
            let _ = writeln!(self.stdout, "目标文件：{}", result.target_path);
            let _ = writeln!(self.stdout, "基线来源：{}", result.baseline_source);
            let _ = writeln!(
                self.stdout,
                "模板模式：{}",
                if result.template_mode == SteamTemplateMode::BlankPassthrough {
                    "blank（全清零透传，配仅游戏时礼让）"
                } else {
                    "mapped（同步布局，配开 Steam 即礼让）"
                }
            );
            let _ = writeln!(
                self.stdout,
                "是否写入：{}；是否通过校验：{}",
                if result.written { "是" } else { "否" },
                if result.verified { "是" } else { "否" }
            );
            let _ = writeln!(
                self.stdout,
                "槽位映射：{mapped_count}/{} 个槽位直接来自当前配置",
                adaptation.slots.len()
            );
            if !warnings.is_empty() {
                let _ = writeln!(self.stdout, "警告：");
                for w in &warnings {
                    let _ = writeln!(self.stdout, "  - {w}");
                }
            }
            let _ = writeln!(self.stdout, "差异摘要：");
            let _ = writeln!(self.stdout, "{}", result.diff_summary);
            let _ = writeln!(self.stdout, "Steam 内后续步骤：");
            for step in &result.next_step_guide {
                let _ = writeln!(self.stdout, "  {step}");
            }
            if let Some(ref insp) = inspection {
                let _ = writeln!(self.stdout);
                self.write_inspection_report(insp);
            }
            if result.dry_run {
                let _ = writeln!(
                    self.stdout,
                    "提示：dry-run 为安全默认，只读不落盘；确认无误后加 --apply 才会真正写入 Steam 模板目录。"
                );
            }
        }

        Ok(0)
    }

    fn write_inspection_report(&mut self, report: &SteamDesktopLayoutReport) {
        let _ = writeln!(self.stdout, "Steam 桌面布局只读巡检报告（未写入任何文件）");
        let _ = writeln!(self.stdout, "==============================================");
        let _ = writeln!(
            self.stdout,
            "Steam 目录：{}（{}）",
            report.steam_directory.as_deref().unwrap_or("（未确定）"),
            if report.steam_directory_exists {
                "存在"
            } else {
                "不存在"
            }
        );
        let _ = writeln!(
            self.stdout,
            "账号目录：{}",
            if report.account_ids.is_empty() {
                "（无）".to_string()
            } else {
                report.account_ids.join("、")
            }
        );
        let account_name_suffix = report
            .current_account_name
            .as_deref()
            .filter(|s| !s.trim().is_empty())
            .map(|n| format!("（{n}）"))
            .unwrap_or_default();
        let _ = writeln!(
            self.stdout,
            "当前账号：{}{account_name_suffix}",
            report.current_account_id.as_deref().unwrap_or("（无法确定）")
        );
        let _ = writeln!(
            self.stdout,
            "configset_controller_triton.vdf：{}；条目数 {}；含 413080 条目：{}",
            if report.triton_config_set_present {
                "存在"
            } else {
                "不存在"
            },
            report.triton_config_set_entry_count,
            if report.triton_config_set_has_413080_entry {
                "是"
            } else {
                "否"
            }
        );
        let _ = writeln!(
            self.stdout,
            "生效桌面布局：{}",
            report.effective_layout_path.as_deref().unwrap_or("（无）")
        );
        let _ = writeln!(
            self.stdout,
            "实际 controller_type：{}；是否 controller_triton：{}；是否已全清零：{}",
            report.actual_controller_type.as_deref().unwrap_or("（缺失）"),
            if report.effective_layout_is_triton {
                "是"
            } else {
                "否"
            },
            if report.effective_layout_is_blank {
                "是"
            } else {
                "否"
            }
        );
        if !report.key_summaries.is_empty() {
            let _ = writeln!(self.stdout, "Default 预设键位摘要：");
            for s in &report.key_summaries {
                let mapped = s
                    .canonical_action
                    .as_deref()
                    .map(|a| format!(" → {a}"))
                    .unwrap_or_else(|| "（无法映射）".to_string());
                let _ = writeln!(
                    self.stdout,
                    "  {}（{}）：{}{mapped}",
                    s.input, s.vdf_input, s.binding_text
                );
            }
        }
        if !report.unsupported_items.is_empty() {
            let _ = writeln!(self.stdout, "不支持项：");
            for item in &report.unsupported_items {
                let _ = writeln!(self.stdout, "  - {item}");
            }
        }
        if !report.warnings.is_empty() {
            let _ = writeln!(self.stdout, "警告：");
            for w in &report.warnings {
                let _ = writeln!(self.stdout, "  - {w}");
            }
        }
    }

    // ------------------------------------------------------------------
    // autostart
    // ------------------------------------------------------------------

    fn run_autostart(&mut self, rest: &[String]) -> Result<i32, CliErr> {
        let Some((sub, args)) = rest.split_first() else {
            return Err(CliErr::usage(
                "missing_subcommand",
                "autostart 需要子命令：status、xml、on、off。运行 desk-daemon.exe help autostart 查看用法。",
            ));
        };

        let sub_lower = sub.to_ascii_lowercase();
        if sub_lower == "help" {
            let _ = write!(self.stdout, "{}", build_autostart_help());
            return Ok(0);
        }

        if !matches!(sub_lower.as_str(), "status" | "xml" | "on" | "off") {
            return Err(CliErr::usage(
                "unknown_command",
                format!("未知的 autostart 子命令“{sub}”。合法子命令：status、xml、on、off。"),
            ));
        }

        let exe_path = self.parse_exe_option(args)?;
        let exe_str = exe_path.to_string_lossy().into_owned();

        match sub_lower.as_str() {
            "status" => {
                let enabled = self
                    .env
                    .is_autostart_enabled(&exe_path)
                    .map_err(|e| CliErr::op("autostart_query_failed", format!("查询计划任务自启状态失败：{e}")))?;
                if self.json {
                    self.write_json(&json!({
                        "ok": true,
                        "command": "autostart status",
                        "enabled": enabled,
                        "taskName": ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
                        "exePath": exe_str,
                    }));
                } else {
                    let _ = writeln!(
                        self.stdout,
                        "计划任务：{}",
                        ScheduledTaskAutoStart::DEFAULT_TASK_NAME
                    );
                    let _ = writeln!(
                        self.stdout,
                        "是否启用：{}",
                        if enabled { "已启用" } else { "未启用" }
                    );
                    let _ = writeln!(self.stdout, "主程序路径：{exe_str}");
                }
                Ok(0)
            }
            "xml" => {
                let xml = self
                    .env
                    .build_autostart_xml(&exe_path)
                    .map_err(|e| CliErr::op("autostart_xml_failed", format!("生成计划任务 XML 失败：{e}")))?;
                if self.json {
                    self.write_json(&json!({
                        "ok": true,
                        "command": "autostart xml",
                        "taskName": ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
                        "exePath": exe_str,
                        "xml": xml,
                    }));
                } else {
                    let _ = writeln!(self.stdout, "{xml}");
                }
                Ok(0)
            }
            "on" | "off" => {
                let enable = sub_lower == "on";
                let verb = if enable { "启用" } else { "关闭" };
                if !self.env.is_administrator() {
                    let cmd_hint = format!(
                        r#"desk-daemon.exe autostart {} --exe "{exe_str}""#,
                        if enable { "on" } else { "off" }
                    );
                    return Err(CliErr::op(
                        "permission_denied",
                        format!(
                            "{verb}开机自启需要管理员权限：请以管理员身份打开 PowerShell 或终端后重试（{cmd_hint}）。当前进程不是管理员，未做任何更改。"
                        ),
                    ));
                }

                let res = if enable {
                    self.env.enable_autostart(&exe_path)
                } else {
                    self.env.disable_autostart(&exe_path)
                };
                res.map_err(|e| {
                    CliErr::op(
                        "autostart_failed",
                        format!("{verb}开机自启失败（该操作需要管理员权限，失败时不会做任何更改）：{e}"),
                    )
                })?;

                let message = if enable {
                    "已注册并启用开机登录后的提权计划任务自启。"
                } else {
                    "已关闭并移除开机计划任务自启（若任务本来不存在则视为成功）。"
                };

                if self.json {
                    self.write_json(&json!({
                        "ok": true,
                        "command": format!("autostart {}", if enable { "on" } else { "off" }),
                        "enabled": enable,
                        "taskName": ScheduledTaskAutoStart::DEFAULT_TASK_NAME,
                        "exePath": exe_str,
                        "message": message,
                    }));
                } else {
                    let _ = writeln!(self.stdout, "{message}");
                    let _ = writeln!(
                        self.stdout,
                        "计划任务：{}",
                        ScheduledTaskAutoStart::DEFAULT_TASK_NAME
                    );
                    let _ = writeln!(self.stdout, "主程序路径：{exe_str}");
                }
                Ok(0)
            }
            _ => unreachable!(),
        }
    }

    fn parse_exe_option(&self, args: &[String]) -> Result<PathBuf, CliErr> {
        let mut exe: Option<String> = None;
        let mut i = 0;
        while i < args.len() {
            let arg = &args[i];
            if is_option(arg, "--exe") {
                if i + 1 >= args.len() {
                    return Err(CliErr::usage(
                        "missing_option_value",
                        "--exe 需要一个程序路径参数。",
                    ));
                }
                i += 1;
                if args[i].trim().is_empty() {
                    return Err(CliErr::usage(
                        "invalid_option_value",
                        "--exe 的路径不能为空。",
                    ));
                }
                exe = Some(args[i].clone());
            } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--exe=") {
                if val.trim().is_empty() {
                    return Err(CliErr::usage(
                        "invalid_option_value",
                        "--exe 的路径不能为空。",
                    ));
                }
                exe = Some(val.to_string());
            } else if arg.starts_with('-') {
                return Err(CliErr::usage(
                    "unknown_option",
                    format!("未知的 autostart 选项“{arg}”。可用：--exe <path>、--json。"),
                ));
            } else {
                return Err(CliErr::usage(
                    "invalid_arguments",
                    format!("autostart 不接受多余参数“{arg}”。"),
                ));
            }
            i += 1;
        }

        let raw = match exe {
            Some(p) => PathBuf::from(p.trim()),
            None => self.env.default_exe_path().map_err(|e| {
                CliErr::op(
                    "exe_path_error",
                    format!("无法确定默认程序路径：{e}"),
                )
            })?,
        };
        Ok(normalize_absolute_path(&raw))
    }

    // ------------------------------------------------------------------
    // audio-haptics
    // ------------------------------------------------------------------

    fn run_audio_haptics(
        &mut self,
        rest: &[String],
        options: &GlobalOptions,
    ) -> Result<i32, CliErr> {
        let Some((sub, args)) = rest.split_first() else {
            return Err(CliErr::usage(
                "missing_subcommand",
                "audio-haptics 需要子命令：status、start、stop。运行 desk-daemon.exe help audio-haptics 查看用法。",
            ));
        };

        let sub_lower = sub.to_ascii_lowercase();
        if sub_lower == "help" {
            let _ = write!(self.stdout, "{}", build_audio_haptics_help());
            return Ok(0);
        }

        if !matches!(sub_lower.as_str(), "status" | "start" | "stop") {
            return Err(CliErr::usage(
                "unknown_command",
                format!("未知的 audio-haptics 子命令“{sub}”。合法子命令：status、start、stop。"),
            ));
        }

        reject_extra_arguments(args, &format!("audio-haptics {sub_lower}"))?;

        let (config_path, _) = self.resolve_paths(options);
        let (config, _, valid, load_err) = load_config_for_status(&config_path);
        if !valid {
            if let Some(err) = load_err {
                let _ = writeln!(
                    self.stderr,
                    "警告：当前配置文件校验未通过，audio-haptics 将按默认配置执行。原因：{err}"
                );
            }
        }

        let audio_cfg = &config.audio_haptics;
        let status = match sub_lower.as_str() {
            "status" => self.env.get_audio_haptics_status(audio_cfg),
            "start" => self.env.start_audio_haptics(audio_cfg),
            _ => self.env.stop_audio_haptics(audio_cfg),
        };

        if sub_lower == "start" && !status.is_running {
            let code = if status.file_exists {
                "audio_haptics_start_failed"
            } else {
                "audio_haptics_not_found"
            };
            return Err(CliErr::op(code, status.message));
        }

        if sub_lower == "stop" && status.is_running {
            return Err(CliErr::op("audio_haptics_stop_failed", status.message));
        }

        let config_path_str = config_path.to_string_lossy().into_owned();
        if self.json {
            self.write_json(&json!({
                "ok": true,
                "command": format!("audio-haptics {sub_lower}"),
                "isRunning": status.is_running,
                "pid": status.pid,
                "executablePath": status.executable_path,
                "fileExists": status.file_exists,
                "hasAutoInstallUsbpcapWarning": status.has_auto_install_usbpcap_warning,
                "disableLizardRescue": audio_cfg.disable_lizard_rescue,
                "message": status.message,
                "configPath": config_path_str,
            }));
        } else {
            let state_text = if status.is_running {
                match status.pid {
                    Some(pid) => format!("运行中（PID {pid}）"),
                    None => "运行中".to_string(),
                }
            } else if status.file_exists {
                "已停止".to_string()
            } else {
                "未找到程序".to_string()
            };
            let _ = writeln!(self.stdout, "音频转震动状态：{state_text}");
            let _ = writeln!(
                self.stdout,
                "可执行文件路径：{}",
                if status.executable_path.is_empty() {
                    "（未配置）"
                } else {
                    &status.executable_path
                }
            );
            let _ = writeln!(
                self.stdout,
                "文件存在：{}",
                if status.file_exists { "是" } else { "否" }
            );
            let _ = writeln!(
                self.stdout,
                "注入 SC_LIZARD_RESCUE=0：{}",
                if audio_cfg.disable_lizard_rescue {
                    "是"
                } else {
                    "否"
                }
            );
            if status.has_auto_install_usbpcap_warning {
                let _ = writeln!(
                    self.stdout,
                    "提示：同目录存在 USBPcapSetup-*.exe；若无需原生 USB 接管建议移走，并推荐使用「SC触觉反馈纯净模式」预设。"
                );
            }
            let _ = writeln!(self.stdout, "说明：{}", status.message);
        }

        Ok(0)
    }

    // ------------------------------------------------------------------
    // probe
    // ------------------------------------------------------------------

    fn run_probe(&mut self, rest: &[String]) -> Result<i32, CliErr> {
        let mut seconds = 2.0f64;
        let mut i = 0;
        while i < rest.len() {
            let arg = &rest[i];
            if is_option(arg, "--seconds") {
                if i + 1 >= rest.len() {
                    return Err(CliErr::usage(
                        "missing_option_value",
                        "--seconds 需要一个秒数（默认 2，上限 30）。",
                    ));
                }
                i += 1;
                seconds = parse_probe_seconds(&rest[i])?;
            } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--seconds=") {
                seconds = parse_probe_seconds(val)?;
            } else if arg.starts_with('-') {
                return Err(CliErr::usage(
                    "unknown_option",
                    format!("未知的 probe 选项“{arg}”。可用：--seconds <n>、--json。"),
                ));
            } else {
                return Err(CliErr::usage(
                    "invalid_arguments",
                    format!("probe 不接受多余参数“{arg}”。"),
                ));
            }
            i += 1;
        }

        let res = self.env.probe_controllers(seconds);
        let ok = res
            .last_error
            .as_deref()
            .is_none_or(|s| s.trim().is_empty());

        if self.json {
            let mut map = Map::new();
            map.insert("ok".to_string(), json!(ok));
            map.insert("command".to_string(), json!("probe"));
            map.insert("seconds".to_string(), json!(res.seconds));
            map.insert("pollCount".to_string(), json!(res.poll_count));
            map.insert("connected".to_string(), json!(res.connected));
            map.insert("deviceName".to_string(), json!(res.device_name));
            map.insert("buttons".to_string(), json!(res.buttons));
            map.insert("rawSdlButtons".to_string(), json!(res.raw_sdl_buttons));
            map.insert("leftTouchpad".to_string(), touchpad_json(res.left_touchpad));
            map.insert("rightTouchpad".to_string(), touchpad_json(res.right_touchpad));
            map.insert(
                "leftTouchpadMaxPressure".to_string(),
                json!(res.left_touchpad_max_pressure),
            );
            map.insert(
                "rightTouchpadMaxPressure".to_string(),
                json!(res.right_touchpad_max_pressure),
            );
            map.insert("lastError".to_string(), json!(res.last_error));
            if !ok {
                map.insert("error".to_string(), json!(res.last_error));
                map.insert("errorCode".to_string(), json!("probe_failed"));
            }
            self.write_json(&Value::Object(map));
        } else {
            let _ = writeln!(
                self.stdout,
                "手柄探测结果（采样 {} 秒，共轮询 {} 次）",
                res.seconds, res.poll_count
            );
            let _ = writeln!(
                self.stdout,
                "是否识别到手柄：{}",
                if res.connected { "是" } else { "否" }
            );
            let _ = writeln!(
                self.stdout,
                "设备名称：{}",
                if res.device_name.is_empty() {
                    "（无）"
                } else {
                    &res.device_name
                }
            );
            let _ = writeln!(
                self.stdout,
                "检测到的按下按钮：{}",
                if res.buttons.is_empty() {
                    "（无）".to_string()
                } else {
                    res.buttons.join("、")
                }
            );
            let raw_text = if res.raw_sdl_buttons.is_empty() {
                "（无）".to_string()
            } else {
                res.raw_sdl_buttons
                    .iter()
                    .map(|n| n.to_string())
                    .collect::<Vec<_>>()
                    .join("、")
            };
            let _ = writeln!(
                self.stdout,
                "检测到的原始 SDL_GamepadButton 编号（0..25）：{raw_text}"
            );
            let _ = writeln!(self.stdout, "{}", format_touchpad("左触控板", res.left_touchpad));
            let _ = writeln!(
                self.stdout,
                "左触控板最大 pressure：{:.3}",
                res.left_touchpad_max_pressure
            );
            let _ = writeln!(
                self.stdout,
                "{}",
                format_touchpad("右触控板", res.right_touchpad)
            );
            let _ = writeln!(
                self.stdout,
                "右触控板最大 pressure：{:.3}",
                res.right_touchpad_max_pressure
            );
            if let Some(ref err) = res.last_error {
                if !err.trim().is_empty() {
                    let _ = writeln!(self.stdout, "最后错误：{err}");
                }
            }
        }

        if !ok {
            let _ = writeln!(
                self.stderr,
                "错误：{}",
                res.last_error.as_deref().unwrap_or("手柄探测失败。")
            );
            return Ok(1);
        }

        Ok(0)
    }

    // ------------------------------------------------------------------
    // 输出与错误辅助
    // ------------------------------------------------------------------

    fn write_json<T: Serialize + ?Sized>(&mut self, value: &T) {
        if let Ok(text) = serde_json::to_string_pretty(value) {
            let _ = writeln!(self.stdout, "{text}");
            let _ = self.stdout.flush();
        }
    }

    fn fail(&mut self, error_code: &str, message: &str, exit_code: i32) -> i32 {
        let text = if message.trim().is_empty() {
            "命令执行失败。".to_string()
        } else {
            message.trim().to_string()
        };

        if self.json {
            self.write_json(&json!({
                "ok": false,
                "error": text,
                "errorCode": error_code,
            }));
        }

        let _ = writeln!(self.stderr, "错误：{text}");
        let _ = self.stderr.flush();
        exit_code
    }
}

fn parse_global_options(args: &[String]) -> Result<GlobalOptions, CliErr> {
    let mut tokens = Vec::new();
    let mut config_path: Option<String> = None;
    let mut status_path: Option<String> = None;
    let mut json = false;
    let mut help = false;
    let mut version = false;

    let mut i = 0;
    while i < args.len() {
        let arg = &args[i];
        if is_option(arg, "--json") {
            json = true;
        } else if is_option(arg, "-h") || is_option(arg, "--help") || arg == "/?" {
            help = true;
        } else if is_option(arg, "--version") || arg == "-V" {
            version = true;
        } else if is_option(arg, "--config") {
            if i + 1 >= args.len() {
                return Err(CliErr::usage(
                    "missing_option_value",
                    "--config 需要一个配置文件路径参数。",
                ));
            }
            i += 1;
            if args[i].trim().is_empty() {
                return Err(CliErr::usage(
                    "invalid_option_value",
                    "--config 的路径不能为空。",
                ));
            }
            config_path = Some(args[i].clone());
        } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--config=") {
            if val.trim().is_empty() {
                return Err(CliErr::usage(
                    "invalid_option_value",
                    "--config 的路径不能为空。",
                ));
            }
            config_path = Some(val.to_string());
        } else if is_option(arg, "--status") {
            if i + 1 >= args.len() {
                return Err(CliErr::usage(
                    "missing_option_value",
                    "--status 需要一个状态文件路径参数。",
                ));
            }
            i += 1;
            if args[i].trim().is_empty() {
                return Err(CliErr::usage(
                    "invalid_option_value",
                    "--status 的路径不能为空。",
                ));
            }
            status_path = Some(args[i].clone());
        } else if let Some(val) = strip_prefix_ignore_ascii_case(arg, "--status=") {
            if val.trim().is_empty() {
                return Err(CliErr::usage(
                    "invalid_option_value",
                    "--status 的路径不能为空。",
                ));
            }
            status_path = Some(val.to_string());
        } else {
            tokens.push(arg.clone());
        }
        i += 1;
    }

    Ok(GlobalOptions {
        tokens,
        config_path,
        status_path,
        json,
        help,
        version,
    })
}

fn load_config_for_status(config_path: &Path) -> (AppConfig, bool, bool, Option<String>) {
    if !config_path.exists() {
        return (DefaultConfig::create(), false, true, None);
    }

    let text = match fs::read_to_string(config_path) {
        Ok(t) => t,
        Err(err) => {
            return (
                DefaultConfig::create(),
                true,
                false,
                Some(format!("读取或解析配置文件失败：{err}")),
            );
        }
    };

    let mut parsed = match AppConfig::from_json_str(&text) {
        Ok(cfg) => cfg,
        Err(err) => {
            return (
                DefaultConfig::create(),
                true,
                false,
                Some(format!("读取或解析配置文件失败：{err}")),
            );
        }
    };

    let _ = ConfigMigrations::migrate_to_current(&mut parsed);
    let errors = ConfigValidator::validate(&parsed);
    if !errors.is_empty() {
        return (
            DefaultConfig::create(),
            true,
            false,
            Some(errors.join("；")),
        );
    }

    (parsed, true, true, None)
}

fn apply_config_field(
    config: &mut AppConfig,
    canonical_key: &str,
    raw_value: &str,
) -> Result<(Value, Value), CliErr> {
    match canonical_key {
        "mouseSensitivity" => {
            let parsed = parse_finite_f64(raw_value, canonical_key)?;
            let prev = json!(config.mouse_sensitivity);
            config.mouse_sensitivity = parsed;
            Ok((prev, json!(parsed)))
        }
        "mouseDeadzone" => {
            let parsed = parse_finite_f64(raw_value, canonical_key)?;
            let prev = json!(config.mouse_deadzone);
            config.mouse_deadzone = parsed;
            Ok((prev, json!(parsed)))
        }
        "scrollSensitivity" => {
            let parsed = parse_finite_f64(raw_value, canonical_key)?;
            let prev = json!(config.scroll_sensitivity);
            config.scroll_sensitivity = parsed;
            Ok((prev, json!(parsed)))
        }
        "invertVerticalScroll" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.invert_vertical_scroll);
            config.invert_vertical_scroll = parsed;
            Ok((prev, json!(parsed)))
        }
        "invertHorizontalScroll" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.invert_horizontal_scroll);
            config.invert_horizontal_scroll = parsed;
            Ok((prev, json!(parsed)))
        }
        "trackpadHapticsEnabled" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.trackpad_haptics_enabled);
            config.trackpad_haptics_enabled = parsed;
            Ok((prev, json!(parsed)))
        }
        "trackpadHapticsStrength" => {
            let parsed = parse_haptics_strength(raw_value)?;
            let prev = json!(format!("{:?}", config.trackpad_haptics_strength));
            config.trackpad_haptics_strength = parsed;
            Ok((prev, json!(format!("{parsed:?}"))))
        }
        "steamCoexistenceMode" => {
            let parsed = parse_coexistence_mode(raw_value)?;
            let prev = json!(format!("{:?}", config.steam_coexistence_mode));
            config.steam_coexistence_mode = parsed;
            Ok((prev, json!(format!("{parsed:?}"))))
        }
        "autoStart" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.auto_start);
            config.auto_start = parsed;
            Ok((prev, json!(parsed)))
        }
        "audioHaptics.executablePath" => {
            let prev = json!(config.audio_haptics.executable_path);
            config.audio_haptics.executable_path = raw_value.to_string();
            Ok((prev, json!(raw_value)))
        }
        "audioHaptics.disableLizardRescue" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.audio_haptics.disable_lizard_rescue);
            config.audio_haptics.disable_lizard_rescue = parsed;
            Ok((prev, json!(parsed)))
        }
        "leftTriggerHold.enabled" => {
            let parsed = parse_bool(raw_value, canonical_key)?;
            let prev = json!(config.left_trigger_hold.enabled);
            config.left_trigger_hold.enabled = parsed;
            Ok((prev, json!(parsed)))
        }
        _ => Err(CliErr::usage(
            "unknown_config_key",
            format!("未知的配置字段“{canonical_key}”。"),
        )),
    }
}

fn parse_finite_f64(raw: &str, field: &str) -> Result<f64, CliErr> {
    raw.parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .ok_or_else(|| {
            CliErr::usage(
                "invalid_config_value",
                format!("配置字段 {field} 需要有限数字（小数点使用 .），实际为“{raw}”。"),
            )
        })
}

fn parse_bool(raw: &str, field: &str) -> Result<bool, CliErr> {
    if raw.eq_ignore_ascii_case("true") {
        Ok(true)
    } else if raw.eq_ignore_ascii_case("false") {
        Ok(false)
    } else {
        Err(CliErr::usage(
            "invalid_config_value",
            format!("配置字段 {field} 只接受 true 或 false，实际为“{raw}”。"),
        ))
    }
}

fn parse_haptics_strength(raw: &str) -> Result<TrackpadHapticStrength, CliErr> {
    if raw.eq_ignore_ascii_case("Low") {
        Ok(TrackpadHapticStrength::Low)
    } else if raw.eq_ignore_ascii_case("Medium") {
        Ok(TrackpadHapticStrength::Medium)
    } else if raw.eq_ignore_ascii_case("High") {
        Ok(TrackpadHapticStrength::High)
    } else {
        Err(CliErr::usage(
            "invalid_config_value",
            format!("trackpadHapticsStrength 只接受 Low、Medium 或 High，实际为“{raw}”。"),
        ))
    }
}

fn parse_coexistence_mode(raw: &str) -> Result<SteamCoexistenceMode, CliErr> {
    if raw.eq_ignore_ascii_case("OffWhileSteam") {
        Ok(SteamCoexistenceMode::OffWhileSteam)
    } else if raw.eq_ignore_ascii_case("OffOnlyInGame") {
        Ok(SteamCoexistenceMode::OffOnlyInGame)
    } else if raw.eq_ignore_ascii_case("Manual") {
        Ok(SteamCoexistenceMode::Manual)
    } else {
        Err(CliErr::usage(
            "invalid_config_value",
            format!(
                "steamCoexistenceMode 只接受 OffWhileSteam、OffOnlyInGame 或 Manual，实际为“{raw}”。"
            ),
        ))
    }
}

fn parse_bind_layer(raw: &str) -> Result<&'static str, CliErr> {
    let trimmed = raw.trim();
    if trimmed.eq_ignore_ascii_case("base") {
        Ok("base")
    } else if trimmed.eq_ignore_ascii_case("leftTrigger") || trimmed.eq_ignore_ascii_case("lt") {
        Ok("leftTrigger")
    } else {
        Err(CliErr::usage(
            "invalid_option_value",
            format!("--layer 只接受 base、leftTrigger 或 lt，实际为“{raw}”。"),
        ))
    }
}

fn parse_steam_template_mode(raw: &str) -> Result<SteamTemplateMode, CliErr> {
    let trimmed = raw.trim();
    if trimmed.eq_ignore_ascii_case("mapped") {
        Ok(SteamTemplateMode::Mapped)
    } else if trimmed.eq_ignore_ascii_case("blank") {
        Ok(SteamTemplateMode::BlankPassthrough)
    } else {
        Err(CliErr::usage(
            "invalid_config_value",
            format!("sync-steam --mode 只接受 mapped 或 blank，实际为“{raw}”。"),
        ))
    }
}

fn parse_probe_seconds(raw: &str) -> Result<f64, CliErr> {
    let parsed = raw
        .trim()
        .parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .ok_or_else(|| {
            CliErr::usage(
                "invalid_seconds",
                "--seconds 需要一个数字（秒），例如 --seconds 2。",
            )
        })?;
    if parsed <= 0.0 {
        return Err(CliErr::usage("invalid_seconds", "--seconds 必须大于 0。"));
    }
    if parsed > 30.0 {
        return Err(CliErr::usage("invalid_seconds", "--seconds 上限为 30 秒。"));
    }
    Ok(parsed)
}

fn map_store_err(err: ConfigStoreError) -> CliErr {
    match err {
        ConfigStoreError::Validation(v) => CliErr::usage("config_validation_failed", v.to_string()),
        ConfigStoreError::Io(io_err) => {
            if io_err.kind() == std::io::ErrorKind::PermissionDenied {
                CliErr::op(
                    "access_denied",
                    format!("访问配置文件或目录被拒绝（请检查权限）：{io_err}"),
                )
            } else {
                CliErr::op("io_error", format!("文件读写失败：{io_err}"))
            }
        }
        ConfigStoreError::Serialize(s) => CliErr::op("unexpected_error", s.to_string()),
    }
}

fn reject_extra_arguments(args: &[String], command_name: &str) -> Result<(), CliErr> {
    if args.is_empty() {
        Ok(())
    } else {
        Err(CliErr::usage(
            "invalid_arguments",
            format!(
                "{command_name} 不接受额外参数：{}。运行 desk-daemon.exe help 查看用法。",
                args.join(" ")
            ),
        ))
    }
}

fn is_option(value: &str, option: &str) -> bool {
    value.eq_ignore_ascii_case(option)
}

fn strip_prefix_ignore_ascii_case<'a>(value: &'a str, prefix: &str) -> Option<&'a str> {
    let val_bytes = value.as_bytes();
    let pfx_bytes = prefix.as_bytes();
    if val_bytes.len() >= pfx_bytes.len()
        && val_bytes[..pfx_bytes.len()].eq_ignore_ascii_case(pfx_bytes)
    {
        Some(&value[pfx_bytes.len()..])
    } else {
        None
    }
}

fn format_steam_probe(probe: SteamProbeResult) -> &'static str {
    if !probe.steam_running {
        "Steam 未运行"
    } else if probe.game_running {
        "Steam 正在运行游戏"
    } else {
        "Steam 客户端在运行（未进入游戏）"
    }
}

fn format_json_scalar(v: &Value) -> String {
    match v {
        Value::Null => String::new(),
        Value::Bool(b) => b.to_string(),
        Value::Number(n) => n.to_string(),
        Value::String(s) => s.clone(),
        other => other.to_string(),
    }
}

fn resolve_steam_root_from_target(target_path: &str) -> String {
    let p = Path::new(target_path);
    p.parent()
        .and_then(|t| t.parent())
        .and_then(|c| c.parent())
        .map(|r| r.to_string_lossy().into_owned())
        .unwrap_or_else(|| target_path.to_string())
}

fn touchpad_json(pad: TouchpadState) -> Value {
    json!({
        "down": pad.down,
        "x": pad.x,
        "y": pad.y,
        "pressure": pad.pressure,
    })
}

fn format_touchpad(label: &str, pad: TouchpadState) -> String {
    if !pad.down {
        format!("{label}：未触摸")
    } else {
        format!(
            "{label}：按下 x={:.4} y={:.4} pressure={:.3}",
            pad.x, pad.y, pad.pressure
        )
    }
}

fn build_schema_json() -> Value {
    let aliases: BTreeMap<&str, &str> = CONTROLLER_BUTTON_ALIASES.iter().copied().collect();
    let accepted_buttons: Vec<&str> = ControllerButtonCatalog::canonical_names()
        .iter()
        .copied()
        .chain(CONTROLLER_BUTTON_ALIASES.iter().map(|(a, _)| *a))
        .collect();

    let button_details: Vec<Value> = ControllerButtonCatalog::all()
        .iter()
        .map(|&btn| {
            let canonical = ControllerButtonCatalog::get_canonical_name(btn);
            let btn_aliases: Vec<&str> = CONTROLLER_BUTTON_ALIASES
                .iter()
                .filter(|(_, c)| *c == canonical)
                .map(|(a, _)| *a)
                .collect();
            json!({
                "name": canonical,
                "friendlyName": ControllerButtonCatalog::get_friendly_name(btn),
                "aliases": btn_aliases,
            })
        })
        .collect();

    let fields: Vec<Value> = CONFIG_FIELDS
        .iter()
        .map(|f| {
            json!({
                "name": f.name,
                "type": f.field_type,
                "description": f.description,
                "defaultValue": (f.default_value)(),
                "constraint": f.constraint,
                "allowedValues": f.allowed_values,
                "exampleCommand": f.example_command,
            })
        })
        .collect();

    let field_names: Vec<&str> = CONFIG_FIELDS.iter().map(|f| f.name).collect();
    let commands: Vec<Value> = COMMAND_INFOS
        .iter()
        .map(|c| {
            json!({
                "name": c.name,
                "usage": c.usage,
                "description": c.description,
                "requiresAdmin": c.requires_admin,
            })
        })
        .collect();

    let valid_mouse_buttons = [
        MouseButtonKind::Left.as_str(),
        MouseButtonKind::Right.as_str(),
        MouseButtonKind::Middle.as_str(),
    ];
    let valid_actions = [
        format!("{:?}", ActionKind::None),
        format!("{:?}", ActionKind::MouseButton),
        format!("{:?}", ActionKind::Key),
        format!("{:?}", ActionKind::SystemAction),
    ];
    let steam_sync_slots: Vec<Value> = SUPPORTED_SLOTS
        .iter()
        .map(|s| json!({ "slot": s.slot, "button": s.button }))
        .collect();

    json!({
        "tool": TOOL_NAME,
        "version": TOOL_VERSION,
        "description": "Steam Controller 桌面鼠标统一原生二进制（125Hz 守护引擎 + 完整 Agent CLI）。",
        "usage": "desk-daemon.exe <命令> [参数...] [--json] [--config <path>] [--status <path>]",
        "globalOptions": [
            {
                "name": "--json",
                "description": "只向 stdout 输出干净的 UTF-8 JSON（camelCase、中文不转义）；失败时 stdout 也是 { ok:false, error, errorCode } 的 JSON，stderr 另附中文原因。"
            },
            {
                "name": "--config <path>",
                "description": r"覆盖 config.json 路径（默认 %LOCALAPPDATA%\SteamControllerDesk\config.json）；未传 --status 时 status 与 daemon 使用同目录的 runtime-status.json，方便隔离测试。"
            },
            {
                "name": "--status <path>",
                "description": r"覆盖 runtime-status.json 路径（默认跟随 --config 同目录，或 %LOCALAPPDATA%\SteamControllerDesk\runtime-status.json）。"
            },
            {
                "name": "--help / -h",
                "description": "显示中文帮助；help <命令> 可查看单条命令。"
            },
            {
                "name": "--version",
                "description": "输出工具名称与版本号（2.0.0）。"
            }
        ],
        "commands": commands,
        "configFieldNames": field_names,
        "configFields": fields,
        "readOnlyConfigFields": ["schemaVersion", "bindings"],
        "bindingsHint": "bindings 与 leftTriggerHold.bindings 请勿用 config set 修改；请用 config bind <button> <action> [--layer base|leftTrigger|lt]（leftTrigger 层设为 None 会移除条目以回落基础层）。",
        "configBindLayers": ["base", "leftTrigger", "lt"],
        "controllerButtons": accepted_buttons,
        "validControllerButtonNames": ControllerButtonCatalog::canonical_names(),
        "controllerButtonAliases": aliases,
        "controllerButtonDetails": button_details,
        "validKeyNames": KeyNameCatalog::canonical_names(),
        "validMouseButtonNames": valid_mouse_buttons,
        "validActionNames": valid_actions,
        "actionBindingFormat": "<ActionKind>: <value>，例如 MouseButton: Left、Key: RightControl、SystemAction: ToggleTouchKeyboard、None。种类与键名忽略大小写，键名支持别名（rctrl→RightControl、enter→Return、esc→Escape、back→Backspace）。",
        "actionBindingExamples": [
            "MouseButton: Left",
            "MouseButton: Right",
            "MouseButton: Middle",
            "Key: RightControl",
            "Key: Backspace",
            "SystemAction: ToggleTouchKeyboard",
            "None"
        ],
        "validSystemActionNames": [SystemActionType::ToggleTouchKeyboard.as_str()],
        "steamSyncSlots": steam_sync_slots,
        "steamSyncTarget": r"<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf",
        "steamSyncBlankTarget": r"<Steam>\controller_base\templates\controller_triton_desk_mouse_blank.vdf",
        "steamSyncModes": ["mapped", "blank"],
        "controlProtocol": {
            "flag": "--control-stdin",
            "transport": "stdin/stdout NDJSON（每行一条 JSON，stdout 每行立即 flush；stdin 遇 EOF 立即优雅退出）",
            "commands": [
                r#"{"cmd":"pause"}"#,
                r#"{"cmd":"resume"}"#,
                r#"{"cmd":"reload"}"#,
                r#"{"cmd":"yield","active":true}"#,
                r#"{"cmd":"shutdown"}"#
            ],
            "events": [
                r#"{"event":"ready","pid":1234,"version":"2.0.0"}"#,
                r#"{"event":"status","status":{}}"#,
                r#"{"event":"radial","action":"open|update|commit|cancel","sessionId":1,"activeIndex":0,"items":[]}"#,
                r#"{"event":"log","level":"info|warn|error","message":"..."}"#
            ]
        },
        "examples": EXAMPLE_COMMANDS,
        "exitCodes": {
            "0": "成功",
            "1": "运行失败（含权限不足、Steam 目录不可用、SDL3 加载失败等）",
            "2": "参数错误、未知命令/字段或配置校验失败"
        },
        "errorJsonShape": {
            "ok": false,
            "error": "中文错误原因",
            "errorCode": "invalid_config_value"
        },
        "notes": [
            "所有修改 config.json 的命令都经 ConfigStore 原子保存；运行中的 desk-daemon 会通过防抖轮询自动热重载，无需重启。",
            "v2.0.0 默认启用 leftTriggerHold（LT+B=Backspace、LT+A=Space），可通过 config set leftTriggerHold.enabled 与 config bind --layer leftTrigger 管理。",
            "sync-steam 默认 dry-run 只读；只有显式 --apply 才会写入 Steam 目录。",
            "sync-steam --mode blank 克隆真实 desktop_neptune.vdf，把全部 group 设为 disabled 并删除 inputs/settings/gameactions，生成配 OffOnlyInGame 的全清零布局；找不到真实基线会直接报错。",
            "autostart on/off 需要管理员权限；xml 与 status 不需要。",
            "probe 默认采样 2 秒、上限 30 秒，结束时总会安全释放。"
        ],
        "defaultConfig": DefaultConfig::create(),
    })
}

fn build_schema_human() -> String {
    let mut s = String::new();
    s.push_str("desk-daemon 自描述（schema） — Steam Controller 桌面鼠标统一原生二进制\n");
    s.push_str("用法：desk-daemon.exe <命令> [参数...] [--json] [--config <path>] [--status <path>]\n\n");
    s.push_str("合法配置字段（config set）：\n");
    for f in CONFIG_FIELDS {
        let allowed = f
            .allowed_values
            .map(|v| format!("；允许值：{}", v.join(" / ")))
            .unwrap_or_default();
        s.push_str(&format!(
            "  {}（{}，默认 {}）：{} {}{}\n",
            f.name,
            f.field_type,
            format_json_scalar(&(f.default_value)()),
            f.description,
            f.constraint,
            allowed
        ));
    }
    s.push_str("\n合法手柄按钮：\n  ");
    s.push_str(&ControllerButtonCatalog::canonical_names().join("、"));
    s.push_str("\n\n命令：\n");
    for c in COMMAND_INFOS {
        s.push_str(&format!("  {}\n      {}\n", c.usage, c.description));
    }
    s.push_str("\n退出码：0 成功；1 运行失败；2 参数或校验错误。\n");
    s
}

fn build_help(topics: &[String]) -> String {
    if topics.is_empty() {
        return build_general_help();
    }
    let first = topics[0].to_ascii_lowercase();
    if first == "help" {
        return build_general_help();
    }
    if topics.len() >= 2 {
        let candidate = format!("{first} {}", topics[1].to_ascii_lowercase());
        if let Some(info) = COMMAND_INFOS
            .iter()
            .find(|c| c.name.eq_ignore_ascii_case(&candidate))
        {
            return build_command_help(info);
        }
    }
    match first.as_str() {
        "config" => build_config_help(),
        "autostart" => build_autostart_help(),
        "audio-haptics" => build_audio_haptics_help(),
        _ => {
            if let Some(info) = COMMAND_INFOS
                .iter()
                .find(|c| c.name.eq_ignore_ascii_case(&topics[0]))
            {
                build_command_help(info)
            } else {
                format!("{}\n未知帮助主题：{}", build_general_help(), topics.join(" "))
            }
        }
    }
}

fn build_general_help() -> String {
    let mut s = String::new();
    s.push_str("desk-daemon v2.0.0 — Steam Controller 桌面鼠标统一原生二进制（守护引擎 + Agent CLI）\n\n");
    s.push_str("用法：\n");
    s.push_str("  desk-daemon.exe <命令> [参数...] [--json] [--config <path>] [--status <path>]\n\n");
    s.push_str("全局选项（可放在命令任意位置）：\n");
    s.push_str("  --json                 只向 stdout 输出干净的 UTF-8 JSON；出错时 stdout 也是 ok=false 的 JSON\n");
    s.push_str("  --config <path>        覆盖 config.json 路径（默认 %LOCALAPPDATA%\\SteamControllerDesk\\config.json）\n");
    s.push_str("  --status <path>        覆盖 runtime-status.json 路径（默认跟随 --config 同目录）\n");
    s.push_str("  -h, --help             显示中文帮助（help <命令> 查看单条命令）\n");
    s.push_str("  --version              显示版本号\n\n");
    s.push_str("退出码：0 成功；1 运行失败（含权限不足）；2 参数错误或配置校验失败。\n\n");
    s.push_str("命令：\n");
    for c in COMMAND_INFOS {
        let admin = if c.requires_admin { "（需要管理员权限）" } else { "" };
        s.push_str(&format!("  {}\n      {}{}\n", c.usage, c.description, admin));
    }
    s.push_str("\n自发现：运行 desk-daemon.exe schema --json 可获得全部合法字段、键名与控制协议。\n");
    s
}

fn build_command_help(info: &CommandInfo) -> String {
    let mut s = format!("命令：{}\n用法：{}\n\n{}\n", info.name, info.usage, info.description);
    if info.requires_admin {
        s.push_str("注意：该子命令需要管理员权限，请以管理员身份运行终端后重试。\n");
    }
    s.push_str("\n全局选项：--json、--config <path>、--status <path>、--help。\n");
    s
}

fn build_config_help() -> String {
    let mut s = String::from("config 子命令（修改后自动热重载；配置路径可用 --config 覆盖）：\n\n");
    for info in COMMAND_INFOS.iter().filter(|c| c.name.starts_with("config ")) {
        s.push_str(&format!("  {}\n      {}\n", info.usage, info.description));
    }
    s.push_str("\n合法配置字段（config set <key> <value>）：\n");
    for f in CONFIG_FIELDS {
        s.push_str(&format!("  {}（{}）：{}\n", f.name, f.field_type, f.description));
    }
    s.push_str("\nconfig bind：--layer base|leftTrigger|lt（leftTrigger/lt 层设为 None 会移除条目回落基础层）。\n");
    s
}

fn build_autostart_help() -> String {
    let mut s = String::from("autostart 子命令（计划任务 \\SteamControllerDesk\\AutoStart）：\n\n");
    for info in COMMAND_INFOS.iter().filter(|c| c.name.starts_with("autostart ")) {
        s.push_str(&format!("  {}\n      {}\n", info.usage, info.description));
    }
    s.push_str("\n说明：status 与 xml 只读；on/off 需要管理员权限。\n");
    s
}

fn build_audio_haptics_help() -> String {
    let mut s = String::from("audio-haptics 子命令（音频转震动.exe 联动管理）：\n\n");
    for info in COMMAND_INFOS.iter().filter(|c| c.name.starts_with("audio-haptics ")) {
        s.push_str(&format!("  {}\n      {}\n", info.usage, info.description));
    }
    s
}

# DeskMouse.Cli — Agent 友好的命令行伴随工具

`DeskMouse.Cli.exe` 是纯控制台程序（`OutputType=Exe`、`net8.0-windows10.0.19041.0`、清单显式 `asInvoker`），
与 WinUI 主程序 `DeskMouse.exe` 放在同一安装目录中即可使用。它本身不需要管理员权限；
只有 `autostart on/off` 会修改需要管理员权限的计划任务，非管理员会得到中文提示与非零退出码。

- 所有修改 `config.json` 的命令都经 `ConfigStore` 原子保存；运行中的 `DeskMouse.exe` 会通过
  `ConfigWatcher` 自动热重载，**无需重启**。
- `--json` 时 stdout 始终是干净的 UTF-8 JSON（无 BOM、中文不转义）。出错时 stdout 也是
  `{"ok":false,"error":"中文原因","errorCode":"..."}`，stderr 另附一行中文错误。
- 退出码：`0` 成功；`1` 运行失败（含权限不足、Steam 目录不可用等）；`2` 参数错误或配置校验失败。

## 用法速查

```powershell
# 查看帮助与自描述（Agent 自发现）
DeskMouse.Cli.exe help
DeskMouse.Cli.exe schema --json

# 状态：PID 存活、过期状态文件、实时 Steam、配置有效绑定数、计划任务自启
DeskMouse.Cli.exe status --json

# 配置
DeskMouse.Cli.exe config path
DeskMouse.Cli.exe config get --json
DeskMouse.Cli.exe config set mouseSensitivity 1500 --json
DeskMouse.Cli.exe config set trackpadHapticsEnabled false --json
DeskMouse.Cli.exe config set trackpadHapticsStrength High --json
DeskMouse.Cli.exe config set steamCoexistenceMode Manual --json
DeskMouse.Cli.exe config set steamCoexistenceMode OffOnlyInGame --json
DeskMouse.Cli.exe config set audioHaptics.executablePath "C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe" --json
DeskMouse.Cli.exe config set audioHaptics.disableLizardRescue true --json
DeskMouse.Cli.exe config set leftTriggerHold.enabled true --json
DeskMouse.Cli.exe config bind R1 "MouseButton: Left" --json
DeskMouse.Cli.exe config bind X "Key: rctrl" --json      # -> Key: RightControl
DeskMouse.Cli.exe config bind L4 "Key: Backspace" --json
DeskMouse.Cli.exe config bind East "Key: Back" --layer leftTrigger --json
DeskMouse.Cli.exe config bind South "Key: Space" --layer leftTrigger --json
DeskMouse.Cli.exe config bind East "None" --layer leftTrigger --json   # 移除 LT 层绑定，回落基础层
DeskMouse.Cli.exe config bind RightTrackpadClick "MouseButton: Left" --json
DeskMouse.Cli.exe config bind LeftTrackpadClick "MouseButton: Right" --json
DeskMouse.Cli.exe config bind West "SystemAction: ToggleTouchKeyboard" --json
DeskMouse.Cli.exe config bind R1 "None" --json            # 解绑
DeskMouse.Cli.exe config reset --json

# 音频转震动驱动联动（status/start/stop）
DeskMouse.Cli.exe audio-haptics status --json
DeskMouse.Cli.exe audio-haptics start --json
DeskMouse.Cli.exe audio-haptics stop --json

# Steam 模板同步（默认 dry-run，安全只读；只有显式 --apply 才写盘）
DeskMouse.Cli.exe sync-steam --inspect --json
DeskMouse.Cli.exe sync-steam --dry-run --json
DeskMouse.Cli.exe sync-steam --apply --json
DeskMouse.Cli.exe sync-steam --apply --json --steam-dir "D:\Temp\Steam"
DeskMouse.Cli.exe sync-steam --dry-run --mode blank --json   # 配 OffOnlyInGame 的全清零布局
DeskMouse.Cli.exe sync-steam --apply --mode blank --json

# 计划任务自启（status/xml 只读无需管理员；on/off 需要管理员）
DeskMouse.Cli.exe autostart status --json
DeskMouse.Cli.exe autostart xml --exe "C:\Program Files\DeskMouse\DeskMouse.exe" --json
DeskMouse.Cli.exe autostart on --exe "C:\Program Files\DeskMouse\DeskMouse.exe" --json
DeskMouse.Cli.exe autostart off --json

# 手柄采样（默认 2 秒，上限 30 秒，结束总会 Release() + Dispose()）
DeskMouse.Cli.exe probe --seconds 2 --json
```

全局选项可放在命令任意位置：

- `--json`：机器可读输出（UTF-8）。
- `--config <path>`：覆盖 `config.json` 路径（默认 `%LOCALAPPDATA%\SteamControllerDesk\config.json`）。
  指定后 `status` 读取 **同目录** 的 `runtime-status.json`，方便隔离测试；默认配置下两者仍位于
  `%LOCALAPPDATA%\SteamControllerDesk`。
- `--help` / `-h`。

## 命令与 JSON 要点

### `status [--json]`

读取 `RuntimeStatusStore` 并检查 `status.Pid` 是否存活；PID 已退出（或状态文件损坏/残留）时
`engineRunning=false, staleStatusFile=true`。同时报告：

- `steam`：实时 `SteamWatcher.ProbeDefault()` 的 `running` / `gameRunning` / `state`
  （`NoSteam` / `SteamIdle` / `InGame`），并附 `steamRunning`、`steamGameRunning`、`steamState` 扁平字段；
- `configPath`、`configExists`、`configValid`、`bindingsCount`（当前配置非 `None` 的有效绑定数）；
- `autoStartEnabled`、`autoStartTaskName`、`autoStartExePath`；
- `statusPath`、`statusFileExists`、`statusFileReadable`、`runtimeStatus`（原始状态对象或 `null`）、`statusError`。

`status` 对配置和运行态文件都是只读的：不会创建缺失的配置，也不会清理过期状态文件。

### `config get [--json]`

JSON 直接输出与 `config.json` 同结构的 `AppConfig`（camelCase、枚举字符串、绑定为
`"MouseButton: Left"` / `"Key: RightControl"` / `"None"`）。首次运行会经 `ConfigStore` 写出默认一期配置。
人类模式输出中文摘要表。

### `config set <key> <value> [--json]`

合法字段（`schema --json` 的 `configFieldNames`）：

| 字段 | 类型 | 约束 | 默认值 |
| --- | --- | --- | --- |
| `mouseSensitivity` | number | 大于 0 的有限数字 | `1200` |
| `mouseDeadzone` | number | `[0, 1)` | `0.0005` |
| `scrollSensitivity` | number | 大于 0 的有限数字 | `32` |
| `invertVerticalScroll` | boolean | `true` / `false` | `false` |
| `invertHorizontalScroll` | boolean | `true` / `false` | `false` |
| `trackpadHapticsEnabled` | boolean | `true` / `false`（触控板 LRA 触觉反馈总开关） | `true` |
| `trackpadHapticsStrength` | enum | `Low`（轻柔，-6 dB）/ `Medium`（适中，-3 dB）/ `High`（明显，0 dB） | `Medium` |
| `steamCoexistenceMode` | enum | `OffWhileSteam` / `OffOnlyInGame` / `Manual` | `OffWhileSteam` |
| `autoStart` | boolean | `true` / `false` | `false` |
| `audioHaptics.executablePath` | string | 不含控制字符或非法路径字符，允许为空字符串 | `C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe` |
| `audioHaptics.disableLizardRescue` | boolean | `true` / `false`（启动时注入 `SC_LIZARD_RESCUE=0`） | `true` |
| `leftTriggerHold.enabled` | boolean | `true` / `false`（是否启用左扳机 LT 组合键层） | `true` |

成功 JSON 含 `ok`、`key`、`value`（新值）、`previousValue`、`configPath`、`config`、`hotReload`、`message`。
字段名大小写不敏感。非法字段/非法值返回退出码 2 且不改动配置文件。

### `config bind <button> <action> [--layer base|leftTrigger] [--json]`

- `<button>` 接受规范名或别名（均忽略大小写）：`RightShoulder` / `R1`、`LeftShoulder` / `L1`、
  `South` / `A`、`East` / `B`、`West` / `X`、`North` / `Y`、`DPadUp`…、`L4`、`L5`、`R4`、`R5`、
  `View`、`Menu`、`Steam`、扳机点击 `L2Click` / `R2Click`、双触摸板按压 `LeftTrackpadClick` / `RightTrackpadClick` 等（共 21 个规范按钮），完整列表见 `schema --json`。
- `<action>` 合法格式：`"MouseButton: Left"`、`"MouseButton: Right"`、`"MouseButton: Middle"`、
  `"Key: RightControl"`、`"Key: Backspace"`（可用别名 `Key: Back`）、`"Key: Space"`、`"SystemAction: ToggleTouchKeyboard"`、`"None"`。键名忽略大小写并支持别名
  （`Key: rctrl` → `Key: RightControl`）。
- `--layer base|leftTrigger`（默认 `base`）：
  - `base`（缺省）：写入基础键位表 `config.Bindings[canonicalButton]`（`None` 写为 `"None"`，兼容旧脚本）；
  - `leftTrigger`：写入左扳机组合键层 `config.LeftTriggerHold.Bindings[canonicalButton]`；当 `<action>` 为 `"None"` 时**移除**该条目，使其按 `fallthroughToBase` 回落基础层。
- 保存时按钮键规范化为规范名（`R1` → `RightShoulder`）；旧配置中的同义别名条目会被替换而不是重复叠加。
- 成功 JSON 含 `layer`（`"base"` / `"leftTrigger"`）、`button`（规范名）、`requestedButton`、`action`（规范动作文本）、`binding`、`isNone`、
  `bindingsCount`、`leftTriggerBindingsCount`、`configPath`、`config`、`hotReload`、`message`。

### `config reset [--json]`

用 `DefaultConfig.Create()` 原子覆盖当前配置并返回新配置；成功 JSON 含 `configPath`、`config`、
`bindingsCount`（12：基础 10 条 + 右触摸板按压 1 条 + `View` 触摸键盘 1 条）、`hotReload`、`message`（默认同时启用 `leftTriggerHold`：`East=Key: Backspace`、`South=Key: Space`）。

### `schema [--json]`

输出 Agent 自发现元数据（v1.4.0：`version=1.4.0`）：`validKeyNames`（含 `RightControl`、`Backspace`、`Space`）、`controllerButtons`（规范名 + 别名，含
`R1` 与 `RightShoulder`）、`validControllerButtonNames`、`controllerButtonAliases`、`configBindLayers`（`base` / `leftTrigger`）、
`validMouseButtonNames`、`validActionNames`（含 `SystemAction`）、`validSystemActionNames`、`configFieldNames`、`configFields`（类型/默认值/约束，含 `leftTriggerHold.enabled`）、
`steamSyncSlots`、`steamSyncModes`（`mapped` / `blank`）、`steamSyncTarget`、`steamSyncBlankTarget`、`examples`、`commands`、`exitCodes`、
`defaultConfig`（`schemaVersion=3`，12 条基础 `bindings`，`leftTriggerHold` 默认启用并内置 `East=Key: Backspace` / `South=Key: Space`，含 `rightTriggerHold` / `audioHaptics` 默认值）等。

### `sync-steam [--dry-run | --apply] [--inspect] [--steam-dir <path>] [--mode mapped|blank] [--json]`

`ConfigSyncAdapter.Adapt(AppConfig)` 把当前绑定桥接为 `SteamSyncProfile`：

| Steam 槽位 | DeskMouse 规范按钮 |
| --- | --- |
| `R1` | `RightShoulder` |
| `L1` | `LeftShoulder` |
| `A` / `B` / `X` / `Y` | `South` / `East` / `West` / `North` |
| `DPadUp` / `DPadDown` / `DPadLeft` / `DPadRight` | 十字键 |

动作转为无空格规范格式 `MouseButton:Left` / `Key:RightControl`。`None`、缺失槽位、Steam 不支持的
动作（如 `Key:Pause`、`F13`）或不在 10 个槽位中的额外按钮（如 `L4`）**不会崩溃**：会产生清晰的中文
`warnings`，对无效槽位回退为该槽位的 Steam 默认动作，保证模板仍能通过 `SteamVdfSyncService` 的完整校验。
双触摸板按压 `RightTrackpadClick` / `LeftTrackpadClick` 由 DeskMouse 自己注入，不属于 Steam 10 个槽位，适配时**安静忽略、不产生 warning**。
`mapping` 数组逐槽位列出 `slot` / `button` / `action` / `steamAction` / `mapped` / `fallback` / `warning`。

`--mode blank`（默认 `mapped`）生成配 `OffOnlyInGame` 的「全清零透传」模板 `controller_triton_desk_mouse_blank.vdf`：
必须存在真实 `controller_base\desktop_neptune.vdf` 基线（缺失返回 `steam_sync_failed`，不用内置骨架）；
全部 group 设 `disabled` 并彻底删除 `inputs/settings/gameactions`，`action_layers` 清空，保留 `actions`/`preset`/`group_source_bindings` 骨架。
该模式不受 10 槽位映射 warning 影响（不混入 `warnings`）；JSON 顶层新增 `templateMode`（`Mapped` / `BlankPassthrough`）字段，`mode` 仍表示 dry-run/apply。

- 未传 `--apply`（包括不传任何开关）→ `dryRun=true, written=false, verified=true`，只返回预览；
  **不创建目录、不写任何文件**。
- `--apply` → `dryRun=false, written=true, verified=true`，原子写入并重新读取校验
  `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`。
- `--inspect` 单独使用 → `mode="inspect", readOnly=true`，输出 `inspection`（`SteamDesktopLayoutReport`）
  以及 `steamDir` / `steamDirectoryExists` / `warnings`；对不存在的 Steam 目录也返回 0 与告警报告。
- `--inspect` 与 `--dry-run` / `--apply` 同用 → 同时进行巡检（`inspection` 字段），`mode` 为
  `inspect+dry-run` 或 `inspect+apply`。
- `--dry-run` 与 `--apply` 同用是用法错误（退出码 2，不写盘）。
- `--steam-dir` 用于显式指定 Steam 安装目录（缺省时使用 `SteamVdfSyncService.DetectSteamInstallDir()`）。

同步结果 JSON 顶层字段：`ok`、`mode`、`templateMode`、`dryRun`、`written`、`verified`、`steamDir`、`steamDirectory`、
`targetPath`、`baselineSource`、`diffSummary`、`generatedVdf`、`appliedBindings`、`appliedTrackpadModes`、
`warnings`、`nextStepGuide`、`profile`、`mapping`、`mappedBindingCount`、`configPath`。

### `audio-haptics status|start|stop [--json]`

- `status`：读取 `config.AudioHaptics`，探测进程名 `音频转震动` 或规范化路径是否存活，同时只读检查同目录是否存在 `USBPcapSetup-*.exe`（`hasAutoInstallUsbpcapWarning`）。
- `start`：幂等防双开启动（已在运行直接返回 `ok=true`）；校验路径存在、设置 `WorkingDirectory` 并在 `disableLizardRescue=true` 时注入 `SC_LIZARD_RESCUE=0`；未找到文件或启动即退出返回退出码 1。
- `stop`：优先调用 `CloseMainWindow()` 等待最多 1500ms（让驱动清理 PCM 资源），超时再 `Kill(entireProcessTree: true)`；未运行时幂等返回 0。

### `autostart status|xml|on|off [--exe <path>] [--json]`

- `status`：查询计划任务 `\SteamControllerDesk\AutoStart` 是否启用（`enabled`、`taskName`、`exePath`）。
- `xml`：人类模式直接打印 `ScheduledTaskAutoStart.BuildTaskXml()`（含 `S-1-5-32-544`、
  `HighestAvailable`、`LogonTrigger`、`--minimized`）；`--json` 时为 `{ok, command, taskName, exePath, xml}`。
- `on` / `off`：经 `ScheduledTaskAutoStart.Enable()` / `Disable()` 注册或移除任务；成功 JSON 含
  `enabled`、`taskName`、`exePath`、`message`。非管理员会得到 `errorCode="permission_denied"` 的中文权限提示
  与退出码 1，且不会尝试任何更改。
- `--exe` 缺省为与 `DeskMouse.Cli.exe` 同目录的 `DeskMouse.exe`。

### `probe [--seconds <n>] [--json]`

加载 `Sdl3ControllerBackend`（实现经可注入工厂创建），在请求时长内每 50ms 轮询一次（默认 2 秒，
`(0, 30]` 内的数字，超过 30 返回参数错误退出码 2）。JSON 字段：`ok`、`seconds`、`pollCount`、`connected`、
`deviceName`、`buttons`（采样期间按下过的手柄按钮规范名并集，如 `South`、`RightShoulder`、`West`）、
`leftTouchpad` / `rightTouchpad`（`down`、`x`、`y`、`pressure`，取最近一次已连接样本）、`lastError`。
无论成功、未识别到手柄（`connected=false`，无错误退出码仍为 0）、`LastError` 非空（退出码 1）还是
`Poll()` 抛出异常，finally 中都会依次调用 `Release()` 与 `Dispose()`。

## 工程结构

- `CliCommandRunner.cs`：全部参数解析、业务逻辑、JSON/人类输出；构造注入 `TextWriter stdout/stderr`
  与 `CliDependencies`，离线测试可直接调用 `Run(string[])`。
- `CliDependencies.cs`：可替换的依赖（Steam 探测、PID 存活、计划任务、手柄后端工厂、`TimeProvider`、
  `Sleep`、管理员判断等）。
- `ConfigSyncAdapter.cs`：`AppConfig` → `SteamSyncProfile` 的桥接、逐槽位映射与 warning。
- `Program.cs`：仅初始化无 BOM UTF-8 控制台编码并转发到 `CliCommandRunner`。
- `app.manifest`：显式 `asInvoker`（零 UAC）。

## 构建与离线测试

```powershell
dotnet build .\DeskMouse.Cli\DeskMouse.Cli.csproj -c Release -warnaserror
dotnet build .\DeskMouse.Cli.Tests\DeskMouse.Cli.Tests.csproj -c Release -warnaserror
.\DeskMouse.Cli.Tests\bin\Release\net8.0-windows10.0.19041.0\DeskMouse.Cli.Tests.exe
```

`DeskMouse.Cli.Tests` 是不依赖 xUnit / 网络的独立控制台自检程序（822 条断言），所有 CLI 调用都通过
`--config <临时目录>\config.json` 指向临时目录；Steam 同步使用临时假 Steam 目录；计划任务、Steam
探测、PID 存活或手柄后端在需要处使用可注入替身，**不触碰真实的 `%LOCALAPPDATA%\SteamControllerDesk`、
真实 Steam 目录或真实计划任务**。测试默认使用系统临时目录，若受限沙箱拒绝该目录会回退到测试程序集
同目录下的 `.deskmouse-cli-tests`（也可用环境变量 `DESKMOUSE_CLI_TEST_TEMP` 显式指定可写临时根）。

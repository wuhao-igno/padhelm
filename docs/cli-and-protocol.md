# 命令行与配置

安装包里的命令行工具叫 `desk-daemon.exe`。如果你在源码中看到 [DeskMouse.Cli](../src/DeskMouse.Cli/README.md)，那是保留给回归测试用的旧版 C# 项目。

## 查状态，试一次改键

在 Windows 的 PowerShell 窗口中运行。下面各节沿用这里的 `$cli`。其他平台可以从 [macOS 应用包](macos-port-guide.md)或 [Steam Deck 用户目录](steam-deck.md)运行 `desk-daemon`，子命令写法相同。

```powershell
$cli = Join-Path $env:ProgramFiles 'Steam Controller Desk\desk-daemon.exe'
& $cli status --json
& $cli config path
& $cli help config
```

先看 `engineRunning`。如果它是 `true`，再看 `runtimeStatus.state` 和 `steamState`。`staleStatusFile` 表示状态文件记录的进程已经退出。`config path` 可以确认你即将修改哪个文件。

想练习改键，可以新建一份临时配置。下面把 L4 改成退格，把鼠标灵敏度调到 1500，再读回结果。

```powershell
$tmp = Join-Path $env:TEMP ("padhelm-" + [guid]::NewGuid().ToString('N')) 'config.json'
& $cli --config $tmp config set mouseSensitivity 1500 --json
& $cli --config $tmp config bind L4 "Key: Backspace" --json
& $cli --config $tmp config get --json
```

`--config` 只指定配置文件。状态文件默认随它放在同一目录，也可以用 `--status` 单独指定。**这两个选项都不会隔离系统操作**。写入 Steam 模板、修改登录任务、切换麦克风仍会影响本机。

## 在日常配置里改键

下面的命令会保存设置。守护进程每 250 毫秒检查一次文件，等连续修改停止约 300 毫秒后重新加载。请逐条选用。

```powershell
# 右板按下映射为鼠标左键
& $cli config bind RightTrackpadClick "MouseButton: Left" --json

# 按住 LT 再按 A 输入空格
& $cli config bind A "Key: Space" --layer lt --json
```

`--layer lt` 等同于 `--layer leftTrigger`。在这一层绑定 `None` 会移除该条组合键，默认回到基础动作。在基础层绑定 `None` 则会明确禁用该按键。`config reset` 会覆盖整份自定义配置，包含键位和轮盘。只改一个键时请用 `config bind`。

用 `schema --json` 查当前版本接受的按钮名、别名、动作和按键名。除了单键和鼠标按钮，也可以用 `"KeyCombo: LeftAlt+Tab"`、`"SystemAction: ToggleTouchKeyboard"` 等动作。SDL 后端若没有上报物理扳机微动，给 `L2Click` 或 `R2Click` 绑定动作也不会触发。LT 和 RT 的模拟量仍可用。

## 调整灵敏度和滚动方向

`config set` 每次修改一个字段，例如 `& $cli config set invertVerticalScroll true --json` 会打开自然滚动。

| 字段名 | 类型 | 默认值 | 合法约束 |
|---|---|---|---|
| `mouseSensitivity` | number | `1200` | 大于 0 的有限数字 |
| `mouseDeadzone` | number | `0.0005` | `[0, 1)` |
| `scrollSensitivity` | number | `32` | 大于 0 的有限数字 |
| `invertVerticalScroll` | boolean | `false` | `true` / `false` |
| `invertHorizontalScroll` | boolean | `false` | `true` / `false` |
| `trackpadHapticsEnabled` | boolean | `true` | `true` / `false` |
| `trackpadHapticsStrength` | enum | `Medium` | `Low` / `Medium` / `High` |
| `steamCoexistenceMode` | enum | `OffWhileSteam` | `OffWhileSteam` / `OffOnlyInGame` / `Manual` |
| `autoStart` | boolean | `false` | 只记录标记，登录启动由 `autostart` 管理 |
| `leftTriggerHold.enabled` | boolean | `true` | `true` / `false` |

## 轮盘和麦克风

用 `radial presets` 查看本机快捷键，`mic list` 查看录音设备 ID。轮盘从正上方的 0 号位起顺时针编号，正右方是 2 号位。

```powershell
& $cli radial presets --json
& $cli mic list --json
```

下面两条会开启轮盘，再把正右方设为「复制」。开启空轮盘会自动在正上方加入「切换麦克风」。

```powershell
& $cli radial on --json
& $cli radial set 2 copy --json
```

`radial set 2 none` 清空一个方向，`radial off` 关闭轮盘并保留设置。`mic select "设备 ID 1" "设备 ID 2"` 按顺序保存设备，省略全部 ID 会清空列表。`mic cycle` 会立即切换系统默认麦克风。Steam Deck 暂不支持这项操作。

## 其他命令

| 子命令 | 什么时候用 |
|---|---|
| `probe --seconds 2` | 采样手柄按键、触控板坐标和压力。采样时长须大于 0，最多 30 秒。分享输出前遮盖设备标识 |
| `sync-steam --inspect` | 查当前桌面布局。预览用 `--dry-run`，写模板用 `--apply`，详见 [Steam 共存](steam-coexistence.md) |
| `autostart status`、`autostart xml` | 查看自启状态或将要生成的任务定义 |
| `autostart on`、`autostart off` | 注册或删除自启。Windows 需要管理员权限，注册托盘应用时用 `--exe` 指向 `DeskMouse.exe`。MSI 安装时会尝试注册 |
| `daemon` | 启动输入映射。桌面应用已在运行时请勿再启动第二个实例 |

## 写脚本和接入界面

一次性命令加 `--json` 后，从标准输出读取 UTF-8 JSON。退出码 `0` 表示成功，`1` 表示运行失败，`2` 表示参数或配置不合法。报错时读取 `errorCode` 和 `error`。`config get --json` 直接返回配置对象，缺少文件时会创建默认配置。

| 平台 | 配置文件（`config.json`） | 运行态快照（`runtime-status.json`） | 登录启动方式 |
|---|---|---|---|
| Windows | `%LOCALAPPDATA%\SteamControllerDesk\config.json` | 同目录 `runtime-status.json` | 计划任务 `\SteamControllerDesk\AutoStart` |
| macOS | `~/Library/Application Support/SteamControllerDesk/config.json` | 同目录 `runtime-status.json` | `~/Library/LaunchAgents/io.github.wuhao-igno.deskmouse.plist` |
| Steam Deck / Linux | `$XDG_CONFIG_HOME/steam-controller-desk/config.json`（默认 `~/.config/steam-controller-desk/config.json`） | 同目录 `runtime-status.json` | `~/.config/systemd/user/desk-mouse.service` |

当前配置版本为 3。读取旧版时程序会迁移并写回。遇到无法解析或版本过高的配置，会备份为 `config.bad-<UTC>.json` 并恢复默认值。编辑前建议先另存一份。以下仅展示默认配置中的扳机设置。

```json
{
  "schemaVersion": 3,
  "leftTriggerHold": {
    "enabled": true,
    "enterThreshold": 0.65,
    "exitThreshold": 0.45,
    "fallthroughToBase": true,
    "bindings": {
      "East": "Key: Backspace",
      "South": "Key: Space",
      "North": "KeyCombo: LeftAlt+Tab"
    }
  },
  "rightTriggerHold": {
    "enabled": false,
    "enterThreshold": 0.65,
    "exitThreshold": 0.45,
    "radialMenu": {
      "innerDeadzone": 0.35,
      "deadzoneHysteresis": 0.05,
      "angularHysteresisDegrees": 6.0,
      "rotationOffsetDegrees": 0.0,
      "microphoneIds": [],
      "items": []
    }
  }
}
```

### 与守护进程通信

界面启动 `desk-daemon daemon --control-stdin` 后，双方通过标准输入输出交换 NDJSON，每行一个 JSON 对象。关闭标准输入会让守护进程释放按键并退出。键盘消息中的 `session` 和 `revision` 必须取自最近收到的布局，表中数字仅作示例。

### 控制端 → 守护进程（`stdin`）

| 命令 | 示例 | 说明 |
|---|---|---|
| `pause` / `resume` | `{"cmd":"pause"}` | 暂停或恢复桌面输入接管 |
| `reload` | `{"cmd":"reload"}` | 立即重读 `config.json` |
| `yield` | `{"cmd":"yield","active":true}` | `Manual` 模式下显式切换礼让状态 |
| `shutdown` | `{"cmd":"shutdown"}` | 释放按键后退出 |
| `keyboardEnable` | `{"cmd":"keyboardEnable"}` | 界面声明支持浮动键盘（Windows 和 macOS） |
| `keyboard` | `{"cmd":"keyboard","session":1,"revision":1,"action":"ready","foreground":0}` | 上报浮层就绪（`ready`）、收起（`dismiss`）、标题栏切换位置（`toggleDock`）、回退系统键盘（`fallback`）、键帽点击（`{"key":12}`）、退格按下（`{"keyDown":29}`）或取消按压（`cancelPress`） |

### 守护进程 → 控制端（`stdout`）

| 事件 | 关键字段 | 说明 |
|---|---|---|
| `ready` | `pid`, `version` | 守护引擎启动完成 |
| `status` | `status`（完整 `RuntimeStatus`） | 状态变化时推送。约 500 毫秒的心跳另写入状态文件 |
| `radial` | `action`（`open`/`update`/`commit`/`cancel`）, `sessionId`, `activeIndex`, `items` | 右扳机 8 扇区轮盘实时状态 |
| `microphone` | `ok`, `message` | 后台切换麦克风的结果提示 |
| `keyboard` | `state`（`session`, `revision`, `visible`, `selected`, `rightSelected`, `shift`, `symbols`, `blocked`, `pressed`, `rightPressed`, `dualPad`, `dockBottom`, 可选 `keys` 键帽表） | `dockBottom` 默认为假，表示贴顶。移动后更新 `revision` 并取消旧位置的按压。`shift` 表示当前大写层，包含 LT 按住和单次 Shift。快捷键占用修饰键时 `blocked` 为真 |
| `log` | `level`（`info`/`warn`/`error`）, `message` | 诊断日志条目 |

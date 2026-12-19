# Steam Controller 桌面鼠

用手柄操作桌面、滚动网页和输入文字。Windows 版按 View 呼出半透明软键盘，左板滑动选键、轻按输入，右板保持鼠标功能。按住 RT 可以打开自定义轮盘。

| 平台 | 当前范围 |
|---|---|
| Windows x64 | 2026 款 Steam Controller，原生托盘程序、自制键盘、轮盘和可选虚拟 HID 驱动 |
| macOS | SDL3、Rust 核心和 SwiftUI 菜单栏程序，轮盘与麦克风切换待真机验证 |
| Steam Deck | 仅支持 SteamOS 桌面模式和内置手柄，当前使用 Steam 软键盘 |

本项目采用 [GNU GPL v3.0（仅此版本）](LICENSE)，详见[许可与第三方组件](NOTICE.md)。这是独立社区项目，与 Valve 无隶属关系。仓库发布源码，构建入口见[Windows](#构建离线测试与-msi-打包)、[Steam Deck](#steam-deck--steamos-桌面模式部署linux-原生核心)和[macOS](#macos-桌面模式适配与一键打包)。

### 本地数据与权限

程序需要读取手柄、发送键鼠事件，并可按配置检测 Steam 运行状态。Windows 桌面程序以管理员身份运行。同步布局前请先使用 `sync-steam --inspect` 检查，执行 `--apply` 会写入 Steam 模板。提交问题前请遮盖诊断信息中的用户名、路径、Steam 账号、设备标识和序列号。

## Windows 版概览

面向 2026 款 Steam Controller（Steam 内部控制器类型 `controller_triton`）的 Windows 桌面输入工具：
不启动 Steam 时由 SDL3 直接读取手柄并映射为鼠标、键盘与语音唤醒键；启动 Steam 时自动礼让，
并提供「Steam Controller 桌面鼠标」桌面布局模板的同步能力。

程序采用**跨平台 Rust 原生核心 + 零 FFI 原生 UI 薄壳 + 自研 UMDF2 VHF 虚拟 HID 驱动**三层架构：

- **desk-daemon.exe**（Rust 原生统一二进制，`core-rs/`，约 1.37 MB）：同时承担 125Hz 守护引擎（`daemon --control-stdin`）与完整 Agent CLI（`status` / `config` / `radial` / `mic` / `schema` / `sync-steam` / `autostart` / `probe`），零 .NET 核心依赖；
- **DeskMouse.exe**（WinUI 3 高权限托盘薄原生壳）：仅保留 Windows 界面与托盘，通过标准流 NDJSON（`DaemonProcessHost`）与 `--json` CLI（`DaemonCliClient`）零 FFI 托管和桥接 `desk-daemon.exe`；
- **DeskMouse.VhfHid**（自研 UMDF 2.x + 收件箱 `Vhf.sys` 复合虚拟 HID 驱动）：暴露免 `TESTSIGNING` 虚拟键盘/鼠标/2D 滚轮设备，并由 `DeskMouse.VhfSetup.exe` 负责驱动安装与探针验收。

> **v2.4.1** Windows 版右板轻按与左板选键使用相同力度。浮动键盘支持长按退格连删，主键盘增加输入法翻页键。安装包为 `SteamControllerDesk-2.4.1.msi`，兼容现有配置。
>
> v2.0.0 引入原生守护核心和桌面界面分层。
> ① **Rust 原生核心重构（`core-rs/`）**：把配置、输入状态机、触觉/VHF 协议、Steam 共存状态机与 Steam VDF 同步全部沉淀到纯跨平台 crate（`desk-core`、`desk-steamsync`），Windows 平台适配收口到 `desk-platform-win`，并由统一原生二进制 `desk-daemon.exe` 对外提供守护引擎与Agent CLI（行为契约见 [`docs/rust-core-tdd-spec.md`](docs/rust-core-tdd-spec.md)，后续 **macOS SwiftUI 薄壳**移植调研与实施指南见 [`docs/macos-port-guide.md`](docs/macos-port-guide.md)）；
> ② **零 FFI WinUI 3 薄原生壳（`DeskMouse.App`）**：彻底移除对 `DeskMouse.Core` / `DeskMouse.SteamSync` 的引用，主程序通过 `DaemonProcessHost`（Windows Job Object `KILL_ON_JOB_CLOSE` + `--control-stdin` 双向 NDJSON 控制协议）与 `DaemonCliClient` 托管 `desk-daemon.exe`，MSI 安装包不再夹带 `DeskMouse.Core.dll`、`DeskMouse.SteamSync.dll` 与旧版 `DeskMouse.Cli.exe`；
> ③ **Rust + C# 双栈构建与 MSI 2.4.1**：`scripts\build.ps1` 串联 `cargo clippy -D warnings` + `cargo test --workspace`（153 条 Rust 测试）+ Release 编译 + `.NET 8` 编译 + 三套 C# 离线基线测试（3242 条断言），合计 3395 项全通过；`Package.wxs` 升级至 `2.4.1`，`QuietAutostartOn` 改调 `desk-daemon.exe autostart on`。
>
> 保留能力与历史基线（v1.1.0–v1.4.0）：
> - 默认启用 **LT 组合键层（`leftTriggerHold`）**与 Schema v3 无损迁移（`LT + B = Backspace`、`LT + A = Space`）；
> - **左触摸板专注纯净 2D 滚轮** + **右触控板相对鼠标与 LRA 触觉反馈**（`0x82 HAPTIC_COMMAND`）；
> - **Steam 按序列号布局巡检**（`configset_<serial>.vdf` + `413080\<serial>.vdf`）、`OffWhileSteam` / `OffOnlyInGame` / `Manual` 共存策略与 `mapped` / `blank` VDF 模板同步；
> - **自研 UMDF2 VHF 复合虚拟 HID 驱动**（`LLKHF_INJECTED == 0` 穿透豆包输入法与 UAC 安全桌面，未安装时安全降级 `Win32SendInput`）；
> - MSI 的 `UpgradeCode` 保持 `1D6CDDD7-00F8-4287-A61E-7653820EBC2E` 不变，`MajorUpgrade` 可直接从 v1.1.0 / v1.2.0 / v1.3.x / v1.4.0 无缝覆盖升级到 v2.0.0。

## 能力概览

- **右触控板相对鼠标移动**：带死区、亚像素累积与抬手重置，首次触摸不会跳指针；滑行时触控板 LRA 发出轻柔刻度反馈
  （累积约 `0.045` 归一化欧氏距离且距上次 ≥ `18ms` 才发一次，抬手清累积器）。
- **左触控板 2D 滚轮**：垂直 + 水平滚轮，可单独设置灵敏度和反转方向；每次实际滚轮输出伴随一次清脆的 Left 侧 LRA tick
  （距上次 ≥ `25ms` 才发）。
- **触控板震动反馈**：`trackpadHapticsEnabled`（默认开）+ `trackpadHapticsStrength`（`Low` 轻柔 / `Medium` 适中 / `High` 明显）；
  通过 SDL 当前手柄接口路径共享打开 HID，写 Triton `0x82 HAPTIC_COMMAND` 驱动左右触控板的独立 LRA。读不到路径、打不开或写失败都会静默降级，不阻塞主轮询线程。
- **双触控板按压**：`RightTrackpadClick`（右板按压）默认→ 鼠标左键（沿用 18px 防误拖点击锁）；左触摸板专注纯净 2D 滚轮（`LeftTrackpadClick` 默认未绑定，右键走左肩键 `L1`）。若手动绑定左板按压，仍保留滚动活动后 120ms 保护窗（实际输出滚轮刻度或位移 `>= 0.06` 才激活；落板微抖 `0.01~0.03` 不误触发）与 75ms 防弹跳，
  被接受的按压触发一次 `0x82 command=0x02 (CLICK_STRONG)` 触觉（Left/Right 侧），被门控拦截时不震动；按住已接受的左板按压期间暂停左板滚轮输出，抬起后清空余量恢复。
- **默认键位（12 条）**：`R1` 左键、`L1` 右键、`A` Enter、`B` Esc、`X` 右 Ctrl（唤醒豆包语音输入，按下/松开直通；
  v1.1.0 起标准键改用 `wVk=0 + wScan=硬件扫描码 + KEYEVENTF_SCANCODE`，Windows 才会把右 Ctrl 的 `WM_KEYDOWN.wParam` 派发为 `VK_CONTROL (0x11)`，TSF 输入法才识别）、
  `Y` 中键、十字键方向键、`RightTrackpadClick` 左键、`View`（双框视图键）切换浮动键盘；其余按钮（`LeftTrackpadClick`、`L4/L5/R4/R5`、`Menu/Steam`、`L2Click/R2Click` 等）可在界面或用 CLI 动态绑定。
- **WinUI 3 托盘界面**：状态卡片、权限状态、当前手柄、Steam 状态、灵敏度与键位编辑、暂停/恢复、立即重载、
  Steam 模板预览与写入、最近 30 条运行日志。核心参数卡片新增「触控板震动反馈」开关与强度下拉框；
  滚轮反转标签改为「反转垂直滚轮（自然滚动：手指下滑内容下移）」/「反转水平滚轮方向」。
  关闭主窗口只隐藏到托盘；托盘右键菜单新增带 `MF_CHECKED` 勾选状态的
  「左触控板自然滚动（反转垂直）」与「触控板震动反馈」，点击即保存 `config.json` 并热重载，无需打开主窗口。
- **配置与热重载**：`config.json` 原子保存；运行中的 `DeskMouse.exe` 约 0.3 秒防抖后热重载引擎，
  WinUI 界面约每 1.5 秒轮询外部配置并自动刷新，全程不重启窗口。坏配置自动备份为 `config.bad-<UTC>.json` 并回退默认。
- **Steam 礼让**：默认 `OffWhileSteam` 模式下，发现 `steam.exe` 立即释放全部按键并让出手柄，
  状态变为 `YieldedToSteam`；Steam 完全退出并连续 6 秒探测不到后自动恢复 `Active`。新增 `OffOnlyInGame`：
  `NoSteam → Active`、`SteamIdle → Active`、`InGame → Yield`；退出游戏 `InGame → SteamIdle` 等 400ms `InGameReclaimDebounce` 后收回，
  Steam 退出仍是 6 秒 `ResumeDebounce`。也支持 `Manual` 手动礼让。`Mode` setter 统一走 `ComputeShouldYield()`，运行中切换模式不会残留旧礼让态。
- **Steam VDF 模板同步**：`mapped` 模式把当前配置映射到 10 个 Steam 桌面布局槽位，写入
  `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`；`blank` 模式克隆真实 `desktop_neptune.vdf` 生成
  `<Steam>\controller_base\templates\controller_triton_desk_mouse_blank.vdf`（27 个 group 全 `disabled`、删除 `inputs/settings/gameactions`、
  清空 `action_layers`、保留 `actions`/`preset`/`group_source_bindings` 骨架、`settings.left_trackpad_mode = right_trackpad_mode = 0`），
  配 `OffOnlyInGame` 使用。找不到真实基线直接报错，绝不用残缺内置骨架。两种模式都不改 Steam 的云同步 autosave（`413080` 目录）。
- **左扳机组合键层（`leftTriggerHold`，v1.4.0 默认启用）**：模拟量迟滞阈值（进入 `0.65` / 退出 `0.45`）；默认开启并预设 **`LT + B = Backspace`（删除）**、**`LT + A = Space`（空格）**、**`LT + Y = KeyCombo: LeftAlt+Tab`（切窗口；Windows 为 `Alt+Tab`，macOS 为 `Option+Tab`，按住 LT 可连续点按 Y 选择多个窗口，松开 LT 自动释放修饰键确认）**；切层时先抬起旧层全部按住动作并重播种按键集合，按住键切层绝不卡键、绝不误弹回触发；`fallthroughToBase = true` 让未单独配置的按键回落基础绑定（支持 WinUI 主界面「LT 组合键（按住左扳机）」卡片与 CLI `--layer leftTrigger` 编辑）。
- **RT 快捷轮盘**（`rightTriggerHold`）支持八方向自定义、切换麦克风、截图、切窗口、复制、粘贴等预设。轮盘打开时暂停普通映射与 LT 组合键，换格提供触觉反馈，回中、空位、暂停、断连和配置重载均可取消。
- **浮动键盘**：Windows 托盘程序接管现有 `SystemAction: ToggleTouchKeyboard`，不必重绑 View。无界面、显示失败或点「系统键盘」时仍可调用 Win11 触摸键盘（优先 COM `ITipInvocation.Toggle(GetDesktopWindow())`，
  回退启动 `CommonProgramFiles\microsoft shared\ink\TabTip.exe`），在独立 STA 后台线程执行，绝不阻塞 125Hz 输入轮询线程。
- **安全的 0 秒 Lizard Mode 恢复**：仅当释放原因为 `PauseOrSuspend` / `ProcessExit` **且** `SteamWatcher.State == NoSteam` 时，
  才向 Triton 发送 64 字节恢复帧 `[0x01,0x85,0…]`（`ID_SET_DEFAULT_DIGITAL_MAPPINGS`）与 `[0x01,0x8E,0…]`（`ID_LOAD_DEFAULT_SETTINGS`）；
  `YieldToSteam`（含进游戏交权）绝不发送。
- **输入后端（VHF 虚拟 HID + 自动降级）**：优先通过 `VhfClient` 把键盘、相对鼠标、鼠键与 2D 滚轮注入自研 UMDF2 + VHF 虚拟 HID 驱动（`VhfVirtualHid`）；
  驱动未安装或发生故障时，在零按键/鼠键按住的安全边界无感降级到 `Win32SendInput`，并在 `runtime-status.json`、`desk-daemon.exe status --json` 与主界面状态卡展示 `inputBackend`、`virtualHidReady`、`virtualHidVersion` 与 `fallbackReason`。浮动键盘复用同一输入后端。
- **免 UAC 提权开机自启**：MSI 安装/升级时在 `InstallFiles` 之后以 SYSTEM 身份注册计划任务
  `\SteamControllerDesk\AutoStart`；登录后延迟 3 秒以 `HighestAvailable` + `--minimized` 静默启动托盘程序，
  不再弹 UAC。卸载时用 `System64Folder\schtasks.exe` 删除计划任务。
- **Agent 友好**：所有 CLI 命令支持 `--json`（UTF-8 干净 JSON）、`schema --json` 自描述，退出码 0/1/2 语义固定。

## 一期键位总表

| 手柄按钮 | 配置规范名 / 别名 | 默认绑定（配置文本） | 作用 |
|---|---|---|---|
| R1 右肩键 | `RightShoulder` / `R1` | `MouseButton: Left` | 鼠标左键 |
| L1 左肩键 | `LeftShoulder` / `L1` | `MouseButton: Right` | 鼠标右键 |
| A 下方面键 | `South` / `A` | `Key: Return` | Enter |
| B 右方按键 | `East` / `B` | `Key: Escape` | Esc |
| X 左方按键 | `West` / `X` | Windows/Linux：`Key: RightControl`<br>macOS：`Key: RightAlt`（右 Option） | 直通按下/松开，唤醒豆包等语音输入 |
| Y 上方按键 | `North` / `Y` | `MouseButton: Middle` | 鼠标中键 |
| 十字键上 | `DPadUp` | `Key: Up` | ↑ |
| 十字键下 | `DPadDown` | `Key: Down` | ↓ |
| 十字键左 | `DPadLeft` | `Key: Left` | ← |
| 十字键右 | `DPadRight` | `Key: Right` | → |
| 右触控板按压 | `RightTrackpadClick` | `MouseButton: Left` | 鼠标左键（沿用 18px 防误拖点击锁） |
| View 视图键（双框键） | `View` | `SystemAction: ToggleTouchKeyboard` | Windows 托盘版呼出或收起浮动键盘，无界面时使用系统键盘 |
| **LT + B**（按住左扳机 ≥ 0.65） | `leftTriggerHold.bindings["East"]` | `Key: Backspace`（可用别名 `Key: Back`） | 删除键（Backspace，HID `0x2A`） |
| **LT + A**（按住左扳机 ≥ 0.65） | `leftTriggerHold.bindings["South"]` | `Key: Space` | 空格键（Space，HID `0x2C`） |
| **LT + Y**（按住左扳机 ≥ 0.65） | `leftTriggerHold.bindings["North"]` | `KeyCombo: LeftAlt+Tab` | 切换窗口（Windows `Alt+Tab` / macOS `Option+Tab`；按住 LT 可连按 Y 选窗，松开 LT 确认） |

| 触控板 | 默认行为 | 相关配置（默认值） |
|---|---|---|
| 右触控板 | 相对鼠标移动（首次防跳、亚像素累积、抬手重置）+ 滑行 LRA tick | `mouseSensitivity = 1200`，`mouseDeadzone = 0.0005` |
| 左触控板 | 2D 滚轮（垂直 + 水平）+ 滚轮刻度 LRA tick | `scrollSensitivity = 32`，`invertVerticalScroll = false`，`invertHorizontalScroll = false` |
| 右触控板按压 | 鼠标左键 + Right 侧 `CLICK_STRONG` 触觉 | `RightTrackpadClick = MouseButton: Left` |
| 左触控板按压 | 默认未绑定（专注纯净 2D 滚轮；若手动绑定则启用滚动后 120ms 防误按 + 75ms 防弹跳） | 默认不写入 `bindings` |

触觉默认：`trackpadHapticsEnabled = true`，`trackpadHapticsStrength = Medium`。旧版 `config.json` 缺这两个字段时自动取默认值。

### View 浮动键盘（Windows 托盘版）

macOS 和 SteamOS 桌面版的现有基础、接入步骤及真机验收项见[浮动键盘跨平台适配说明](docs/keyboard-port.md)。

先点中目标输入框再按 View。浮层出现在鼠标所在屏幕的工作区底部，不激活窗口。点「移到顶部」可以避开输入框，按 View 或点「收起」关闭。点「系统键盘」会收起浮层并调用 Windows 触摸键盘。

- 键盘打开时，左板暂停滚动。滑动可选键盘左侧 56% 范围内的键，绿色 L 标出当前选择。轻按输入一次，按住滑动不会重复输入。收起键盘后左板恢复双向滚动。
- 左板选键和 Windows 版 Triton 右板点击共用 SDL 归一化压力阈值，达到 8% 触发，低于 3.5% 复位。实体按压仍然有效，轻按后继续按到底只输入一次。打开键盘时已经按住的左板需先松开。
- 右板始终控制鼠标，RB（默认鼠标左键）可以点击任意键帽或操作键盘外的桌面。鼠标悬停用蓝色描边提示，右板轻按沿用原有右板按压绑定，键盘收起后仍然生效。握把接触不参与切换。
- 用 RB、右板或鼠标按下退格立即删除一个字符，按住 400 毫秒后每隔约 60 毫秒删除一次。松开、移出键帽、切换前台窗口或收起键盘都会停止。
- 主键盘底行的 `-` 和 `+` 位于方向键左边，分别发送不带 Shift 的 `-` 和 `=` 实体键，供输入法翻页。输入法需启用对应快捷键。要输入加号，可点 Shift 再点 `+`，或直接点符号层的 `+`。
- 键盘跟随 Windows 的浅色或深色应用模式，窗口不透明度为 85%。独立守护进程和其他平台沿用原行为。
- Shift 对下一键生效，#+= 切换符号，ABC 回字母。首版按美式 QWERTY 键位发送实体键，中文拼音及候选由当前应用的输入法处理。不同系统布局、全角标点或大写锁定可能改变实际字符。LT 修饰层启用期间保留组合键并暂停键帽输入，RT 轮盘打开时暂时隐藏键盘。断连、暂停、重载或礼让 Steam 会关闭浮层。
- 用 `pwsh -File .\scripts\build.ps1` 运行完整构建和离线测试。使用下文的 MSI 可直接覆盖升级。同一用户会话只允许一个实例，点击主窗口右上角关闭按钮只会隐藏到托盘。

### 触控板 LRA 触觉协议（已核实）

- SDL 3.4.22 的 `SDL_RumbleGamepad` 只驱动握把大马达（`0x80`）；关闭 `SETTING_LIZARD_MODE` 后固件不再自动发触控板震动。
  因此本工具直接写 Triton 的短输出报告（Windows `SDL_hid_write` 返回 64 = HIDAPI 补齐后的输出报告长度，按“≥ 报告长度”判成功）。
- **`0x82 HAPTIC_COMMAND`（4 字节）**：`[0]=0x82`、`[1]=side`（`0=左`、`1=右`、`2=双侧`）、
  `[2]=command`（`0=停止全部`、`1=CLICK/TICK 轻`、`2=CLICK_STRONG 重`）、`[3]=gain_db`（有符号 int8，范围 -23..24）。
- **`0x81 HAPTIC_PULSE`（8 字节，本工具不发送）**：`[0]=0x81`、`[1]=side`、`[2..3]=on_us`、`[4..5]=off_us`、`[6..7]=repeat_count`（均 u16 小端）。
  注意 **0x81 的 side 与 0x82 相反**：`0=右`、`1=左`、`2=双侧`；本工具为免踩坑只发送 0x82，但保留 0x81 打包辅助并做离线字节序断言。
- 强度 → `gain_db`：`Low = -6`、`Medium = -3`、`High = 0`；左右两侧都用 4 字节 `0x82` 报告
  （`[0x82, 0x00, 0x01, gain]` 左板、`[0x82, 0x01, 0x01, gain]` 右板）。
- 寻址：手柄打开后取 `SDL_GetGamepadPath` 的精确路径（Puck `28DE:1304` 有 MI_02..MI_05 四个槽位 + usage `0x0002` 的底座接口；
  只开 SDL 正在使用的那条 usage `0xFF00/0x0001` 路径），`SDL_hid_open_path` 共享打开，`SDL_hid_write` 写报告。
  所有 HID I/O 在独立后台线程执行；手柄断开/暂停/礼让 Steam/退出时同步关闭句柄，打不开或写失败静默降级。

默认未绑定但可通过 `config bind` 使用的按钮：`L4`、`L5`、`R4`、`R5`、`Menu`、`Steam`、
`LeftTriggerClick`（`L2Click`）、`RightTriggerClick`（`R2Click`）。
`config bind` 接受全部规范名与上述别名（共 21 个规范按键），大小写不敏感。
动作还支持内置系统动作 `SystemAction: ToggleTouchKeyboard`（切换键盘，见上文）。

## 系统架构（v2.0.0 分层设计）

```
+------------------------------------------------------------------------+
|  DeskMouse.exe（WinUI 3 高权限托盘薄原生壳，零 FFI，不含映射核心）         |
|  Program (单实例 / --minimized) + MainWindow + TrayIconManager         |
|  DaemonProcessHost (Job Object + --control-stdin 双向 NDJSON)          |
|  DaemonCliClient   (调用 desk-daemon.exe ... --json)                   |
+----------------------------+----------------------+--------------------+
                             | NDJSON stdin/stdout  | CLI --json
                             v                      v
+------------------------------------------------------------------------+
|  desk-daemon.exe（Rust 原生统一二进制：守护引擎 + Agent CLI）            |
|  ├── desk-daemon        (CLI 入口 + --control-stdin 协议 + 配置防抖同步) |
|  ├── desk-platform-win  (SDL3 后端 / VHF IOCTL / SendInput / Steam探测) |
|  ├── desk-core          [纯跨平台] 配置迁移/InputMapper/触觉/共存状态机  |
|  └── desk-steamsync     [纯跨平台] KV1 VDF 解析 / Mapped & Blank / 巡检 |
+------+---------------------+----------------------+--------------------+
       | SDL3 HIDAPI         | 原子写/防抖读         | 优先 VHF / 降级 Win32
       v                     v                      v
+--------------+  %LOCALAPPDATA%\SteamControllerDesk\  +-----------------+
| Steam        |    config.json                        | DeskMouse.VhfHid |
| Controller   |    runtime-status.json                | (UMDF2 + Vhf.sys)|
| (triton)     |    startup.log                        +-----------------+
+--------------+
       ^
       | steam.exe 运行时默认礼让 → Steam 桌面布局（mapped / blank .vdf）
```

> 跨平台预留：`desk-core` 与 `desk-steamsync` 零 Win32 API 依赖，可直接编译为 macOS 原生静态库/守护核心，由 SwiftUI 薄壳通过同一套 NDJSON / CLI 协议托管复用。

### 组件职责

- **Rust 原生工作区 `core-rs/`（v2.4.1 核心）**：
  - `desk-core`：纯跨平台核心库——`AppConfig` Schema v1→v2→v3 无损迁移与校验、`ConfigStore` 原子读写、`InputMapper` 状态机（右板相对鼠标、左板 2D 滚轮、LT 组合键迟滞层、RT 8 扇区轮盘状态机、Guide 组合键保护）、Triton `0x82`/`0x81` 与 Steam Deck Neptune `0xEA` LRA 触觉协议、VHF 报告封包与 `SteamWatcher` 共存状态机；
  - `desk-steamsync`：纯跨平台 Steam KV1 VDF 解析器、10 槽位 Mapped 模板生成、基于真实 `desktop_neptune.vdf` 的 Triton `blank` 与 Steam Deck `blank-deck`（仅保留 View 键唤起 SteamOS 软键盘）清零模板生成、`configset_<serial>.vdf` 与 `413080` 序列号布局只读巡检；
  - `desk-platform-win`：Windows 平台适配层——`SDL3.dll` 动态加载后端、VHF 虚拟 HID IOCTL 客户端、Win32 `SendInput` 与 `ToggleTouchKeyboard` 降级注入、Triton HID 触觉/Lizard 恢复、Steam 进程/注册表探测与计划任务自启；
  - `desk-platform-linux`：Linux / SteamOS（Steam Deck）平台适配层——零外部 `.so` 依赖，被动读取 `/dev/hidrawX` 64 字节 Neptune `0x09` 原始报告、独立后台线程 `0xEA` LRA 触觉、`/dev/uinput` 复合虚拟鼠键（原生 Wayland / Xwayland 高分辨率 2D 滚轮）、基于 `/proc` + `gameprocess_log.txt` + `controller.txt` 的大屏幕/软键盘/游戏态自动礼让探测、以及绑定 `plasma-workspace.target` 的 `systemd --user` 桌面模式专属自启；
  - `desk-platform-mac`：macOS 平台适配层——动态 `dlopen("libSDL3.dylib")`（`SDL_HINT_MAC_BACKGROUND_APP=1` + `CFRunLoopRunInMode`）、独立后台线程 Triton `0x82` LRA 触觉、CoreGraphics `CGEventPost`（`*MouseDragged` 拖拽、像素级平滑 2D 滚轮、`kCGEventFlagsChanged` 独立修饰键）、`libproc` + `gameprocess_log.txt` Steam 探测、Accessibility / Input Monitoring 权限检测与用户态 `LaunchAgent` 自启；
  - `desk-daemon`：编译为单文件原生可执行文件（Windows `desk-daemon.exe` / Linux & macOS `desk-daemon`），提供 125Hz 守护引擎（支持 `--control-stdin` 双向 NDJSON 控制协议）以及完整 Agent CLI 命令/选项。
- **ui-mac**（`ui-mac/`，Swift 5.9 / SwiftUI `MenuBarExtra`，macOS 13+）：纯原生 macOS 菜单栏薄壳，通过 `DaemonProcessHost.swift` 与 `DaemonCliClient.swift` 零 FFI 托管内嵌的 `desk-daemon`（含权限引导、实时日志、灵敏度/触觉/LT 组合层与 Steam 模板同步）。
- **DeskMouse.App**（`net8.0-windows10.0.19041.0`，WinUI 3，`requireAdministrator`）：零 FFI 薄原生壳（`Program` 单实例互斥 + `--minimized`、`MainWindow`、`TrayIconManager` 纯 Win32 托盘），通过 `DaemonBridge/`（`DaemonProcessHost`、`DaemonCliClient`、`DaemonModels`）托管 `desk-daemon.exe`，已移除对 `DeskMouse.Core` 与 `DeskMouse.SteamSync` 的项目引用。
- **DeskMouse.VhfHid**（`native/DeskMouse.VhfHid/`）：自研 UMDF 2.x + 收件箱 `Vhf.sys` 复合虚拟 HID 驱动（键盘 + 相对鼠标 + 2D 滚轮）。
- **DeskMouse.VhfSetup**（`net8.0-windows`）：独立虚拟 HID 驱动安装、卸载、状态检查与 `WH_KEYBOARD_LL`/`WH_MOUSE_LL` 实机验收探针工具。
- **C# 基线库与三套离线测试**（`DeskMouse.Core`、`DeskMouse.SteamSync`、`DeskMouse.Cli` + `DeskMouse.Tests`、`DeskMouse.SteamSync.Tests`、`DeskMouse.Cli.Tests`）：保留在解决方案中作为协议与行为对照基线，每次双栈构建均全量回归验证。

### 高权限 / 中权限边界

- `DeskMouse.exe` 的清单是 `requireAdministrator`；托盘常驻由计划任务以 `HighestAvailable` 启动，
  拉起的子进程 `desk-daemon.exe` 继承高完整性级别并绑定 Windows Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`），
  可打开严格 SDDL 保护的 VHF 驱动并向管理员窗口/输入法悬浮窗注入输入，主窗口异常退出时子进程也会由内核立即回收。
- 直接在普通终端调用 `desk-daemon.exe` 时以调用者权限运行；只有 `autostart on/off` 需要管理员权限，
  非管理员会得到中文提示和退出码 1，不会做任何修改。
- CLI 修改 `config.json` 后，运行中的 `desk-daemon.exe` 自动热重载，UI 通过 `--control-stdin` 实时收到新状态；不需要也不应该重启主程序。
- MSI 的安装期自定义动作由 Windows Installer 以 SYSTEM 身份执行（`Execute=deferred`、`Impersonate=no`），
  直接调用 `"[INSTALLFOLDER]desk-daemon.exe" autostart on --exe "[INSTALLFOLDER]DeskMouse.exe"`，不需要用户再次确认 UAC。

### 关键路径

| 用途 | 路径 |
|---|---|
| 安装目录 | `C:\Program Files\Steam Controller Desk\` |
| 主程序（WinUI 3 薄壳） | `C:\Program Files\Steam Controller Desk\DeskMouse.exe` |
| Rust 原生核心 / CLI | `C:\Program Files\Steam Controller Desk\desk-daemon.exe` |
| 配置 | `%LOCALAPPDATA%\SteamControllerDesk\config.json` |
| 运行态 | `%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json` |
| 启动诊断日志 | `%LOCALAPPDATA%\SteamControllerDesk\startup.log`（不可写时回退 `%TEMP%\DeskMouse-startup.log`） |
| 计划任务 | `\SteamControllerDesk\AutoStart` |
| Steam 模板 | `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf` |
| 开始菜单快捷方式 | `%ProgramData%\Microsoft\Windows\Start Menu\Programs\Steam Controller 桌面鼠\Steam Controller 桌面鼠.lnk` |
| MSI（构建产物，不入库） | `installer\out\SteamControllerDesk-2.4.1.msi` |
| 发布目录（构建产物，不入库） | `publish\` |
| UIPI 排查辅助（只读） | `scripts\inspect-integrity.ps1`（读取指定进程的令牌完整性级别，用法见交接手册） |

`runtime-status.json` 由守护引擎在状态变化或约每 1 秒心跳时原子写入；`status` 通过 PID 判活，PID 已退出的残留文件会标记
`staleStatusFile=true`。界面里的「运行日志」只保留最近 30 条内存记录，不落盘；启动失败细节看 `startup.log`。

## Agent CLI 与守护协议（desk-daemon.exe）

安装后的默认路径：

```powershell
$cli = 'C:\Program Files\Steam Controller Desk\desk-daemon.exe'
```

### 守护进程模式与双向 NDJSON 控制协议

```powershell
# 独立运行 125Hz 原生守护引擎
& $cli daemon

# 由 WinUI 3 / SwiftUI 薄壳托管：启用 stdin/stdout 双向 NDJSON 协议（stdin EOF 时优雅退出）
& $cli daemon --control-stdin
```

- **stdin 指令（每行一条 JSON）**：`{"cmd":"pause"}`、`{"cmd":"resume"}`、`{"cmd":"reload"}`、`{"cmd":"yield","active":true|false}`、`{"cmd":"shutdown"}`；
- **stdout 事件（每行一条 JSON 并立即 flush）**：`ready`（`pid`、`version`）、`status`（完整 `RuntimeStatus`）、`radial`（`open`/`update`/`commit`/`cancel` + `sessionId`、`activeIndex`、`items`）、`microphone`（`ok`、`message`）、`log`（`info`/`warn`/`error`、`message`）。

### RT 快捷轮盘与麦克风轮换

1. 在设置中打开「RT 快捷轮盘」。初始关闭，首次开启空列表时正上方自动放入「切换麦克风」。任一方向都可换预设或选「留空」。仅已绑定方向显示白色圆形按钮，空位透明。选中时按钮放大并变紫，中央显示动作名称和松开提示。Windows 可用「预览轮盘」检查布局。
2. 在「麦克风轮换」中按顺序勾选常用输入，例如 USB 立麦和无线麦。重新勾选可排到末尾。「刷新设备」会重新枚举，「切换到下一个」可立即验证。只保存设备 ID，枚举和切换都不采集声音。
3. 按住 RT 至 65% 打开，推动右摇杆选中目标，**保持方向再松开 RT**（低于 45%）执行一次。先把摇杆回中即可取消。默认中心死区 0.35，回中阈值 0.30，方向迟滞 6°。使用模拟扳机轴，无需触发 R2Click。
4. 每次操作都读取系统当前默认输入，跳过离线设备。当前设备不在所选列表时从首个在线设备开始。没有其他候选时保留当前输入并显示提示。应用内固定选择了某支麦克风时，需先将该应用设为跟随系统默认输入。

**截图预设**

在任一方向选择「截图」，或运行 `radial set 2 screenshot` 绑定到正右方。上方的麦克风动作保持不变，升级不会自动覆盖已有方向。松开 RT 后先隐藏浮层，约 100 毫秒后再触发一次组合键。重开、断连、暂停和重载都会取消等待中的截图。

- Windows 发送 `Ctrl + Alt + A`。
- macOS 发送 `Control + Command + A`，配置中的 `LeftWindows` 在 Mac 上映射为 Command。

该动作需要截图工具已在本机注册相应全局热键。桌面鼠只发送快捷键，不读取或存储屏幕内容。预设在选择时写入平台对应的按键组合，跨系统复制配置后请在目标系统重新选择「截图」。

**麦克风平台支持**

Windows 通过 Core Audio 枚举活动录音端点，用非公开的 [IPolicyConfig 接口](https://github.com/amate/SetDefaultAudioDevice/blob/master/PolicyConfig.h) 更新常规、媒体、通信三种输入角色。macOS 使用 Core Audio HAL 设备 UID 和默认输入属性。两端需分别勾选设备，macOS 尚待实机验证。Linux 暂不支持切换麦克风。

Agent 可直接使用下列命令。设备 ID 取自本机的 `mic list`，请核对设备名称及 ID 后再写入。配置变更即时保存，守护进程自动重载。

```powershell
& $cli radial presets --json
& $cli radial on --json
& $cli radial set 0 mic --json
& $cli radial set 2 screenshot --json
& $cli radial set 4 "Key: F5" "刷新" --json
& $cli radial set 6 none --json
& $cli mic list --json
# 将两个占位值替换成实际 ID，可继续追加。省略全部 ID 会清空列表。
& $cli mic select "<输入设备 ID 1>" "<输入设备 ID 2>" --json
& $cli mic cycle --json
& $cli config get --json
```

`radial set` 以正上方为 0，顺时针编号到 7，留空保留原有方向。`radial off` 关闭轮盘并保留配置。`schema --json` 的 `radialPresets` 列出本平台预设；`SystemAction: CycleMicrophone` 也可以通过 `config bind` 绑定到单键或 LT 层。

### 全局选项与退出码

全局选项（可放在命令任意位置）：`--json` 输出干净 UTF-8 JSON；`--config <path>` 覆盖配置文件路径；`--status <path>` 覆盖运行态路径（默认跟随 `--config` 同目录，便于隔离测试）；`--help` / `-h`；`--version`。
退出码：`0` 成功，`1` 运行失败（含权限不足、Steam 目录不可用等），`2` 参数错误或配置校验失败。
出错且带 `--json` 时 stdout 也是 `{ "ok": false, "error": "...", "errorCode": "..." }`，stderr 另附中文说明。

### 帮助与自发现

```powershell
& $cli help
& $cli help sync-steam
& $cli help config
& $cli schema --json
```

`schema --json` 返回合法按钮名（含别名）、全部合法键名、鼠标按键名、动作种类、配置字段/约束/默认值、Steam 同步槽位、
命令表、示例与 `defaultConfig`。

### 状态

```powershell
& $cli status --json
```

关键字段：`engineRunning`、`staleStatusFile`、`statusPath`、`runtimeStatus`（原始状态对象：`pid`、`state`、`steamState`、
`controllerName`、`foregroundElevated`、`bindingsCount`、`inputBackend`、`inputBackendName`、`lastMessage`）、`steam.running/gameRunning/state`、
`configValid`、`bindingsCount`、`autoStartEnabled`、`autoStartTaskName`、`autoStartExePath`。
`state` 取值：`Active` / `YieldedToSteam` / `Paused` / `NoController` / `Error`。

### 配置读写

```powershell
& $cli config path
& $cli config get --json
& $cli config set mouseSensitivity 1500 --json
& $cli config set mouseDeadzone 0.001 --json
& $cli config set scrollSensitivity 24 --json
& $cli config set invertVerticalScroll true --json
& $cli config set invertHorizontalScroll true --json
& $cli config set trackpadHapticsEnabled false --json
& $cli config set trackpadHapticsStrength High --json
& $cli config set steamCoexistenceMode Manual --json
& $cli config set steamCoexistenceMode OffWhileSteam --json
& $cli config set steamCoexistenceMode OffOnlyInGame --json
& $cli config set autoStart true --json
& $cli config set leftTriggerHold.enabled true --json
& $cli config bind R1 "MouseButton: Left" --json
& $cli config bind L1 "MouseButton: Right" --json
& $cli config bind X "Key: rctrl" --json
& $cli config bind X "Key: RightControl" --json
& $cli config bind L4 "Key: Backspace" --json
& $cli config bind East "Key: Back" --layer leftTrigger --json
& $cli config bind South "Key: Space" --layer leftTrigger --json
& $cli config bind East "None" --layer leftTrigger --json
& $cli config bind Y "MouseButton: Middle" --json
& $cli config bind RightTrackpadClick "MouseButton: Left" --json
& $cli config bind LeftTrackpadClick "MouseButton: Right" --json
& $cli config bind West "SystemAction: ToggleTouchKeyboard" --json
& $cli config bind R1 "None" --json
& $cli config reset --json
```

| `config set` 字段 | 类型 | 默认值 | 约束 / 说明 |
|---|---|---|---|
| `mouseSensitivity` | number | `1200` | 大于 0 的有限数字 |
| `mouseDeadzone` | number | `0.0005` | `[0, 1)` |
| `scrollSensitivity` | number | `32` | 大于 0 的有限数字 |
| `invertVerticalScroll` | boolean | `false` | `true` / `false` |
| `invertHorizontalScroll` | boolean | `false` | `true` / `false` |
| `trackpadHapticsEnabled` | boolean | `true` | `true` / `false`，是否启用左右触控板 LRA 触觉反馈 |
| `trackpadHapticsStrength` | enum | `Medium` | `Low`（轻柔，-6 dB）/ `Medium`（适中，-3 dB）/ `High`（明显，0 dB） |
| `steamCoexistenceMode` | enum | `OffWhileSteam` | `OffWhileSteam`（开 Steam 即礼让）/ `OffOnlyInGame`（仅游戏时礼让，推荐配 Steam 桌面清零）/ `Manual`（仅手动） |
| `autoStart` | boolean | `false` | 仅配置标记；真实的计划任务用 `autostart on/off` 或界面开关管理 |
| `leftTriggerHold.enabled` | boolean | `true` | 是否启用左扳机（LT）组合键修饰层 |

- `config bind <button> <action> [--layer base|leftTrigger]`：未传 `--layer` 时默认 `base`；传 `--layer leftTrigger` 时写入 `config.LeftTriggerHold.Bindings[canonicalButton]`，设为 `None` 时移除该条目使其回落基础层；`<action>` 合法格式：`MouseButton: Left` / `MouseButton: Right` / `MouseButton: Middle`、
  `Key: <合法键名>`、`KeyCombo: <修饰键+主键>`（例如 `KeyCombo: LeftAlt+Tab` / `KeyCombo: Option+Tab`）、`SystemAction: ToggleTouchKeyboard`、`None`。键名大小写不敏感，支持别名（`rctrl` → `RightControl`、`ropt`/`RightOption` → `RightAlt`、`opt`/`Option` → `LeftAlt`、`enter` → `Return`、
  `esc` → `Escape`、`back` → `Backspace`、`del` → `Delete` 等）。
- 保存时按钮键会规范化为规范名（`R1` → `RightShoulder`），`base` 层同义旧条目被替换（`None` 写为 `"None"`）；`leftTrigger` 层 `None` 移除条目。
- `config set` / `bind` / `reset` 成功 JSON 都包含 `hotReload: true`、`configPath` 与完整新配置（`config bind` 另含 `layer` 与 `leftTriggerBindingsCount`）。
- 合法键盘键名完整列表用 `schema --json` 的 `validKeyNames` 查询。

### Steam 模板同步

```powershell
& $cli sync-steam --inspect --json
& $cli sync-steam --dry-run --json
& $cli sync-steam --apply --json
& $cli sync-steam --dry-run --mode blank --json
& $cli sync-steam --apply --mode blank --json
& $cli sync-steam --apply --inspect --json
& $cli sync-steam --apply --steam-dir "C:\Program Files (x86)\Steam" --json
```

- 默认（不传 `--apply`）是 **dry-run 只读预览**，不创建目录、不写任何文件。
- `--apply` 才原子写入 `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf` 并回读校验；
  不修改 `413080` 的云同步 autosave。
- `--mode mapped|blank`（默认 `mapped`）。`--mode blank` 生成配 `OffOnlyInGame` 的「全清零透传」模板
  `<Steam>\controller_base\templates\controller_triton_desk_mouse_blank.vdf`（标题 `Steam Controller 桌面清零 (DeskMouse 接管)`）：
  必须存在真实 `controller_base\desktop_neptune.vdf`（缺失直接报错，**不会**回退内置最小骨架）；遍历全部 group 设置 `mode="disabled"` 并彻底删除
  `inputs` / `settings` / `gameactions`，清空 `action_layers`，保留 `actions` / `preset` / `group_source_bindings` 骨架与
  `settings.left_trackpad_mode = right_trackpad_mode = 0`；校验全树零 `binding` 节点、零 `key_press/mouse_button/mouse_wheel/xinput_button/controller_action`。
- `--inspect` 只读巡检当前账号的 `configset_controller_triton.vdf`、按序列号生效的 `configset_<serial>.vdf` 与 `413080` 桌面布局，输出 `inspection` 报告
  （`effectiveLayoutPath`、`effectiveLayoutIsTriton`、`actualControllerType`、`keySummaries`、`warnings` 等）。
  当检测到序列号 `configset_<serial>.vdf` 含 `413080` 条目时：若对应 `413080\<serial>.vdf` 存在且为 `controller_triton` 则优先纳入有效布局识别；若缺失则在 `warnings` 中明确告警 Steam 会回退到内置 `steamdesktop.vdf` 造成冲突。
- 模板固定覆盖 10 个 Steam 槽位：`R1 L1 A B X Y DPadUp DPadDown DPadLeft DPadRight`。
  `None`、锁定槽位缺失或 Steam 不支持的动作会给出中文 `warnings` 并回退为槽位默认动作；
  不在 10 个槽位内的绑定（如 `L4`、`Key: Backspace` 等）同样告警并被忽略。
- 顶层结果字段：`ok`、`mode`、`dryRun`、`written`、`verified`、`steamDir`、`targetPath`、`baselineSource`、
  `templateMode`、`diffSummary`、`generatedVdf`、`appliedBindings`、`appliedTrackpadModes`、`warnings`、`nextStepGuide`、`profile`、`mapping`。
- `--inspect` 报告的每个 `SteamDesktopLayoutScan` 新增 `isEffectivelyBlank`、`enabledGroupCount`、`nonDisabledGroups`；
  顶层 `SteamDesktopLayoutReport` 新增 `effectiveLayoutIsBlank`（WinUI 的「仅游戏时礼让」提示条据此显示）。

### 配置 schema v3 与扩展层

`config.json` 的 `schemaVersion` 现为 **3**。读取 `schemaVersion == 1` 的旧配置时会按 `V1ToV2 → V2ToV3` 链式**无损迁移**并原子写回 v3；读取 `schemaVersion == 2` 时按 `V2ToV3` 无损迁移：
保留所有灵敏度、反转滚轮、Steam 模式、触觉设置与已有按键绑定；若 `LeftTriggerHold` 为 `null` 或处于未启用且无绑定的默认占位状态，则自动补齐并启用默认 LT 组合键（`LT+B=Backspace`、`LT+A=Space`）；若用户此前已经自定义过 `LeftTriggerHold`（已启用或有绑定），则原样保留绝不覆盖。`schemaVersion > 3` 被拒绝（坏配置按原逻辑备份并回退默认）。

```jsonc
{
  "schemaVersion": 3,
  "leftTriggerHold": {          // 左扳机迟滞修饰层，默认启用
    "enabled": true,
    "enterThreshold": 0.65,
    "exitThreshold": 0.45,
    "fallthroughToBase": true,
    "bindings": {
      "East": "Key: Backspace",
      "South": "Key: Space"
    }
  },
  "rightTriggerHold": {         // 右扳机 8 扇区轮盘，默认关闭
    "enabled": false,
    "enterThreshold": 0.65,
    "exitThreshold": 0.45,
    "radialMenu": {
      "innerDeadzone": 0.35,
      "deadzoneHysteresis": 0.05,
      "angularHysteresisDegrees": 6.0,
      "rotationOffsetDegrees": 0.0,
      "microphoneIds": [],        // 依次保存所选设备 ID，允许离线
      "items": []                 // 正上方起顺时针，每项包含 id、label、action
    }
  }
}
```

可通过 WinUI 主界面「LT 组合键（按住左扳机）」卡片、CLI `config set leftTriggerHold.enabled` / `config bind ... --layer leftTrigger` 或直接编辑 `config.json` 管理 `leftTriggerHold`。
`SystemAction: ToggleTouchKeyboard` 可直接用 `config bind <button> "SystemAction: ToggleTouchKeyboard"` 绑定到任意按钮。

### 计划任务自启

```powershell
& $cli autostart status --json
& $cli autostart xml --exe "C:\Program Files\Steam Controller Desk\DeskMouse.exe" --json
& $cli autostart xml --json
# 以下两条需要管理员 PowerShell；普通权限返回 errorCode=permission_denied 与退出码 1
& $cli autostart on --exe "C:\Program Files\Steam Controller Desk\DeskMouse.exe" --json
& $cli autostart off --json
```

任务名 `\SteamControllerDesk\AutoStart`，XML 含 `LogonTrigger` + `<Delay>PT3S</Delay>`、
`GroupId=S-1-5-32-544`（Administrators 组 SID）、`RunLevel=HighestAvailable`、`--minimized` 参数。
`--exe` 省略时默认使用与 `desk-daemon.exe` 同目录的 `DeskMouse.exe`。

### 手柄探测

```powershell
& $cli probe --seconds 2 --json
& $cli probe --seconds 10 --json
```

默认 2 秒、上限 30 秒、50ms 轮询一次。返回 `connected`、`deviceName`、`buttons`（采样期间按下过的规范名并集）、
`rawSdlButtons`（采样期间检测到的原始 `SDL_GamepadButton` 编号 `0..25` 并集）、`leftTouchpad`/`rightTouchpad`（`down`、`x`、`y`、`pressure`）、
`leftTouchpadMaxPressure` / `rightTouchpadMaxPressure` 与 `lastError`；结束时总会 `Release()` + `Dispose()`。

### 隔离配置路径

```powershell
& $cli --config "$env:TEMP\desk-mouse-test\config.json" config get --json
& $cli --config "$env:TEMP\desk-mouse-test\config.json" status --json
& $cli --config "$env:TEMP\desk-mouse-test\config.json" schema --json
```

指定 `--config` 后，`status` 读取同目录的 `runtime-status.json`，不会触碰真实 `%LOCALAPPDATA%` 下的配置。

## 构建、离线测试与 MSI 打包

### 环境要求

- Windows 10 1809+ / Windows 11 **x64**，PowerShell 5.1 或 PowerShell 7（脚本只用两者都支持的语法，并保存为 UTF-8 BOM）；
- **Rust 工具链**（`cargo.exe` / `rustc` / `clippy`）：默认使用 `%USERPROFILE%\.cargo\bin\cargo.exe`，不存在时回退 PATH 中的 `cargo.exe`；
- **.NET 8 SDK**：默认使用 `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`，不存在时回退 PATH 中的 `dotnet.exe`；
- 运行 WinUI 3 应用需要 **Windows App Runtime 1.8**（未随仓库提供）；
- 首次执行 `ensure-sdl3.ps1` 会从 SDL 官方 GitHub Release 下载 **SDL3 3.4.22** 的 `win32-x64` 包并校验 SHA-256，
  只解压 `native\win-x64\SDL3.dll`；
- 首次准备 WiX 需要 NuGet 网络；之后可离线复用 `installer\.tools`。

### 一键双栈构建 + 联合测试

```powershell
cd C:\src\steam-controller-desk-mouse
pwsh -File .\scripts\build.ps1
```

脚本步骤（PowerShell 5.1 / 7 兼容）：

1. `[1/5]` 调用 `scripts\ensure-sdl3.ps1`，保证 `native\win-x64\SDL3.dll` 存在；
2. `[2/5]` 在 `core-rs\` 执行 Rust 核心检查与 Release 编译：
   `cargo clippy --workspace --all-targets -- -D warnings` → `cargo test --workspace`（153 条测试）→ `cargo build --release -p desk-daemon`（约 1.37 MB）；
3. `[3/5]` 用 .NET 8 SDK 执行 `dotnet build SteamControllerDesk.sln -c Release -warnaserror -p:Platform=x64 --nologo`，
   `DeskMouse.App` 自动复制新鲜编出的 `desk-daemon.exe` 与 `SDL3.dll`；
4. `[4/5]` 依次运行三套 C# 离线基线测试（`DeskMouse.Tests`、`DeskMouse.SteamSync.Tests`、`DeskMouse.Cli.Tests`）；
5. `[5/5]` 输出 Rust（153 条）+ C#（3242 条断言）= 合计 3395 项双栈联合校验汇总；任一步失败立即非 0 退出。

### 驱动编译、安装与探针验证（UMDF2 + VHF）

环境要求：Visual Studio 2022 BuildTools（MSVC x64）、Windows 11 SDK `10.0.26100.0`；WDK 依赖包（`Microsoft.Windows.WDK.x64`）会在首次编译时自动下载并缓存到被 `.gitignore` 忽略的 `native\.wdk\`。

```powershell
# 1. 仅编译驱动并生成 .cat（不改本机信任根、不安装驱动）
pwsh -File .\scripts\build-vhf-driver.ps1

# 2. 编译并使用本地代码签名证书签名（公钥导出到 out\x64\DeskMouseVhfHid.cer，私钥留在 CurrentUser\My）
pwsh -File .\scripts\build-vhf-driver.ps1 -Sign

# 3. 管理员 PowerShell 下安装/验证/卸载（DeskMouse.VhfSetup.exe）
$setup = '.\src\DeskMouse.VhfSetup\bin\x64\Release\net8.0-windows10.0.19041.0\DeskMouse.VhfSetup.exe'
& $setup status --json
& $setup install --driver-dir .\native\DeskMouse.VhfHid\out\x64 --cert .\native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.cer --json
& $setup verify-probe --json
& $setup uninstall --json
```

### 生成 WiX 5 MSI（v2.4.1）

```powershell
pwsh -File .\installer\build-msi.ps1
# 跳过测试（仅确保 desk-daemon.exe 存在后直接发布 + 打包）：
pwsh -File .\installer\build-msi.ps1 -SkipTests
# 可选参数：
pwsh -File .\installer\build-msi.ps1 -DotnetPath 'C:\path\to\dotnet.exe' -CargoPath 'C:\path\to\cargo.exe' -WixVersion '5.0.2'
```

脚本实际流程：

1. 调用 `scripts\ensure-sdl3.ps1`；
2. 默认调用 `scripts\build.ps1`（Rust + .NET 8 双栈构建与联合测试）；`-SkipTests` 时跳过测试，仅确保 `core-rs\target\release\desk-daemon.exe` 已存在（缺失时自动编译）；
3. 清空 `publish\`，用 `dotnet publish`（`-c Release -r win-x64 --self-contained false -p:Platform=x64`）
   仅发布 `DeskMouse.App`，并确保同步 `core-rs\target\release\desk-daemon.exe` 到 `publish\desk-daemon.exe`（不再合并旧版 `DeskMouse.Cli`）；
4. 校验 `publish\` 必备清单（`DeskMouse.exe`、`DeskMouse.dll`、`DeskMouse.deps.json`、`DeskMouse.runtimeconfig.json`、`DeskMouse.pri`、`App.xbf`、`MainWindow.xbf`、`SDL3.dll`、`Assets\DeskMouse.ico`、`desk-daemon.exe`），
   并**反向校验不存在**旧核/旧 CLI 残留（`DeskMouse.Core.dll`、`DeskMouse.SteamSync.dll`、`DeskMouse.Cli.exe`）；
   随后运行 `publish\desk-daemon.exe schema --json` 自检并断言 `tool=desk-daemon`、`version=2.4.1`；
5. 准备 WiX 5.0.2：`installer\.tools\wix.exe` 不存在时，执行
   `dotnet tool install --tool-path installer\.tools wix --version 5.0.2`；并确保
   `WixToolset.Util.wixext` 已在当前用户的 WiX 全局扩展缓存中（`wix extension add -g ...`，`WixQuietExec` 所需）；
6. 执行 `wix build installer\Package.wxs -arch x64 -ext WixToolset.Util.wixext -o installer\out\SteamControllerDesk-2.4.1.msi`。
   本机 WiX Util 在系统临时目录解包时会被拒绝，因此 WiX 在 `installer\out` 下独立暂存，退出时清理，
   构建成功会打印 MSI 路径与大小。

本机实测产物：

- `installer\out\SteamControllerDesk-2.4.1.msi`；
- `publish\` 共 **49 个文件**（含 `DeskMouse.exe`、`desk-daemon.exe`、`DeskMouse.pri`、`App.xbf`、
  `MainWindow.xbf`、`SDL3.dll`、`Assets\DeskMouse.ico` 及 Windows App SDK 投影 DLL，无任何旧版 `.NET` 核心或旧 CLI 残留）；
- 同目录还会生成 `SteamControllerDesk-2.4.1.wixpdb`（调试符号，非安装必需）。

### MSI 内容与自定义动作

- `Name="Steam Controller 桌面鼠"`、`Manufacturer="wuhao-igno"`、`Version="2.4.1"`、`Language="2052"`、
  `Codepage="936"`、`Scope="perMachine"`、`Compressed="yes"`、`MediaTemplate EmbedCab="yes"`；
- 沿用 v1.x 的 `UpgradeCode="1D6CDDD7-00F8-4287-A61E-7653820EBC2E"` 不变，`MajorUpgrade`（降级有中文提示）；
  每次构建的 `ProductCode` 自动不同，升级时走 MajorUpgrade；
- 安装目录 `C:\Program Files\Steam Controller Desk\`，`Files Include="..\publish\**"` 收录全部 49 个文件；
- 开始菜单快捷方式「Steam Controller 桌面鼠」→ `[INSTALLFOLDER]DeskMouse.exe`；
  **不绑定 MSI Icon 表**，从固定路径 exe 读取内嵌图标，避免升级后任务栏固定副本丢图标；
- **安装/升级自定义动作**（`WixQuietExec`，`Execute=deferred`、`Impersonate=no`、`Return=ignore`）：
  `"[INSTALLFOLDER]desk-daemon.exe" autostart on --exe "[INSTALLFOLDER]DeskMouse.exe"`；
  排在 `InstallFiles` 之后，条件 `(NOT Installed OR REINSTALL OR UPGRADINGPRODUCTCODE) AND NOT REMOVE="ALL"`；
- **卸载自定义动作**：`"[System64Folder]schtasks.exe" /Delete /TN "\SteamControllerDesk\AutoStart" /F`；
  排在 `InstallInitialize` 之后、`RemoveFiles` 之前，条件 `REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE`，不依赖应用文件；
- 两个动作都用 `WixToolset.Util.wixext` 的 `WixQuietExec`，不会闪黑框；退出码被忽略（`Return=ignore`），
  即使任务注册/删除失败也不会让安装回滚。安装后可查看 MSI 日志里的 `WixQuietExec` 输出排查。

### 安装、启动与卸载

1. 双击 `installer\out\SteamControllerDesk-2.4.1.msi`（或 `msiexec /i ...`）。perMachine 安装会让 UAC 确认一次，
   向导完成后文件落在 `C:\Program Files\Steam Controller Desk\`，并已注册计划任务与开始菜单快捷方式。
   **从 v1.1.0–v2.4.0 覆盖升级**：直接运行 `2.4.1` MSI 即可（同一 `UpgradeCode` + `MajorUpgrade`，不必先手工卸载）；
   `%LOCALAPPDATA%\SteamControllerDesk\config.json` 保留，旧配置若为 `schemaVersion: 1` 或 `2`，
   Rust 核心会在首次读取时按 `V1→V2→V3` 无损迁移为 v3并原子写回。
2. **免 UAC 自启**：注销/重启后登录，计划任务延迟 3 秒以 `HighestAvailable` + `--minimized` 启动到托盘。
   验收时也可直接运行 `schtasks /Run /TN "\SteamControllerDesk\AutoStart"` 模拟登录触发，不应再弹 UAC。
3. 手动从开始菜单快捷方式启动 `DeskMouse.exe` 时，因为清单是 `requireAdministrator`，会弹一次 UAC；这是预期行为。
   验证命令：

   ```powershell
   schtasks /Query /TN "\SteamControllerDesk\AutoStart" /XML
   & 'C:\Program Files\Steam Controller Desk\desk-daemon.exe' autostart status --json
   & 'C:\Program Files\Steam Controller Desk\desk-daemon.exe' status --json
   ```

4. 卸载：设置 → 应用 → 已安装的应用 → 「Steam Controller 桌面鼠」→ 卸载（或对该 MSI 选卸载）。
   建议先从托盘菜单「退出程序」；卸载自定义动作会用 `schtasks.exe /Delete` 删除计划任务，并移除开始菜单快捷方式与安装目录。
   `%LOCALAPPDATA%\SteamControllerDesk\` 下的用户配置、运行态与启动日志**不会**被 MSI 删除，需要时手工清理。

完整的 GUI + 真机逐项验收步骤见 [`docs/computer-use-handoff.md`](docs/computer-use-handoff.md)。

## Steam 模板启用 3 步引导

1. **写入模板**：先确认当前配置已保存（必要时 `config reset` 回到一期默认），再执行：

   ```powershell
   & 'C:\Program Files\Steam Controller Desk\desk-daemon.exe' sync-steam --apply --json
   ```

   确认返回 `ok=true`、`written=true`、`verified=true`，且 `targetPath` 指向
   `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`。若 Steam 装在非默认位置，可加
   `--steam-dir "D:\Steam"`。
2. **在 Steam 里选用模板**：打开 Steam → 设置 → 控制器 → 桌面布局 → 模板 → 选中
   **「Steam Controller 桌面鼠标」** → 应用并保存为当前桌面布局。
3. **验证并回到桌面**：用 `sync-steam --inspect --json` 看 `inspection.effectiveLayoutIsTriton` 是否为 true；
   然后退出 Steam（约 6 秒后 DeskMouse 自动恢复 `Active`）用 DeskMouse，或保持 Steam 运行让 Steam 接管。
   若模板列表里暂时看不到「Steam Controller 桌面鼠标」，**完全退出并重启 Steam** 再看。

### 仅游戏时礼让（OffOnlyInGame）+ 桌面清零布局

1. 生成清零布局模板（默认 dry-run，确认后 `--apply`）：

   ```powershell
   & $cli sync-steam --dry-run --mode blank --json
   & $cli sync-steam --apply --mode blank --json
   ```

   需要真实 `controller_base\desktop_neptune.vdf`（缺失会报错，不用内置骨架）；只写 `controller_triton_desk_mouse_blank.vdf`。
2. 在 Steam → 设置 → 控制器 → 桌面布局中选用 **「Steam Controller 桌面清零 (DeskMouse 接管)」** 并保存；
   `sync-steam --inspect --json` 的 `inspection.effectiveLayoutIsBlank` 应变为 `true`。
3. 把共存策略设为 `OffOnlyInGame`（UI 选「仅游戏时礼让（推荐配 Steam 桌面清零）」，或 `config set steamCoexistenceMode OffOnlyInGame`）。
   Steam 桌面空闲时由 DeskMouse 接管手柄；进入游戏立刻礼让，退出游戏 400ms 后收回。
4. 如果选了 `OffOnlyInGame` 但当前 Steam 桌面布局不是清零布局，主界面会显示警告提示条引导先完成上面两步。
5. 想回到旧流程：`config set steamCoexistenceMode OffWhileSteam`，Steam 桌面布局重新选「Steam Controller 桌面鼠标」。

## Steam Deck / SteamOS 桌面模式部署（Linux 原生核心）

通过 `desk-platform-linux` 可在 Steam Deck 桌面模式（SteamOS 3.9+ / KDE Plasma Wayland）下复用同一套 `desk-core` 状态机与 `config.json` 交互，同时保证：

- **游戏模式（Gamescope / 大屏幕）完全零介入**：`desk-mouse.service` 绑定 `PartOf=plasma-workspace.target` 与 `WantedBy=plasma-workspace.target`，仅在 KDE Plasma 桌面模式启动；
- **桌面模式内自动礼让**：实时监控 `gameprocess_log.txt`（UI mode 4=大屏幕 / 7=桌面 + 游戏 PID 验活）与 `controller.txt`（`app: 413080` 桌面 vs `app: 769` 大屏幕/SteamOS 虚拟键盘 vs 游戏 AppID），一旦切进大屏幕、弹出软键盘或启动游戏即秒级交权给 Steam；
- **零 root / 不修改只读根分区**：直接利用 SteamOS 原厂 `70-steam-jupiter-input.rules` 授予 `deck` 用户的 `/dev/hidraw*` 与 `/dev/uinput` `uaccess` 权限，全部文件落在 `/home/deck/` 下（`~/.local/bin/desk-daemon`、`~/.config/steam-controller-desk/config.json`、`~/.config/systemd/user/desk-mouse.service`），系统更新不丢失；
- **View 键原生唤起 SteamOS 软键盘**：使用 `--mode blank-deck` 生成 `controller_neptune_desk_mouse_blank.vdf`（标题 `Steam Deck 桌面清零 (DeskMouse 接管)`），禁用其余 26 个 group，仅保留 `View`（`button_menu`）→ `controller_action SHOW_KEYBOARD`。

### 从 Windows 主机一键编译并部署到 Steam Deck

前置条件：本机 WSL（如 `Ubuntu-20.04`）已安装 Rust 与 GCC，且已配置免密 `ssh steamdeck`。

```powershell
cd C:\src\steam-controller-desk-mouse
# 完整执行 Linux clippy + 离线测试 + Release 编译 + 上传 + 生成 blank-deck 模板 + 重启服务
pwsh -File .\scripts\deploy-steamdeck.ps1 -SyncSteamTemplate -RestartService
```

首次部署后，在 Steam Deck 桌面模式打开 **Steam → 设置 → 控制器 → 桌面布局（Desktop Layout）→ 编辑 → 模板**，选择 **「Steam Deck 桌面清零 (DeskMouse 接管)」** 并应用即可。

## macOS 桌面模式适配与一键打包

`desk-platform-mac`、`desk-steamsync`（自动识别 `Steam.AppBundle/Steam/Contents/MacOS/controller_base`）、`desk-daemon` macOS 接线与 `ui-mac/` SwiftUI 菜单栏薄壳已有实现，本轮浮动键盘仍仅在 Windows 版可用。一键构建与固定本地签名步骤：

```bash
# 1. 前置依赖（Xcode Command Line Tools + Rust + SDL3）
brew install sdl3

# 2. 编译 Rust 核心 + SwiftUI 菜单栏壳并组装 SteamControllerDesk.app
cd steam-controller-desk-mouse
# 默认自动调用 scripts/ensure-mac-signing.sh，在未入库的 .local-signing/ 目录生成并持久化
# 10 年期本地固定代码签名证书与专用钥匙串（首次仅需一次用户级信任确认），用于保持签名身份稳定。升级后请复核辅助功能和输入监控权限。
# 如需改用已有外部钥匙串证书，也可传入 DESK_MOUSE_SIGN_IDENTITY="..."
./scripts/build-mac.sh

# 3. 启动并按菜单栏/设置页引导勾选「辅助功能」与「输入监控」权限
open dist/mac/SteamControllerDesk.app
```

详细原理、豆包语音唤醒门禁与排查清单见 [`docs/macos-port-guide.md`](docs/macos-port-guide.md)。

## 已知限制

- **Windows 端面向 2026 款 Steam Controller（`controller_triton`）与 Windows x64**；**Steam Deck 桌面模式通过 `desk-platform-linux` 面向内置 `controller_neptune`（`28DE:1205`）**。
- **Steam 共存策略**：默认 `OffWhileSteam` 只要发现 `steam.exe` 就立即放弃手柄，退出后 6 秒才恢复（推荐配 mapped 同步布局）。
  `OffOnlyInGame` 只在 `InGame` 礼让（推荐配 blank 清零布局，否则 Steam 空闲时两套输入会打架）；
  `Manual` 不会自动礼让，可用「暂停接管」手动让出（Steam 与 DeskMouse 同时读手柄可能产生竞争，不推荐日常使用）。
- **Steam 模板只有 10 个槽位**（R1、L1、A、B、X、Y、十字键四向）。触摸板按压 `RightTrackpadClick` / `LeftTrackpadClick`（默认未绑定）与 `View`
  由 DeskMouse 自己注入，不属于 10 个槽位，适配时安静忽略、不产生 warning；其他绑定（`L4/L5/R4/R5`、`Menu/Steam` 等）
  在 `sync-steam` 中只会产生 warning 并被忽略；`None` 或 Steam 不支持的动作会回退为槽位默认动作。
- **右扳机轮盘**由桌面鼠守护核心执行。暂停或礼让 Steam 时不可用。只有运行 WinUI 或 SwiftUI 桌面界面时才显示浮层。
- **Lizard Mode 恢复**：只在 `PauseOrSuspend` / `ProcessExit` 且 `SteamWatcher.State == NoSteam` 时发送 0x85 / 0x8E；礼让 Steam 绝不发送。
  `SDL_SendGamepadEffect` 失败时回退 HID 特征报告，仍失败则静默降级，不影响暂停/退出。
- **L2/R2 扳机点击**：SDL 3.4.22 的 Triton HIDAPI 驱动尚未上报 `TRITON_*_TRIGGER_CLICK`，配置和映射逻辑已就绪，
  但 `L2Click` / `R2Click` 目前不会触发，需等待 SDL 更新。
- **UIPI / 完整性级别**：只有高权限运行的 `DeskMouse.exe` 才能向更高完整性级别的窗口注入。如果桌面显示
  「标准用户（可能受 UIPI 拦截）」，说明引擎不是管理员，对提权窗口或输入法悬浮窗的点击可能被系统拦截。
  Steam 以普通权限运行时，它的桌面布局合成点击也可能被以更高完整性运行的输入法进程（如 `ImeService`）拦截；
  这属于 Windows UIPI 行为，排查方法见 `docs/computer-use-handoff.md` 的任务 5。
- **运行时依赖**：需要 .NET 8 桌面运行时（Windows Desktop Runtime x64）与 Windows App Runtime 1.8；安装包不内置它们。首次 SDL3 下载与首次 WiX 安装需要网络。
- **MSI 未签名**：可能出现 SmartScreen/UAC 的未知发布者提示，正式分发前应自行签名。
- **卸载保留用户数据**：`%LOCALAPPDATA%\SteamControllerDesk\`（config、runtime-status、startup.log）不在 MSI 组件内。
- **运行日志不持久**：UI 只显示最近 30 条内存日志；持久记录只有启动诊断 `startup.log`。
- 休眠/唤醒、系统关机时会释放全部按键并关闭手柄句柄；若异常断开手柄，引擎在下一次轮询重新枚举（约 250ms 尝试一次）。

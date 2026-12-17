# Computer Use 接力验收手册 — Steam Controller 桌面鼠

> 读者：拿到构建产物、可使用 **Computer Use（GUI 截图 / 鼠标键盘）** 的 验收代理。
>
> 本手册覆盖 5 个可以直接逐项执行的 **GUI + 真机** 验证任务。前序执行工程师已经实际跑通
> `scripts/build.ps1` 与 `installer/build-msi.ps1`，生成了 MSI；但按约定**没有安装 MSI**、
> 没有创建真实计划任务、也没有写真实 Steam 目录。安装与真机验证由拿到本手册的验收代理执行。
>
> 记号约定：**预期** 是正常结果；**若不符** 下面紧跟排查命令与处理方向。请逐项记录实测结果与证据，
> 不要为了让结果“通过”而修改系统安全设置（UAC、UIPI 等）。

## 0. 验收红线与操作约定

- 只有在验收被明确授权时才安装 MSI。安装会请求一次 UAC，由验收代理在 Computer Use 的桌面上确认。
- **只允许** `DeskMouse.Cli.exe sync-steam --apply` 写 `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`，
  以及 `sync-steam --apply --mode blank` 写 `<Steam>\controller_base\templates\controller_triton_desk_mouse_blank.vdf`。
  不要直接编辑、覆盖或删除 `C:\Program Files (x86)\Steam` 下的其他文件（尤其不要动 `413080` 云同步 autosave）。
  在 Steam 界面里选用模板，由 Steam 自己保存桌面布局。
- 不要替换 `C:\Program Files\Steam Controller Desk\SDL3.dll` 等安装文件；构建产物在仓库 `publish\` 中，验收时不需要重新构建。
- 验收证据建议放 `C:\src\steam-controller-desk-mouse\installer\out\acceptance-evidence\`
  （`installer\out\` 已被 `.gitignore` 忽略，不会误提交）。不要提交 `publish\`、`native\`、`installer\.tools\`、`installer\out\`。
- 每次测试结束恢复默认配置：`& $cli config reset --json`；若改过共存模式，确保回到 `OffWhileSteam`。
- 本机受限环境中系统 `%TEMP%` 可能拒绝子进程写入。需要临时文件时请放在
  `$root\installer\out\handoff-temp\` 下，并用完清理。

## 公共准备：前置环境与产物路径

### 前置环境

| 项目 | 要求 / 检查 |
|---|---|
| 系统 | Windows 10 1809+ 或 Windows 11，**x64**。`[Environment]::Is64BitOperatingSystem` 应为 `True`。 |
| 权限 | 用于安装的账户在 Administrators 组；UAC 保持开启（这样才能验证“免 UAC 提权自启”）。 |
| .NET 8 运行时 | WinUI 应用与 CLI 都是框架依赖发布。`dotnet --list-runtimes` 应含 `Microsoft.NETCore.App 8.x` 与 `Microsoft.WindowsDesktop.App 8.x`。 |
| Windows App Runtime 1.8 | WinUI 3 非打包应用需要。可查 `Get-AppxPackage | Where-Object Name -like '*WindowsAppRuntime*'`，版本应含 8。缺它时 `startup.log` 会有 Bootstrap 初始化失败的记录。 |
| Steam | 已安装并已登录；知道安装目录。通常 `C:\Program Files (x86)\Steam`，可用 `(Get-ItemProperty 'HKCU:\Software\Valve\Steam').SteamPath` 确认。 |
| Steam Controller（2026） | 已通过 USB、蓝牙或 Puck 连接并唤醒；`controller_type` 为 `controller_triton`。任务 2/3 还需要真机按压。 |
| 豆包输入法 | 已启动，能正常用语音输入；屏幕右下角能看到**豆包输入法悬浮语音按钮**；任务 5 要比较其 `ImeService` 进程完整性级别。 |
| 其他 | Steam 已完全退出（包括托盘）才能做任务 2；任务 4/5 才打开 Steam。 |

### 产物路径

| 名称 | 路径 |
|---|---|
| 仓库根 | `C:\src\steam-controller-desk-mouse` |
| MSI | `C:\src\steam-controller-desk-mouse\installer\out\SteamControllerDesk-1.2.0.msi` |
| 构建用发布目录 | `...\desk-mouse\publish\`（57 个文件） |
| 安装目录 | `C:\Program Files\Steam Controller Desk\` |
| 主程序（高权限） | `C:\Program Files\Steam Controller Desk\DeskMouse.exe` |
| CLI（中权限） | `C:\Program Files\Steam Controller Desk\DeskMouse.Cli.exe` |
| 配置 | `%LOCALAPPDATA%\SteamControllerDesk\config.json` |
| 运行态 | `%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json` |
| 启动日志 | `%LOCALAPPDATA%\SteamControllerDesk\startup.log`（不可写时 `%TEMP%\DeskMouse-startup.log`） |
| 计划任务 | `\SteamControllerDesk\AutoStart` |
| Steam 模板 | `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf` |
| 开始菜单快捷方式 | `%ProgramData%\Microsoft\Windows\Start Menu\Programs\Steam Controller 桌面鼠\Steam Controller 桌面鼠.lnk` |
| 完整性级别辅助脚本 | `...\desk-mouse\scripts\inspect-integrity.ps1`（只读） |

> 说明：MSI 按需求只创建**开始菜单**快捷方式（目标 `[INSTALLFOLDER]DeskMouse.exe`），不创建桌面快捷方式。
> “桌面入口”请从桌面按 Win 打开开始菜单搜索 / 所有应用中的「Steam Controller 桌面鼠」；没有桌面快捷方式不算失败。

### 统一变量（每个新 PowerShell 窗口先执行一次）

```powershell
$root    = 'C:\src\steam-controller-desk-mouse'
$msi     = Join-Path $root 'installer\out\SteamControllerDesk-1.2.0.msi'
$install = 'C:\Program Files\Steam Controller Desk'
$exe     = Join-Path $install 'DeskMouse.exe'
$cli     = Join-Path $install 'DeskMouse.Cli.exe'
$cfgDir  = Join-Path $env:LOCALAPPDATA 'SteamControllerDesk'
$cfg     = Join-Path $cfgDir 'config.json'
$ev      = Join-Path $root 'installer\out\acceptance-evidence'
New-Item -ItemType Directory -Path $ev -Force | Out-Null
```

## v1.2.0（Phase A）新增能力与验收要点

> **本阶段边界**：只完成代码、离线单元测试与 MSI 构建；**没有修改本机 Steam 目录下的真实用户配置，也没有安装 1.2.0 MSI**。
> 下面列出 v1.2.0 相对 1.1.0 的新增与修复，便于验收代理在获授权后逐项核对；旧版验收任务 1~5 的基本流程仍然适用。

1. **Steam 共存 `OffOnlyInGame = 2`**（UI 文案「仅游戏时礼让（推荐配 Steam 桌面清零）」）：
   `NoSteam → Active`、`SteamIdle → Active`、`InGame → Yield`；`InGame → SteamIdle` 有独立 400ms 短去抖 `InGameReclaimDebounce`，
   Steam 整个退出仍走 6 秒 `ResumeDebounce`。`SteamWatcher.Mode` setter 统一由 `ComputeShouldYield()` 计算，
   运行中从 `OffWhileSteam` 切到 `OffOnlyInGame` 不会残留 `_shouldYield=true`；`RemainingGrace` 在短去抖期间也返回剩余时间。
2. **SteamWatcher 假阳性修复**：`IsSteamGameRunning` 只读 `HKCU\Software\Valve\Steam\RunningAppID != 0`，彻底移除 `Apps\*` 的 `Running` OR 回退
   （本机 `Apps\1088850\Running=1` 的卸载残留不再造成永久的 `InGame`）。`IsSteamGameRunningFrom(Func<string, object?>)` 作为可注入的离线测试入口。
3. **SDL 手柄选型与模拟量**：`Sdl3ControllerBackend.IsPhysicalSteamController(vendor, product, name)` 只接受 Valve 物理 PID 白名单
   `0x1102 / 0x1142 / 0x1302 / 0x1303 / 0x1304 / 0x1305`，显式排除 `0x11FF` 与名称含 `Steam Virtual Gamepad` 的虚拟手柄；
   `TryInitialize` 补 `SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS","1")`；读取 `SDL_GetGamepadAxis` 的
   LEFT_TRIGGER=4 / RIGHT_TRIGGER=5 / RIGHTX=2 / RIGHTY=3，归一化写入 `ControllerState` 的新 `init` 属性
   `LeftTrigger`、`RightTrigger`、`RightStickX`、`RightStickY`。
4. **双触摸板按压 + LeftPadClickGate**：`ControllerButton.LeftTrackpadClick = 1u << 19`（SDL_GAMEPAD_BUTTON_TOUCHPAD = 20）、
   `RightTrackpadClick = 1u << 20`（SDL_GAMEPAD_BUTTON_MISC2 = 21）；默认 `RightTrackpadClick → MouseButton: Left`、
   `LeftTrackpadClick → MouseButton: Right`。左板滚动活动后 120ms 内的按压静默抑制到物理抬起（不补发），75ms 防按压弹跳；
   一旦接受左板右键按下，按住期间暂停左板滚轮输出，抬起后清空余量恢复。被接受的左右按压触发 `PulseTrackpadClick`（`0x82 command=0x02 CLICK_STRONG`），
   被门控拦截时不震动；pending 槽给 CLICK_STRONG 最高优先级，绝不会被下一帧普通 tick 覆盖。
5. **schema v2 无损迁移 `ConfigMigrations.V1ToV2`**：读取 `schemaVersion == 1` 的旧 `config.json` 时无损保留灵敏度、反转滚轮、Steam 模式、
   触觉与已有按键绑定，升为 v2 并原子写回；缺失 `RightTrackpadClick` / `LeftTrackpadClick` 时自动补齐为左键 / 右键；
   新扩展层默认 `enabled: false`；`schemaVersion > 2` 仍拒绝。
6. **左扳机修饰层 `leftTriggerHold`**：迟滞阈值进入 0.65 / 退出 0.45、`fallthroughToBase` 默认 true、`bindings` 字典；
   每次切层 `ReleaseHeldActionsOnly()` 抬起旧层全部按住动作并重播种 `_lastButtons` / `_suppressedUntilRelease`，按住键切层绝不卡键、绝不误弹回触发。
7. **右扳机 8 扇区轮盘口子 `rightTriggerHold` + `RadialMenuOptions`**：`RadialMenuStateMachine`（0=正上顺时针 8 扇区，`atan2(x,-y)`，
   wrap `[-180,180)`，角度迟滞 6°、中心死区 0.35 + 迟滞 0.05、`SessionId` 递增、换格触发 `PulseRadialSelectionChanged`），
   `IRadialMenuHost` / `NullRadialMenuHost`；轮盘打开时优先于 `LeftTriggerHold` 并 flush 旧层。`items` 为预留列表，本阶段没有轮盘 UI。
8. **内置系统动作**：`ActionKind.SystemAction` / `SystemActionType.ToggleTouchKeyboard`，绑定文本 `"SystemAction: ToggleTouchKeyboard"`；
   `Win32InputInjector.SystemAction` 在独立 STA 后台线程优先调用 COM `ITipInvocation.Toggle(GetDesktopWindow())`
   （CLSID_UIHostNoLaunch `4CE576FA-83DC-4F88-951C-9D0782B4E376`，IID_ITipInvocation `37C994E7-432B-4834-A2F7-DCE1F13B834B`），
   失败回退启动 `CommonProgramFiles\microsoft shared\ink\TabTip.exe`；绝不阻塞输入线程，异常吞掉记录到 `LastSystemActionError`。
9. **安全的 0 秒 Lizard Mode 恢复**：`TritonLizardModeRestore` 构造两条 64 字节恢复帧 `[0x01,0x85,0…]` / `[0x01,0x8E,0…]`；
   `IControllerBackend.Release(ControllerReleaseReason reason, bool restoreLizardMode)`（保留无参 `Release()` 不恢复）。
   **只有 `reason` 为 `PauseOrSuspend` / `ProcessExit` 且 `SteamWatcher.State == NoSteam` 才传 `restoreLizardMode = true`**，
   `YieldToSteam`（含进游戏交权）与 `DisconnectOrError` 绝不发送 `0x85` / `0x8E`；后端优先 `SDL_SendGamepadEffect`，失败回退 HID 特征报告。
10. **输入后端抽象**：`DeskMouse.Core.Input.IInputBackendInfo` / `InputBackendKind`（`Win32SendInput = 0` 默认 / `VhfVirtualHid = 1` 为 v1.3.0 预留）；
    `Win32InputInjector` 实现该接口；`RuntimeStatus` 新增 `inputBackend`、`inputBackendName` 诊断字段。本阶段不安装任何 VHF 驱动。
11. **WinUI 3**：Steam 共存下拉新增「仅游戏时礼让（推荐配 Steam 桌面清零）」；选中 `OffOnlyInGame` 且当前 Steam 桌面布局
    `effectiveLayoutIsBlank == false` 时显示醒目中文 `BlankLayoutHintBar`；新增「触摸板按压（左板右键 · 右板左键）」编辑区、
    `SystemAction: ToggleTouchKeyboard` 选项；Steam 同步区提供「生成清零布局（配仅游戏时礼让）」与「生成同步布局（配开 Steam 即礼让）」两个操作。
12. **版本与 MSI**：全部 csproj 的 `Version` = `1.2.0`、`AssemblyVersion` / `FileVersion` = `1.2.0.0`；`installer\Package.wxs` 的 `Version="1.2.0"`；
    CLI `schema.version = 1.2.0`；产物 `installer\out\SteamControllerDesk-1.2.0.msi`。`UpgradeCode` 仍为 `1D6CDDD7-00F8-4287-A61E-7653820EBC2E`。

### v1.2.0 建议的验收命令（只读 / dry-run 优先）

```powershell
$schema = & $cli schema --json | ConvertFrom-Json
$schema.version                                        # 预期 1.2.0
$schema.validControllerButtonNames.Count               # 预期 21
$schema.validActionNames -contains 'SystemAction'      # 预期 True
$schema.steamSyncModes                                 # 预期 mapped blank

$cfg = & $cli config get --json | ConvertFrom-Json
$cfg.schemaVersion                                     # 预期 2
$cfg.bindings.RightTrackpadClick                       # 预期 MouseButton: Left
$cfg.bindings.LeftTrackpadClick                        # 预期 MouseButton: Right
$cfg.leftTriggerHold.enabled; $cfg.rightTriggerHold.enabled   # 预期 False False

& $cli config set steamCoexistenceMode OffOnlyInGame --json
& $cli config bind West 'SystemAction: ToggleTouchKeyboard' --json

# 会写 Steam 模板目录；未获授权写 Steam 时只做 --dry-run
& $cli sync-steam --dry-run --mode blank --json        # templateMode=BlankPassthrough，targetPath 以 _blank.vdf 结尾，verified=True
& $cli sync-steam --inspect --json                     # inspection.effectiveLayoutIsBlank / layouts[].enabledGroupCount / nonDisabledGroups
```

**验收注意**：`OffOnlyInGame` 必须配合 Steam 桌面「清零布局」才安全（界面有醒目提示条；Steam 空闲时 DeskMouse 仍在接管，若 Steam 桌面布局还在输出鼠标/键盘，两套输入会打架）。
写完清零布局后仍需在 Steam 桌面布局 UI 里选「Steam Controller 桌面清零 (DeskMouse 接管)」并保存；与 old `OffWhileSteam` 配「Steam Controller 桌面鼠标」的流程互不影响。
切回 `OffWhileSteam` 之前可 `config reset --json`（默认回到 `OffWhileSteam`，12 条键位含双触摸板按压）。

## v1.1.0 真机反馈修复与新增能力（相对 1.0.0）

> 1.1.0 是“真机反馈修复版”，下面 3 项是本次验收的重点（对应任务 2、3 里的新增条目）。

1. **`X → 右 Ctrl` 唤醒豆包语音（修复 1）**：标准键改用硬件 Set-1 扫描码注入——`wVk=0`、`wScan=0x1D`、
   `dwFlags=0x0009`（按下：`KEYEVENTF_SCANCODE|KEYEVENTF_EXTENDEDKEY`）/`0x000B`（抬起：再加 `KEYEVENTF_KEYUP`）。
   Windows 因此向 TSF 输入法派发 `wParam=VK_CONTROL (0x11)` + `lParam` 扩展位，豆包 `ITfKeyEventSink` 才认得出是右 Ctrl；
   旧版直接填 `wVk=0xA3` 会让 TSF 收到 `wParam=0xA3`，所以无法唤醒。左 Ctrl 为 `wScan=0x1D` 无 EXTENDEDKEY（`0x0008/0x000A`）；
   右 Shift `0x36` 无 EXTENDEDKEY；右 Alt `0x38` + EXTENDEDKEY。媒体/浏览器键、F13..F24、Windows/Apps 等仍走原 `wVk` 模式。
   **验收**：Steam 退出、DeskMouse `Active` 时，在可输入文字的文本框单按一次手柄 `X` → 豆包语音浮层弹出并持续收音，
   再按一次 `X` → 结束；与物理键盘右 Ctrl 对照结果一致（任务 2 第 8 项）。
2. **触控板 LRA 震动反馈（修复 2）**：`SDL_GetGamepadPath` 取 SDL 当前手柄接口路径 → `SDL_hid_open_path` 共享打开 →
   `SDL_hid_write` 写 Triton `0x82`（4 字节 `[0x82, side, command, gain_db]`；0x82 的 `side: 0=左 / 1=右`，
   `command=1`，gain：Low -6 dB / Medium -3 dB / High 0 dB）。右触控板滑行按归一化欧氏位移累积 0.045 且间隔 ≥18ms
   发 Right tick；左触控板每次实际滚轮输出且间隔 ≥25ms 发 Left tick；抬手清空右板累积器；`trackpadHapticsEnabled=false` 时全静默。
   **验收**：任务 2 第 10–13 项。
3. **左触控板自然滚动一键切换 + 触觉开关（修复 3）**：
   - WinUI 文案：「反转垂直滚轮（自然滚动：手指下滑内容下移）」「反转水平滚轮方向」；核心参数卡片新增
     「触控板震动反馈」ToggleSwitch 与强度 ComboBox（轻柔 / 适中（默认）/ 明显），改动实时保存并热重载。
   - 托盘右键菜单新增带 `MF_CHECKED` 勾选状态的两项：「左触控板自然滚动（反转垂直）」「触控板震动反馈」，
     点击即写 `config.json` 并热重载（约 1 秒级），不需要打开主窗口。
   - CLI `config set` / `schema` 新增 `trackpadHapticsEnabled`（true/false）与 `trackpadHapticsStrength`（Low/Medium/High）；
     `schema.version = 1.1.0`。
   - MSI：`Version="1.1.0"`，`UpgradeCode` 仍为 `1D6CDDD7-00F8-4287-A61E-7653820EBC2E`，可直接覆盖升级 1.0.0
     （旧 `config.json` 缺少触觉字段时自动取 `true` / `Medium`）。

---

## 任务 1：MSI 安装与免 UAC 提权自启验证

**目标**：安装 MSI 到 `C:\Program Files\Steam Controller Desk\`，核实计划任务、入口、托盘/右键菜单和“管理员”状态显示，
并证明计划任务启动时**不再弹 UAC**。

### 1.1 安装前基线（先记录）

```powershell
Test-Path -LiteralPath $msi                 # 预期 True
(Get-Item -LiteralPath $msi).Length          # 预期 9764864（本次构建；重建可能略有差异）
Test-Path -LiteralPath $install              # 预期 False（若是 True，说明已有旧安装，先确认/卸载干净）
Get-Process DeskMouse -ErrorAction SilentlyContinue   # 预期无输出
schtasks /Query /TN "\SteamControllerDesk\AutoStart" 2>$null
$LASTEXITCODE                                # 预期非 0：任务尚不存在（记住这个基线）
```

若已有旧 `DeskMouse.exe` 或旧计划任务：先在 设置 → 应用 中卸载旧版，确认安装目录和计划任务都不存在后再继续；
在记录里注明“基线不干净”。

### 1.2 安装

两种方式任选其一（推荐用 Computer Use 走图形界面，日志更直观的是命令行方式）：

**A. Computer Use（双击）**

1. 用资源管理器打开 `$root\installer\out`，双击 `SteamControllerDesk-1.2.0.msi`。
2. 在 UAC 对话框选择「是」。本包没有自定义安装向导，通常只出现 Windows Installer 的进度窗口并自动结束。
3. 注意观察：安装过程中及结束后**不应再有第二个 UAC**，不应弹出命令行黑框。

**B. PowerShell 带日志安装**

```powershell
$msiLog = Join-Path $ev 'msi-install.log'
$p = Start-Process msiexec.exe -ArgumentList "/i `"$msi`" /l*v `"$msiLog`"" -Verb RunAs -PassThru -Wait
$p.ExitCode     # 预期 0；3010 也表示成功但要求重启
```

**预期**：退出码 0/3010；安装日志末尾没有 `Return value 3`。

```powershell
Select-String -Path $msiLog -Pattern 'WixQuietExec|QuietAutostartOn|Return value 3' |
    Select-Object -Last 30 | ForEach-Object { $_.Line }
```

日志中应能看到 `WixQuietExec` 执行
`"C:\Program Files\Steam Controller Desk\DeskMouse.Cli.exe" autostart on --exe "C:\Program Files\Steam Controller Desk\DeskMouse.exe"`，
且没有 `Return value 3`。自定义动作 `Return="ignore"`：若任务没建成，安装仍会成功，需要靠下面的任务查询来判断。

### 1.3 安装文件与开始菜单入口

```powershell
'DeskMouse.exe','DeskMouse.Cli.exe','DeskMouse.pri','App.xbf','MainWindow.xbf','SDL3.dll','Assets\DeskMouse.ico' |
    ForEach-Object { [pscustomobject]@{ File = $_; Exists = Test-Path -LiteralPath (Join-Path $install $_) } } |
    Format-Table -AutoSize
(Get-ChildItem -LiteralPath $install -Recurse -File).Count    # 预期 57

$lnk = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Steam Controller 桌面鼠\Steam Controller 桌面鼠.lnk'
Test-Path -LiteralPath $lnk                                   # 预期 True
$sc = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
$sc.TargetPath                                                # 预期 C:\Program Files\Steam Controller Desk\DeskMouse.exe
$sc.WorkingDirectory                                          # 预期 C:\Program Files\Steam Controller Desk
```

再按 Win 键输入 `Steam Controller 桌面鼠` 搜索，截图记录开始菜单入口。也可以点击该快捷方式启动
（会弹一次 UAC，因为 `DeskMouse.exe` 的清单是 `requireAdministrator`；点「是」后窗口应出现）。

### 1.4 计划任务与免 UAC 启动（核心）

```powershell
schtasks /Query /TN "\SteamControllerDesk\AutoStart" /XML
$taskXml = (schtasks /Query /TN "\SteamControllerDesk\AutoStart" /XML) -join "`n"
$taskXml -match 'HighestAvailable'          # 预期 True
$taskXml -match 'S-1-5-32-544'               # 预期 True：Administrators 组
$taskXml -match 'PT3S'                       # 预期 True：登录后延迟 3 秒
$taskXml -match '--minimized'                # 预期 True
$taskXml -match 'Steam Controller Desk\\DeskMouse\.exe'   # 预期 True

& $cli autostart status --json | ConvertFrom-Json | Select-Object enabled,taskName,exePath
# 预期 enabled=True、taskName=\SteamControllerDesk\AutoStart、exePath=...\DeskMouse.exe
```

现在**用计划任务**模拟登录自启（不是从快捷方式启动，避免拿 UAC 提权后的状态冒充验证）：

```powershell
schtasks /Run /TN "\SteamControllerDesk\AutoStart"
Start-Sleep -Seconds 5
Get-Process DeskMouse | Select-Object Id,ProcessName,Path
```

**预期**：

- 不出现 UAC 弹窗、不出现主窗口（只驻留托盘，`--minimized`），托盘区出现图标（Windows 11 可能在“隐藏的图标”∧ 里，点开再看）；
- `Get-Process DeskMouse` 有且仅有一个进程，路径是 `C:\Program Files\Steam Controller Desk\DeskMouse.exe`；
- 此时 `& $cli status --json | ConvertFrom-Json` 应显示 `engineRunning=True`；`runtimeStatus.state` 在 Steam 已退出且有手柄时是
  `Active`，没有手柄是 `NoController`，Steam 正在运行则是 `YieldedToSteam`（**不是失败**）；`runtimeStatus.controllerName` 非空时说明手柄已识别。
- 确认这是高权限进程：

```powershell
& "$root\scripts\inspect-integrity.ps1" -Name DeskMouse,explorer,steam
```

  预期 `DeskMouse` 的 `Integrity` 是 **`High / 高（管理员）`**（SID `S-1-16-12288`）；`explorer` 通常是 Medium。
  若 `DeskMouse` 是 Low/Medium：立即按下面的排查处理，否则后续 UIPI 相关结论不成立。

### 1.5 托盘图标、右键菜单与高权限状态显示（GUI）

1. 找到托盘里的 DeskMouse 图标（隐藏图标面板里可能），**右键**。截图并核对菜单项：
   - `打开设置窗口`
   - `暂停接管`（若当前已暂停则显示 `恢复接管`）
   - `☑ 左触控板自然滚动（反转垂直）`（带勾选状态；默认未勾选，点击后应勾选）
   - `☑ 触控板震动反馈`（带勾选状态；默认已勾选）
   - `同步配置到 Steam 模板`
   - 分隔线
   - `退出程序`
2. 点击 `打开设置窗口`（或左键/双击托盘图标）。应出现标题为 `Steam Controller 桌面鼠` 的 WinUI 3 窗口。
3. 在窗口顶部卡片核对：
   - 「权限状态」= **`管理员（可穿透 UIPI）`**；
   - 状态徽章按实际显示 `运行中` / `已礼让 Steam` / `未连接手柄` / `已暂停` / `错误`之一；
   - 「当前手柄」在已连接时显示设备名称（如 `Steam Controller`）；「Steam 状态」显示 `未运行` 或 `已运行（桌面）`；
   - 可见「核心开关与参数」「按键映射总览与动态编辑器」「Steam 模板同步与 Agent 接入」「运行日志」等区块；
   - 核心参数卡片里有：`反转垂直滚轮（自然滚动：手指下滑内容下移）`、`反转水平滚轮方向`、`触控板震动反馈` ToggleSwitch、
     `触控板震动强度` ComboBox（`轻柔` / `适中（默认）` / `明显`）。
4. （可选）右键托盘 → `暂停接管` → 徽章变为 `已暂停`，菜单项变为 `恢复接管`；再点一次恢复。不要给后续任务留下暂停状态。

### 1.6 任务 1 通过标准

- [ ] MSI 退出码 0/3010；安装目录 57 个文件齐全；开始菜单快捷方式指向正确；
- [ ] `schtasks /Query ... /XML` 成功，XML 含 HighestAvailable、S-1-5-32-544、PT3S、--minimized；
- [ ] `autostart status --json` 的 `enabled=True`；
- [ ] `schtasks /Run` 后**没有 UAC**、无主窗口、托盘图标出现，`DeskMouse` 完整性为 High；
- [ ] 界面「权限状态」显示 `管理员（可穿透 UIPI）`，界面新文案与触觉开关/强度下拉框齐全；
- [ ] 托盘右键菜单 6 个功能项齐全（含 2 个带 `MF_CHECKED` 勾选状态的新开关）；
- [ ] `status --json` 的 `engineRunning=True`，状态与当前 Steam/手柄情况一致。

### 1.7 若不符：排查与修复

| 现象 | 排查 | 处理 |
|---|---|---|
| `msiexec` 返回 1603 / 安装失败 | `Get-Content $msiLog -Tail 80`；搜索 `Return value 3` | 确认用管理员账户安装、MSI 文件大小正确；若被杀毒拦截需放行。重跑安装前先卸载残留。 |
| 安装成功但任务不存在 | 日志搜索 `WixQuietExec`、`QuietAutostartOn`；看是否被条件跳过 | 用**管理员 PowerShell** 手工执行 `& $cli autostart on --exe $exe --json`；若成功说明 CA 未运行，记录并交回开发。若提示权限不足，说明当前终端没有提权。 |
| `schtasks /Query` 提示找不到任务 | 直接 `schtasks /Query /TN "\SteamControllerDesk\AutoStart"` 看中文错误；`Get-ScheduledTask -TaskPath '\SteamControllerDesk\'`（如可用） | 同上一行；必要时手工 `autostart on` 后继续其它验证，并在报告标注“MSI CA 未成功”。 |
| `schtasks /Run` 后 `DeskMouse` 为 Medium/标准用户 | `inspect-integrity.ps1 -Name DeskMouse`；`schtasks /Query /XML` 看 `<RunLevel>` | 先从托盘退出 `DeskMouse`，再 `schtasks /Run`；不要用开始菜单快捷方式（它自己会 UAC）。若仍是 Medium，记录并检查任务的 Principal 配置。 |
| 托盘无图标 / 无进程 | `Get-Content (Join-Path $cfgDir 'startup.log') -Tail 30`；`Test-Path $exe`；`Test-Path "$install\DeskMouse.pri"` | 缺 WinUI 资源 → 重新安装 MSI；缺 Windows App Runtime 1.8 → 安装对应运行时；Bootstrap 失败写进日志。必要时 `Stop-Process -Name DeskMouse -Force` 后由任务重启。 |
| 界面「权限状态」显示 `标准用户（可能受 UIPI 拦截）` | 说明进程不是管理员 | 退出托盘程序，用 `schtasks /Run /TN "\SteamControllerDesk\AutoStart"` 启动；不要以普通方式直接运行 exe。 |
| CLI 报 hostfxr / 缺 .NET | `dotnet --list-runtimes` | 安装 .NET 8 Desktop Runtime；安装后重开终端。 |

---

## 任务 2：脱离 Steam 真机手感与语音输入验证

**目标**：Steam 完全退出时 `DeskMouse` 为 `Active`；右/左触控板、R1/L1/A/B/Y、X→右 Ctrl、以及高权限
`DeskMouse.exe` 直接左击豆包悬浮语音按钮都按预期工作。

### 2.1 前置确认（Steam 完全退出）

1. 退出 Steam：托盘 Steam 图标右键 → `退出`（不是只关窗口）。
2. 等 7 秒以上（退出后有 6 秒去抖）。
3. 若 `DeskMouse` 还在运行但没有主窗口，先通过托盘 `打开设置窗口` 把窗口打开，方便看状态。

```powershell
Get-Process steam -ErrorAction SilentlyContinue | Select-Object Id,Path    # 预期无输出
Start-Sleep -Seconds 7
$s = & $cli status --json | ConvertFrom-Json
$s.engineRunning                       # 预期 True
$s.runtimeStatus.state                 # 预期 Active（手柄已连接时）
$s.runtimeStatus.steamState            # 预期 NoSteam
$s.runtimeStatus.controllerName        # 预期非空（如 Steam Controller）
```

若 `state=NoController`：确认手柄已唤醒并连接，然后做一次采样：

```powershell
& $cli probe --seconds 5 --json
# 采样 5 秒内请按下 A、B、X、Y、R1、L1；观察 connected=true、deviceName、buttons 并集、左右触控板坐标
```

准备：打开「记事本」写一些文字；打开一个可滚动的长页面（例如浏览器的长文或设置长列表）；
确认右下角豆包输入法悬浮语音按钮可见（截图）。

### 2.2 逐项真机验证

| # | 操作 | 预期 |
|---|---|---|
| 1 | 右触控板单指滑动，在桌面和记事本里移动指针 | 指针随滑动相对移动；首次触摸不跳指针；抬起后不留拖动状态 |
| 2 | 在长页面用左触控板上下滑、左右滑 | 产生垂直与水平滚轮滚动；默认向下为正；方向不符合偏好可记录，任务 3 可改灵敏度/反转 |
| 3 | 将指针移到可点击处，按 `R1` | 左键单击 |
| 4 | 空白处 / 文件上按 `L1` | 右键，出现上下文菜单 |
| 5 | 浏览器里把指针悬停在链接上按 `Y` | 鼠标中键：通常在新标签页打开链接（或页面进入中键滚屏） |
| 6 | 记事本里按 `A`；打开一个菜单后按 `B` | A = Enter（换行）；B = Esc（关闭菜单/取消） |
| 7 | 十字键上/下/左/右 | 方向键输入；记事本中光标上下左右移动 |
| 8 | **X → 右 Ctrl 语音输入**：在可输入文字的文本框聚焦，按 `X`（按下/松开），说出词语，等待上屏 | 唤出豆包语音输入浮层；说话后文字上屏。**记录**：从 X 按下到浮层出现的延迟（尽量用录屏/秒表，至少记录“约多少毫秒/秒”）、上屏耗时与最终文字截图 |
| 9 | **高权限 DeskMouse 直接左击豆包悬浮语音按钮**：用右触控板把指针移到屏幕右下角豆包悬浮语音按钮上，按 `R1` 左键 | 语音输入面板出现，能说话上屏；截图前后对比。若失败，立刻做下方“UIPI 排查”并记录结果 |
| 10 | **v1.1.0 触觉**：右触控板正常滑动（先确认 `trackpadHapticsEnabled=true`） | 右侧触控板下有轻柔的 LRA tick；每滑过约 0.045 归一化距离且间隔 ≥18ms 一次，不是连续蜂鸣 |
| 11 | 左触控板在长页面上下滑、滚轮一格一格触发 | 每实际滚出一格在左侧 LRA 听到/感到清脆 tick（间隔 ≥25ms）；滚动方向与速度不受影响 |
| 12 | 在 WinUI 关掉「触控板震动反馈」开关，再滑左右触控板；再打开 | 关闭后完全无触觉但鼠标/滚轮仍正常；打开后恢复（改动实时保存 + 热重载） |
| 13 | 把「触控板震动强度」从 `适中（默认）` 切到 `轻柔` / `明显` | 触觉强弱可区分；`config.json` 的 `trackpadHapticsStrength` 同步为 `Low` / `Medium` / `High` |

> 注意第 8 项依赖豆包输入法把“右 Ctrl”设为语音快捷键；若按 X 无反应，先按排查确认
> `config get --json` 的 `bindings.West` 仍是 `Key: RightControl`，并确认豆包快捷键本身可用（用普通键盘按右 Ctrl 对照）。

### 2.3 若不符：排查与修复

```powershell
& $cli config get --json | ConvertFrom-Json | Select-Object mouseSensitivity,scrollSensitivity,steamCoexistenceMode
(& $cli config get --json | ConvertFrom-Json).bindings | Format-List
& $cli probe --seconds 3 --json
Get-Content (Join-Path $cfgDir 'startup.log') -Tail 30
```

- **Steam 已退但仍是 `YieldedToSteam`**：`Get-Process steam` 是否还在；等 10 秒再看；检查配置
  `steamCoexistenceMode` 是否被设成了 `Manual`（若需恢复：`& $cli config set steamCoexistenceMode OffWhileSteam --json`）。
- **`NoController` / `probe` 的 `connected=false`**：手柄是否休眠/断开（按一下 PS/Steam 键唤醒，换 USB 或重新配对）；
  确认 `SDL3.dll` 在安装目录；`probe` 的 `lastError` 若提到 SDL3 加载失败，重装 MSI。`& $cli autostart status --json` 看主程序是否在运行。
- **指针能动但点击/按键无效**：`& $cli status --json | ConvertFrom-Json` 的 `runtimeStatus.foregroundElevated` 是否为 true；
  用 `& "$root\scripts\inspect-integrity.ps1" -Name DeskMouse,explorer` 确认 DeskMouse 是 High。不是 High 就退出后由计划任务重启。
  确保没有停在 `已暂停`（托盘菜单 `恢复接管`）。
- **X 不唤出语音**：确认 `bindings.West = Key: RightControl`；用 `probe --seconds 5 --json` 按 X 看 `buttons` 是否含 `West`；
  用普通键盘右 Ctrl 验证豆包快捷键；在记事本里测试。可临时 `& $cli config bind X "Key: RightControl" --json` 再试。
v1.1.0 已把标准键改成 `wVk=0` + 硬件扫描码注入（豆包 TSF 才能收到 `wParam=VK_CONTROL 0x11`）；若仍无效，先确认安装的是
当前 v1.2.0 MSI（`& $cli schema --json | ConvertFrom-Json` 的 `version` 为 `1.2.0`）并且没有旧的 1.0.0/1.1.0 进程残留。
- **触控板完全没有震动**：`& $cli config get --json | ConvertFrom-Json` 看 `trackpadHapticsEnabled` 是否为 `true`、
  `trackpadHapticsStrength` 是否非空；确认是 2026 Triton（有线 28DE:1302 或 Puck 28DE:1304）且在 Windows 下。
  触觉是“锦上添花”能力：若 SDL 找不到手柄接口路径、共享打开失败或写入失败，会静默降级且不影响鼠标/键盘（不会抛错、不卡轮询）。
- **点击豆包悬浮按钮失败**：记录 `status --json`（看状态与 `foregroundElevated`）、用
  `inspect-integrity.ps1 -Name DeskMouse,ImeService,steam,explorer` 比较完整性级别，并按任务 5 的 UIPI 流程处理。
- **语音浮层出现但不上屏**：这是输入法/麦克风侧问题，先确认普通键盘语音能上屏；不是按键映射问题。

---

## 任务 3：Agent CLI 动态改键 + 热重载闭环

**目标**：**不关闭 WinUI 窗口、不重启进程**，用 `DeskMouse.Cli.exe config set/bind` 修改灵敏度与键位，
观察界面自动刷新且引擎很快生效；最后 `config reset` 还原。

### 3.1 前置与基线

1. 让 `DeskMouse` 的主窗口保持可见、不要最小化（截图方便对比）。
2. Steam 退出并等 6 秒以上，`status --json` 的 `runtimeStatus.state` 应为 `Active`（手柄已连接）。
   若在 `YieldedToSteam`/`NoController` 状态，键位无法做真机生效验证。

```powershell
& $cli config reset --json | Out-Null     # 从干净默认配置开始
$before = & $cli config get --json | ConvertFrom-Json
$before.mouseSensitivity                   # 预期 1200
$before.bindings.North                     # 预期 MouseButton: Middle
$before.bindings.West                      # 预期 Key: RightControl
$pid0 = (Get-Process DeskMouse).Id          # 记下 PID，之后必须不变
```

### 3.2 改灵敏度（窗口不要关）

```powershell
$r = & $cli config set mouseSensitivity 1800 --json | ConvertFrom-Json
$r.ok; $r.value; $r.previousValue; $r.hotReload
# 预期 ok=True，value=1800，previousValue=1200，hotReload=True
Start-Sleep -Seconds 2
```

**预期**：窗口中的「鼠标灵敏度」数值/滑块在约 1.5–2 秒内自动变成 1800；运行日志出现类似
「检测到外部配置修改，界面已刷新并热重载引擎。」的条目。此时 `Get-Process DeskMouse` 的 PID 仍等于 `$pid0`。

### 3.2b 触觉配置与 schema（v1.1.0 新增字段）

```powershell
$schema = & $cli schema --json | ConvertFrom-Json
$schema.version                                               # 预期 1.2.0
$schema.configFieldNames -contains 'trackpadHapticsEnabled'   # 预期 True
$schema.configFieldNames -contains 'trackpadHapticsStrength'  # 预期 True

$r = & $cli config set trackpadHapticsEnabled false --json | ConvertFrom-Json
$r.ok; $r.value; $r.previousValue; $r.hotReload
# 预期 ok=True、value=False、previousValue=True、hotReload=True
Start-Sleep -Seconds 2
$r = & $cli config set trackpadHapticsStrength High --json | ConvertFrom-Json
$r.value; $r.previousValue                                    # 预期 High / Medium
```

**预期**：WinUI 卡片里的「触控板震动反馈」开关在约 1.5–2 秒内自动变成关（强度下拉框变灰）；
真机触觉立即停止；触觉强度改为 High 后（重新把开关设为 true）感受明显变强。整个过程中 PID 仍应为 `$pid0`。

### 3.3 改键并验证引擎热重载生效

```powershell
$r = & $cli config bind Y "Key: Backspace" --json | ConvertFrom-Json
$r.button; $r.action; $r.hotReload; $r.bindingsCount
# 预期 button=North（规范名）、action=Key: Backspace、hotReload=True、bindingsCount=12
Start-Sleep -Seconds 2
```

**预期**：

- WinUI「按键映射总览」中表格的 `Y` 行（North）在约 1.5–2 秒内自动显示为 Backspace 绑定，窗口没有重启、PID 不变；
- 引擎约 0.3 秒防抖后已生效：打开记事本输入 `abc` 后按手柄 `Y`，最后一个字符被删除（剩 `ab`），而**不再**触发鼠标中键；
- 界面「运行日志」出现外部配置修改并热重载的条目。

### 3.4 还原并确认

```powershell
$r = & $cli config reset --json | ConvertFrom-Json
$r.bindingsCount                          # 预期 12（默认 10 条基础键位 + 双触摸板按压 2 条）
Start-Sleep -Seconds 2
$after = & $cli config get --json | ConvertFrom-Json
$after.mouseSensitivity                    # 预期 1200
$after.bindings.North                      # 预期 MouseButton: Middle
$after.bindings.West                       # 预期 Key: RightControl
$after.trackpadHapticsEnabled              # 预期 True
$after.trackpadHapticsStrength             # 预期 Medium
(Get-Process DeskMouse).Id -eq $pid0       # 预期 True：全程同一进程
```

**预期**：界面约 2 秒内回到灵敏度 1200、Y 行恢复「鼠标中键」、触觉开关回到开且强度 `Medium`；
`status --json` 的 `runtimeStatus.bindingsCount` 回到 12。

### 3.5 若不符：排查与修复

| 现象 | 排查 | 处理 |
|---|---|---|
| CLI 说配置文件访问被拒绝 | `& $cli config path` 是否等于 `...\SteamControllerDesk\config.json`；目录/文件 ACL 是否被改 | 确认没有用 `--config` 指到别处；在普通 PowerShell 里运行 CLI；不要用管理员强行改用户配置目录 ACL。 |
| 界面 5 秒内没刷新 | 是否 `%LOCALAPPDATA%\SteamControllerDesk\config.json` 被 CLI 写了（看修改时间）；界面「运行日志」有没有报错 | 界面每 1.5 秒轮询外部配置；可点「立即重载配置」验证读盘正常，再重试 CLI 修改。仍不行就记录配置路径与时间，交回开发。 |
| CLI 返回退出码 2 | 看 stderr 中文错误/JSON `errorCode`；`schema --json` 查合法字段/键名 | 值或字段拼写有误；例如灵敏度须为大于 0 的有限数，`Key` 别名用 `rctrl` 等。 |
| 改了 bind 但按 Y 还是中键 | `status --json` 是否 `YieldedToSteam`；配置 `bindings.North` 是否已变；是否在记事本聚焦窗口 | 退出 Steam 等 6 秒恢复 Active；重新 `config bind` 并等 2 秒；确认前台不是提权窗口；看 `runtimeStatus.updatedAtUtc` 是否在刷新。 |
| 配置损坏 / 自动恢复默认 | 看 `%LOCALAPPDATA%\SteamControllerDesk` 下生成的 `config.bad-*.json`；界面日志有「配置损坏…回退默认」 | 这是设计内的恢复；用 `config reset --json` 回到干净状态后重试。 |

---

## 任务 4：Steam 模板同步与 UI 套用

**目标**：用 CLI 把模板写入 Steam 模板目录，再在 Steam 的桌面布局 UI 中选择并保存「Steam Controller 桌面鼠标」，
最后用只读巡检确认当前生效的是 `controller_triton` 布局。

### 4.1 先预览，再写入

```powershell
& $cli config reset --json | Out-Null

& $cli sync-steam --dry-run --json
# 预期 ok=True、dryRun=True、written=False、verified=True；
# targetPath 以 \controller_base\templates\controller_triton_desk_mouse.vdf 结尾

$r = & $cli sync-steam --apply --json | ConvertFrom-Json
$r.ok; $r.written; $r.verified; $r.targetPath; $r.steamDir
# 预期 ok=True、written=True、verified=True
Test-Path -LiteralPath $r.targetPath          # 预期 True
(Get-Item -LiteralPath $r.targetPath).Length   # 记录大小
```

注意：这里新写入的文件是 `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`；
**不要**用 `sync-steam --apply` 做其他文件写入，也不要编辑 `413080` 目录。

**若报 `steam_dir_not_found`**：手动给 Steam 目录：

```powershell
$steamDir = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
$steamDir
& $cli sync-steam --apply --json --steam-dir "$steamDir"
```

**若报 `steam_sync_access_denied`**：Steam 安装在 Program Files 下时普通权限可能写不进去，请在**管理员 PowerShell**里重试同一条命令
（仍使用 `asInvoker` 的 CLI，只是调用者令牌是管理员）。不要修改 Steam 目录 ACL。

### 4.2 在 Steam 里套用模板（GUI）

1. 打开 Steam（如尚未打开），登录进入主界面。
2. **设置**（左上 Steam 菜单或齿轮）→ **控制器** → **桌面布局**（也常显示为「Steam Controller 桌面布局」；
   英文界面：**Settings → Controller → Desktop Layout**）。
3. 打开「模板」下拉框（英文 Templates / 模板），选择 **「Steam Controller 桌面鼠标」**，
   应用并按界面提示**确认保存**为当前桌面布局（如有覆盖提示，确认）。
4. 若模板下拉框中没有看到「Steam Controller 桌面鼠标」：完全退出 Steam（托盘右键退出、确认无 `steam` 进程）后重启 Steam，
   再进入同一路径查看；也可以先做一次 4.1 的 `--apply`（文件不存在时列表当然不会出现）。

### 4.3 用只读巡检确认

```powershell
$i = & $cli sync-steam --inspect --json | ConvertFrom-Json
$i.ok                                         # 预期 True
$i.inspection.effectiveLayoutPath              # 保存/应用后应该指向当前账号 413080 下的 controller_triton.vdf（或等效布局）
$i.inspection.effectiveLayoutIsTriton          # 应用后预期 True
$i.inspection.actualControllerType             # 应用后预期 controller_triton
$i.inspection.keySummaries | Select-Object Input,VdfInput,BindingText | Format-Table -AutoSize
# 预期能看到 R1→mouse_button LEFT、L1→mouse_button RIGHT、X→key_press RIGHT_CONTROL 等默认一期映射
```

**预期**：

- `sync-steam --apply --json` 返回 `written=true`、`verified=true`，模板文件真实存在；
- Steam UI 模板列表能选到「Steam Controller 桌面鼠标」并保存成功；
- `--inspect` 显示当前生效桌面布局的 `controller_type` 是 `controller_triton`，而不是旧的 `controller_neptune`；
- 没有 `L4`/不支持动作等 warning 时说明使用默认一期配置；若之前改过硬绑，先 `config reset`。

### 4.4 若不符：排查与修复

| 现象 | 排查 | 处理 |
|---|---|---|
| `steam_dir_not_found` | `(Get-ItemProperty 'HKCU:\Software\Valve\Steam').SteamPath`；`Test-Path "$steamDir\controller_base\templates"` | 用 `--steam-dir "<实际路径>"` 重新 `--apply`；不要随意创建 Steam 不存在的目录。 |
| `steam_sync_access_denied` | 目标目录写权限 | 管理员 PowerShell 重试；或确认 Steam 安装可写。不要改 ACL。 |
| Steam UI 里没有模板 | `Test-Path $r.targetPath`；文件名/路径；是否需要重启 | 完全退出并重启 Steam；确认文件在 `<Steam>\controller_base\templates\controller_triton_desk_mouse.vdf`。 |
| 选了模板但没有生效 / inspect 仍是 neptune | Steam 中是否点了「应用/保存」；是否同时开着游戏的旧控制器配置 | 重新在桌面布局 UI 选择并确认；看 inspect 的 `effectiveLayoutPath`。 |
| 出现很多 warning（L4、None 等；`RightTrackpadClick` / `LeftTrackpadClick` 不在 Steam 10 槽位内会被安静忽略，不产生 warning） | `& $cli config get --json` 看 `bindings` | 先 `config reset --json` 恢复默认 12 条键位再 `--apply`。 |

---

## 任务 5：Steam 礼让闭环 + 排查“开 Steam 后左击豆包悬浮按钮不生效”

**目标**：验证打开 Steam 时 `DeskMouse` 自动 `YieldedToSteam`、退出 Steam 约 6 秒后自动回到 `Active`；
在 Steam 接管桌面布局期间，实测豆包悬浮语音按钮的悬停/左键是否生效，并核查 `ImeService` 的完整性与 UIPI 现象。

### 5.1 起点：Steam 退出，DeskMouse 已接管

任务 4 之后 Steam 可能还开着。先完全退出 Steam，等 7 秒：

```powershell
Get-Process steam -ErrorAction SilentlyContinue | Select-Object Id,Path   # 应无输出
Start-Sleep -Seconds 7
$s = & $cli status --json | ConvertFrom-Json
$s.engineRunning; $s.runtimeStatus.state; $s.runtimeStatus.steamState
# 预期 engineRunning=True，state=Active，steamState=NoSteam
```

### 5.2 打开 Steam：确认自动礼让

用 Computer Use 启动 Steam（开始菜单 / 桌面 Steam 图标），可轮询观察状态文件。下面每 300 毫秒读一次，最多 15 秒：

```powershell
$deadline = (Get-Date).AddSeconds(15)
do {
    Start-Sleep -Milliseconds 300
    $s = & $cli status --json | ConvertFrom-Json
    '{0:HH:mm:ss.fff} state={1} steamState={2}' -f (Get-Date), $s.runtimeStatus.state, $s.runtimeStatus.steamState
} while ($s.runtimeStatus.state -ne 'YieldedToSteam' -and (Get-Date) -lt $deadline)
```

**预期**：Steam 进程出现后很快（约 1–2 秒内）`state` 变为 **`YieldedToSteam`**，`steamState` 变为 `SteamIdle`（没有游戏运行）。
看 WinUI 窗口（如开着）：徽章变成橙色的 **`已礼让 Steam`**，详情文字提示检测到 Steam 运行、已释放全部按键并让出控制权。

```powershell
$s = & $cli status --json | ConvertFrom-Json
$s.runtimeStatus.state            # 预期 YieldedToSteam
$s.runtimeStatus.foregroundElevated   # 记录实际值（辅助信息，见 5.3）
```

### 5.3 在 Steam 接管时实测豆包悬浮语音按钮（关键）

前提：确认任务 4 的桌面布局模板已套用；Steam 正在运行；右下角豆包输入法悬浮语音按钮可见；手柄已连接。

**先记录环境**（只读）：

```powershell
Get-Process -Name ImeService -ErrorAction SilentlyContinue | Select-Object Id,ProcessName,Path
Get-Process -Name steam,explorer -ErrorAction SilentlyContinue | Select-Object Id,ProcessName,Path

# 如果进程名不完全是 ImeService，用下面命令找豆包/输入法相关进程：
Get-Process | Where-Object { $_.ProcessName -match 'ime|doubao|bytedance|豆包' } |
    Select-Object Id,ProcessName,Path

# 只读比较完整性级别（High / Medium / Low / System …）
& "$root\scripts\inspect-integrity.ps1" -Name DeskMouse,ImeService,steam,explorer
```

把实际输出（每个进程的 `Integrity` 与 `Sid`）记进报告。典型预期样本：`DeskMouse=High (S-1-16-12288)`、`steam=Medium`、
`explorer=Medium`；`ImeService` 的级别**以实测为准**（它可能是 High，也可能是 Medium）。

**用 Computer Use 实测**：

1. 截图确认豆包悬浮语音按钮位置（在屏幕右下角）。
2. 用 Computer Use 的指针**悬停**在悬浮按钮上并截图（按钮通常有 hover 高亮）。
3. 用 Computer Use **左键点击**它，截图并记录：语音输入浮层是否出现？是否能说话上屏？
4. 再用真机手柄走 **Steam 桌面布局**做一遍：右触控板移动指针到同一按钮上，按 `R1`（Steam 模板里 R1=左键）点击，
   记录是否出现语音浮层。
5. 记录两路结果（Computer Use 指针 / 真机手柄经 Steam），以及 `status --json` 的 `runtimeStatus.state` 与 `foregroundElevated`。

> 提示：Computer Use 自己的点击也可能是中完整性的合成输入，可能和 Steam 一样被 UIPI 拦。
> 若 Computer Use 也点不动，请再用物理鼠标（或触控屏）点一次作为对照：物理鼠标不受 UIPI 限制。

**判读（把事实和结论分开写）**：

- 若 `ImeService` 的完整性**高于** `steam`（例如 ImeService=High，steam=Medium），而物理鼠标能点、Steam/中权限合成点击不行：
  这与 **UIPI 拦截**一致——Windows 禁止低完整性进程的合成输入送到高完整性窗口。
- 若 `DeskMouse` 是高权限，**Steam 退出后**它能点开语音按钮，而 Steam 运行时（已礼让，注入者是 Steam）点不开：
  同样支持“Steam 侧的注入被 UIPI 拦”，不是 DeskMouse 丢失了映射。
- 若 `DeskMouse` 自己不是 High，则先按任务 1 用计划任务重启它，否则无法判断。
- 若 `ImeService` 也是 Medium 且所有方式都失败：更可能是豆包输入法/窗口自身状态问题（例如悬浮窗失去响应、被遮挡、
  语音服务未就绪），不是 UIPI；用普通键盘 Ctrl 和物理鼠标交叉验证并记录。

### 5.4 退出 Steam：确认 6 秒去抖后恢复接管

从 Steam 托盘图标右键 → **退出**（确认没有 `steam` 进程；`steamwebhelper` 残留不影响判断，但以 `Get-Process steam` 为准）。
从退出时刻起计时，轮询 `status --json`：

```powershell
$t0 = Get-Date
$seen = @()
while (((Get-Date) - $t0).TotalSeconds -lt 20) {
    $s = & $cli status --json | ConvertFrom-Json
    $seen += ('{0,5:N1}s  state={1}' -f ((Get-Date) - $t0).TotalSeconds, $s.runtimeStatus.state)
    if ($s.runtimeStatus.state -eq 'Active') { break }
    Start-Sleep -Milliseconds 300
}
$seen
```

**预期**：Steam 进程退出后，`state` 仍短暂为 `YieldedToSteam`（6 秒去抖期间），到**约 6 秒后**变为 **`Active`**（不是立刻）。
UI 徽章变回绿色 `运行中`，`runtimeStatus.steamState=NoSteam`。记录实测恢复耗时（考虑 CLI 启动耗时，通常在 6–7 秒左右）。

**恢复后**再用真机手柄按右触控板 → R1 去点豆包悬浮语音按钮一次，记录此时是否成功（与 5.3 对照），并再次
`inspect-integrity.ps1 -Name DeskMouse,ImeService` 确认此刻参与注入的是高权限的 DeskMouse。

### 5.5 请给出对比表与结论

把测量结果填成表格（证据路径写截图文件名）：

| 阶段 | `runtimeStatus.state` | 谁在注入 | 豆包悬浮语音按钮结果 | 证据 |
|---|---|---|---|---|
| Steam 退出（7 秒后） | `Active` | DeskMouse（High） | 成功 / 失败 | |
| Steam 运行（桌面布局已套用） | `YieldedToSteam` | Steam（Medium?） | 成功 / 失败 | |
| 退出 Steam 约 6 秒后 | `Active` | DeskMouse（High） | 成功 / 失败 | |

再附上 `inspect-integrity.ps1` 的完整性级别表与 `status --json` 相关片段，给出“是否为 UIPI 拦截”的结论（或说明证据不足）。

### 5.6 若不符：排查命令与修复指引

| 现象 | 排查 | 修复 / 结论 |
|---|---|---|
| 开 Steam 后一直不 `YieldedToSteam` | `& $cli config get --json | ConvertFrom-Json` 的 `steamCoexistenceMode` 是否 `Manual`；`Get-Process steam` 是否在运行；`$s.runtimeStatus.updatedAtUtc` 是否新鲜 | 设回 `& $cli config set steamCoexistenceMode OffWhileSteam --json`；等一个心跳（约 1 秒）再查；确保 engineRunning=True。 |
| 退出 Steam 超过 10 秒仍 `YieldedToSteam` | `Get-Process steam` 看是否其实还在；`steamCoexistenceMode`；`runtimeStatus.updatedAtUtc` 是否更新（引擎是否还在） | 确认彻底退出 Steam 托盘；若状态文件不更新，程序可能已崩溃（看 startup.log / 重启任务）；确认不是 `Manual`。 |
| 开 Steam 后 DeskMouse 仍 `Active` 并继续接管，出现双重输入 | 看配置模式与 Steam 进程 | 默认应是 `OffWhileSteam`；不要为了让某个按键能用而长期设 `Manual`（两边会抢手柄）。先恢复默认再重测。 |
| Steam 中 controller 没反应 / Steam 未识别到控制器 | 退出 Steam 后 `& $cli probe --seconds 3 --json` 确认硬件；Steam → 设置 → 控制器 的设备列表 | 重新连接手柄 / 重开 Steam；确保 4.2 的桌面布局已保存。 |
| 5.3 点击失败 | 记录 `state`、`foregroundElevated`、`inspect-integrity.ps1` 输出、物理鼠标与 CUA 的对照，以及是否出现语音浮层 | 见 5.3 判读。若确认 UIPI 拦截，可按下面“缓解办法”处理，并在报告写明。 |
| DeskMouse 被显示为 Medium/Low | `inspect-integrity.ps1 -Name DeskMouse`；`schtasks /Query /XML` 的 RunLevel | 不是由计划任务启动导致的；退出托盘后 `schtasks /Run /TN "\SteamControllerDesk\AutoStart"`。高完整性是绕过 UIPI 的前提。 |

**若确认是 UIPI（Steam=Medium，ImeService=High）——可尝试的缓解办法（逐项记录是否有效）**：

1. **退出 Steam**，等约 6 秒让高权限 DeskMouse 重新接管，再用真机手柄点击该按钮；
2. 从**管理员 PowerShell** 启动 Steam（`Start-Process steam.exe -Verb RunAs`）使 Steam 的注入也处于高完整性，再测一次
   （注意这只是验证/临时手段，Steam 自动更新或重启后可能又回普通权限）；
3. 把豆包输入法**以普通权限重启**（退出豆包输入法后从普通开始菜单启动，不通过管理员终端），让它的窗口降到 Medium 后再测；
4. 临时 `& $cli config set steamCoexistenceMode Manual --json` 让高权限 DeskMouse 在 Steam 运行时继续接管，
   验证是否能点（Steam 与 DeskMouse 可能同时读手柄，**仅作诊断**）；测完立即 `config set steamCoexistenceMode OffWhileSteam --json`。
5. 以上都只是规避；根因是完整性级别不一致，最终修复应在开发侧或输入法/Steam 的启动方式上，不要在报告中隐去。

---

## 6. 交接结论模板

```text
验收日期 / 验收人：
MSI SHA-256（可选）：(Get-FileHash $msi -Algorithm SHA256).Hash
安装退出码：            计划任务存在：是/否        任务 XML 关键字段：HighestAvailable / S-1-5-32-544 / PT3S / --minimized
DeskMouse 完整性级别：   High/Medium/Low           窗口权限状态显示：管理员（可穿透 UIPI）/标准用户

任务 1：通过 / 失败（备注）
任务 2：右触控板__ 左触控板__ R1__ L1__ A__ B__ Y__ X 语音延迟__ms 上屏__ 豆包按钮点击__
任务 3：set 后 UI 刷新__秒；bind 后 UI 刷新__秒；Y=Backspace 生效__；reset 后恢复__；PID 不变__
任务 4：apply 成功__ targetPath 存在__；Steam 模板可选__；inspect.effectiveLayoutIsTriton__
任务 5：YieldedToSteam 延迟__秒；ImeService 完整性__；Steam__；DeskMouse__；恢复 Active 用时__秒；
         UIPI 结论：是 / 否 / 证据不足

截图与日志目录：$ev
阻塞项（如有）：
```

## 7. 验收后清理

```powershell
# 恢复默认配置（若任务 3/5 改过）
& $cli config reset --json

# 从托盘退出 DeskMouse：托盘右键 → 退出程序（确认没有 DeskMouse 进程）
# 若验收要求恢复干净机器，再卸载 MSI：
#   设置 → 应用 → 已安装的应用 → Steam Controller 桌面鼠 → 卸载
#   或管理员 PowerShell：Start-Process msiexec.exe -ArgumentList "/x `"$msi`"" -Verb RunAs -Wait

# 卸载后确认任务已被删除（预期非 0 / 找不到任务），安装目录已消失：
schtasks /Query /TN "\SteamControllerDesk\AutoStart"
Test-Path -LiteralPath $install

# 可选：删除验收期间生成的用户配置（会丢失自改的灵敏度/键位）
# Remove-Item -LiteralPath $cfgDir -Recurse -Force
```

卸载默认**保留** `%LOCALAPPDATA%\SteamControllerDesk\`（config.json、runtime-status.json、startup.log）；
Steam 中的桌面布局如已切换为「Steam Controller 桌面鼠标」，可在 Steam 设置里改回原模板。
不要手动删除 Steam 目录的其它文件，也不要提交任何构建产物。

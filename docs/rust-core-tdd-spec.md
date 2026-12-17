# DeskMouse Rust 核心重构 TDD 行为回归契约（v2.0.0）

本文档汇总我们在 Windows 真机多轮联调中确认过的**全部核心行为与已修复 Bug 回归红线**，作为 `core-rs/` TDD 开发的强制验收基线。所有 Rust 单元测试（`cargo test`）必须逐条覆盖，绝不允许行为回退。

## 1. 配置模型与无损迁移（`desk-core::config`）
- 与现有 `%LOCALAPPDATA%\SteamControllerDesk\config.json` **100% 字节/字段兼容**（JSON camelCase）：
  - `schemaVersion` 当前为 `3`，支持 `v1 → v2 → v3` 链式无损迁移，绝不重置用户已调好的灵敏度、自然滚动、Steam 模式与自定义键位。
  - `v2 → v3` 迁移：仅在 `leftTriggerHold` 为空或未启用且 `bindings` 为空时，自动启用并补齐默认 `East -> Key: Backspace`、`South -> Key: Space`；若用户已自定义 `leftTriggerHold` 则原样保留。
  - 默认键位（12 条基础 + 2 条 LT 组合）：`R1=Left`、`L1=Right`、`Y=Middle`、`A=Return`、`B=Escape`、`X=RightControl`、方向键、`RightTrackpadClick=Left`、`View=SystemAction: ToggleTouchKeyboard`（默认不绑定 `LeftTrackpadClick`）；`LeftTriggerHold` 默认启用：`East=Backspace`、`South=Space`。
  - 坏 JSON 自动备份并回退默认；非法键名或 `schemaVersion > 3` 拒绝；原子写入（同目录临时文件 + 替换）。

## 2. 右触摸板鼠标与点击防误拖（`desk-core::input::mapper`）
- **首次防跳**：`Down: false -> true` 当帧只记录基准点，不输出位移。
- **亚像素累积 + 死区**：`mouseDeadzone`（默认 `0.0005`）内忽略但不推进基准，跨过死区后亚像素小数部分保留累积。
- **18px 点击防误拖锁（关键回归！）**：按下**任意鼠标按键**（`Left` / `Right` / `Middle`，即 `R1`、`RightTrackpadClick`、`L1`、`Y`）瞬间冻结光标位移，累计位移 `< 18px` 保持原地干脆单击/弹右键菜单；`>= 18px` 视为有意拖拽，解除锁定并平滑补发累积位移。
- **右板 LRA 触觉**：累计归一化欧氏位移 `>= 0.045` 且距上次脉冲 `>= 18ms` 触发右侧 `TICK`。

## 3. 左触摸板 2D 滚轮与 `LeftPadClickGate`（`desk-core::input::mapper` / `left_pad_gate`）
- **1.5× 主轴锁定（关键回归！防 WinUI 3 抽搐）**：`|dy| >= |dx| * 1.5` 清零 `dx`；`|dx| >= |dy| * 1.5` 清零 `dy`。
- **可切换自然/传统滚动**：支持独立开关 `invertVerticalScroll` 与 `invertHorizontalScroll`。
- **`LeftPadClickGate` 防误触与防误吞（关键回归！）**：
  - 手指落板微抖（`0.01~0.03`）**绝不能**触发 120ms 滚动保护窗；
  - 仅在真正产出滚轮刻度或相对防误触原点位移 `>= 0.06` 时才激活 `120ms` 保护窗；
  - `75ms` 最小按压间隔防弹跳；被接受按压期间暂停滚轮输出，抬起后清空滚轮余量。

## 4. Force Touch 触觉与 Triton 报文协议（`desk-core::input::haptics` / `lizard`）
- `0x82` 4 字节触觉帧：`[0x82, side (0=Left, 1=Right), cmd (1=TICK, 2=CLICK_STRONG), gain_db (i8)]`。
- **`HapticPendingSlots` 优先级**：`CLICK_STRONG (0x02)` 优先级高于 `TICK (0x01)`，绝不能被下一帧滑行 `TICK` 覆盖。
- **0 秒 Lizard Mode 安全恢复红线**：64 字节帧 `[0x01, 0x85, 0...]` + `[0x01, 0x8E, 0...]` **仅允许**在 `PauseOrSuspend` 或 `ProcessExit` 且 `SteamState == NoSteam` 时发送；`YieldToSteam`（含进游戏交权）**绝对禁止发送**。

## 5. LT 左扳机修饰层与 R2 8 扇区轮盘（`desk-core::input::mapper` / `radial`）
- **LT 修饰层**：模拟轴迟滞（`enter >= 0.65`, `exit <= 0.45`），默认 `LT+B=Backspace`、`LT+A=Space`，`fallthroughToBase = true`。
- **切层防卡键状态机**：任意层切换先释放旧层全部已按住动作，重播种 `_lastButtons` 与 `_suppressedUntilRelease`，确保跨层按住的物理键绝不卡键、松开 LT 后绝不误触发基础层。
- **R2 8 扇区轮盘**：`enter >= 0.65` / `exit <= 0.45`，0=正上顺时针 0..7，`atan2(x, -y)` + wrap `[-180, 180)` 角度迟滞 `±6°`（覆盖 7↔0 边界），中心死区 `0.35` / 退出 `0.30` 迟滞，`SessionId` 单调递增，优先级高于 LT 层。

## 6. VHF 复合虚拟 HID 与无缝降级（`desk-core::input::vhf`）
- 与 `native/DeskMouse.VhfHid/DeskMouseVhfHid.h` 字节级一致：
  - GUID `{7A4D8B92-3E1F-4C6A-9D52-8B1E4F7C2A10}`，4 个 IOCTL（`0x00226004` / `0x0022A008` / `0x0022A00C` / `0x0022A010`）；
  - 9 字节 Boot 键盘帧（`ReportId=0x01`，`RightControl -> 0x10`、`Backspace -> 0x2A`、`Space -> 0x2C`，6KRO）；
  - 8 字节相对鼠标 + 2D 滚轮帧（`ReportId=0x02`，`int16` X/Y 小端，`int8` VWheel/HWheel 刻度 `±1`）。
- **`CompositeInputInjector` 防跨后端粘键**：驱动就绪走 VHF（穿透豆包 `LLKHF_INJECTED=0` 与 UAC 安全桌面）；故障时若有按住的键，延迟降级至全部松开后再切回 Win32，绝不向 Win32 发孤立 up；`ToggleTouchKeyboard` 始终走 Win32；空闲期节流热恢复。

## 7. Steam 共存、VDF 清零与序列号巡检（`desk-core::coexistence` / `desk-steamsync`）
- **`SteamWatcher`**：
  - `OffWhileSteam`（退出 6 秒去抖）、`OffOnlyInGame`（退游戏 400ms 恢复去抖）、`Manual`；
  - `InGame` **只信 `RunningAppID != 0`**，绝不回退扫描残留 `Apps\*\Running`（历史假阳性 Bug！）；
  - SDL3 物理手柄 PID 白名单（`0x1102/0x1142/0x1302/0x1303/0x1304/0x1305`），显式排除 `0x11FF` / `Steam Virtual Gamepad`。
- **`desk-steamsync`**：
  - 保留重复键顺序的 KV1 `VdfParser` 往返一致；
  - `Mapped` 模式（`controller_triton_desk_mouse.vdf`）与 `BlankPassthrough` 模式（全部 27 个 group 置 `mode="disabled"`，删除 `inputs/settings/gameactions`，全树 0 个 `binding` 与输出 token，输出 `controller_triton_desk_mouse_blank.vdf`）；
  - **序列号布局巡检（关键回归！）**：检测 `configset_<serial>.vdf` 的 `413080` 条目，校验 `413080\<serial>.vdf` 是否存在（防止 Steam 静默回退 `steamdesktop.vdf` 导致 `X=PAGE_UP` 与反向滚动抽风！）。

## 8. 音频转震动伴侣管理与 WinUI 3 薄壳桥接（`desk-platform-win` / `desk-daemon` / `DeskMouse.App`）
- 音频转震动伴侣：默认路径 `C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe`、防双开、自动注入 `SC_LIZARD_RESCUE=0`、优雅关闭（1500ms）后强杀进程树、只读探测 `USBPcapSetup-*.exe` 温和提示。
- WinUI 3 零 FFI 桥接：`DeskMouse.exe`（WinUI 3 高权限托盘应用）托管内置 `desk-daemon.exe daemon` 子进程，通过 `config.json` + `runtime-status.json` + `desk-daemon.exe <子命令> --json` 通信，完全兼容既有 CLI JSON 协议与 WiX 5 MSI 静默升级路径。

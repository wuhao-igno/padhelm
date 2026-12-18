# Steam Controller 桌面鼠 macOS 移植调研报告与实施指南

> **文档目的**：完整沉淀前期针对 macOS（Apple Silicon / macOS 14–15+）的全部底层技术调研结论、权限与安全边界、已拍板的跨平台架构方案以及基于仓库现役 **v2.0.0 Rust 共享核心**的直接落地步骤。在 Mac 上 `git clone` 本仓库后，可直接按本文档开工，无需重复做底层可行性调研。
>
> **前置基线**：Windows 端已完成 **v2.0.0 Rust 共享核心重构**（`core-rs/`：`desk-core`、`desk-steamsync` 与统一原生二进制 `desk-daemon`，含 `--control-stdin` 零 FFI 双向 NDJSON 控制协议与全套 CLI）。
>
> **预开发进度（待 Mac 真机实测联调）**：
> - ✅ `core-rs/crates/desk-platform-mac/` 已落地（`sdl3.rs`、`mac_injector.rs`、`steam_probe.rs`、`permissions.rs`、`autostart.rs`、`paths.rs`、`process.rs`、`mac_ffi.rs` + 离线单测）；
> - ✅ `core-rs/crates/desk-steamsync/` 已补齐 macOS `Steam.AppBundle/Steam/Contents/MacOS/controller_base` 路径拆分与回归测试；
> - ✅ `core-rs/crates/desk-daemon/` 已完成 `#[cfg(target_os = "macos")]` 条件编译接线，且通过 `cargo clippy --target aarch64-apple-darwin --all-targets -- -D warnings` 零警告校验；
> - ✅ `ui-mac/` 原生 SwiftUI `MenuBarExtra` 薄壳（`Package.swift` + 6 个 Swift 源码文件 + `Info.plist.template`）与一键打包脚本 `scripts/build-mac.sh` 已就绪。
> - ⏳ **Mac 接手实测步骤**：`git pull` → `brew install sdl3` → `DESK_MOUSE_SIGN_IDENTITY="DeskMouse Local" ./scripts/build-mac.sh` → `open dist/mac/SteamControllerDesk.app` 并验证权限弹窗、Triton 触觉与豆包语音唤醒。

---

## 一、已拍板的总体架构与场景定位

### 1.1 架构选型结论：**Rust 统一核心 + 双端纯原生薄 UI 壳（零 FFI）**

为同时满足三个核心约束——① **Core 层只有一套代码**（避免 Win/Mac 逻辑漂移）、② **双端坚持纯原生 UI**（WinUI 3 + SwiftUI）、③ **适配多 Agent 重载工作 Mac 的极低内存/闪存占用（无 .NET 运行时包袱）**——已确定采用业界主流桌面工具（1Password / Tailscale / Raycast / Zed）的同款架构：

```text
steam-controller-desk-mouse/
├─ core-rs/                           ★ 唯一跨平台 Rust 原生核心（已上线 Windows v2.0.0）
│  ├─ crates/desk-core/               # [已就绪] 纯平台无关：InputMapper、18px 点击防误拖、主轴锁定 2D 滚轮、
│  │                                  #   LeftPadClickGate、LT 组合层防卡键、R2 8 扇区轮盘、Config v1→v3、
│  │                                  #   Triton 0x82/0x85/0x8E 帧与 HapticPendingSlots、SteamWatcher 状态机
│  ├─ crates/desk-steamsync/          # [已就绪] 纯平台无关：KV1 VDF AST、Mapped/Blank 模板、序列号布局巡检
│  ├─ crates/desk-platform-win/       # [已就绪] Windows 平台适配（SDL3/VHF/SendInput/RunningAppID/计划任务）
│  ├─ crates/desk-platform-mac/       # [待建]   macOS 平台适配（SDL3/CGEventPost/Steam 日志探测/LaunchAgent）
│  └─ crates/desk-daemon/             # [已就绪，需加 #[cfg(target_os = "macos")] 接线]
│                                     #   单一原生二进制（Windows Release 仅 1.29 MB）：daemon + 全套 CLI
├─ native/DeskMouse.VhfHid/           # Windows 专属 UMDF2 VHF 复合驱动（macOS 忽略）
├─ src/DeskMouse.App/                 # [已就绪] Windows 纯原生薄壳：WinUI 3（零 FFI 托管 desk-daemon）
└─ ui-mac/                            # [待建]   macOS 纯原生薄壳：SwiftUI MenuBarExtra（零 FFI 托管 desk-daemon）
```

- **零 FFI 通信契约（已固化在 `core-rs/crates/desk-daemon/src/control.rs`）**：
  - `ui-mac`（SwiftUI）不写任何 C-ABI / Swift-Rust FFI，直接把编译好的 arm64 `desk-daemon` 与 `libSDL3.dylib` 打包进 `.app/Contents/MacOS/`（或 `Frameworks/`）；
  - 托盘壳以子进程拉起 `desk-daemon daemon --control-stdin`，通过标准流双向 NDJSON 控制（`pause`/`resume`/`reload`/`yield`/`shutdown`，**父进程退出导致 `stdin` EOF 时守护进程自动优雅释放按键并退出**），实时接收 `ready`/`status`/`radial`/`log` 事件；
  - 所有配置读写、键位绑定、Steam 同步等操作直接调用同一二进制 `desk-daemon <subcommand> --json`（原生启动耗时约 2ms），AI Agent 在双端共享同一套 CLI 与 JSON Schema。
- **预期 Mac 资源占用**：Rust 核心二进制约 1.5–3 MB（加 `libSDL3.dylib` 总计 < 10 MB），配合极薄 `SwiftUI MenuBarExtra`，常驻总内存约 **15–20 MB**，无 GC 停顿。

### 1.2 macOS 场景取舍（已确认范围）

- **一期必做（高频办公人体工学鼠标核心）**：
  - 右触摸板相对鼠标（防跳、死区、亚像素累积、18px 点击防误拖、按住拖拽）；
  - 左触摸板像素级平滑 2D 滚轮（1.5× 主轴锁定、独立水平/垂直方向反转）；
  - 触控板 LRA 触觉反馈（`0x82` 滑行 + Force Touch 反馈，独立后台线程防阻塞）；
  - 基础键位 + 左扳机（LT）修饰层（`LT+B=Backspace`、`LT+A=Space`）+ R2 轮盘协议预留；
  - 豆包 macOS 版语音唤醒（`X` 键，先实测 `CGEventPost`，按需再决定是否支持可选 Karabiner 虚拟 HID）；
  - 轻量 Steam 礼让（至少 `OffWhileSteam` 检测 `steam_osx`；完整 `OffOnlyInGame` + `Blank 413080` 按需启用）；
  - 0 秒安全恢复 Lizard Mode（`0x85`/`0x8E`）；
  - 原生 `SwiftUI MenuBarExtra` 菜单栏图标、权限引导页、`config.json` 热重载与开机自启。
- **本期不做 / 明确接受的 OS 边界**：
  - ❌ **音频转握把震动**：不搬运 Windows `音频转震动.exe`（下文第 4 节保留 macOS 14.2+ Core Audio Process Tap 调研备忘，未来有兴趣再做）；
  - ❌ **Win11 触摸键盘（`TabTip`）**：macOS 无等价通用系统触摸键盘，`View` 键在 Mac 端默认可绑为 Spotlight、表情面板（`Ctrl+Cmd+Space`）或 `None`；
  - ❌ **管理员密码弹窗穿透（`SecurityAgent` / `EnableSecureEventInput`）**：macOS 安全隔离硬限制，接受该边界，授权弹窗走 Touch ID / 物理键盘；
  - ❌ **自研 Apple DriverKit 虚拟 HID 驱动**：需向 Apple 申请受限 Entitlement `com.apple.developer.driverkit.family.hid.virtual.device`，人工审批通常 4–8 周且个人工具极易被拒，未获批前需关闭 SIP（`csrutil disable`），不值得投入。

---

## 二、逐项能力可行性对照表

| 核心能力 | macOS 可行性 | 实现方式与关键注意事项 |
|---|---|---|
| 右触控板相对鼠标（防跳/亚像素/18px 防误拖） | ✅ 完美复刻 | SDL3 + 复用 `desk-core::InputMapper` + `CGEventPost(kCGEventMouseMoved / *MouseDragged)` |
| 左触控板 2D 滚轮（主轴锁定/方向反转） | ✅ **优于 Windows** | `CGEventCreateScrollWheelEvent2(..., kCGScrollEventUnitPixel, 2, ...)` 原生触控板级平滑像素滚动 |
| 触控板 LRA 震动（`0x82` 滑行/按压） | ✅ 完美复刻 | 复用 `HapticPendingSlots` + 独立后台线程发 4 字节 `0x82`（防 BLE 同步阻塞） |
| 基础键位 + LT 组合层 + R2 轮盘口子 | ✅ 完美复刻 | 直接复用 `desk-core`，新增 `VirtualKeyCode → macOS CGKeyCode` 静态映射表 |
| X 键唤起豆包语音输入 | ⚠️ 需 10 分钟真机验证 | 单独修饰键必须走 `kCGEventFlagsChanged`；若豆包过滤 `kCGEventSourceUnixProcessID != 0`，改绑标准组合键或接开源公证的 `Karabiner-DriverKit-VirtualHIDDevice` |
| Steam 共存（`OffWhileSteam` / `OffOnlyInGame` + `Blank 413080`） | ✅ 完美复刻 | 复用 `desk-steamsync`（拆分 `Steam.AppBundle/.../controller_base`）；`steam_osx` + `gameprocess_log.txt` + `kill(pid, 0)` 替代注册表 `RunningAppID` |
| 0 秒安全恢复 Lizard Mode（`0x85`/`0x8E`） | ✅ 完美复刻 | 复用 `desk-core` 恢复帧与策略 + `SDL_hid_send_feature_report` |
| 菜单栏常驻 / 开机自启 / 热重载 / CLI | ✅ 完美复刻 | `SwiftUI MenuBarExtra` + `SMAppService` / `LaunchAgents` plist + 复用 `desk-daemon` |
| 音频转握把震动（可选远期） | ⚠️ 需原生重写 | macOS 14.2+ `AudioHardwareCreateProcessTap`（无需 BlackHole），仅 USB/Puck 可用，BLE 不支持 |
| 管理员密码弹窗穿透（UAC 等价物） | ❌ OS 硬限制 | `SecurityAgent` 与 `EnableSecureEventInput` 拦截 `CGEventPost` 且隔离虚拟 HID，走 Touch ID / 物理键盘 |
| Win11 触摸键盘切换（`View` 键） | ❌ 不适用 | macOS 无等价系统触摸键盘，可重映射或留空 |

---

## 三、底层技术调研详录（Mac 端开发直接查阅）

### 3.1 硬件接入层：SDL 3.4.22+ 与 IOKit HID（Triton `VID 0x28DE`）

1. **SDL 3.4.22+ 原生支持范围**：
   - `libsdl-org/SDL` 的 `src/joystick/hidapi/SDL_hidapi_steam_triton.c` 与 `steam/controller_structs.h` 已完整内置 2026 Steam Controller (Triton)：
     - 有线 USB：`0x1302`
     - 蓝牙 BLE：`0x1303`
     - Proteus 无线接收器 Puck：`0x1304`
     - Nereid：`0x1305`
   - 物理白名单过滤逻辑与 Windows 相同，直接复用 `desk_core::input::is_physical_valve_controller(vid, pid, name)`，坚决排除 `0x11FF` / `"Steam Virtual Gamepad"`。
   - 完整上报双触摸板坐标与压力（`SDL_GetNumGamepadTouchpads == 2`、`SDL_GetGamepadTouchpadFinger`）、LT/RT 模拟扳机、4 个背键、左板按压 `SDL_GAMEPAD_BUTTON_TOUCHPAD (20)`、右板按压 `SDL_GAMEPAD_BUTTON_MISC2 (21)`、`View = BACK (4)`、`Menu = START (6)`。
   - 已知与 Windows 一致的缺口：SDL 3.4.22 尚未把物理扳机微动（`TRITON_*_TRIGGER_CLICK`）映射为独立 `SDL_GamepadButton`。

2. **macOS 无窗口后台常驻的 `CFRunLoop` 必坑点**：
   - 在 macOS 上，SDL 的 `IOHIDManager` 枚举与设备热插拔回调绑定在**主线程 `CFRunLoop`** 上。
   - `desk-daemon` 作为无窗口子进程运行时，**必须**同时做到：
     1. 在 `SDL_Init` 前设置：
        - `SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS=1`
        - `SDL_HINT_JOYSTICK_HIDAPI_STEAM=1`
        - `SDL_HINT_JOYSTICK_HIDAPI_STEAM_HOME_LED=0`
        - **`SDL_HINT_MAC_BACKGROUND_APP=1`**（防止 SDL 把子进程提升为前台 GUI 应用导致 Dock 弹跳或抢焦点！）
     2. 在 125Hz 主线程循环中每次调用 `SDL_PumpEvents()` 或显式泵一次 `CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.0, true)`，否则 `SDL_GetGamepads()` 会永远返回 0。

3. **`Input Monitoring` 权限与固定签名要求**：
   - macOS 10.15+ 读取底层 HID 需授权 **系统设置 → 隐私与安全性 → 输入监控（Input Monitoring / `kTCCServiceListenEvent`）**。
   - 未授权时 `IOHIDDeviceOpen` 返回 `kIOReturnNotPermitted`（`0xe00002e2`）。
   - **关键工程纪律**：TCC 权限严格绑定 `.app` 的 Bundle ID 与代码签名（CDHash）。开发期若每次重编译都用匿名 ad-hoc 签名或跑裸 CLI，权限会反复失效。**第一天就应创建固定本地自签证书（Keychain 证书）并以 `.app` Bundle 形式签名调试**。

4. **`IOHIDDeviceSetReport` 规则、返回值与 BLE 差异**：
   - **共享打开**：SDL3 macOS HIDAPI 默认以 `kIOHIDOptionsTypeNone`（共享模式，非 `kIOHIDOptionsTypeSeizeDevice` 独占）打开设备，通过 `SDL_GetGamepadPath` + `SDL_hid_open_path` 可与手柄读取共享句柄写报告。
   - **Report ID 首字节规则**：HIDAPI 在 macOS 上自动提取 `data[0]` 作为 `reportID`。Triton 触觉帧（4 字节 `[0x82, side, cmd, gain]`）与 Lizard Mode 恢复帧（64 字节 Feature Report `[0x01, 0x85/0x8E, 0...]`）均为**非零 Report ID**，不会触发 macOS `reportID == 0x00` 的首字节剥离 bug。
   - **返回值差异**：Windows `SDL_hid_write` 把短报告补齐到 64 字节并返回 `64`；macOS 返回实际写入字节数（如 `4`）。判断成功务必用 `written >= report.len()`（与现有 Rust/C# 逻辑一致）。
   - **BLE 同步阻塞与带宽限制**：
     - macOS `IOHIDDeviceSetReport` 为**同步阻塞**调用，BLE（`0x1303`，走 HOGP / ATT MTU）拥堵时可能卡住调用线程，因此**必须沿用 `desk_core::input::HapticPendingSlots` + 独立后台 HID 发送线程**，绝不在 125Hz 主循环内直接写 HID；
     - 有线/Puck 使用 `0x42` 输入报告，BLE 使用 `0x45`/`0x47`，SDL3 已屏蔽输入差异；高带宽 PCM 震动流（`0x86/0x88`）仅 USB/Puck 支持，BLE 端仅支持 `0x82` / `0x83`。

---

### 3.2 系统输入注入层：`CGEventPost`、豆包语音与虚拟 HID 边界

1. **辅助功能权限（Accessibility）**：
   - 使用 CoreGraphics `CGEventPost(kCGHIDEventTap, event)` 需授权 **系统设置 → 隐私与安全性 → 辅助功能（`kTCCServiceAccessibility`）**，可通过 `AXIsProcessTrustedWithOptions` 实时检测并弹窗引导。注入延迟 < 1ms。

2. **鼠标移动与按住拖拽（必坑点）**：
   - 相对位移通过 `CGEventCreateMouseEvent` + 设置 `kCGMouseEventDeltaX` / `kCGMouseEventDeltaY`（同时维护当前光标坐标 `CGEventGetLocation` 叠加增量）。
   - **关键坑**：当鼠标左/右/中键处于按下状态移动时，macOS WindowServer 与 AppKit **要求事件类型切换为 `kCGEventLeftMouseDragged` / `kCGEventRightMouseDragged` / `kCGEventOtherMouseDragged`**；若继续发 `kCGEventMouseMoved`，选区框选、拖拽窗口、滚动条拖动全部会失灵！

3. **像素级平滑 2D 滚轮（体验超越 Windows）**：
   - 使用 `CGEventCreateScrollWheelEvent2(source, kCGScrollEventUnitPixel, 2, deltaY, deltaX, 0)`。
   - 传入 `kCGScrollEventUnitPixel` 时系统自动标记 `kCGEventScrollWheelEventIsContinuous = 1`，Safari / Xcode / Finder / 终端会呈现与 MacBook 原生触控板一致的像素级丝滑 2D 滚动。
   - 注意：`desk-core::InputMapper` 当前输出的是滚轮刻度（或亚像素累积后整数刻度），在 macOS 后端可把每个刻度换算为合适的像素步长（例如 `10–16 px`），或在后续为 macOS 开放直接像素增量模式以进一步提升顺滑度。

4. **键盘事件与单独修饰键（`kCGEventFlagsChanged` 必坑点）**：
   - 普通键使用 `CGEventCreateKeyboardEvent(source, cg_keycode, key_down)`，需在 `desk-platform-mac` 中维护 `desk_core::input::VirtualKeyCode → CGKeyCode` 映射表（例如 `Return = 0x24`、`Escape = 0x35`、`Backspace(Delete) = 0x33`、`Space = 0x31`、`Tab = 0x30`、`Left/Right/Down/Up = 0x7B/0x7C/0x7D/0x7E`、`RightControl = 0x3E`、`LeftCommand = 0x37`、`RightOption = 0x3D`）。
   - **修饰键单按必坑点**：在 macOS 上单独按下/抬起修饰键（例如 `X` 键绑定的 `RightControl`，`kVK_RightControl = 0x3E`）**不能只发 `kCGEventKeyDown/Up`**，必须把事件类型设为 **`kCGEventFlagsChanged`** 并维护当前聚合修饰键位图（增删 `kCGEventFlagMaskControl` / `Shift` / `Alternate` / `Command`），系统与输入法才会正确识别修饰键触发！

5. **豆包 macOS 版语音唤醒（`com.bytedance.inputmethod.doubaoime`）与虚拟 HID 选型**：
   - macOS 没有 Windows 的 `LLKHF_INJECTED` 标志，但接收方可通过 `CGEventTap` 检查 `CGEventGetIntegerValueField(event, kCGEventSourceUnixProcessID)`（物理外设为 `0`，`CGEventPost` 为发送方 PID）。
   - **优先路径（零驱动）**：开工前在 Mac 上用 30 行原型实测 `CGEventPost` 发送 `kCGEventFlagsChanged(kVK_RightControl)` 以及组合键能否直接唤醒豆包 macOS 语音输入。只要放行，全程纯用户态零驱动，体验最轻最稳。
   - **备选路径（仅当豆包过滤 `kCGEventSourceUnixProcessID != 0` 且组合键也无效时启用）**：
     - 接入开源公有领域（The Unlicense）的 **`Karabiner-DriverKit-VirtualHIDDevice`**（`pqrs-org`，Kanata / Karabiner 同款）：官方已附带 Apple 正式签名并公证的 `.dext`，**无需关闭 SIP**，用户只需在「登录项与扩展 → 驱动程序扩展」启用；同时提供 `VirtualHIDKeyboard` 与 `VirtualHIDPointing`，内核视作物理外设（`kCGEventSourceUnixProcessID == 0`）。
     - 代价：连接 `/Library/Application Support/org.pqrs/tmp/rootonly/` socket 需要 root 权限守护进程，且需匹配其客户端协议版本（v8+）。可作为 `CompositeInputInjector` 的可插拔后端按需接入。

6. **密码框与管理员弹窗（`SecurityAgent` / `EnableSecureEventInput`）**：
   - `EnableSecureEventInput`（密码输入框、终端安全输入）与 `SecurityAgent`（管理员提权弹窗、FileVault 解锁）会直接丢弃 `CGEventPost`，并且 macOS 会隔离/降级 DriverKit 虚拟 HID，仅信任物理按键、Touch ID 或 Apple Watch。
   - 建议直接接受该 OS 边界，不在安全弹窗上硬刚。

---

### 3.3 Steam 共存与 VDF 同步（macOS 差异）

1. **`desk-steamsync` 路径拆分（只需小改）**：
   - VDF 语法、`413080` 桌面布局结构、`configset_<serial>.vdf` 与 `BlankPassthrough` 27-group 清零逻辑在 macOS 上 **100% 相同**。
   - 唯一区别是目录拆分：
     - **Steam 数据与用户配置根**：`~/Library/Application Support/Steam/`（含 `config/loginusers.vdf`、`logs/`、`steamapps/common/Steam Controller Configs/<accountId>/config/`）；
     - **Steam 内置资产与模板目录**：`~/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/controller_base/`（`/Applications/Steam.app` 仅是启动壳，自更新后真实 `controller_base` 位于 `Steam.AppBundle` 内）。
   - 在 `desk-steamsync` 中把 `steam_dir` 拆分为 `steam_data_dir` 与 `controller_base_dir`（Windows 上两者相等，macOS 上分别指向上述两个路径）即可复用全部逻辑与 14 条测试。
   - 注意：Steam 客户端更新后可能重置 `Steam.AppBundle` 下的 `controller_base/templates/`，启动巡检提示重新同步即可；切勿重签 `Steam.app` 以免破坏其自身虚拟手柄 Entitlement。

2. **替代 Windows 注册表 `RunningAppID` 的探测方案**：
   - **为什么不读 `registry.vdf` 或进程环境变量**：macOS 的 `~/Library/Application Support/Steam/registry.vdf` 中 `RunningAppID` 刷新滞后且易残留；现代 macOS 会剥离 `ps eww` 环境变量，`sysctl(KERN_PROCARGS2)` 读取 Hardened Runtime 游戏进程环境也会被 SIP 拒绝。
   - **推荐零 root 混合探测方案（实现 `desk_core::coexistence::SteamProbe`）**：
     - **`NoSteam` 判定**：检测进程 `steam_osx`（`libproc` / `NSWorkspace` 匹配 `com.valvesoftware.steam`）。
     - **`InGame` 判定（主信号 + 验活防假阳性）**：
       1. 增量 tail `~/Library/Application Support/Steam/logs/gameprocess_log.txt`（< 200ms 延迟），解析 Steam 追加的 `adding PID [X] as a tracked process` 与 `no longer tracking PID [X], exit code ...`，维护 `active_tracked_pids: HashSet<i32>`；
       2. 每次轮询对集合中每个 PID 调 `kill(pid, 0)`（区分 `ESRCH` 与 `EPERM`）验活，已退出的 PID 立刻剔除——彻底避免 Steam 异常退出导致的永久 `InGame` 假阳性；
       3. 可选辅以检查运行中进程路径是否包含 `steamapps/common/` 或 `GameOverlayUI`。
   - 如果你在 Mac 上平时几乎不玩 Steam 游戏，一期甚至可以先只实现 `steam_osx` 检测（配 `OffWhileSteam`），等有游戏需求再补 `gameprocess_log.txt` 增量追踪！

---

### 3.4 远期可选：音频转震动（Core Audio Process Tap）

仅作为远期技术备忘（本期不做）：
- macOS 14.2+ 新增原生 **Core Audio Process Tap API**（无需安装 BlackHole 虚拟声卡）：
  `CATapDescription` → `AudioHardwareCreateProcessTap` → 绑定私有 `AudioHardwareCreateAggregateDevice` → 通过 HAL `IOProc` 直读系统音频 PCM，经环形缓冲投递给后台 HID 发送线程下发 Triton `0x86`/`0x88` 握把 PCM 流。
- 约束：
  1. 必须在带 `Info.plist`（含 `NSAudioCaptureUsageDescription`）的 `.app` Bundle 中运行才能触发 TCC 系统音频录制弹窗（纯 CLI 二进制会静默输出全零静音，且拒绝授权时 API 仍可能返回 `noErr`）；
  2. 高频 PCM 流仅 USB（`0x1302`）与 Puck（`0x1304`）可用，BLE（`0x1303`）带宽不支持。

---

## 四、在 Mac 上 clone 仓库后的直接开工路线图

仓库中 `core-rs/crates/desk-core`（93 条测试）与 `core-rs/crates/desk-steamsync`（14 条测试）已经 100% 跨平台且稳定，**在 Mac 上完全不需要动这两层的核心算法**。按以下 5 步即可快速落地：

### 第 0 步：10 分钟真机门禁验证（开工前必跑）
在 Mac 上安装 Rust（`rustup`）、Xcode Command Line Tools 与 SDL3（`brew install sdl3` 或下载官方 `SDL3-3.4.22+.dmg`）：
1. **验豆包语音唤醒**：写一段 30 行 Swift/Rust 原型调 `CGEventPost` 发送 `kCGEventFlagsChanged(kVK_RightControl)` 及常见组合键，实测豆包 macOS 版是否放行（决定是否零驱动收官）；
2. **验 SDL3 + Triton BLE/Puck**：验证在无窗口后台进程中开启 `SDL_HINT_MAC_BACKGROUND_APP=1` + 主线程 `CFRunLoopRunInMode` 能否稳定读到 2026 Triton 双触摸板，并实测发送 4 字节 `0x82` 震动与 `0x85/0x8E` 恢复帧的延迟与手感。

### 第 1 步：验证现有共享测试在 macOS 直接飘绿
```bash
cd steam-controller-desk-mouse/core-rs
cargo test -p desk-core
cargo test -p desk-steamsync
```
（此时 `desk-core` 93 条回归测试应直接在 Apple Silicon 上 0 修改全绿！）

### 第 2 步：新增 `core-rs/crates/desk-platform-mac/`
参照 `crates/desk-platform-win/` 的结构与 trait 签名，实现以下模块（保持纯中文注释与单元测试）：
- `sdl3.rs`：动态 `dlopen("libSDL3.dylib")`（优先 `.app/Contents/Frameworks/libSDL3.dylib` → 可执行文件同目录 → `/opt/homebrew/lib/libSDL3.dylib`），设置 `SDL_HINT_MAC_BACKGROUND_APP=1` + 泵 `CFRunLoopRunInMode`，实现 `desk_core::input::ControllerBackend` 与 `probe`；
- `hid_triton.rs`：复用 `HapticPendingSlots` + 独立后台线程发 4 字节 `0x82`（`written >= report.len()`），及 `0x85/0x8E` 64 字节恢复；
- `mac_injector.rs`：实现 `desk_core::input::InputInjector`，封装 CoreGraphics `CGEventPost`（`*MouseDragged`、像素平滑 2D 滚轮、`VirtualKeyCode → CGKeyCode` 表、`kCGEventFlagsChanged` 修饰键跟踪）；
- `steam_probe.rs`：实现 `desk_core::coexistence::SteamProbe`（`steam_osx` + `gameprocess_log.txt` + `kill(pid, 0)`）；
- `paths.rs`：配置与运行态路径 `~/Library/Application Support/SteamControllerDesk/config.json` 与 `runtime-status.json`；
- `autostart.rs`：`~/Library/LaunchAgents/io.github.wuhao-igno.deskmouse.plist`（或由 SwiftUI 壳用 `SMAppService.mainApp` 管理）；
- `permissions.rs`：检测 Accessibility (`AXIsProcessTrusted`) 与 Input Monitoring (`IOHIDCheckAccess(kIOHIDRequestTypeListenEvent)`) 状态，供 CLI `status --json` 与 UI 权限引导页展示。

### 第 3 步：`core-rs/crates/desk-daemon/` 条件编译接线
- 在 `crates/desk-daemon/Cargo.toml` 使用 `[target.'cfg(target_os = "windows")'.dependencies]` 与 `[target.'cfg(target_os = "macos")'.dependencies]` 分别引入 `desk-platform-win` 与 `desk-platform-mac`；
- `daemon.rs`、`control.rs`、`cli.rs` 绝大部分代码双端共用，仅把平台后端组装抽成 `platform_wiring.rs`（`cfg(windows)` / `cfg(target_os = "macos")`）；
- 同时给 `desk-steamsync` 补齐 macOS `Steam.AppBundle/.../controller_base` 路径拆分；
- 产出 `target/release/desk-daemon`（`aarch64-apple-darwin`）并通过 `cargo clippy --workspace --all-targets -- -D warnings` 与 `cargo test --workspace`。

### 第 4 步：新增 `ui-mac/`（纯原生 SwiftUI `MenuBarExtra` 薄壳）
完全复刻 Windows `src/DeskMouse.App/DaemonBridge/` 的零 FFI 思路：
- `DaemonProcessHost.swift`：用 `Foundation.Process` + `Pipe` 拉起内置 `.app/Contents/MacOS/desk-daemon daemon --control-stdin`，解析 stdout NDJSON 事件（`ready` / `status` / `radial` / `log`），退出时发 `{"cmd":"shutdown"}` 并关闭 stdin pipe（daemon 遇 EOF 也会自动优雅退出）；
- `DaemonCliClient.swift`：异步调用 `desk-daemon <subcommand> --json` 读写配置、绑定键位、查状态、同步 Steam 模板；
- `DeskMouseMacApp.swift`：`MenuBarExtra`（常驻状态、一键暂停/恢复、灵敏度/反转/触觉/LT 组合层开关、Steam 共存模式、权限状态检测与一键跳转系统设置面板、设置窗口与实时日志）；
- 打包脚本 `scripts/build-mac.sh`：生成固定 `Bundle Identifier` 与固定本地证书签名的 `SteamControllerDesk.app`（含 `Info.plist` `LSUIElement = true` 隐藏 Dock 图标 + 内嵌 `desk-daemon` 与 `libSDL3.dylib`）。

---

## 五、参考资料索引

- **SDL3 Triton 驱动源码**：`libsdl-org/SDL` — `src/joystick/hidapi/SDL_hidapi_steam_triton.c`、`src/joystick/hidapi/steam/controller_structs.h`
- **2026 Triton 固件协议研究**：[CouchTurtle/sc2-research](https://github.com/CouchTurtle/sc2-research)
- **Apple IOKit HID**：[`IOHIDDeviceSetReport`](https://developer.apple.com/documentation/iokit/1588635-iohiddevicesetreport)
- **Apple CoreGraphics 平滑滚轮**：[`CGEventCreateScrollWheelEvent2`](https://developer.apple.com/documentation/coregraphics/1455365-cgeventcreatescrollwheelevent2)
- **开源公证虚拟 HID 备选方案**：[pqrs-org/Karabiner-DriverKit-VirtualHIDDevice](https://github.com/pqrs-org/Karabiner-DriverKit-VirtualHIDDevice)、[Kanata macOS 安装文档](https://github.com/jtroo/kanata/blob/main/docs/setup-macos.md)
- **Apple System Extension / Virtual HID Entitlement**：[Apple Entitlement Request](https://developer.apple.com/contact/request/system-extension)
- **macOS 14.2+ Core Audio Process Tap**：[`AudioHardwareCreateProcessTap`](https://developer.apple.com/documentation/coreaudio/4418026-audiohardwarecreateprocesstap)、[insidegui/AudioCap](https://github.com/insidegui/AudioCap)
- **本仓库 TDD 行为契约**：[rust-core-tdd-spec.md](./rust-core-tdd-spec.md)

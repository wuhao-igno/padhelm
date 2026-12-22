# Rust 核心与回归测试

以按 View 为例，平台后端把按键报告交给 [InputMapper](../core-rs/crates/desk-core/src/input/mapper.rs)，[键盘状态机](../core-rs/crates/desk-core/src/input/keyboard.rs)决定显示哪些键。Windows 托盘程序收到布局后画出浮层，把用户点击的键号传回守护进程。下一次调整键位时，应先改 Rust 中的布局和测试，再检查各端显示是否正确。

## 从哪里开始改

| 任务 | 代码入口 |
|---|---|
| 改按键、压力、组合键、轮盘和配置迁移 | [desk-core](../core-rs/crates/desk-core/src) |
| 读写 Steam 桌面模板，检查实际生效的布局 | [desk-steamsync](../core-rs/crates/desk-steamsync/src) |
| 管理进程、命令行、状态文件与[控制协议](cli-and-protocol.md) | [desk-daemon](../core-rs/crates/desk-daemon/src) |
| 读取硬件、检查权限、向系统发送输入 | [Windows](../core-rs/crates/desk-platform-win/src)、[macOS](../core-rs/crates/desk-platform-mac/src)、[Linux](../core-rs/crates/desk-platform-linux/src) |
| 调整窗口、主题、坐标转换与焦点 | [WinUI 托盘程序](../src/DeskMouse.App)、[SwiftUI 菜单栏应用](../ui-mac/Sources/DeskMouseMac) |

桌面界面通过标准输入输出与 `desk-daemon` 通信，Steam Deck 直接运行守护进程。新增共享行为应遵循[开发约定](../AGENTS.md)。旧的 [C# CLI](../src/DeskMouse.Cli/README.md) 及关联项目用于离线对照测试。

## 离线测试

在 Windows 仓库根目录运行 `pwsh -File .\scripts\build.ps1` 可检查 Rust 和 .NET 两部分。只测 Rust 时，在 `core-rs/` 执行以下命令。

```powershell
cargo clippy --workspace --all-targets -- -D warnings
cargo test --workspace
```

在 Mac 上按平台选择包。Linux 命令见 [Steam Deck 构建步骤](steam-deck.md)。

```bash
cargo clippy -p desk-core -p desk-steamsync -p desk-platform-mac -p desk-daemon --all-targets -- -D warnings
cargo test -p desk-core -p desk-steamsync -p desk-platform-mac -p desk-daemon
```

## 改动后要检查什么

- [配置](../core-rs/crates/desk-core/tests/config_tests.rs)要覆盖旧版迁移、显式禁用的键和损坏文件恢复。只有旧配置的 LT 层未启用且绑定为空时，才补默认组合键。
- [输入映射](../core-rs/crates/desk-core/tests/input_tests.rs)要验证首次触摸不跳动，单击后位移累计达到 18 像素才拖动。右板滑动累计约 0.045 个归一化单位且间隔至少 18 毫秒才反馈一次。左板以 1.5 倍主轴比例过滤斜滑，滚轮反馈间隔至少 25 毫秒。
- 给左板按压绑定动作后，实际滚动或位移达到 0.06 才启动 120 毫秒的误按保护。按压去抖为 75 毫秒。接受按压后暂停滚动，松手清空余量。
- 测 LT 和 RT 时，在按住其他键的情况下切层。旧层按键应释放，仍按住的物理键不能触发第二次。RT 优先于 LT，测试右摇杆经过 7 和 0 号扇区的交界、回中、空位、断连和暂停。截图动作要等浮层隐藏后再发送。
- [键盘](keyboard-port.md)的按压阈值为 8%，保持按下直到压力低于 3.5% 或抬手。实体点击与压力信号重叠时只触发一次。测旧会话点击、界面未就绪、重载、失焦和退格停删。覆盖 LT+B 和指针退格的 400 毫秒延迟、60 毫秒间隔和过期取消。检查按住 LT 连续大写、单次 Shift 和独立切换键的松键顺序。
- [输入后端](../core-rs/crates/desk-core/tests/vhf_tests.rs)故障时，按住的鼠标键和键盘键都要释放，再换到另一个后端。驱动的报告格式见[驱动说明](../native/DeskMouse.VhfHid/README.md)。
- [Steam 共存](../core-rs/crates/desk-core/tests/coexistence_runtime_tests.rs)要分别测试退出游戏和完全退出 Steam，对应的恢复等待时间为 400 毫秒和 6 秒。[模板测试](../core-rs/crates/desk-steamsync/tests/steamsync_integration.rs)应保留 KV1 重复键顺序，检查清空布局、Deck 的 View 例外和序列号布局缺失。
- [命令行测试](../core-rs/crates/desk-daemon/tests/daemon_cli_tests.rs)要验证 JSON、退出码、配置隔离和控制指令。窗口焦点、输入法和硬件手感还需要[真机检查](computer-use-handoff.md)。

## 手柄协议备忘

### 物理手柄白名单

仅接收 Valve 物理手柄 PID：`0x1102`、`0x1142`、`0x1302`（Triton 有线）、`0x1303`（Triton BLE）、`0x1304`（Triton Puck 接收器）、`0x1305`（Nereid），以及 Linux 端的 Steam Deck Neptune（`28DE:1205`）。显式排除 `0x11FF` 与名称含 `Steam Virtual Gamepad` 的虚拟手柄。

### 触控板 LRA 触觉协议

所有触觉写入均在独立后台线程执行，通过 `HapticPendingSlots` 按优先级（`ClickStrong > RadialSelection > Tick`）合并，同种类仅保留最新一条，避免阻塞 125 Hz 输入轮询。打不开句柄或写失败均静默降级。

- **Triton `0x82 HAPTIC_COMMAND`（4 字节短输出报告，Windows / macOS 使用）**：
  - `[0] = 0x82`、`[1] = side`（`0=左`、`1=右`、`2=双侧`）、`[2] = command`（`0=停`、`1=轻 tick`、`2=CLICK_STRONG`）、`[3] = gain_db`（有符号 `i8`：`Low=-6`、`Medium=-3`、`High=0`）。
  - 寻址：取 `SDL_GetGamepadPath` 的精确 usage `0xFF00/0x0001` 路径共享打开。写入按 `written >= report.len()` 判成功（Windows HIDAPI 补齐返回 `64`，macOS 返回实际字节数 `4`）。
  - 辅助打包保留 `0x81 HAPTIC_PULSE`（8 字节），注意其 `side` 与 `0x82` 相反（`0=右`、`1=左`），生产代码不发送 `0x81`。
- **Steam Deck Neptune `0xEA ID_TRIGGER_HAPTIC_CMD`（65 字节 `HIDIOCSFEATURE`）**：
  - `[0]=0x00`、`[1]=0xEA`、`[2]=19`、`[3]=side`（`1=左`、`2=右`、`3=双侧`，与 Triton 不同）、`[4]=cmd`（`1=TICK`、`2=CLICK`）、`[5]=0`、`[6]=gain_db (i8)`。

### Steam Deck Neptune 输入报告（Linux）

- 共享只读打开 `/dev/hidrawX` 被动消费 64 字节 `0x09`（`ID_CONTROLLER_DECK_STATE`）报告（头字节 `0x01, 0x00, 0x09`），桌面模式与 Steam 共存时不抢占设备。仅在无 Steam 运行且持续收不到报文时发 `0x81` 关闭 Lizard Mode 并定时重发以维持该状态。

### 恢复 Triton 固件的默认映射

- 恢复帧为两条 64 字节特征报告：`[0x01, 0x85, 0…]`（`ID_SET_DEFAULT_DIGITAL_MAPPINGS`）与 `[0x01, 0x8E, 0…]`（`ID_LOAD_DEFAULT_SETTINGS`）。
- 仅当释放原因为 `PauseOrSuspend` 或 `ProcessExit` **且** `SteamState == NoSteam` 时才允许发送。`YieldToSteam`（含进入游戏交权）与 `DisconnectOrError` 时禁止发送。

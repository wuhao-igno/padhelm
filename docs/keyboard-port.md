# 浮动键盘跨平台适配说明

以 Windows 2.4.1 为行为基准。目前自制键盘只在 Windows 托盘版启用。建议先在 macOS 验证原生窗口，再适配 Steam Deck 内置触控板和 Plasma 桌面。游戏模式和外接 Steam Controller 分开评估。

## 可以共用的部分

- [键盘状态机](../core-rs/crates/desk-core/src/input/keyboard.rs)维护 47 个键帽、键位坐标、Shift、符号层、按压锁定和会话。界面按键帽表绘制，点击时只回传键号。无需在 Swift 或 QML 复制键盘布局。
- [映射器](../core-rs/crates/desk-core/src/input/mapper.rs)在打开时用左板选择左侧 56% 的键，右板继续移鼠，RB 继续点击。关闭后恢复滚轮。两侧都可复用 `TouchpadState::light_pressed` 的 8% 触发和 3.5% 复位。右板合并实体点击目前只接入了 Windows Triton 后端，其他设备应先校准再启用。
- [守护进程](../core-rs/crates/desk-daemon/src/daemon.rs)目前只在 Windows 处理 `keyboardEnable` 和 `keyboard`。扩展时保留界面主动声明能力的机制。使用 `daemon --control-stdin`，收到布局后显示并回传 `ready`。后续按 `session`、`revision` 更新，丢弃旧点击。1.5 秒没有确认时会尝试系统键盘，需分别验证后备行为。
- 退格连删目前在 [Windows 浮层](../src/DeskMouse.App/KeyboardOverlay.cs)里。可提取到 Rust 统一计时，界面负责报告按下、松开和取消。必须有失联停止机制。也可先沿用各平台本地定时器，每次只发一次完整按键，避免界面异常退出后持续删除。

## macOS

1. 复用 [SwiftUI 轮盘](../ui-mac/Sources/DeskMouseMac/RadialOverlay.swift) 的 [非激活 NSPanel](https://developer.apple.com/documentation/appkit/nswindow/stylemask-swift.struct/nonactivatingpanel) 与 [NSHostingView](https://developer.apple.com/documentation/swiftui/nshostingview)。键盘需要接收鼠标，不能照搬轮盘的 `ignoresMouseEvents = true`。验证首次点击、全屏空间、多屏和前台文本焦点。
2. 在 Swift 宿主解析键盘事件。点击时记录目标应用和焦点，抬起或重复前复核。沿用 [CoreGraphics 注入](../core-rs/crates/desk-platform-mac/src/mac_injector.rs)，由输入法处理组合文本。检查辅助功能、输入监控及签名变化后的授权。当前 macOS 的 `system_action` 为空，浮层不可用时应明确提示。
3. macOS 已有 SDL3 手柄后端、轮盘和 Core Audio 麦克风实现。用真机确认压力曲线、触觉、设备轮换和截图快捷键，尤其是输入法候选页的实际绑定。

## Steam Deck 桌面模式

1. [SteamOS 基于 Arch，桌面为 KDE Plasma](https://www.steamdeck.com/en/tech)。建议使用 Qt Quick。Wayland 下先探测合成器的层协议，用 [LayerShellQt](https://api.kde.org/legacy/plasma/layer-shell-qt/html/window_8h_source.html) 的覆盖层和无键盘焦点模式，保留鼠标点击。X11 下验证 [Qt 不接收焦点窗口](https://doc.qt.io/qt-6/qt.html#WindowType-enum)。两者都需验证原输入框持续接收按键。
2. 复用 [Neptune 原始报告](../core-rs/crates/desk-platform-linux/src/neptune_hid.rs)和 [uinput 虚拟键鼠](https://docs.kernel.org/input/uinput.html)。验证当前用户对手柄和虚拟输入设备的权限。若用外接 Triton，需要另外接入相应的 Linux 设备后端及多手柄选择。
3. [现有桌面服务](../core-rs/crates/desk-platform-linux/src/autostart.rs)直接启动守护进程。可改为桌面宿主管理子进程，避免两个实例同时注入。为[桌面模板](../core-rs/crates/desk-steamsync/src/sync_service.rs)增加自制键盘选项，解除 View 上的 `SHOW_KEYBOARD`。保留原模板供无界面模式使用。
4. Wayland 下需单独验证目标窗口识别与失焦取消。取不到可靠的焦点变化信号时，先禁用跨窗口风险较高的连删。Linux 的轮盘浮层和默认麦克风切换还需补齐。

## 验收顺序

先让一个不抢焦点的键帽向原输入框输入一次字符，再测试手柄左右板并用、RB 点击、退格短按与长按、切窗立即停删、输入法翻页、明暗主题和透明度。最后验证断连、界面退出、LT、RT、Steam 礼让和恢复滚轮。

当前服务绑定 Plasma 桌面会话。[Gamescope](https://github.com/ValveSoftware/gamescope) 游戏模式需另行验证浮层可见性、输入焦点和 Steam Input 所有权。桌面验收通过不代表游戏模式可用。

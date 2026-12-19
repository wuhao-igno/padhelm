# 把浮动键盘移植到其他平台

现在只有 Windows 托盘版支持[自制键盘](usage.md)。下面是 macOS 和 Steam Deck 桌面模式的开发计划。移植时先验证一件事，点一个键帽，字符能否进入原来的输入框，窗口焦点能否留在原处。

## 先复用 Rust 中的键盘逻辑

[键盘状态机](../core-rs/crates/desk-core/src/input/keyboard.rs)负责 47 个键帽的坐标、Shift、符号页和按压状态。界面收到键帽表后按坐标绘制，点击时回传键号。Swift 和 QML 都不需要再维护键位表。

[输入映射器](../core-rs/crates/desk-core/src/input/mapper.rs)在打开键盘后把左板映射到键盘左侧 56% 的区域。右板和 RB 继续控制鼠标，收起键盘后左板恢复滚动。按压判定复用 [TouchpadState::light_pressed](../core-rs/crates/desk-core/src/input/controller.rs)。右板的压力与实体按压目前只在 Windows 合并，其他设备要先实测压力曲线。

[守护进程](../core-rs/crates/desk-daemon/src/daemon.rs)目前只在 Windows 处理[键盘消息](cli-and-protocol.md)。界面启动后发送 `keyboardEnable`，收到布局并完成显示后回复 `ready`。使用 `session` 和 `revision` 拒绝旧点击。超过 1.5 秒没有收到确认时，要按平台能力决定能否打开系统键盘。

[Windows 浮层](../src/DeskMouse.App/KeyboardOverlay.cs)还负责退格连删计时。移植前应把重复延迟、频率和失联停止移入 `desk-core`，让界面只报告按下、松开、移出和失焦。

## macOS

复用 [SwiftUI 轮盘](../ui-mac/Sources/DeskMouseMac/RadialOverlay.swift)的非激活 `NSPanel` 和 `NSHostingView`。键盘需要接收鼠标点击，不能沿用轮盘的 `ignoresMouseEvents = true`。先验证首次点击、全屏空间和多显示器。

Swift 宿主在按下时记录目标窗口，松开或重复前复核。用现有的 [CoreGraphics 后端](../core-rs/crates/desk-platform-mac/src/mac_injector.rs)发送按键，由输入法处理拼音和候选词。现在系统键盘动作尚未实现，浮层打不开时应给出明确提示。

## Steam Deck 桌面模式

建议先用 Qt Quick 做单键验证。Wayland 下检查合成器是否支持 LayerShellQt 所需协议，让浮层接收点击并保留原窗口的键盘焦点。X11 下验证 Qt 的不接收焦点窗口。如果无法可靠识别焦点变化，先禁用退格连删。

复用 [Neptune 手柄读取](../core-rs/crates/desk-platform-linux/src/neptune_hid.rs)和 [uinput 虚拟键鼠](../core-rs/crates/desk-platform-linux/src/uinput_injector.rs)。目前[用户服务](../core-rs/crates/desk-platform-linux/src/autostart.rs)直接启动守护进程，接入界面后由宿主管理子进程，避免两个实例重复发送输入。

[Steam 桌面模板](../core-rs/crates/desk-steamsync/src/sync_service.rs)还需增加一个选项，在使用自制键盘时解除 View 的 `SHOW_KEYBOARD` 绑定。保留现有 `blank-deck` 模板，供没有界面时继续使用 Steam 软键盘。

## 验收

先按 [Windows 验收清单](computer-use-handoff.md)检查输入、选词、切窗和停删，再测试界面退出、断连、LT、RT 和 Steam 接管。Steam Deck 从桌面切回游戏模式时必须释放按键并停止输入，游戏模式下不启动服务或显示浮层。

# 在 Mac 上构建菜单栏应用

准备 macOS 13 或更高版本、支持 Swift 5.9 的 Xcode 命令行工具、Rust 和 SDL3。以下步骤以 Apple Silicon 为例。菜单栏、RT 快捷轮盘、LT 组合键配置面板和 View 浮动软键盘均使用 SwiftUI 原生薄壳，复用 `desk-core` 的跨平台状态机。实体手柄的 RT 轮盘、左板选键、麦克风轮换和蓝牙触觉仍建议结合手柄做完整实测。

## 首次构建

在仓库根目录执行。已经安装 SDL3 时可以跳过第一行。

```bash
brew install sdl3
./scripts/build-mac.sh
open dist/mac/Padhelm.app
```

[构建脚本](../scripts/build-mac.sh)会检查并测试 Rust 代码，编译 SwiftUI 应用，打包 `desk-daemon` 和 SDL3，再校验签名并运行 `schema --json`。找不到 SDL3 时，把 `SDL3_DYLIB` 设为本机 `libSDL3.dylib` 的完整路径。

首次签名时，[签名脚本](../scripts/ensure-mac-signing.sh)会在 `.local-signing/` 创建专用钥匙串和证书，可能需要确认用户级信任。后续构建复用同一身份，减少重复授权。已有签名身份时可设置 `DESK_MOUSE_SIGN_IDENTITY`。请勿提交或分享该目录里的私钥和口令文件。

## 连上手柄后先检查权限

在「系统设置 → 隐私与安全性」中，给应用开启「输入监控」以读取手柄，再开启「辅助功能」以控制指针和键盘。更新后失效时，检查应用路径和签名身份，重新授权并启动应用。系统授权对话框请用物理键盘或 Touch ID 操作。

先退出 Steam，试着移动右板，用 RB 拖动窗口，再用左板滚动长网页。X 默认发送右 Option。若语音输入没有响应，先核对输入法热键。

## 查询状态和登录启动

```bash
BIN="$PWD/dist/mac/Padhelm.app/Contents/MacOS"
DAEMON="$BIN/desk-daemon"
"$DAEMON" status --json
"$DAEMON" autostart status --json
```

把应用移到「应用程序」后，先把 `BIN` 改成 `/Applications/Padhelm.app/Contents/MacOS`，再设置 `DAEMON`。希望登录时启动菜单栏应用，可运行下面的命令注册用户级 LaunchAgent。

```bash
"$DAEMON" autostart on --exe "$BIN/DeskMouseMac" --json
```

取消自启用 `"$DAEMON" autostart off --json`。配置、状态文件和 LaunchAgent 的路径见[命令行参考](cli-and-protocol.md)。

## 排查平台差异

### SDL3 后台常驻与 `CFRunLoop`

- `desk-platform-mac` 动态加载 `libSDL3.dylib`（优先 `.app/Contents/Frameworks/`，回退可执行文件同目录与 Homebrew 路径）。
- 初始化 SDL3 前显式设置 `SDL_MAC_BACKGROUND_APP=1`、`SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS=1`、`SDL_JOYSTICK_HIDAPI_STEAM=1` 与 `SDL_JOYSTICK_HIDAPI_STEAM_HOME_LED=0`，避免无窗口子进程抢焦点或触发 Dock 图标弹跳。
- 125 Hz 主循环在主线程调用 `CFRunLoopRunInMode`，保证 `IOHIDManager` 热插拔与设备枚举正常工作。

### CoreGraphics 输入注入差异

- **按住拖拽事件**：左/右/中键按下后移动指针时必须切换为 `kCGEventLeftMouseDragged` / `kCGEventRightMouseDragged` / `kCGEventOtherMouseDragged`，否则选区和拖窗失效。
- **像素级平滑 2D 滚轮**：使用 `CGEventCreateScrollWheelEvent2(..., kCGScrollEventUnitPixel, 2, ...)` 输出连续像素滚动。
- **独立修饰键**：`X` 键默认映射为 `RightAlt`（右 Option，`kVK_RightOption`）。单独按下/松开修饰键必须发送 `kCGEventFlagsChanged` 并维护聚合修饰键位图，而不能仅发普通键按下/抬起。
- **快捷键差异**：`LT + Y` 在 macOS 发送 `Option + Tab`。轮盘内置预设「切换窗口 / 复制 / 粘贴 / 截图」在 macOS 写入时分别映射为 `Cmd+Tab`、`Cmd+C`、`Cmd+V` 与 `Ctrl+Cmd+A`（配置中的 `LeftWindows` 在 Mac 上映射为 Command）。

### Triton HID 写入与 BLE 差异

- `SDL_hid_write` 在 macOS 上返回实际写入字节数（如 `4`），不同于 Windows 补齐后的 `64`，代码按 `written >= report.len()` 判成功。
- macOS 的 `IOHIDDeviceSetReport` 为同步阻塞调用，蓝牙 BLE（`0x1303`）拥堵时可能卡顿，因此所有 `0x82` 触觉帧统一在独立后台线程通过 `HapticPendingSlots` 发送，避免阻塞主循环。

### Steam 目录拆分与探测

- `/Applications/Steam.app` 仅是启动壳，真实内置资源在 `~/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/controller_base/`。Steam 客户端更新后可能重置该目录内的自定义模板，先按[布局指南](steam-coexistence.md)预览，再决定是否重新写入。切勿重签 `Steam.app`。
- 游戏态探测不读易滞后的 `registry.vdf`，而是用 `libproc` 检测 `steam_osx` 并增量追踪 `logs/gameprocess_log.txt`，配合 `kill(pid, 0)` 验活避免假阳性。

## 真机验证

1. 分别通过接收器和蓝牙连接手柄，检查热插拔、移动、拖动、双向滚动和触觉反馈。
2. 按住 LT 切换组合键，再松开 LT，检查修饰键是否释放。试用轮盘，分别测试松开 RT 执行、回中取消和切换麦克风。
3. 启动和退出 Steam，核对当前输入由谁处理。重新构建后，检查辅助功能与输入监控权限是否仍有效。

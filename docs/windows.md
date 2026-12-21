# 在 Windows 上安装 Padhelm

Windows 版支持 x64 系统和 2026 款 Steam Controller。仓库提供源码。如果你已经有 `Padhelm-2.4.3.msi`，可以直接跳到[安装和升级](#安装和升级)。

## 从源码生成安装包

准备 PowerShell 7、Rust 的 MSVC 工具链（含 Clippy）、Visual Studio 的 C++ 生成工具、Windows SDK 和 .NET 8 SDK。首次构建需要联网获取依赖。脚本会下载并校验 SDL3，准备 WiX 5 和 Util 扩展。

在仓库根目录打开 PowerShell，运行下面这一条命令就能完成测试和打包。

```powershell
pwsh -File .\installer\build-msi.ps1
```

成功后打开 `installer\out\`，里面的 `Padhelm-2.4.3.msi` 就是安装包。脚本会重新生成 `publish\`，校验文件清单和 `desk-daemon.exe schema --json` 的版本。打包本身不会安装应用、修改 Steam 布局或注册登录任务。

只改代码、暂时不用 MSI 时，运行 `pwsh -File .\scripts\build.ps1` 即可。它会对 Rust 工作区运行 Clippy、测试和 Release 编译，再构建 x64 版 .NET 解决方案，运行三套 C# 回归测试。打包脚本默认也会执行这一流程。`-SkipTests` 会跳过检查，可能沿用旧的 Rust 程序。

## 安装和升级

1. 检查是否安装了 **.NET 8 桌面运行时 x64** 和 **Windows App Runtime 1.8 x64**。两者都没有打进 MSI。
2. 如果旧版还在运行，右键单击托盘图标，选「退出程序」。关掉设置窗口只会把它藏到托盘。
3. 双击 MSI，确认安装来源和 Windows 的管理员权限提示。安装目录默认是 `C:\Program Files\Steam Controller Desk\`。从旧版「Steam Controller 桌面鼠」升级可以直接运行新 MSI，已有配置会保留。
4. 在开始菜单里找「Padhelm」。先完全退出 Steam，连接手柄，试试[移动指针、滚动和打字](usage.md)。

托盘程序 `DeskMouse.exe` 需要管理员权限，手动启动时会出现 UAC 提示。安装程序会尝试注册登录任务 `\SteamControllerDesk\AutoStart`。注册成功后，登录约 3 秒会以 `--minimized` 启动托盘程序。MSI 会忽略任务注册失败，安装完成后可以用下方命令核对。普通终端里的 `desk-daemon.exe` 沿用当前用户权限。

## 启动后没有反应

在 PowerShell 里检查运行状态和登录任务。

```powershell
$cli = Join-Path $env:ProgramFiles 'Steam Controller Desk\desk-daemon.exe'
& $cli status --json
& $cli autostart status --json
```

- `engineRunning` 为 `false` 时，先从开始菜单启动应用。如果程序很快退出，查看 `%LOCALAPPDATA%\SteamControllerDesk\startup.log`，备用日志在 `%TEMP%\DeskMouse-startup.log`。
- 看见 `YieldedToSteam` 时，先读[开着 Steam 时，谁来控制桌面？](steam-coexistence.md)。
- `enabled` 反映当前终端能否查到任务。若为 `false`，请在管理员终端复核任务是否存在。可以用 `schtasks /Query /TN "\SteamControllerDesk\AutoStart" /XML` 查看任务定义，目标应为 `DeskMouse.exe`。
- 只有个别程序收不到输入时，可用 [inspect-integrity.ps1](../scripts/inspect-integrity.ps1) 检查进程权限。报告问题前请遮盖个人路径、账号和设备标识。

## 能移动鼠标，触控板却没有震动？

先确认设置里已开启触觉反馈。自 2.4.3 起，打开触觉设备或写入失败时，Windows 后台会在 100 毫秒后重试，连续失败时逐步延长间隔，最长 2 秒。恢复后滑动触控板或切换轮盘选项即可感受反馈，之前的震动不会补发。若仍无反馈，请记录是否刚从休眠唤醒、重连手柄或退出游戏，以及两侧是否同时受影响。

## 需要单独装驱动吗？

一般不用。没有虚拟 HID 驱动也可以通过 Windows 的 `SendInput` 操作桌面。若某个输入法只接受硬件键盘事件，再考虑[可选驱动](../native/DeskMouse.VhfHid/README.md)。驱动需要单独签名和安装，会改变系统的设备和信任设置。

用 `status --json` 查看 `inputBackend`。驱动可用时优先使用 `VhfVirtualHid`，不可用时会在所有按键松开后切到 `Win32SendInput`，`fallbackReason` 显示原因。

## 卸载

先从托盘退出，然后在 Windows「设置 → 应用 → 已安装的应用」中卸载「Padhelm」。卸载会移除程序、快捷方式和登录任务，保留 `%LOCALAPPDATA%\SteamControllerDesk\` 下的配置和日志。单独安装的驱动需按驱动说明处理。

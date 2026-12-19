# Windows 可选虚拟 HID 驱动

Padhelm 在没有驱动时通过 `Win32SendInput` 发送键鼠事件。只有遇到输入兼容问题或开发驱动时才需要本目录。驱动使用 UMDF 2.x 和 Windows 自带的 Virtual HID Framework，安装包中没有自带的内核 `.sys` 文件。

以下操作从仓库根目录执行。编译、签名、安装和卸载是独立步骤。安装会改动系统设备和证书信任，请先阅读下方说明。

## 文件清单

| 文件 | 作用 |
|---|---|
| `DeskMouseVhfHid.h` | 公开协议头：设备接口 GUID、4 个 `METHOD_BUFFERED` IOCTL、版本与报告结构体 |
| `DeskMouseVhfHid.c` | UMDF 2.x 驱动实现：复合双 TLC HID 描述符、`VhfCreate`/`VhfStart`/`VhfReadReportSubmit`/`VhfDelete`、防粘键看门狗 |
| `DeskMouseVhfHid.inf` | Root-enumerated 驱动包清单（Hardware ID：`ROOT\DESKMOUSE_VHF_HID`），引用 `WUDFRD.inf` 与收件箱 `vhf` 下层过滤器 |
| `DeskMouseVhfHid.def` | 模块导出定义（导出 `FxDriverEntryUm`） |

## 复合 HID 报告结构

1. **TLC 1（`Report ID = 0x01`）— Boot 兼容键盘**（总长 9 字节）：
   - Byte 0：`0x01`（Report ID）
   - Byte 1：8-bit 修饰键位图（`0x01=LeftControl`、`0x02=LeftShift`、`0x04=LeftAlt`、`0x08=LeftGui`、`0x10=RightControl`、`0x20=RightShift`、`0x40=RightAlt`、`0x80=RightGui`）
   - Byte 2：保留字节（`0x00`）
   - Byte 3..8：6 字节按键数组（`Usage Page 0x07`, `0x00..0xE7`，6KRO）
   - 附带 1 字节 LED 输出报告（Num/Caps/Scroll/Compose/Kana + 3-bit padding），驱动在 `EvtVhfAsyncOperationWriteReport` 中直接以 `STATUS_SUCCESS` 完成。
2. **TLC 2（`Report ID = 0x02`）— 相对鼠标 + 2D 滚轮**（总长 8 字节）：
   - Byte 0：`0x02`（Report ID）
   - Byte 1：5-bit 按键位图（`Left/Right/Middle/X1/X2`）+ 3-bit padding
   - Byte 2..3：相对 X 位移（`int16` 小端，`-32767..32767`）
   - Byte 4..5：相对 Y 位移（`int16` 小端，`-32767..32767`）
   - Byte 6：垂直滚轮（`Usage 0x38`, `int8`, `-127..127`）
   - Byte 7：水平滚轮 / AC Pan（`Usage Page 0x0C, Usage 0x0238`, `int8`, `-127..127`）

## 控制接口与安全边界

- 设备接口 GUID：`{7A4D8B92-3E1F-4C6A-9D52-8B1E4F7C2A10}`
- 访问控制 SDDL：`D:P(A;;GA;;;SY)(A;;GA;;;BA)`（仅 `SYSTEM` 与 `Administrators` 可打开，普通低/中权限进程无法打开或注入按键）
- IOCTL（全部为 `METHOD_BUFFERED`）：
  - `IOCTL_DESKMOUSE_VHF_GET_VERSION`（`0x00226004`）
  - `IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD`（`0x0022A008`）— 校验输入长度 = 9 且 `buf[0] == 0x01`
  - `IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE`（`0x0022A00C`）— 校验输入长度 = 8 且 `buf[0] == 0x02`
  - `IOCTL_DESKMOUSE_VHF_RELEASE_ALL`（`0x0022A010`）— 下发全零键盘报告 + 全零鼠标报告
- **防粘键看门狗**：在 `EvtFileCleanup`、`EvtFileClose` 与 `EvtDeviceD0Exit` 中自动发送全零键盘与全零鼠标报告。即使客户端进程被强杀，也会立即松开全部按住的键。

## 本地编译与签名

环境要求：Visual Studio 2022 BuildTools（MSVC x64）与 Windows 11 SDK `10.0.26100.0`。构建脚本 `scripts\build-vhf-driver.ps1` 会在首次运行时下载并缓存官方 NuGet 包 `Microsoft.Windows.WDK.x64` 到被 `.gitignore` 忽略的 `native\.wdk\`。

```powershell
# 仅编译驱动并校验 INF / 生成 .cat（不改本机证书库、不安装驱动）
pwsh -File .\scripts\build-vhf-driver.ps1

# 编译并用本机代码签名证书（CN=DeskMouse Local VHF Driver）签名。
# 公钥导出到 native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.cer，私钥留在 CurrentUser\My，不自动改 LocalMachine\Root
pwsh -File .\scripts\build-vhf-driver.ps1 -Sign
```

## 查询和管理驱动

先在仓库根目录运行 `pwsh -File .\scripts\build.ps1` 编译管理工具。下方命令共用变量 `$setup`，请在同一管理员 PowerShell 窗口内逐步执行。`status` 只查询状态，`install` 会写入驱动存储，并把指定证书加入本机信任列表。

```powershell
$setup = '.\src\DeskMouse.VhfSetup\bin\x64\Release\net8.0-windows10.0.19041.0\DeskMouse.VhfSetup.exe'

# 只读查询驱动、设备节点与证书状态
& $setup status --json
```

### 安装

确认驱动和证书来源后，在管理员终端中执行。安装会创建设备节点 `ROOT\DESKMOUSE_VHF_HID`。

```powershell
& $setup install --driver-dir .\native\DeskMouse.VhfHid\out\x64 --cert .\native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.cer --json
```

### 验证

探针会发送测试输入，先关闭敏感窗口并将焦点放在空白测试文档上。

```powershell
& $setup verify-probe --json
```

### 卸载

退出托盘程序后执行。卸载会移除设备节点、驱动包和匹配的本地驱动证书。

```powershell
& $setup uninstall --json
```

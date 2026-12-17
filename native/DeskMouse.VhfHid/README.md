# DeskMouse.VhfHid（UMDF 2.x + VHF 复合虚拟 HID 驱动）

本目录包含 `DeskMouse v1.3.0`（Phase B）自研的 Windows 用户态虚拟 HID 驱动源码。该驱动基于 **UMDF 2.x** 与 Windows 收件箱自带的 **Virtual HID Framework (`Vhf.sys` / `VhfUm.dll`)**，**不自带任何 `.sys` 内核文件**，无需开启 `TESTSIGNING`，仅需代码签名证书（或本机自签证书信任到 `LocalMachine\Root` + `LocalMachine\TrustedPublisher`）即可加载。

## 为什么需要它

- 绕过输入法（如豆包 TSF `ITfKeyEventSink`）对 `SendInput` 注入标志 `LLKHF_INJECTED`（`0x10`）的过滤：VHF 上报的键盘报告经 `vhf.sys → hidclass.sys → kbdhid.sys` 进入系统输入栈，低级键盘钩子 `WH_KEYBOARD_LL` 看到的 `flags` 不含 `LLKHF_INJECTED`。
- 穿透 UAC 安全桌面与高权限窗口：虚拟 HID 鼠标与键盘位于内核 HID 栈之下，不依赖进程令牌 UIPI 隔离。

## 文件清单

| 文件 | 作用 |
|---|---|
| `DeskMouseVhfHid.h` | 公开协议头：设备接口 GUID、4 个 `METHOD_BUFFERED` IOCTL、版本与报告结构体 |
| `DeskMouseVhfHid.c` | UMDF 2.x 驱动实现：复合双 TLC HID 描述符、`VhfCreate`/`VhfStart`/`VhfReadReportSubmit`/`VhfDelete`、防粘键看门狗 |
| `DeskMouseVhfHid.inf` | Root-enumerated 驱动包清单（Hardware ID：`ROOT\DESKMOUSE_VHF_HID`），引用 `WUDFRD.inf` 与收件箱 `vhf` 下层过滤器 |
| `DeskMouseVhfHid.def` | 模块导出定义（导出 `FxDriverEntryUm`） |

## 复合 HID 报告结构

1. **TLC 1 (`Report ID = 0x01`) — Boot 兼容键盘**（总长 9 字节）：
   - Byte 0：`0x01`（Report ID）
   - Byte 1：8-bit 修饰键位图（`0x01=LeftControl`、`0x02=LeftShift`、`0x04=LeftAlt`、`0x08=LeftGui`、`0x10=RightControl`、`0x20=RightShift`、`0x40=RightAlt`、`0x80=RightGui`）
   - Byte 2：保留字节（`0x00`）
   - Byte 3..8：6 字节按键数组（`Usage Page 0x07`, `0x00..0xE7`，6KRO）
   - 附带 1 字节 LED 输出报告（Num/Caps/Scroll/Compose/Kana + 3-bit padding），驱动在 `EvtVhfAsyncOperationWriteReport` 中直接以 `STATUS_SUCCESS` 完成。
2. **TLC 2 (`Report ID = 0x02`) — 相对鼠标 + 2D 滚轮**（总长 8 字节）：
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
  - `IOCTL_DESKMOUSE_VHF_GET_VERSION` (`0x00226004`)
  - `IOCTL_DESKMOUSE_VHF_SUBMIT_KEYBOARD` (`0x0022A008`) — 严格校验输入长度 = 9 且 `buf[0] == 0x01`
  - `IOCTL_DESKMOUSE_VHF_SUBMIT_MOUSE` (`0x0022A00C`) — 严格校验输入长度 = 8 且 `buf[0] == 0x02`
  - `IOCTL_DESKMOUSE_VHF_RELEASE_ALL` (`0x0022A010`) — 下发全零键盘报告 + 全零鼠标报告
- **防粘键看门狗**：在 `EvtFileCleanup`、`EvtFileClose` 与 `EvtDeviceD0Exit` 中自动发送全零键盘与全零鼠标报告；即使客户端进程被 `taskkill /F` 强杀，也会立即松开全部按住的键。

## WDK 依赖与本地构建

构建脚本位于仓库根目录的 `scripts\build-vhf-driver.ps1`：

- 自动定位 VS 2022 BuildTools `vcvars64.bat` 与 Windows 11 SDK `10.0.26100.0`；
- 自动下载并缓存官方 NuGet 包 `Microsoft.Windows.WDK.x64`（`10.0.26100.6584`）到 `native\.wdk\`（已被 `.gitignore` 忽略，绝不入库）；
- 编译产出 `native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.dll`，复制 `DeskMouseVhfHid.inf`，运行 `InfVerif.exe` 校验 INF，并调用 `Inf2Cat.exe` 生成 `deskmousevhfhid.cat`；
- 可选 `-Sign` 开关：使用本机代码签名证书（`CN=DeskMouse Local VHF Driver`）签名 `.dll` 与 `.cat` 并导出公钥 `.cer`（不自动修改 `LocalMachine\Root`，私钥绝不入库）。

```powershell
# 仅编译 + 生成 .cat（不改本机证书库、不安装驱动）
pwsh -File .\scripts\build-vhf-driver.ps1

# 编译并签名（将公钥导出到 out\x64\DeskMouseVhfHid.cer，私钥保留在当前用户证书库）
pwsh -File .\scripts\build-vhf-driver.ps1 -Sign
```

## 安装与卸载（由 DeskMouse.VhfSetup.exe 完成，需管理员权限）

```powershell
# 查询当前驱动、设备与证书状态
.\DeskMouse.VhfSetup.exe status --json

# 安装驱动包并创建 ROOT\DESKMOUSE_VHF_HID 设备节点
.\DeskMouse.VhfSetup.exe install --driver-dir .\native\DeskMouse.VhfHid\out\x64 --cert .\native\DeskMouse.VhfHid\out\x64\DeskMouseVhfHid.cer

# 验证 WH_KEYBOARD_LL（断言 VHF LLKHF_INJECTED == 0 vs SendInput == 0x10）与鼠标报告
.\DeskMouse.VhfSetup.exe verify-probe --json

# 完全卸载设备节点、驱动包与本工具自签证书
.\DeskMouse.VhfSetup.exe uninstall
```

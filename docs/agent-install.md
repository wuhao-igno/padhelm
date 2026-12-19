# 让 Agent 在自己的电脑上安装和更新

在要使用 Padhelm 的电脑上启动能读写本地文件、运行终端命令的 Agent，复制 [README 里的安装提示词](../README.md)。如果你用 Windows 给 Steam Deck 部署，请在提示末尾补上「目标是我的 Steam Deck 桌面模式」，并告诉它 SSH 主机别名。

## 下载源码，还是先 Fork？

只打算改键、调灵敏度、定制轮盘，直接克隆即可。设置保存在用户目录，更新源码不需要把配置提交到 GitHub。要长期修改代码，先 Fork 到自己账号，再用自己的仓库地址克隆，保留原仓库为 `upstream`。

```bash
git clone https://github.com/wuhao-igno/padhelm.git
cd padhelm
git status --short --branch
```

已有工作目录时跳过克隆。先核对 `git remote -v`、当前分支和未提交修改。旧的 `steam-controller-desk-mouse` 目录可以继续用。只在确认远端属于原项目后才更新它的 URL，别把用户的 Fork 改成上游。

## Agent 应该怎样执行

先读 [AGENTS.md](../AGENTS.md)，确认是首次安装还是升级。记录当前版本、安装位置、配置路径、登录启动方式与已有签名目录。手柄暂未连接也可以完成构建。机器不匹配时不要替用户选择另一套安装方式。

| 目标 | 先检查 | 构建与安装 | 完成的依据 |
|---|---|---|---|
| [Windows x64](windows.md) | PowerShell 7、Rust MSVC 与 Clippy、C++ 构建工具、Windows SDK、.NET 8 SDK、桌面运行时与 Windows App Runtime 1.8 | 在根目录运行 `pwsh -File .\installer\build-msi.ps1`。测试通过后退出旧托盘程序，安装本轮生成的 `installer\out\Padhelm-*.msi` | 从开始菜单启动 Padhelm，核对安装目录里的版本、`status --json` 和登录任务 |
| [macOS 13+](macos-port-guide.md) | Xcode 命令行工具、Swift 5.9+、Rust、Clippy、SDL3 与原签名身份 | 在 Mac 上运行 `./scripts/build-mac.sh`，确认签名自检通过，再将 `dist/mac/Padhelm.app` 安装到原位置或 `~/Applications/` | 从最终路径启动，确认菜单栏、权限、嵌入的守护进程版本和手柄状态 |
| [Steam Deck 桌面模式](steam-deck.md) | 内置手柄、Plasma 桌面、设备权限。远程部署另需 WSL 和已授权的 SSH 连接 | 按平台指南编译并上传。首次先创建用户服务，已有服务才使用 `-RestartService`。写 Steam 模板需要单独授权 | 用户服务为 `active`，回到桌面时能控制指针，离开桌面后停止输入 |

Windows 安装会请求管理员权限并尝试注册登录任务。Mac 首次签名可能需要用户在系统界面确认信任和授权。遇到这些步骤，说明会改什么，由用户完成系统确认。不要索取密码、修改系统保护设置或擅自安装可选驱动。需要写入 Steam 布局时先预览，只有用户明确同意才执行。

如果构建失败，保留原安装，报告第一条有用的错误与对应步骤。若只有从构建目录启动的 CLI 报 `access_denied`，先检查工作目录和配置目录权限。不要删除正常配置，也不要用提权来掩盖失败。

## Mac 更新时，怎样保留权限？

第一次构建会在仓库的 `.local-signing/` 中保存这台 Mac 的签名证书、私钥、专用钥匙串和口令。该目录由 Git 忽略。**后续更新请复用同一个目录**。不要把签名文件发给 Agent、复制到公开仓库或贴进日志。Agent 只需要核对文件是否存在和签名是否一致。

- 更新源码前用 `git check-ignore .local-signing/identity.env` 核对忽略规则。不要用 `git clean -x` 清理此目录。换目录克隆时，先找到原来的签名目录，用 `DESK_MOUSE_SIGNING_DIR` 指向它的绝对路径。若曾用外部签名身份，继续使用相同的 `DESK_MOUSE_SIGN_IDENTITY`。
- 已有安装却找不到原签名时，先找备份。不要悄悄换一张新证书。若首次构建已使用默认目录，后续不需要额外设置变量。
- 在替换旧应用前，对旧版和新版分别运行 `codesign -d -r -`。核对标识符与签名要求，并用 `codesign --verify --deep --strict` 验证新包。旧版可能叫 `SteamControllerDesk.app`。沿用原安装位置，避免留下两个同时启动的副本。
- 稳定签名能减少重新授权的机会。更新后仍要到「隐私与安全性」复核辅助功能、输入监控，并试一次移鼠和点击。

## 下次直接复制这段更新提示词

```text
请更新这台电脑上的 Padhelm。先找到原工作目录和实际运行的应用，保留本地修改、用户配置、轮盘、Steam 布局与签名。
检查 Git 分支和远端，只做可安全快进的更新。若有分叉，先说明冲突，保留我的提交。
在当前平台重新测试和打包，成功后再替换旧版。Mac 继续使用原签名，换证前先停下告诉我。
启动安装后的应用，报告源码提交、程序版本、安装位置、配置是否保留、测试结果和待实测项。
```

## 怎样验收

在最终安装目录运行 `desk-daemon --version` 和 `status --json`，Windows 使用 `desk-daemon.exe`。`engineRunning`、`runtimeStatus.state` 与 `steamState` 能区分程序未启动、等待手柄和 Steam 已接管。没有接手柄时写明「待实测」。交付时请勿贴完整 JSON、设备 ID、账号、序列号和本机私有路径。

下一步可以[试按几个键](usage.md)、[定制轮盘](radial.md)，或在 Windows 上做一次[完整验收](computer-use-handoff.md)。

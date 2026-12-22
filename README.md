# <img src="docs/padhelm.svg" width="48" alt=""> Padhelm

用 Steam Controller 操作电脑。右手移动鼠标，左手滚动网页，按住 LT+B 可以连删。在 Windows 和 macOS 上按 View 打开软键盘，按住 LT 可以连续输入大写字母。键盘默认贴顶，空格两侧的「贴顶」「贴底」可以调整位置。

## 让 Agent 帮你安装

这里提供源码。把下面这段话复制给能在目标电脑上运行命令的 AI Agent。想自己维护改动，可以先 Fork，把链接换成自己的仓库。

```text
请从 https://github.com/wuhao-igno/padhelm 获取源码，已有工作目录就复用。
先读 AGENTS.md 和 docs/agent-install.md，识别本机系统、手柄和已有安装，保留个人配置与本地签名。
按对应平台的指南检查依赖、运行测试，在本机打包并安装。遇到需要授权的系统操作请说明后再进行。
最后启动并验证，告诉我哪些项目还需要手柄实测。不要改动 Steam 布局或安装额外驱动。
```

[安装、升级与保留 Mac 签名](docs/agent-install.md) · [让 Agent 定制右扳机轮盘](docs/radial.md)

## 按平台查看

| 设备 | 安装与使用 |
| --- | --- |
| Windows x64 · 2026 款 Steam Controller | [从源码生成 MSI、安装和升级](docs/windows.md) |
| macOS · 2026 款 Steam Controller | [构建菜单栏应用、签名和授权](docs/macos-port-guide.md) |
| Steam Deck · 内置手柄 | [在 SteamOS 桌面模式下安装和使用](docs/steam-deck.md) |

- [怎么打字、切换窗口、用轮盘换麦克风？](docs/usage.md)
- [为什么启动 Steam 后手柄的操作变了？](docs/steam-coexistence.md)
- [怎么用命令行查询状态、改键和调整灵敏度？](docs/cli-and-protocol.md)

## 参与开发

[开发约定](AGENTS.md) · [Rust 核心与测试](docs/rust-core-tdd-spec.md) · [键盘移植计划](docs/keyboard-port.md) · [Windows 真机验收](docs/computer-use-handoff.md)

Padhelm 是独立社区项目，与 Valve 无隶属关系。采用 [GPL-3.0-only](LICENSE)，详见[许可与第三方组件](NOTICE.md)。

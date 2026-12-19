# 许可与第三方组件

Copyright (C) 2026 wuhao-igno 及贡献者

Padhelm（本仓库）自有源码按 GNU 通用公共许可证第 3 版（仅此版本，`GPL-3.0-only`）发布。你可以根据 [许可证全文](LICENSE) 的条件使用、修改和再分发本程序。本程序不提供任何担保，包括适销性或适用于特定用途的默示担保。

这是独立社区项目，与 Valve 无隶属关系。Steam、Steam Controller 和 Steam Deck 等名称用于说明设备兼容性，相关商标归各自权利人所有。

## 源码与依赖范围

- Rust 依赖在 [Cargo.lock](core-rs/Cargo.lock) 中锁定，各依赖保留自己的许可证。
- [SDL3](https://github.com/libsdl-org/SDL/blob/main/LICENSE.txt) 采用 zlib 许可。Windows 构建按脚本下载并校验动态库，macOS 使用本机安装的动态库。
- .NET、Windows App SDK、Windows SDK、WDK、WiX 和 Apple 系统框架由各自的 SDK、包管理器或构建脚本提供。它们的许可不因本项目的 GPL 声明而改变。
- 用户的 Steam 配置、签名材料及构建输出不属于仓库发布内容。测试中的账号字段与设备序列号为示例数据。

如另外分发安装包或其他二进制，请核对实际打包清单与第三方许可，随版本提供相应的许可证、版权声明和可获得对应源码的途径。构建时使用的本机签名私钥不应发布。

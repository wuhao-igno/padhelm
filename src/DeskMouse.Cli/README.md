# 旧版 C# 命令行测试

Windows 安装包使用 [Rust 命令行工具](../../docs/cli-and-protocol.md)。这里保留 `DeskMouse.Cli` 和对应的回归测试，用来对照旧版配置、命令参数和 Steam 模板行为。MSI 不包含 `DeskMouse.Cli.exe`。

`DeskMouse.Cli` 是框架依赖的 Windows 控制台项目（`net8.0-windows10.0.19041.0`，清单显式 `asInvoker`）：

- `CliCommandRunner.cs`：参数解析、配置读写、`sync-steam`、`autostart`、`probe` 与 JSON/中文输出。通过构造注入 `TextWriter` 与 `CliDependencies`，供离线测试直接调用。
- `CliDependencies.cs`：可替换的系统依赖抽象（Steam 探测、PID 存活、计划任务、手柄后端工厂、`TimeProvider`、管理员判断等）。
- `ConfigSyncAdapter.cs`：`AppConfig` 到 `SteamSyncProfile` 的 10 槽位适配与告警生成。
- `Program.cs`：初始化无 BOM UTF-8 控制台编码并转发至 `CliCommandRunner`。
- `app.manifest`：显式 `asInvoker`（仅 `autostart on/off` 需要管理员权限）。

## 运行测试

在仓库根目录执行 `pwsh -File .\scripts\build.ps1` 会包含这些测试。只检查旧版 CLI 时，可单独运行下面的命令。

```powershell
# 在仓库根目录执行
dotnet build .\src\DeskMouse.Cli\DeskMouse.Cli.csproj -c Release -warnaserror -p:Platform=x64
dotnet build .\src\DeskMouse.Cli.Tests\DeskMouse.Cli.Tests.csproj -c Release -warnaserror -p:Platform=x64
dotnet .\src\DeskMouse.Cli.Tests\bin\x64\Release\net8.0-windows10.0.19041.0\DeskMouse.Cli.Tests.dll
```



测试用临时目录保存配置，以模拟设备和系统服务代替真实手柄、Steam 和计划任务。可用 `DESKMOUSE_CLI_TEST_TEMP` 指定临时目录。

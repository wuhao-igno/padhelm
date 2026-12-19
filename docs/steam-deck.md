# 在 Steam Deck 的桌面模式下使用 Padhelm

在 Steam Deck 上切到 KDE Plasma 桌面后，用内置手柄控制指针和滚轮。按 View 打开 Steam 软键盘。这里暂时没有自制键盘、轮盘界面或麦克风切换。

用户服务跟随 `plasma-workspace.target`，离开桌面时停止。**仅支持桌面模式**，请勿把服务放进游戏模式。操作使用当前用户权限，需要能访问手柄的 `/dev/hidraw*` 和 `/dev/uinput`。

## 第一次从 Windows 部署

在 Windows 准备好 WSL，发行版内安装 Rust、Clippy 和 GCC。确认 `ssh steamdeck` 可以免密连接到 Deck 的普通用户。下面的脚本默认使用 `Ubuntu-20.04` 和 `steamdeck`，如果名称不同，分别传入 `-WslDistro` 和 `-SshHost`。

### 1. 在 Windows 上传程序

从仓库根目录运行[部署脚本](../scripts/deploy-steamdeck.ps1)。它会在 WSL 中检查、测试和编译，停止 Deck 上的旧服务，替换 `~/.local/bin/desk-daemon`。第一次部署时还没有服务文件，先不要加 `-RestartService`。

```powershell
pwsh -File .\scripts\deploy-steamdeck.ps1
```

### 2. 在 Deck 上准备桌面布局

以下命令都在 Steam Deck 的桌面终端执行。先记下原来的 Steam 桌面布局，方便停用时恢复。预览专用模板，确认目标是 `controller_neptune_desk_mouse_blank.vdf`。

```bash
~/.local/bin/desk-daemon sync-steam --mode blank-deck --dry-run --json
```

确认后写入模板。它保留 View 对应的 `SHOW_KEYBOARD`，其余桌面按键交给 Padhelm。

```bash
~/.local/bin/desk-daemon sync-steam --mode blank-deck --apply --json
```

在 Steam 的「设置 → 控制器 → 桌面布局 → 模板」里选择「Steam Deck 桌面清零 (Padhelm 接管)」并保存。没看到模板时重启桌面版 Steam。切换后到服务启动前，可以用触摸屏操作。

### 3. 创建并启动桌面服务

```bash
~/.local/bin/desk-daemon config set steamCoexistenceMode OffOnlyInGame --json
~/.local/bin/desk-daemon autostart on
systemctl --user start desk-mouse.service
systemctl --user is-active desk-mouse.service
~/.local/bin/desk-daemon status --json
```

`autostart on` 会生成并启用 `~/.config/systemd/user/desk-mouse.service`。上面的状态检查应返回 `active`。回到桌面试试两块触控板，再按 View 打开软键盘。Steam 软键盘、大屏幕或游戏接管时，Padhelm 应释放按键，回到桌面后再恢复。

没有反应时，运行 `journalctl --user -u desk-mouse.service -n 50` 查看日志，检查设备权限和 Steam 布局。反馈前请遮盖账号、路径和设备标识。

## 更新或停用

服务已经创建后，可在 Windows 运行以下命令更新程序并重启服务。加上 `-SyncSteamTemplate` 会同时重写模板。

```powershell
pwsh -File .\scripts\deploy-steamdeck.ps1 -RestartService
```

要停用，在 Deck 上运行 `~/.local/bin/desk-daemon autostart off` 并在 Steam 里恢复原来的桌面布局。停用会移除用户服务，保留程序和 `~/.config/steam-controller-desk/` 下的配置。

## 在 Linux 主机上编译

在 `core-rs/` 目录执行。把生成的 `target/release/desk-daemon` 放到 Deck 的 `~/.local/bin/` 后，从上面的布局设置继续。

```bash
cargo clippy -p desk-core -p desk-steamsync -p desk-platform-linux -p desk-daemon --all-targets -- -D warnings
cargo test -p desk-core -p desk-steamsync -p desk-platform-linux -p desk-daemon
cargo build --release -p desk-daemon
```

# 开着 Steam 时，谁来控制桌面？

默认由 Steam 优先。只关掉 Steam 窗口，进程可能还在托盘里，Padhelm 会继续等待。要试用 Padhelm 自带的键盘，先从 Steam 菜单选择「退出」，等约 6 秒再按 View。

如果希望 Steam 在后台下载游戏时也能用 Padhelm，就让 Steam 在桌面上停用自己的键鼠映射。否则两个程序可能同时处理一次按键，点一下就变成双击。

以下步骤适用于 2026 款 Steam Controller。使用 Steam Deck 内置手柄时，请按 [Steam Deck 桌面模式](steam-deck.md) 设置，保留 View 键打开 Steam 键盘的功能。

## 先看看现在用的是哪套布局

在 Windows 的 PowerShell 里执行下面的命令。后面的示例沿用同一个窗口中的 `$cli`。macOS 用户可用[应用内的命令行工具](macos-port-guide.md)运行相同的子命令。

```powershell
$cli = Join-Path $env:ProgramFiles 'Steam Controller Desk\desk-daemon.exe'
& $cli status --json
& $cli sync-steam --inspect --json
```

`YieldedToSteam` 表示 Padhelm 已松开按键并交给 Steam。记下 `inspection.effectiveLayoutPath` 和 Steam 当前布局名，方便恢复。分享诊断结果前，遮盖账号、用户名、序列号和个人路径。

## 希望 Padhelm 一直管桌面，只在游戏里让给 Steam

1. 先预览空白布局。它需要 Steam 安装目录里的 `controller_base/desktop_neptune.vdf` 作为基础。找不到文件时先核对 Steam 路径，必要时给同步命令加上 `--steam-dir "D:\Steam"`。

   ```powershell
   & $cli sync-steam --mode blank --dry-run --json
   ```

2. 确认 `targetPath` 指向 `controller_base/templates/controller_triton_desk_mouse_blank.vdf`，再写入模板。`--apply` 会创建或更新该模板，不会直接替你切换布局，也不会改动 `413080` 下的云同步文件。

   ```powershell
   & $cli sync-steam --mode blank --apply --json
   ```

3. 在 Steam 的「设置 → 控制器 → 桌面布局 → 模板」里选「Steam Controller 桌面清零 (Padhelm 接管)」，应用并保存。如果找不到新模板，完全退出再打开 Steam。可以先备好鼠标，切换时手柄可能暂时无法操作桌面。
4. 重新运行 `sync-steam --inspect --json`。确认 `inspection.effectiveLayoutIsBlank` 为 `true` 后，在 Padhelm 里选「仅游戏时礼让」，或执行下面的命令保存设置。

   ```powershell
   & $cli config set steamCoexistenceMode OffOnlyInGame --json
   ```

回到桌面，右板应该能移动指针。启动游戏后输入交给 Steam，游戏退出约 400 毫秒后恢复。若仍然双击，检查 `inspection.warnings` 和 `inspection.layouts`。同一手柄可能有单独的序列号布局，实际生效的文件可能与刚才选的不同。

## 希望启动 Steam 就交还手柄

先在 Steam 里恢复原来的桌面布局，再把 Padhelm 设回默认模式。

```powershell
& $cli config set steamCoexistenceMode OffWhileSteam --json
```

如果希望 Steam 接管后也沿用常用按键，可以额外同步 `mapped` 模板。它只转换肩键、ABXY 和十字键四向这十个按键槽位。自制键盘、LT 组合键和 RT 轮盘不会随模板一起转移。

```powershell
& $cli sync-steam --mode mapped --dry-run --json
```

检查 `warnings` 和 `targetPath`。确认要更新 `controller_triton_desk_mouse.vdf` 后，把 `--dry-run` 换成 `--apply`，再去 Steam 的桌面布局中选择「Padhelm 桌面布局」。`verified` 只说明模板文件通过校验，当前用的是哪套布局仍要看 `--inspect`。

## 什么时候用 Manual？

调试时，如果要自己决定何时交还输入，可以把 `steamCoexistenceMode` 设为 `Manual`，通过[控制协议](cli-and-protocol.md)发送 `yield`。这个模式不会随 Steam 自动切换，日常使用建议从前面两种方式中选一种。

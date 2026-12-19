# 把常用动作放进右扳机轮盘

如果经常和朋友联机，试试把正上方留给切麦，右边放复制，左边放粘贴。按住 RT，推右摇杆选方向，保持方向松开 RT 就会执行。想取消时，先把摇杆放回中间再松 RT。

Windows 上打开设置中的「RT 快捷轮盘」，给各方向选动作，点「预览轮盘」查看。轮盘默认关闭，第一次开启空轮盘会在正上方放入「切换麦克风」。macOS 有轮盘界面，切麦和轮盘仍待真机验证。Steam Deck 当前没有轮盘界面和切麦支持。

## 直接交给 Agent

```text
请帮我配置 Padhelm 的 RT 轮盘。先运行 config path、schema --json 和 radial presets --json，读出现有布局。
我想把正上方设为切换麦克风，右边复制，左边粘贴，下方留空。其余方向和按键保持不动。
先在临时配置副本上试改，列出会覆盖的已有动作。经过我确认后备份原配置，再把这几项应用到日常配置。
不要切换系统默认麦克风，也不要动 Steam 布局。最后读回配置，把实际方向和恢复方法告诉我。
```

如果需要指定麦克风，可追加「用 mic list 列出设备名称，让我选哪几支麦克风参与轮换。只在本机使用设备 ID」。`mic select` 保存轮换顺序，`mic cycle` 会立刻改变系统默认输入设备。通话软件要跟随系统默认输入才能听到变化。

## 自己选方向和按键

| 方向 | 上 | 右上 | 右 | 右下 | 下 | 左下 | 左 | 左上 |
|---|---|---|---|---|---|---|---|---|
| 编号 | 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 |

用 `radial presets --json` 查询当前平台的预设。常用的有 `mic`、`copy`、`paste`、`switch`、`screenshot`、`enter`、`escape` 和 `space`。`none` 只清空一个方向，`radial off` 关闭轮盘并保留布局。截图预设发出快捷键，需要截图工具响应。

## 先在配置副本上试

以下命令在 Windows PowerShell 7 中执行。已有配置时复制它，首次使用则在临时目录生成默认配置。添加 `--config` 的这些改键命令只改副本。

```powershell
$cli = Join-Path $env:ProgramFiles 'Steam Controller Desk\desk-daemon.exe'
$live = (& $cli config path --json | ConvertFrom-Json).configPath
$work = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ("padhelm-" + [guid]::NewGuid()))
$test = Join-Path $work.FullName 'config.json'
if (Test-Path -LiteralPath $live) { Copy-Item -LiteralPath $live -Destination $test }
& $cli --config $test radial on --json
& $cli --config $test radial set 0 mic --json
& $cli --config $test radial set 2 copy --json
& $cli --config $test radial set 6 paste --json
& $cli --config $test radial set 4 none --json
(& $cli --config $test config get --json | ConvertFrom-Json).rightTriggerHold.radialMenu.items
```

也可以把下方换成保存文档。Windows 示例会发 Ctrl+S，macOS 的 Command 对应 `LeftWindows`。从 `schema --json` 确认组合键在当前版本可用，最后的「保存」是轮盘显示的文字。

```powershell
& $cli --config $test radial set 4 "KeyCombo: LeftControl+S" "保存" --json
```

## 确认、应用和恢复

1. 对照 `rightTriggerHold.radialMenu.items` 的原值和副本，列出有变化的方向。遇到非零退出码就停下检查，别把失败的结果写回。
2. 用户确认后，在配置目录另存一份带日期的备份，记录位置。重读原文件，若已有其他修改就重新比较。只对确认的命令去掉 `--config $test` 后执行，保留其他配置。
3. 再运行 `config get --json` 读回。试着选中「复制」，先回中取消一次，再保持方向松开 RT 执行一次。
4. 想恢复单个方向，用 `radial set` 写回原动作。要恢复全部，请先退出应用，确认备份之后没有要保留的新修改，再用备份还原配置并重启。不要用 `config reset` 撤销一次改键。

只想微调摇杆手感时，可让 Agent 先检查 `rightTriggerHold.radialMenu` 下的 `innerDeadzone`、`deadzoneHysteresis`、`angularHysteresisDegrees` 和 `rotationOffsetDegrees`。这些嵌套值没有通用的 `config set` 入口。先在副本里一次改一项，用 [CLI](cli-and-protocol.md) 校验读回，确认没有触发坏配置恢复，再决定是否使用。

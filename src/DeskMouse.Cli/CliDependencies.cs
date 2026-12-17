using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Companion;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;

namespace DeskMouse.Cli;

/// <summary>
/// CLI 的可注入运行环境依赖。默认实现读取真实 Windows 状态（进程、Steam 计划任务等）；
/// 离线单测可逐项替换，避免触碰真实的计划任务、Steam 目录和本地配置。
/// </summary>
public sealed class CliDependencies
{
    /// <summary>实时探测 Steam 是否运行 / 是否在游戏中；默认调用 <see cref="SteamWatcher.ProbeDefault"/>。</summary>
    public Func<SteamProbeResult> ProbeSteam { get; set; } = SteamWatcher.ProbeDefault;

    /// <summary>探测本机 VHF 虚拟 HID 驱动接口与控制句柄状态；默认调用 <see cref="VhfHidClient.ProbeDeviceInterface"/>。</summary>
    public Func<VhfInterfaceProbeResult> ProbeVirtualHid { get; set; } = VhfHidClient.ProbeDeviceInterface;

    /// <summary>判断指定 PID 的进程是否存活。默认使用 <see cref="Process.GetProcessById(int)"/>。</summary>
    public Func<int, bool> IsProcessAlive { get; set; } = DefaultIsProcessAlive;

    /// <summary>查询计划任务自启是否已启用。默认 new ScheduledTaskAutoStart(exePath).IsEnabled()。</summary>
    public Func<string, bool> IsAutoStartEnabled { get; set; } =
        exePath => new ScheduledTaskAutoStart(exePath).IsEnabled();

    /// <summary>生成计划任务 XML。默认 new ScheduledTaskAutoStart(exePath).BuildTaskXml()。</summary>
    public Func<string, string> BuildAutoStartXml { get; set; } =
        exePath => new ScheduledTaskAutoStart(exePath).BuildTaskXml();

    /// <summary>启用计划任务自启。默认 new ScheduledTaskAutoStart(exePath).Enable()（需要管理员权限）。</summary>
    public Action<string> EnableAutoStart { get; set; } =
        exePath => new ScheduledTaskAutoStart(exePath).Enable();

    /// <summary>关闭计划任务自启。默认 new ScheduledTaskAutoStart(exePath).Disable()（需要管理员权限）。</summary>
    public Action<string> DisableAutoStart { get; set; } =
        exePath => new ScheduledTaskAutoStart(exePath).Disable();

    /// <summary>创建手柄后端。默认 new Sdl3ControllerBackend()；测试可替换为假后端。</summary>
    public Func<IControllerBackend> CreateControllerBackend { get; set; } = () => new Sdl3ControllerBackend();

    /// <summary>probe 采样使用的时钟；测试可用假时钟立即“走完”采样时长。</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>probe 采样等待委托；默认 Thread.Sleep。</summary>
    public Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;

    /// <summary>当前进程是否具有管理员权限。autostart on/off 之前检查，非管理员给出清晰中文提示并不做任何更改。</summary>
    public bool IsAdministrator { get; set; } = DefaultIsAdministrator();

    /// <summary>未传 --exe 时使用的 DeskMouse.exe 路径：默认与 CLI 同目录。</summary>
    public Func<string> GetDefaultExePath { get; set; } =
        () => Path.Combine(AppContext.BaseDirectory, "DeskMouse.exe");

    /// <summary>查询音频转震动驱动当前运行状态；默认调用 <see cref="AudioHapticsManager.GetStatus"/>。</summary>
    public Func<AudioHapticsConfig, AudioHapticsStatus> GetAudioHapticsStatus { get; set; } =
        config => new AudioHapticsManager().GetStatus(config);

    /// <summary>启动音频转震动驱动；默认调用 <see cref="AudioHapticsManager.Start"/>。</summary>
    public Func<AudioHapticsConfig, AudioHapticsStatus> StartAudioHaptics { get; set; } =
        config => new AudioHapticsManager().Start(config);

    /// <summary>优雅关闭音频转震动驱动；默认调用 <see cref="AudioHapticsManager.Stop"/>。</summary>
    public Func<AudioHapticsConfig, AudioHapticsStatus> StopAudioHaptics { get; set; } =
        config => new AudioHapticsManager().Stop(config);

    /// <summary>默认进程存活检查：只把明确“不存在/已退出”视为不存活；无权限访问的系统进程按存活处理。</summary>
    public static bool DefaultIsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // 进程存在但当前用户无权限读取其状态，不能误判为“已死”。
            return true;
        }
    }

    /// <summary>默认管理员判断；非 Windows 或读取失败时返回 false（宁可提示权限不足，也不越权尝试）。</summary>
    public static bool DefaultIsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

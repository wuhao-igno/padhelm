namespace DeskMouse.Core.Config;

/// <summary>
/// 音频转震动驱动（伴随程序 <c>音频转震动.exe</c>）联动配置。
/// </summary>
public sealed class AudioHapticsConfig
{
    /// <summary>默认的音频转震动驱动可执行文件路径。</summary>
    public const string DefaultExecutablePath = @"C:\User Apps\Apps\steam controller 音频控制驱动\音频转震动.exe";

    /// <summary>音频转震动可执行文件绝对路径（允许为空字符串表示未配置）。</summary>
    public string ExecutablePath { get; set; } = DefaultExecutablePath;

    /// <summary>是否在启动子进程时注入环境变量 SC_LIZARD_RESCUE=0，避免 8 秒兜底 0x81 干扰 Steam Input；默认 true。</summary>
    public bool DisableLizardRescue { get; set; } = true;

    /// <summary>返回一份独立副本。</summary>
    public AudioHapticsConfig Clone()
    {
        return new AudioHapticsConfig
        {
            ExecutablePath = ExecutablePath ?? string.Empty,
            DisableLizardRescue = DisableLizardRescue,
        };
    }
}

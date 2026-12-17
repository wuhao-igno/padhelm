namespace DeskMouse.Core.Runtime;

/// <summary>DeskMouseEngine 的可选参数；默认值适合本机日常使用（约 125Hz 轮询）。</summary>
public sealed class DeskMouseEngineOptions
{
    /// <summary>轮询间隔，默认 8ms（125Hz）。建议范围 5~8ms（125~200Hz）。</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(8);

    /// <summary>是否启用配置文件的防抖热重载（默认启用；单测可关闭）。</summary>
    public bool EnableConfigWatcher { get; init; } = true;

    /// <summary>配置热重载防抖时长，默认 300ms。</summary>
    public TimeSpan ConfigWatcherDebounce { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>是否写入 <c>runtime-status.json</c>（默认启用）。</summary>
    public bool WriteRuntimeStatus { get; init; } = true;

    /// <summary>Stop 等待工作线程退出的默认超时时间。</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>是否在轮询线程调用 timeBeginPeriod(1) 提升 Sleep 精度（默认启用）。</summary>
    public bool UseHighResolutionTimer { get; init; } = true;
}

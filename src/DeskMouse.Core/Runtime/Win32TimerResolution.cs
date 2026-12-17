using System.Runtime.InteropServices;

namespace DeskMouse.Core.Runtime;

/// <summary>
/// 在后台轮询线程上临时把 Windows 定时器精度提升到 1ms，让 125~200Hz 的 Sleep 间隔真正生效。
/// 退出时配对调用 timeEndPeriod，避免影响系统全局定时器精度。
/// </summary>
internal sealed class Win32TimerResolution : IDisposable
{
    private uint _period;
    private bool _active;

    private Win32TimerResolution(uint period)
    {
        _period = period;
        _active = true;
    }

    /// <summary>尝试进入高精度定时器模式；失败返回 null（不影响功能，只是轮询间隔会变粗）。</summary>
    public static Win32TimerResolution? TryBegin(uint periodMs)
    {
        try
        {
            if (Native.timeBeginPeriod(periodMs) == 0)
            {
                return new Win32TimerResolution(periodMs);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // 非典型 Windows 环境，忽略即可。
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        try
        {
            Native.timeEndPeriod(_period);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // 退出阶段忽略。
        }
    }

    private static class Native
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        internal static extern uint timeBeginPeriod(uint periodMs);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        internal static extern uint timeEndPeriod(uint periodMs);
    }
}

using System.Buffers.Binary;
using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>
/// 2026 款 Steam Controller（Triton）双触控板 LRA 的原生 HID 触觉反馈。
///
/// <para>背景：SDL3 打开手柄后会发送 <c>SETTING_LIZARD_MODE=0</c> 关闭固件蜥蜴模式，固件随之停止
/// 自动的触控板滑行震动；而 SDL 3.4.22 的 <c>SDL_RumbleGamepad</c> 只驱动握把大马达（0x80），
/// 不驱动左右触控板下的独立 LRA。因此这里直接向 SDL 当前打开的同一个手柄 HID 接口写
/// Triton 输出报告。</para>
///
/// <para>已核实的协议（SDL main 的 <c>steam/controller_structs.h</c>、<c>SDL_hidapi_steam_triton.c</c>，
/// 以及 iczero/steam-controller-stuff 的 Wireshark 解析器与 ddeverill/SteamlessController 的真机实测）：</para>
/// <list type="bullet">
/// <item><b>0x82 HAPTIC_COMMAND，共 4 字节</b>：
/// <c>[0]=0x82</c>、<c>[1]=side</c>、<c>[2]=command</c>、<c>[3]=gain_db（有符号 int8，-23..24）</c>。
/// 其中 0x82 的 side：<c>0=左触控板</c>、<c>1=右触控板</c>、<c>2=双触控板</c>；
/// command：<c>0=停止全部</c>、<c>1=CLICK/TICK（轻）</c>、<c>2=CLICK_STRONG（重）</c>。</item>
/// <item><b>0x81 HAPTIC_PULSE，共 8 字节</b>：
/// <c>[0]=0x81</c>、<c>[1]=side</c>、<c>[2..3]=on_us（u16 LE）</c>、<c>[4..5]=off_us（u16 LE）</c>、
/// <c>[6..7]=repeat_count（u16 LE）</c>。
/// 注意 0x81 的 side 编码与 0x82 <b>不一致</b>：<c>0=右触控板</c>、<c>1=左触控板</c>、<c>2=双触控板</c>
/// （iczero 解析器 / sc2-research HAPTICS.md）。为避免踩到这个反转陷阱，本实现只发送 0x82。</item>
/// </list>
///
/// <para>路径：用 <c>SDL_GetGamepadPath</c> 取 SDL 正在使用的那个句柄接口的精确 HID 路径
/// （Puck 28DE:1304 有 MI_02..MI_05 四个槽位，外加 usage 0x0002 的底座接口；只打开 SDL 已经打开的
/// 那一条 usage 0xFF00 / usage 0x0001 的路径，绝不盲写空槽），再用 <c>SDL_hid_open_path</c>
/// 以共享方式打开、<c>SDL_hid_write</c> 写 4 字节报告。实测 Windows 的 SDL_hid_write 返回 64
/// （HIDAPI 把短报告补齐到输出报告长度），所以成功判定是“返回值 ≥ 报告长度”。
/// 写文件的所有操作都在独立后台线程，主轮询线程只做入队，绝不会被慢设备阻塞。</para>
///
/// <para>生命周期：<see cref="Attach"/> 在 Sdl3ControllerBackend 成功打开手柄后调用；
/// <see cref="Detach"/> 在断开、暂停、礼让 Steam、退出时同步（有限等待）关闭 HID 句柄。</para>
/// </summary>
public sealed class TritonHidHapticFeedback : IHapticFeedback, IDisposable
{
    /// <summary>0x82 触觉命令输出报告 ID（ID_OUT_REPORT_HAPTIC_COMMAND）。</summary>
    public const byte HapticCommandReportId = 0x82;

    /// <summary>0x81 触觉脉冲输出报告 ID（ID_OUT_REPORT_HAPTIC_PULSE；本实现不发送，仅用于报文说明与打包辅助）。</summary>
    public const byte HapticPulseReportId = 0x81;

    /// <summary>0x82 报告长度（含 report id 字节）。</summary>
    public const int HapticCommandReportLength = 4;

    /// <summary>0x81 报告长度（含 report id 字节）。</summary>
    public const int HapticPulseReportLength = 8;

    /// <summary>0x82 command：停止全部效果。</summary>
    public const byte CommandStopAllEffects = 0x00;

    /// <summary>0x82 command：单击 / 轻 tick（解析器里叫 CLICK，SteamlessController 用作 TICK）。</summary>
    public const byte CommandClick = 0x01;

    /// <summary>0x82 command：更重的点击（CLICK_STRONG）。</summary>
    public const byte CommandClickStrong = 0x02;

    /// <summary>0x82 的 side：左触控板。</summary>
    public const byte CommandSideLeftTrackpad = 0x00;

    /// <summary>0x82 的 side：右触控板。</summary>
    public const byte CommandSideRightTrackpad = 0x01;

    /// <summary>0x82 的 side：双触控板。</summary>
    public const byte CommandSideBothTrackpads = 0x02;

    /// <summary>0x81 的 side：右触控板（与 0x82 相反！）。</summary>
    public const byte PulseSideRightTrackpad = 0x00;

    /// <summary>0x81 的 side：左触控板（与 0x82 相反！）。</summary>
    public const byte PulseSideLeftTrackpad = 0x01;

    /// <summary>0x81 的 side：双触控板。</summary>
    public const byte PulseSideBothTrackpads = 0x02;

    /// <summary>Detach 等待工作线程关闭句柄的最长时间；HID 写入卡死时也不会无限阻塞主轮询线程。</summary>
    private const int DetachWaitMs = 250;

    /// <summary>Dispose 等待工作线程退出的最长时间。</summary>
    private const int DisposeWaitMs = 1000;

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _worker;
    private bool _disposed;

    // 以下字段受 _gate 保护（主线程写请求，工作线程消费）。
    private string? _desiredPath;
    private readonly HapticPendingSlots _pending = new();
    private bool _retryRequested;
    private long _requestVersion;
    private long _completedVersion;
    private bool _open;

    // 以下字段只由工作线程访问。
    private IntPtr _device;
    private string? _openPath;
    private string? _failedPath;

    private long _writeCount;
    private long _writeFailureCount;

    /// <summary>工作线程是否已成功打开 HID 句柄（诊断/离线断言用；真实打开由后台线程完成）。</summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _open;
            }
        }
    }

    /// <summary>成功写入 0x82 报告的次数（诊断用）。</summary>
    public long WriteCount => Interlocked.Read(ref _writeCount);

    /// <summary>写入失败（随后静默降级关闭句柄）的次数（诊断用）。</summary>
    public long WriteFailureCount => Interlocked.Read(ref _writeFailureCount);

    /// <summary>
    /// 计算强度对应的 gain_db（有符号 int8）：Low = -6 dB、Medium = -3 dB、High = 0 dB。
    /// 固件允许范围是 -23..24 dB；默认用适中的 -3 dB。
    /// </summary>
    public static sbyte GetGainDb(TrackpadHapticStrength strength)
    {
        switch (strength)
        {
            case TrackpadHapticStrength.Low:
                return -6;
            case TrackpadHapticStrength.High:
                return 0;
            default:
                return -3;
        }
    }

    /// <summary>把逻辑左右侧换算成 0x82 HAPTIC_COMMAND 的 side 字节（0=左，1=右）。</summary>
    public static byte GetCommandSide(TrackpadSide side)
    {
        return side == TrackpadSide.Left ? CommandSideLeftTrackpad : CommandSideRightTrackpad;
    }

    /// <summary>
    /// 打包 0x82 触觉命令报告：[0x82, side, 0x01(CLICK/TICK), gain_db]。
    /// 左右两侧都用轻量的 command=1（更重的 command=2 由带 command 参数的重载显式指定）。
    /// </summary>
    public static byte[] BuildTrackpadCommandReport(TrackpadSide side, TrackpadHapticStrength strength)
    {
        return BuildTrackpadCommandReport(GetCommandSide(side), CommandClick, GetGainDb(strength));
    }

    /// <summary>打包一次按压确认报告：command = 0x02（CLICK_STRONG）。</summary>
    public static byte[] BuildTrackpadClickReport(TrackpadSide side, TrackpadHapticStrength strength)
    {
        return BuildTrackpadCommandReport(GetCommandSide(side), CommandClickStrong, GetGainDb(strength));
    }

    /// <summary>打包一次轮盘换格报告：双触控板（side=2）轻 tick。</summary>
    public static byte[] BuildRadialSelectionReport(TrackpadHapticStrength strength)
    {
        return BuildTrackpadCommandReport(CommandSideBothTrackpads, CommandClick, GetGainDb(strength));
    }

    /// <summary>把一条待发送请求转换成 0x82 触觉命令报告。</summary>
    public static byte[] BuildReport(TrackpadHapticPulse pulse)
    {
        return pulse.Kind switch
        {
            TrackpadHapticPulseKind.ClickStrong => BuildTrackpadClickReport(pulse.Side, pulse.Strength),
            TrackpadHapticPulseKind.RadialSelection => BuildRadialSelectionReport(pulse.Strength),
            _ => BuildTrackpadCommandReport(pulse.Side, pulse.Strength),
        };
    }

    /// <summary>按原始字段打包 0x82 触觉命令报告（4 字节，gain_db 按补码写入）。</summary>
    public static byte[] BuildTrackpadCommandReport(byte side, byte command, sbyte gainDb)
    {
        return new byte[]
        {
            HapticCommandReportId,
            side,
            command,
            unchecked((byte)gainDb),
        };
    }

    /// <summary>
    /// 打包 0x81 触觉脉冲报告（8 字节）：[0x81, side, on_us LE16, off_us LE16, repeat_count LE16]。
    /// 注意 <paramref name="pulseSide"/> 使用 0x81 自己的编码（0=右，1=左，2=双），不要传
    /// <see cref="GetCommandSide"/> 的结果。当前映射逻辑只发送 0x82，此方法仅作为协议与字节序的离线断言入口。
    /// </summary>
    public static byte[] BuildTrackpadPulseReport(byte pulseSide, ushort onUs, ushort offUs, ushort repeatCount)
    {
        var report = new byte[HapticPulseReportLength];
        report[0] = HapticPulseReportId;
        report[1] = pulseSide;
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(2, 2), onUs);
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(4, 2), offUs);
        BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(6, 2), repeatCount);
        return report;
    }

    /// <summary>
    /// 告诉触觉线程：SDL 当前打开的手柄 HID 接口路径变了（或首次可用）。
    /// 传 null / 空白等价于 <see cref="Detach"/>。本方法只记录请求并唤醒后台线程，立即返回。
    /// </summary>
    public void Attach(string? gamepadPath)
    {
        if (string.IsNullOrWhiteSpace(gamepadPath))
        {
            Detach();
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _desiredPath = gamepadPath;
            _pending.Clear(); // 旧手柄排队中的脉冲作废
            _retryRequested = true; // 新的 Attach 总是重新尝试打开（清除上次失败标记）
            _requestVersion++;
            EnsureWorkerLocked();
            _wake.Set();
        }
    }

    /// <summary>
    /// 关闭当前手柄的 HID 句柄（断开 / 暂停 / 礼让 Steam / 退出时调用）。
    /// 会有限等待（最多 250ms）后台线程真正 close 后再返回；即使 HID 写入卡死也不会无限阻塞调用线程，
    /// 等写入返回后工作线程仍会自行关闭句柄。
    /// </summary>
    public void Detach()
    {
        Thread? worker;
        long version;
        lock (_gate)
        {
            if (_disposed || (_desiredPath is null && !_open && _worker is null))
            {
                return;
            }

            _desiredPath = null;
            _pending.Clear();
            _retryRequested = false;
            _requestVersion++;
            version = _requestVersion;
            worker = _worker;
            _wake.Set();
        }

        if (worker is null || ReferenceEquals(worker, Thread.CurrentThread))
        {
            return;
        }

        var deadline = Environment.TickCount64 + DetachWaitMs;
        lock (_gate)
        {
            while (_completedVersion < version && _worker is not null)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    break;
                }

                Monitor.Wait(_gate, (int)Math.Min(remaining, 50));
            }
        }
    }

    /// <inheritdoc />
    public void PulseTrackpadTick(TrackpadSide side, TrackpadHapticStrength strength)
    {
        Enqueue(TrackpadHapticPulse.Tick(side, strength));
    }

    /// <inheritdoc />
    public void PulseTrackpadClick(TrackpadSide side, TrackpadHapticStrength strength)
    {
        Enqueue(TrackpadHapticPulse.ClickStrong(side, strength));
    }

    /// <inheritdoc />
    public void PulseRadialSelectionChanged(TrackpadHapticStrength strength)
    {
        Enqueue(TrackpadHapticPulse.RadialSelection(strength));
    }

    private void Enqueue(TrackpadHapticPulse pulse)
    {
        lock (_gate)
        {
            if (_disposed || string.IsNullOrEmpty(_desiredPath))
            {
                return;
            }

            // 分种类槽位：CLICK_STRONG 优先级最高，不会被紧随其后的普通 tick 覆盖；
            // 同种类只保留最新一次，写入慢时不会积压成一串“crunchy burst”。
            _pending.Enqueue(pulse);
            _wake.Set();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _desiredPath = null;
            _pending.Clear();
            _requestVersion++;
            worker = _worker;
            try
            {
                _wake.Set();
            }
            catch (ObjectDisposedException)
            {
                // 已经释放过同步对象时忽略。
            }
        }

        if (worker is null)
        {
            _wake.Dispose();
            return;
        }

        if (!ReferenceEquals(worker, Thread.CurrentThread))
        {
            // 写入卡死时不无限等待；后台线程是 IsBackground，进程退出不会因此挂住。
            if (!worker.Join(DisposeWaitMs))
            {
                return;
            }
        }

        _wake.Dispose();
    }

    private void EnsureWorkerLocked()
    {
        if (_worker is not null)
        {
            return;
        }

        var thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "DeskMouse Triton 触觉写入",
        };
        _worker = thread;
        thread.Start();
    }

    /// <summary>唯一会触碰 SDL_hid_* 的线程：按请求同步“期望路径 → 已打开句柄”，然后逐条写队列里最新的脉冲。</summary>
    private void WorkerLoop()
    {
        try
        {
            while (true)
            {
                string? desiredPath;
                long version;
                bool retry;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        break;
                    }

                    desiredPath = _desiredPath;
                    version = _requestVersion;
                    retry = _retryRequested;
                    _retryRequested = false;
                }

                if (retry)
                {
                    _failedPath = null;
                }

                if (!string.Equals(desiredPath, _openPath, StringComparison.Ordinal))
                {
                    CloseDeviceWorker();
                    if (desiredPath is not null &&
                        !string.Equals(desiredPath, _failedPath, StringComparison.Ordinal))
                    {
                        var device = TryOpenDevice(desiredPath);
                        if (device != IntPtr.Zero)
                        {
                            _device = device;
                            _openPath = desiredPath;
                            lock (_gate)
                            {
                                _open = true;
                            }
                        }
                        else
                        {
                            // 打不开就记住这个路径，等下一次 Attach 再试；不会在轮询线程里忙等重试。
                            _failedPath = desiredPath;
                        }
                    }
                }

                lock (_gate)
                {
                    if (_completedVersion < version)
                    {
                        _completedVersion = version;
                        Monitor.PulseAll(_gate);
                    }
                }

                var hasPulse = false;
                TrackpadHapticPulse pulse = default;
                lock (_gate)
                {
                    if (_pending.TryDequeue(out var next))
                    {
                        hasPulse = true;
                        pulse = next;
                    }
                }

                if (!hasPulse)
                {
                    _wake.WaitOne();
                    continue;
                }

                if (_device != IntPtr.Zero &&
                    _openPath is not null &&
                    string.Equals(_openPath, desiredPath, StringComparison.Ordinal))
                {
                    var report = BuildReport(pulse);
                    var written = TryWriteDevice(_device, report);
                    if (written >= report.Length)
                    {
                        Interlocked.Increment(ref _writeCount);
                    }
                    else
                    {
                        // 写失败静默降级：关闭句柄并标记该路径失败；等手柄重新打开（Attach）再尝试。
                        Interlocked.Increment(ref _writeFailureCount);
                        _failedPath = _openPath;
                        CloseDeviceWorker();
                    }
                }
            }
        }
        catch (Exception)
        {
            // 触觉是锦上添花的能力：后台线程任何异常都静默降级，绝不能拖垮整个进程。
        }
        finally
        {
            try
            {
                CloseDeviceWorker();
            }
            catch (Exception)
            {
                // 退出阶段尽力而为。
            }

            lock (_gate)
            {
                _completedVersion = _requestVersion;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private static IntPtr TryOpenDevice(string path)
    {
        try
        {
            return Sdl3Native.SDL_hid_open_path(path);
        }
        catch (Exception)
        {
            // SDL3.dll 缺失/不导出（离线环境）等情况一律视为打不开，静默降级。
            return IntPtr.Zero;
        }
    }

    private static int TryWriteDevice(IntPtr device, byte[] report)
    {
        try
        {
            return Sdl3Native.SDL_hid_write(device, report, (nuint)report.Length);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>只能由工作线程调用：关闭当前 HID 句柄并更新共享的打开状态。</summary>
    private void CloseDeviceWorker()
    {
        if (_device != IntPtr.Zero)
        {
            try
            {
                Sdl3Native.SDL_hid_close(_device);
            }
            catch (Exception)
            {
                // 关闭失败也把句柄视为已释放，避免后续继续写入一个坏句柄。
            }

            _device = IntPtr.Zero;
        }

        _openPath = null;
        lock (_gate)
        {
            _open = false;
        }
    }
}

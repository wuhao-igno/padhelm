namespace DeskMouse.Core.Input.Vhf;

/// <summary>
/// VHF 虚拟 HID 驱动传输抽象：真实实现是 <see cref="VhfHidClient"/>，
/// 离线单测使用 Fake 传输验证连接、故障降级、热恢复与防半截粘键。
/// </summary>
public interface IVhfHidTransport : IDisposable
{
    /// <summary>当前是否已打开驱动控制句柄并完成版本握手。</summary>
    bool IsConnected { get; }

    /// <summary>最近一次成功握手取得的驱动版本信息；未连接时为 null。</summary>
    VhfVersionInfo? DriverVersion { get; }

    /// <summary>最近一次探测或传输失败的中文原因；成功时为 null。</summary>
    string? LastError { get; }

    /// <summary>传输出现断链或 IOCTL 错误时触发，参数为中文原因。</summary>
    event Action<string>? Faulted;

    /// <summary>
    /// 确保已连接到驱动控制接口；若尚未连接则尝试 SetupAPI 枚举、打开句柄并执行版本握手。
    /// 成功返回 true，失败将原因写入 <see cref="LastError"/> 并返回 false（绝不抛异常）。
    /// </summary>
    bool TryEnsureConnected();

    /// <summary>下发 9 字节键盘输入报告（Report ID = 0x01）。</summary>
    bool SubmitKeyboardReport(ReadOnlySpan<byte> report);

    /// <summary>下发 8 字节相对鼠标 + 2D 滚轮输入报告（Report ID = 0x02）。</summary>
    bool SubmitMouseReport(ReadOnlySpan<byte> report);

    /// <summary>请求驱动释放全部虚拟按键与鼠键（IOCTL_DESKMOUSE_VHF_RELEASE_ALL）。</summary>
    bool ReleaseAll();

    /// <summary>主动断开并关闭当前驱动控制句柄（若存在）。</summary>
    void Disconnect();
}

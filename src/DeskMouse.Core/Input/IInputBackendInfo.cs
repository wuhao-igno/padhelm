namespace DeskMouse.Core.Input;

/// <summary>
/// 输入注入后端种类。v1.3.0 起优先使用 <see cref="VhfVirtualHid"/>（UMDF2 + VHF 驱动），
/// 驱动未安装或故障时自动无缝降级到 <see cref="Win32SendInput"/>。
/// </summary>
public enum InputBackendKind
{
    /// <summary>Win32 SendInput 后端（未安装 VHF 驱动或发生故障时的降级通道）。</summary>
    Win32SendInput = 0,

    /// <summary>基于 VHF（Virtual HID Framework）的复合虚拟 HID 驱动后端（绕过 LLKHF_INJECTED 与 UIPI）。</summary>
    VhfVirtualHid = 1,
}

/// <summary>
/// 输入后端的自描述信息。真实的注入器实现本接口；<see cref="Runtime/RuntimeStatus"/> 的
/// 诊断字段从该接口读取，方便 CLI / WinUI 一眼看出当前后端与 VHF 就绪/降级状态。
/// </summary>
public interface IInputBackendInfo
{
    /// <summary>后端种类。</summary>
    InputBackendKind BackendKind { get; }

    /// <summary>面向用户的后端名称。</summary>
    string BackendName { get; }

    /// <summary>一句话中文说明（是否虚拟 HID、是否处于降级等）。</summary>
    string BackendDescription { get; }

    /// <summary>VHF 虚拟 HID 驱动当前是否连接并就绪。</summary>
    bool VirtualHidReady => false;

    /// <summary>VHF 虚拟 HID 驱动版本号（例如 1.3.0）；未就绪时为 null。</summary>
    string? VirtualHidVersion => null;

    /// <summary>当处于 Win32 SendInput 降级模式时的中文原因；正常使用 VHF 时为 null。</summary>
    string? FallbackReason => null;
}

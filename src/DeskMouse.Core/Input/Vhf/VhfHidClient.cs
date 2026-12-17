using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeskMouse.Core.Input.Vhf;

/// <summary>SetupAPI 枚举与控制接口探测结果。</summary>
public readonly record struct VhfInterfaceProbeResult(
    bool InterfacePresent,
    string? DevicePath,
    bool CanOpenControl,
    bool AccessDenied,
    VhfVersionInfo? Version,
    string? ErrorMessage);

/// <summary>
/// 基于 Win32 SetupAPI + <c>CreateFileW</c> + <c>DeviceIoControl</c> 的 VHF 虚拟 HID 驱动客户端。
/// <para>负责发现 <see cref="VhfProtocol.DeviceInterfaceGuid"/> 设备接口、握手版本并下发键盘/鼠标报告；
/// 遇到句柄断链或 I/O 错误时立即安全关闭句柄、记录 <see cref="LastError"/> 并触发 <see cref="Faulted"/>。</para>
/// </summary>
public sealed class VhfHidClient : IVhfHidTransport
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorNoMoreItems = 259;

    private readonly object _gate = new();
    private SafeFileHandle? _handle;
    private VhfVersionInfo? _version;
    private string? _lastError;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _handle is { IsInvalid: false, IsClosed: false };
            }
        }
    }

    /// <inheritdoc />
    public VhfVersionInfo? DriverVersion
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <inheritdoc />
    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    /// <inheritdoc />
    public event Action<string>? Faulted;

    /// <inheritdoc />
    public bool TryEnsureConnected()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                _lastError = "VhfHidClient 已释放。";
                return false;
            }

            if (_handle is { IsInvalid: false, IsClosed: false })
            {
                return true;
            }

            CloseHandleLocked();

            var (paths, enumError) = EnumerateDevicePaths();
            if (enumError is not null)
            {
                _lastError = enumError;
                return false;
            }

            if (paths.Count == 0)
            {
                _lastError = "未检测到 DeskMouse VHF 虚拟 HID 驱动设备接口。";
                return false;
            }

            string? lastOpenError = null;
            foreach (var path in paths)
            {
                var handle = Native.CreateFileW(
                    path,
                    GenericRead | GenericWrite,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    FileAttributeNormal,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    var win32Error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    lastOpenError = win32Error == ErrorAccessDenied
                        ? "没有权限打开 DeskMouse VHF 控制接口（仅限管理员或 SYSTEM）。"
                        : $"打开 DeskMouse VHF 设备接口失败：{new Win32Exception(win32Error).Message}（错误码 {win32Error}）。";
                    continue;
                }

                if (!TryQueryVersion(handle, out var version, out var handshakeError))
                {
                    handle.Dispose();
                    lastOpenError = handshakeError;
                    continue;
                }

                if (version.ProtocolVersion != VhfProtocol.ProtocolVersion)
                {
                    handle.Dispose();
                    lastOpenError =
                        $"DeskMouse VHF 驱动协议版本不匹配（期望 {VhfProtocol.ProtocolVersion}，实际 {version.ProtocolVersion}）。";
                    continue;
                }

                _handle = handle;
                _version = version;
                _lastError = null;
                return true;
            }

            _lastError = lastOpenError ?? "无法连接 DeskMouse VHF 虚拟 HID 驱动。";
            return false;
        }
    }

    /// <inheritdoc />
    public bool SubmitKeyboardReport(ReadOnlySpan<byte> report)
    {
        if (report.Length != VhfProtocol.KeyboardReportSize || report[0] != VhfProtocol.ReportIdKeyboard)
        {
            return false;
        }

        return SendInputIoctl(VhfProtocol.IoctlSubmitKeyboard, report, "下发 VHF 键盘报告失败");
    }

    /// <inheritdoc />
    public bool SubmitMouseReport(ReadOnlySpan<byte> report)
    {
        if (report.Length != VhfProtocol.MouseReportSize || report[0] != VhfProtocol.ReportIdMouse)
        {
            return false;
        }

        return SendInputIoctl(VhfProtocol.IoctlSubmitMouse, report, "下发 VHF 鼠标报告失败");
    }

    /// <inheritdoc />
    public bool ReleaseAll()
    {
        return SendInputIoctl(VhfProtocol.IoctlReleaseAll, ReadOnlySpan<byte>.Empty, "下发 VHF 全部释放指令失败");
    }

    /// <inheritdoc />
    public void Disconnect()
    {
        lock (_gate)
        {
            CloseHandleLocked();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_handle is { IsInvalid: false, IsClosed: false })
            {
                try
                {
                    SendIoctlCore(_handle, VhfProtocol.IoctlReleaseAll, ReadOnlySpan<byte>.Empty, out _);
                }
                catch
                {
                    // 退出阶段尽力释放。
                }
            }

            CloseHandleLocked();
            _disposed = true;
        }
    }

    /// <summary>
    /// 只读探测当前系统上是否存在 VHF 驱动接口，并尝试打开校验版本（用于 status / setup 诊断）。
    /// </summary>
    public static VhfInterfaceProbeResult ProbeDeviceInterface()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new VhfInterfaceProbeResult(false, null, false, false, null, "仅支持 Windows。");
        }

        var (paths, enumError) = EnumerateDevicePaths();
        if (enumError is not null)
        {
            return new VhfInterfaceProbeResult(false, null, false, false, null, enumError);
        }

        if (paths.Count == 0)
        {
            return new VhfInterfaceProbeResult(false, null, false, false, null, "未检测到 DeskMouse VHF 设备接口。");
        }

        var firstPath = paths[0];
        using var handle = Native.CreateFileW(
            firstPath,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            var denied = err == ErrorAccessDenied;
            var msg = denied
                ? "检测到 VHF 驱动设备接口，但当前进程无管理员/SYSTEM 权限打开控制句柄。"
                : $"检测到 VHF 驱动设备接口，但打开失败：{new Win32Exception(err).Message}（错误码 {err}）。";
            return new VhfInterfaceProbeResult(true, firstPath, false, denied, null, msg);
        }

        if (!TryQueryVersion(handle, out var version, out var handshakeError))
        {
            return new VhfInterfaceProbeResult(true, firstPath, false, false, null, handshakeError);
        }

        return new VhfInterfaceProbeResult(true, firstPath, true, false, version, null);
    }

    private bool SendInputIoctl(uint ioctlCode, ReadOnlySpan<byte> input, string failurePrefix)
    {
        string? faultReason = null;
        lock (_gate)
        {
            if (_disposed || _handle is null || _handle.IsInvalid || _handle.IsClosed)
            {
                _lastError = failurePrefix + "：驱动控制句柄未打开。";
                return false;
            }

            if (SendIoctlCore(_handle, ioctlCode, input, out var win32Error))
            {
                return true;
            }

            faultReason = $"{failurePrefix}：{new Win32Exception(win32Error).Message}（错误码 {win32Error}）。";
            _lastError = faultReason;
            CloseHandleLocked();
        }

        if (faultReason is not null)
        {
            Faulted?.Invoke(faultReason);
        }

        return false;
    }

    private void CloseHandleLocked()
    {
        if (_handle is not null)
        {
            try
            {
                _handle.Dispose();
            }
            catch
            {
                // 忽略关闭异常。
            }

            _handle = null;
        }

        _version = null;
    }

    private static unsafe bool TryQueryVersion(
        SafeFileHandle handle,
        out VhfVersionInfo version,
        out string? errorMessage)
    {
        version = default;
        var outBuffer = stackalloc byte[VhfProtocol.VersionInfoSize];
        uint bytesReturned = 0;

        var ok = Native.DeviceIoControl(
            handle,
            VhfProtocol.IoctlGetVersion,
            null,
            0,
            outBuffer,
            (uint)VhfProtocol.VersionInfoSize,
            out bytesReturned,
            IntPtr.Zero);

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            errorMessage = $"VHF 版本握手失败：{new Win32Exception(err).Message}（错误码 {err}）。";
            return false;
        }

        var span = new ReadOnlySpan<byte>(outBuffer, (int)Math.Min(bytesReturned, (uint)VhfProtocol.VersionInfoSize));
        if (!VhfVersionInfo.TryParse(span, out version))
        {
            errorMessage = $"VHF 版本握手返回字节无效（返回 {bytesReturned} 字节）。";
            return false;
        }

        errorMessage = null;
        return true;
    }

    private static unsafe bool SendIoctlCore(
        SafeFileHandle handle,
        uint ioctlCode,
        ReadOnlySpan<byte> input,
        out int win32Error)
    {
        fixed (byte* inPtr = input)
        {
            uint bytesReturned = 0;
            var ok = Native.DeviceIoControl(
                handle,
                ioctlCode,
                input.IsEmpty ? null : inPtr,
                (uint)input.Length,
                null,
                0,
                out bytesReturned,
                IntPtr.Zero);

            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
    }

    private static (List<string> Paths, string? Error) EnumerateDevicePaths()
    {
        var paths = new List<string>();
        var interfaceGuid = VhfProtocol.DeviceInterfaceGuid;

        var devInfo = Native.SetupDiGetClassDevsW(
            ref interfaceGuid,
            IntPtr.Zero,
            IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);

        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            var err = Marshal.GetLastWin32Error();
            return (paths, $"SetupDiGetClassDevsW 失败：{new Win32Exception(err).Message}（错误码 {err}）。");
        }

        try
        {
            var interfaceData = new SpDeviceInterfaceData
            {
                CbSize = Marshal.SizeOf<SpDeviceInterfaceData>(),
            };

            for (uint index = 0; ; index++)
            {
                if (!Native.SetupDiEnumDeviceInterfaces(
                        devInfo,
                        IntPtr.Zero,
                        ref interfaceGuid,
                        index,
                        ref interfaceData))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == ErrorNoMoreItems)
                    {
                        break;
                    }

                    return (paths, $"SetupDiEnumDeviceInterfaces 失败：{new Win32Exception(err).Message}（错误码 {err}）。");
                }

                uint requiredBytes = 0;
                Native.SetupDiGetDeviceInterfaceDetailW(
                    devInfo,
                    ref interfaceData,
                    IntPtr.Zero,
                    0,
                    out requiredBytes,
                    IntPtr.Zero);

                var probeError = Marshal.GetLastWin32Error();
                if (probeError != ErrorInsufficientBuffer || requiredBytes < 8)
                {
                    continue;
                }

                var buffer = Marshal.AllocHGlobal((int)requiredBytes);
                try
                {
                    // x64 下 SP_DEVICE_INTERFACE_DETAIL_DATA_W 的 cbSize 固定为 8（4 字节 DWORD + 2 字节 WCHAR + 2 字节对齐）。
                    var detailHeaderSize = IntPtr.Size == 8 ? 8 : 6;
                    Marshal.WriteInt32(buffer, detailHeaderSize);

                    if (!Native.SetupDiGetDeviceInterfaceDetailW(
                            devInfo,
                            ref interfaceData,
                            buffer,
                            requiredBytes,
                            out _,
                            IntPtr.Zero))
                    {
                        continue;
                    }

                    var devicePath = Marshal.PtrToStringUni(buffer + 4);
                    if (!string.IsNullOrWhiteSpace(devicePath))
                    {
                        paths.Add(devicePath);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return (paths, null);
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    private static class Native
    {
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr SetupDiGetClassDevsW(
            ref Guid classGuid,
            IntPtr enumerator,
            IntPtr hwndParent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            ref Guid interfaceClassGuid,
            uint memberIndex,
            ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr deviceInfoSet,
            ref SpDeviceInterfaceData deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize,
            out uint requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern unsafe bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte* lpInBuffer,
            uint nInBufferSize,
            byte* lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);
    }
}

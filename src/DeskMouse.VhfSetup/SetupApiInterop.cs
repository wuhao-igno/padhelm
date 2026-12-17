using System.ComponentModel;
using System.Runtime.InteropServices;
using DeskMouse.Core.Input.Vhf;

namespace DeskMouse.VhfSetup;

/// <summary>枚举到的 ROOT\DESKMOUSE_VHF_HID 设备节点信息。</summary>
internal sealed record VhfDeviceNodeInfo(
    string InstanceId,
    uint StatusFlags,
    uint ProblemCode,
    bool HasProblem,
    string StatusSummary);

/// <summary>
/// 封装 SetupAPI / CfgMgr32 / NewDev P/Invoke，用于检查、创建、更新与卸载
/// <c>ROOT\DESKMOUSE_VHF_HID</c> 根枚举设备节点。
/// </summary>
internal static class SetupApiInterop
{
    private const uint DigcfAllClasses = 0x00000004;
    private const uint SpdrpHardwareId = 0x00000001;
    private const uint DicdGenerateId = 0x00000001;
    private const uint DifRegisterDevice = 0x00000019;
    private const uint DifRemove = 0x00000005;
    private const uint DiRemoveDelete = 0x00000001;
    private const uint InstallFlagForce = 0x00000001;
    private const int ErrorNoMoreItems = 259;
    private const int MaxClassNameLen = 32;
    private const uint DnHasProblem = 0x00000400;

    /// <summary>枚举本机上所有 HardwareId 匹配 ROOT\DESKMOUSE_VHF_HID 的设备节点。</summary>
    public static List<VhfDeviceNodeInfo> EnumerateVhfDeviceNodes()
    {
        var nodes = new List<VhfDeviceNodeInfo>();
        var emptyGuid = Guid.Empty;
        var devInfo = Native.SetupDiGetClassDevsW(
            ref emptyGuid,
            "ROOT",
            IntPtr.Zero,
            DigcfAllClasses);

        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            return nodes;
        }

        try
        {
            var devInfoData = new SpDevinfoData
            {
                CbSize = Marshal.SizeOf<SpDevinfoData>(),
            };

            for (uint index = 0; ; index++)
            {
                if (!Native.SetupDiEnumDeviceInfo(devInfo, index, ref devInfoData))
                {
                    if (Marshal.GetLastWin32Error() == ErrorNoMoreItems)
                    {
                        break;
                    }

                    break;
                }

                var hardwareIds = GetMultiSzProperty(devInfo, ref devInfoData, SpdrpHardwareId);
                if (!hardwareIds.Any(id => string.Equals(id, VhfProtocol.HardwareId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var instanceId = GetDeviceInstanceId(devInfo, ref devInfoData);
                var cr = Native.CM_Get_DevNode_Status(out var statusFlags, out var problemCode, devInfoData.DevInst, 0);
                var hasProblem = cr != 0 || (statusFlags & DnHasProblem) != 0;
                var summary = cr != 0
                    ? $"CM_Get_DevNode_Status=0x{cr:X8}"
                    : hasProblem
                        ? $"存在设备问题（Problem={problemCode}，Status=0x{statusFlags:X8}）"
                        : $"正常就绪（Status=0x{statusFlags:X8}）";

                nodes.Add(new VhfDeviceNodeInfo(instanceId, statusFlags, problemCode, hasProblem, summary));
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }

        return nodes;
    }

    /// <summary>
    /// 创建或更新 ROOT\DESKMOUSE_VHF_HID 设备节点并安装给定 INF 驱动。
    /// 若节点已存在则直接调用 UpdateDriverForPlugAndPlayDevicesW，避免重复创建根设备。
    /// </summary>
    public static bool InstallOrUpdateRootDevice(string infPath, out bool createdNewNode, out bool rebootRequired)
    {
        var fullInf = Path.GetFullPath(infPath);
        if (!File.Exists(fullInf))
        {
            throw new FileNotFoundException("找不到驱动 INF 文件。", fullInf);
        }

        var existing = EnumerateVhfDeviceNodes();
        createdNewNode = false;

        if (existing.Count == 0)
        {
            CreateRootDeviceNode(fullInf);
            createdNewNode = true;
        }

        if (!Native.UpdateDriverForPlugAndPlayDevicesW(
                IntPtr.Zero,
                VhfProtocol.HardwareId,
                fullInf,
                InstallFlagForce,
                out rebootRequired))
        {
            var err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"UpdateDriverForPlugAndPlayDevicesW 失败（错误码 {err}）。");
        }

        return true;
    }

    /// <summary>移除本机全部 ROOT\DESKMOUSE_VHF_HID 设备节点，返回移除的节点数量。</summary>
    public static int RemoveAllRootDeviceNodes()
    {
        var removed = 0;
        var emptyGuid = Guid.Empty;
        var devInfo = Native.SetupDiGetClassDevsW(
            ref emptyGuid,
            "ROOT",
            IntPtr.Zero,
            DigcfAllClasses);

        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            return 0;
        }

        try
        {
            var devInfoData = new SpDevinfoData
            {
                CbSize = Marshal.SizeOf<SpDevinfoData>(),
            };

            for (uint index = 0; ; index++)
            {
                if (!Native.SetupDiEnumDeviceInfo(devInfo, index, ref devInfoData))
                {
                    break;
                }

                var hardwareIds = GetMultiSzProperty(devInfo, ref devInfoData, SpdrpHardwareId);
                if (!hardwareIds.Any(id => string.Equals(id, VhfProtocol.HardwareId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var removeParams = new SpRemovedeviceParams
                {
                    ClassInstallHeader = new SpClassinstallHeader
                    {
                        CbSize = Marshal.SizeOf<SpClassinstallHeader>(),
                        InstallFunction = DifRemove,
                    },
                    Scope = DiRemoveDelete,
                    HwProfile = 0,
                };

                if (!Native.SetupDiSetClassInstallParamsW(
                        devInfo,
                        ref devInfoData,
                        ref removeParams,
                        Marshal.SizeOf<SpRemovedeviceParams>()))
                {
                    var err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"SetupDiSetClassInstallParamsW(DIF_REMOVE) 失败（错误码 {err}）。");
                }

                if (!Native.SetupDiCallClassInstaller(DifRemove, devInfo, ref devInfoData))
                {
                    var err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"SetupDiCallClassInstaller(DIF_REMOVE) 失败（错误码 {err}）。");
                }

                removed++;
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }

        return removed;
    }

    private static void CreateRootDeviceNode(string infPath)
    {
        var classNameBuffer = new char[MaxClassNameLen];
        if (!Native.SetupDiGetINFClassW(infPath, out var classGuid, classNameBuffer, MaxClassNameLen, out _))
        {
            var err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"SetupDiGetINFClassW 读取 INF 类失败（错误码 {err}）。");
        }

        var className = new string(classNameBuffer).TrimEnd('\0');
        var devInfo = Native.SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            var err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"SetupDiCreateDeviceInfoList 失败（错误码 {err}）。");
        }

        try
        {
            var devInfoData = new SpDevinfoData
            {
                CbSize = Marshal.SizeOf<SpDevinfoData>(),
            };

            if (!Native.SetupDiCreateDeviceInfoW(
                    devInfo,
                    className,
                    ref classGuid,
                    null,
                    IntPtr.Zero,
                    DicdGenerateId,
                    ref devInfoData))
            {
                var err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"SetupDiCreateDeviceInfoW 创建设备节点失败（错误码 {err}）。");
            }

            // REG_MULTI_SZ 需要以双 \0 结尾
            var multiSzBytes = System.Text.Encoding.Unicode.GetBytes(VhfProtocol.HardwareId + "\0\0");
            if (!Native.SetupDiSetDeviceRegistryPropertyW(
                    devInfo,
                    ref devInfoData,
                    SpdrpHardwareId,
                    multiSzBytes,
                    (uint)multiSzBytes.Length))
            {
                var err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"SetupDiSetDeviceRegistryPropertyW 设置 HardwareID 失败（错误码 {err}）。");
            }

            if (!Native.SetupDiCallClassInstaller(DifRegisterDevice, devInfo, ref devInfoData))
            {
                var err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"SetupDiCallClassInstaller(DIF_REGISTERDEVICE) 失败（错误码 {err}）。");
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static string GetDeviceInstanceId(IntPtr devInfo, ref SpDevinfoData devInfoData)
    {
        var buffer = new char[512];
        if (Native.SetupDiGetDeviceInstanceIdW(devInfo, ref devInfoData, buffer, (uint)buffer.Length, out _))
        {
            return new string(buffer).TrimEnd('\0');
        }

        return string.Empty;
    }

    private static string[] GetMultiSzProperty(IntPtr devInfo, ref SpDevinfoData devInfoData, uint property)
    {
        Native.SetupDiGetDeviceRegistryPropertyW(
            devInfo,
            ref devInfoData,
            property,
            out _,
            null,
            0,
            out var requiredBytes);

        if (requiredBytes == 0)
        {
            return Array.Empty<string>();
        }

        var buffer = new byte[requiredBytes];
        if (!Native.SetupDiGetDeviceRegistryPropertyW(
                devInfo,
                ref devInfoData,
                property,
                out _,
                buffer,
                requiredBytes,
                out _))
        {
            return Array.Empty<string>();
        }

        var text = System.Text.Encoding.Unicode.GetString(buffer);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public int CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpClassinstallHeader
    {
        public int CbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpRemovedeviceParams
    {
        public SpClassinstallHeader ClassInstallHeader;
        public uint Scope;
        public uint HwProfile;
    }

    private static class Native
    {
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr SetupDiGetClassDevsW(
            ref Guid classGuid,
            string? enumerator,
            IntPtr hwndParent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInfo(
            IntPtr deviceInfoSet,
            uint memberIndex,
            ref SpDevinfoData deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceRegistryPropertyW(
            IntPtr deviceInfoSet,
            ref SpDevinfoData deviceInfoData,
            uint property,
            out uint propertyRegDataType,
            byte[]? propertyBuffer,
            uint propertyBufferSize,
            out uint requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInstanceIdW(
            IntPtr deviceInfoSet,
            ref SpDevinfoData deviceInfoData,
            [Out] char[] deviceInstanceId,
            uint deviceInstanceIdSize,
            out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetINFClassW(
            string infName,
            out Guid classGuid,
            [Out] char[] className,
            int classNameSize,
            out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        internal static extern IntPtr SetupDiCreateDeviceInfoList(
            ref Guid classGuid,
            IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiCreateDeviceInfoW(
            IntPtr deviceInfoSet,
            string deviceName,
            ref Guid classGuid,
            string? deviceDescription,
            IntPtr hwndParent,
            uint creationFlags,
            ref SpDevinfoData deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiSetDeviceRegistryPropertyW(
            IntPtr deviceInfoSet,
            ref SpDevinfoData deviceInfoData,
            uint property,
            byte[] propertyBuffer,
            uint propertyBufferSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiSetClassInstallParamsW(
            IntPtr deviceInfoSet,
            ref SpDevinfoData deviceInfoData,
            ref SpRemovedeviceParams classInstallParams,
            int classInstallParamsSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiCallClassInstaller(
            uint installFunction,
            IntPtr deviceInfoSet,
            ref SpDevinfoData deviceInfoData);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UpdateDriverForPlugAndPlayDevicesW(
            IntPtr hwndParent,
            string hardwareId,
            string fullInfPath,
            uint installFlags,
            [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

        [DllImport("cfgmgr32.dll")]
        internal static extern uint CM_Get_DevNode_Status(
            out uint pulStatus,
            out uint pulProblemNumber,
            uint dnDevInst,
            uint ulFlags);
    }
}

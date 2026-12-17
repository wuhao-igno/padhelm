using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;

namespace DeskMouse.VhfSetup;

/// <summary>DriverStore 中枚举到的 DeskMouseVhfHid 驱动包条目。</summary>
internal sealed record DriverPackageEntry(
    string PublishedName,
    string OriginalName,
    string? ProviderName,
    string? ClassName,
    string? Version);

/// <summary>本机证书信任状态。</summary>
internal sealed record CertificateTrustStatus(
    string Subject,
    IReadOnlyList<string> RootThumbprints,
    IReadOnlyList<string> TrustedPublisherThumbprints)
{
    public bool IsTrusted => RootThumbprints.Count > 0 && TrustedPublisherThumbprints.Count > 0;
}

/// <summary>
/// <c>DeskMouse.VhfSetup.exe</c> 命令分发器：
/// 实现 <c>status</c>、<c>install</c>、<c>uninstall</c> 与 <c>verify-probe</c>。
/// </summary>
internal sealed class VhfSetupRunner
{
    internal const string ExpectedCertificateSubject = "CN=DeskMouse Local VHF Driver";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private bool _json;

    public VhfSetupRunner(TextWriter stdout, TextWriter stderr)
    {
        _stdout = stdout;
        _stderr = stderr;
    }

    public int Run(string[] args)
    {
        _json = args.Any(a => string.Equals(a, "--json", StringComparison.OrdinalIgnoreCase));
        var tokens = new List<string>();
        string? driverDir = null;
        string? certPath = null;
        string? certThumbprint = null;
        string? probeKeyName = null;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (IsOpt(arg, "--json"))
                {
                    _json = true;
                }
                else if (IsOpt(arg, "-h") || IsOpt(arg, "--help") || arg == "/?")
                {
                    PrintHelp();
                    return 0;
                }
                else if (IsOpt(arg, "--driver-dir"))
                {
                    driverDir = RequireValue(args, ref i, "--driver-dir");
                }
                else if (IsOpt(arg, "--cert"))
                {
                    certPath = RequireValue(args, ref i, "--cert");
                }
                else if (IsOpt(arg, "--cert-thumbprint"))
                {
                    certThumbprint = RequireValue(args, ref i, "--cert-thumbprint");
                }
                else if (IsOpt(arg, "--key"))
                {
                    probeKeyName = RequireValue(args, ref i, "--key");
                }
                else if (arg.StartsWith("-", StringComparison.Ordinal))
                {
                    return Fail("unknown_option", $"未知选项：{arg}", 2);
                }
                else
                {
                    tokens.Add(arg);
                }
            }

            if (tokens.Count == 0)
            {
                PrintHelp();
                return 0;
            }

            var command = tokens[0].ToLowerInvariant();
            if (tokens.Count > 1)
            {
                return Fail("unexpected_argument", $"命令 {command} 不接受多余位置参数：{tokens[1]}", 2);
            }

            return command switch
            {
                "status" => RunStatus(),
                "install" => RunInstall(driverDir, certPath),
                "uninstall" => RunUninstall(certThumbprint),
                "verify-probe" => RunVerifyProbe(probeKeyName),
                "help" => HelpReturnZero(),
                _ => Fail("unknown_command", $"未知命令：{tokens[0]}。支持：status、install、uninstall、verify-probe。", 2),
            };
        }
        catch (ArgumentException ex)
        {
            return Fail("invalid_arguments", ex.Message, 2);
        }
        catch (Exception ex)
        {
            return Fail("unexpected_error", ex.Message, 1);
        }
    }

    private int HelpReturnZero()
    {
        PrintHelp();
        return 0;
    }

    private int RunStatus()
    {
        var isAdmin = IsAdministrator();
        var certStatus = InspectCertificates();
        var driverPackages = EnumerateDriverPackages();
        var deviceNodes = SetupApiInterop.EnumerateVhfDeviceNodes();
        var ifaceProbe = VhfHidClient.ProbeDeviceInterface();

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "status",
                ["isAdministrator"] = isAdmin,
                ["hardwareId"] = VhfProtocol.HardwareId,
                ["deviceInterfaceGuid"] = VhfProtocol.DeviceInterfaceGuid.ToString("B").ToUpperInvariant(),
                ["certificate"] = certStatus,
                ["driverPackages"] = driverPackages,
                ["driverInstalled"] = driverPackages.Count > 0,
                ["deviceNodes"] = deviceNodes,
                ["devicePresent"] = deviceNodes.Count > 0,
                ["controlInterface"] = new Dictionary<string, object?>
                {
                    ["interfacePresent"] = ifaceProbe.InterfacePresent,
                    ["devicePath"] = ifaceProbe.DevicePath,
                    ["canOpenControl"] = ifaceProbe.CanOpenControl,
                    ["accessDenied"] = ifaceProbe.AccessDenied,
                    ["driverVersion"] = ifaceProbe.Version?.VersionText,
                    ["protocolVersion"] = ifaceProbe.Version?.ProtocolVersion,
                    ["error"] = ifaceProbe.ErrorMessage,
                },
            });
            return 0;
        }

        _stdout.WriteLine("DeskMouse VHF 虚拟 HID 驱动状态");
        _stdout.WriteLine("================================");
        _stdout.WriteLine($"当前进程管理员权限：{(isAdmin ? "是" : "否")}");
        _stdout.WriteLine($"本地代码签名证书（{ExpectedCertificateSubject}）：{(certStatus.IsTrusted ? "已受信任（Root + TrustedPublisher）" : "未完整信任")}");
        _stdout.WriteLine($"DriverStore 驱动包数：{driverPackages.Count}");
        foreach (var pkg in driverPackages)
        {
            _stdout.WriteLine($"  - {pkg.PublishedName}（{pkg.OriginalName}，版本 {pkg.Version ?? "未知"}）");
        }

        _stdout.WriteLine($"ROOT 设备节点（{VhfProtocol.HardwareId}）：{deviceNodes.Count} 个");
        foreach (var node in deviceNodes)
        {
            _stdout.WriteLine($"  - {node.InstanceId}：{node.StatusSummary}");
        }

        _stdout.WriteLine($"控制接口存在：{ifaceProbe.InterfacePresent}；可打开：{ifaceProbe.CanOpenControl}；版本：{ifaceProbe.Version?.VersionText ?? "—"}");
        if (!string.IsNullOrWhiteSpace(ifaceProbe.ErrorMessage))
        {
            _stdout.WriteLine($"控制接口说明：{ifaceProbe.ErrorMessage}");
        }

        return 0;
    }

    private int RunInstall(string? driverDir, string? certPath)
    {
        if (!IsAdministrator())
        {
            return Fail("permission_denied", "install 命令需要以管理员身份运行 PowerShell。", 1);
        }

        if (string.IsNullOrWhiteSpace(driverDir))
        {
            return Fail("missing_driver_dir", "必须指定 --driver-dir <dir>（包含 DeskMouseVhfHid.inf / .dll / .cat）。", 2);
        }

        var fullDir = Path.GetFullPath(driverDir);
        var infPath = Path.Combine(fullDir, "DeskMouseVhfHid.inf");
        var dllPath = Path.Combine(fullDir, "DeskMouseVhfHid.dll");
        var catPath = Path.Combine(fullDir, "deskmousevhfhid.cat");

        foreach (var required in new[] { infPath, dllPath, catPath })
        {
            if (!File.Exists(required))
            {
                return Fail("missing_driver_file", $"驱动目录缺少必需文件：{required}", 1);
            }
        }

        var resolvedCertPath = !string.IsNullOrWhiteSpace(certPath)
            ? Path.GetFullPath(certPath)
            : Path.Combine(fullDir, "DeskMouseVhfHid.cer");

        string? installedThumbprint = null;
        if (!string.IsNullOrWhiteSpace(certPath) && !File.Exists(resolvedCertPath))
        {
            return Fail("missing_cert_file", $"找不到指定的公钥证书文件：{resolvedCertPath}", 1);
        }

        if (File.Exists(resolvedCertPath))
        {
            installedThumbprint = InstallPublicCertificate(resolvedCertPath);
        }

        // 1. pnputil /add-driver ... /install
        var (pnpExit, pnpOutput) = RunProcess("pnputil.exe", $"/add-driver \"{infPath}\" /install");
        if (pnpExit != 0)
        {
            return Fail("pnputil_add_failed", $"pnputil /add-driver 失败（退出码 {pnpExit}）：{pnpOutput}", 1);
        }

        // 2. 创建或更新 ROOT\DESKMOUSE_VHF_HID 节点
        SetupApiInterop.InstallOrUpdateRootDevice(infPath, out var createdNewNode, out var rebootRequired);

        // 3. 轮询等待控制接口就绪并握手版本
        VhfVersionInfo? readyVersion = null;
        string? connectError = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        using (var client = new VhfHidClient())
        {
            while (DateTime.UtcNow < deadline)
            {
                if (client.TryEnsureConnected())
                {
                    readyVersion = client.DriverVersion;
                    connectError = null;
                    break;
                }

                connectError = client.LastError;
                Thread.Sleep(250);
            }
        }

        if (readyVersion is null)
        {
            return Fail(
                "driver_not_ready",
                $"驱动已添加，但控制接口在 10 秒内未能就绪：{connectError ?? "未知错误"}",
                1);
        }

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "install",
                ["driverDir"] = fullDir,
                ["infPath"] = infPath,
                ["certThumbprint"] = installedThumbprint,
                ["createdNewDeviceNode"] = createdNewNode,
                ["rebootRequired"] = rebootRequired,
                ["driverVersion"] = readyVersion.Value.VersionText,
                ["protocolVersion"] = readyVersion.Value.ProtocolVersion,
                ["pnpOutput"] = pnpOutput.Trim(),
            });
        }
        else
        {
            _stdout.WriteLine("DeskMouse VHF 虚拟 HID 驱动安装成功。");
            _stdout.WriteLine($"  驱动版本：{readyVersion.Value.VersionText}（协议 v{readyVersion.Value.ProtocolVersion}）");
            _stdout.WriteLine($"  新建设备节点：{(createdNewNode ? "是" : "否（更新已有节点）")}");
            if (!string.IsNullOrWhiteSpace(installedThumbprint))
            {
                _stdout.WriteLine($"  已信任证书指纹：{installedThumbprint}");
            }

            if (rebootRequired)
            {
                _stdout.WriteLine("  注意：系统提示需要重启以完成部分 PnP 配置。");
            }
        }

        return 0;
    }

    private int RunUninstall(string? certThumbprint)
    {
        if (!IsAdministrator())
        {
            return Fail("permission_denied", "uninstall 命令需要以管理员身份运行 PowerShell。", 1);
        }

        // 1. 卸载前尽力归零所有按键，避免残留按键态
        var releasedBeforeRemove = false;
        using (var client = new VhfHidClient())
        {
            if (client.TryEnsureConnected())
            {
                releasedBeforeRemove = client.ReleaseAll();
                client.Disconnect();
            }
        }

        // 2. 移除 ROOT\DESKMOUSE_VHF_HID 设备节点
        var removedNodes = SetupApiInterop.RemoveAllRootDeviceNodes();

        // 3. 删除 DriverStore 中所有 deskmousevhfhid.inf 驱动包
        var packages = EnumerateDriverPackages();
        var deletedPackages = new List<string>();
        foreach (var pkg in packages)
        {
            var (exit, output) = RunProcess("pnputil.exe", $"/delete-driver {pkg.PublishedName} /uninstall /force");
            if (exit != 0)
            {
                return Fail(
                    "pnputil_delete_failed",
                    $"删除驱动包 {pkg.PublishedName} 失败（退出码 {exit}）：{output}",
                    1);
            }

            deletedPackages.Add(pkg.PublishedName);
        }

        // 4. 仅清理明确 CN=DeskMouse Local VHF Driver 的本地信任证书
        var removedThumbprints = RemoveDeskMouseCertificates(certThumbprint);

        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = "uninstall",
                ["releasedBeforeRemove"] = releasedBeforeRemove,
                ["removedDeviceNodes"] = removedNodes,
                ["deletedDriverPackages"] = deletedPackages,
                ["removedCertThumbprints"] = removedThumbprints,
            });
        }
        else
        {
            _stdout.WriteLine("DeskMouse VHF 虚拟 HID 驱动卸载完成。");
            _stdout.WriteLine($"  移除设备节点：{removedNodes} 个");
            _stdout.WriteLine($"  删除驱动包：{(deletedPackages.Count == 0 ? "无" : string.Join("、", deletedPackages))}");
            _stdout.WriteLine($"  清理本地证书：{(removedThumbprints.Count == 0 ? "无" : string.Join("、", removedThumbprints))}");
        }

        return 0;
    }

    private int RunVerifyProbe(string? keyName)
    {
        if (!IsAdministrator())
        {
            return Fail("permission_denied", "verify-probe 需要管理员权限打开 VHF 控制接口。", 1);
        }

        var targetKey = VirtualKeyCode.F24;
        if (!string.IsNullOrWhiteSpace(keyName))
        {
            if (!KeyNameCatalog.TryGetKey(keyName, out targetKey))
            {
                return Fail("invalid_key", $"未知按键名：{keyName}", 2);
            }
        }

        var result = VerifyProbeRunner.Run(targetKey);

        if (_json)
        {
            WriteJson(result);
        }
        else
        {
            _stdout.WriteLine($"DeskMouse VHF 实机探针验证（测试键：{result.KeyName} / VK 0x{result.ExpectedVkCode:X2}）");
            _stdout.WriteLine($"  驱动版本：{result.DriverVersion ?? "未知"}");
            _stdout.WriteLine($"  VHF 键盘：{(result.VhfKeyboardPassed ? "通过" : "失败")} " +
                              (result.VhfKeyDownSample is { } v
                                  ? $"(flags=0x{v.Flags:X2}, LLKHF_INJECTED={(v.IsInjected ? 1 : 0)})"
                                  : "(未捕获事件)"));
            _stdout.WriteLine($"  SendInput 对照：{(result.SendInputControlPassed ? "通过" : "失败")} " +
                              (result.SendInputKeyDownSample is { } s
                                  ? $"(flags=0x{s.Flags:X2}, LLKHF_INJECTED={(s.IsInjected ? "0x10" : "0")})"
                                  : "(未捕获事件)"));
            _stdout.WriteLine($"  VHF 鼠标微位移：{(result.VhfMousePassed ? "通过" : "失败")} " +
                              (result.VhfMouseSample is { } m
                                  ? $"(flags=0x{m.Flags:X2}, LLMHF_INJECTED={(m.IsInjected ? 1 : 0)})"
                                  : "(未捕获事件)"));
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                _stdout.WriteLine($"  失败原因：{result.Error}");
            }
        }

        return result.Ok ? 0 : 1;
    }

    private static string InstallPublicCertificate(string cerPath)
    {
        using var cert = new X509Certificate2(cerPath);
        if (!string.Equals(cert.Subject, ExpectedCertificateSubject, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"拒绝安装未知主题的证书：{cert.Subject}（仅允许 {ExpectedCertificateSubject}）。");
        }

        foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            var existing = store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, validOnly: false);
            if (existing.Count == 0)
            {
                store.Add(cert);
            }
        }

        return cert.Thumbprint;
    }

    private static CertificateTrustStatus InspectCertificates()
    {
        var rootThumbs = FindDeskMouseCertThumbprints(StoreName.Root);
        var pubThumbs = FindDeskMouseCertThumbprints(StoreName.TrustedPublisher);
        return new CertificateTrustStatus(ExpectedCertificateSubject, rootThumbs, pubThumbs);
    }

    private static List<string> FindDeskMouseCertThumbprints(StoreName storeName)
    {
        var list = new List<string>();
        try
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            foreach (var cert in store.Certificates)
            {
                if (string.Equals(cert.Subject, ExpectedCertificateSubject, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(cert.Thumbprint);
                }
            }
        }
        catch
        {
            // 非管理员或受限环境只读打开失败时返回空列表
        }

        return list;
    }

    private static List<string> RemoveDeskMouseCertificates(string? thumbprintFilter)
    {
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedFilter = thumbprintFilter?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();

        foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            var toRemove = new List<X509Certificate2>();
            foreach (var cert in store.Certificates)
            {
                // 安全红线：永远只删 CN=DeskMouse Local VHF Driver，绝不误删其他系统根证书！
                if (!string.Equals(cert.Subject, ExpectedCertificateSubject, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(normalizedFilter)
                    && !string.Equals(cert.Thumbprint, normalizedFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                toRemove.Add(cert);
            }

            foreach (var cert in toRemove)
            {
                store.Remove(cert);
                removed.Add(cert.Thumbprint);
            }
        }

        return removed.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<DriverPackageEntry> EnumerateDriverPackages()
    {
        var list = new List<DriverPackageEntry>();
        var (exit, output) = RunProcess("pnputil.exe", "/enum-drivers");
        if (exit != 0 || string.IsNullOrWhiteSpace(output))
        {
            return list;
        }

        string? published = null;
        string? original = null;
        string? provider = null;
        string? className = null;
        string? version = null;

        void FlushIfMatch()
        {
            if (!string.IsNullOrWhiteSpace(published)
                && string.Equals(original, "deskmousevhfhid.inf", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new DriverPackageEntry(published, original!, provider, className, version));
            }

            published = null;
            original = null;
            provider = null;
            className = null;
            version = null;
        }

        foreach (var rawLine in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                FlushIfMatch();
                continue;
            }

            var colon = line.IndexOfAny(new[] { ':', '：' });
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();

            if (key.Contains("Published Name", StringComparison.OrdinalIgnoreCase) || key.Contains("发布名称", StringComparison.Ordinal))
            {
                published = value;
            }
            else if (key.Contains("Original Name", StringComparison.OrdinalIgnoreCase) || key.Contains("原始名称", StringComparison.Ordinal))
            {
                original = value;
            }
            else if (key.Contains("Provider Name", StringComparison.OrdinalIgnoreCase) || key.Contains("提供程序名称", StringComparison.Ordinal))
            {
                provider = value;
            }
            else if (key.Contains("Class Name", StringComparison.OrdinalIgnoreCase) || key.Contains("类名", StringComparison.Ordinal))
            {
                className = value;
            }
            else if (key.Contains("Driver Version", StringComparison.OrdinalIgnoreCase) || key.Contains("驱动程序版本", StringComparison.Ordinal))
            {
                version = value;
            }
        }

        FlushIfMatch();
        return list;
    }

    private static (int ExitCode, string Output) RunProcess(string fileName, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        var sb = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                sb.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                sb.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return (process.ExitCode, sb.ToString());
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new ArgumentException($"{option} 必须提供参数值。");
        }

        return args[++index];
    }

    private static bool IsOpt(string arg, string expected) =>
        string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase);

    private int Fail(string errorCode, string message, int exitCode)
    {
        if (_json)
        {
            WriteJson(new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["errorCode"] = errorCode,
                ["error"] = message,
            });
        }

        _stderr.WriteLine("错误：" + message);
        return exitCode;
    }

    private void WriteJson(object payload)
    {
        _stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private void PrintHelp()
    {
        _stdout.WriteLine("DeskMouse.VhfSetup.exe - DeskMouse VHF 虚拟 HID 驱动安装/卸载/探针工具");
        _stdout.WriteLine();
        _stdout.WriteLine("用法：");
        _stdout.WriteLine("  DeskMouse.VhfSetup.exe status [--json]");
        _stdout.WriteLine("  DeskMouse.VhfSetup.exe install --driver-dir <dir> [--cert <cer>] [--json]");
        _stdout.WriteLine("  DeskMouse.VhfSetup.exe uninstall [--cert-thumbprint <hex>] [--json]");
        _stdout.WriteLine("  DeskMouse.VhfSetup.exe verify-probe [--key <F24|RightControl|...>] [--json]");
    }
}

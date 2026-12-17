using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DeskMouse.App.DaemonBridge;

/// <summary>调用 <c>desk-daemon.exe --json</c> 子命令失败时抛出的异常，透传中文错误信息与错误码。</summary>
public sealed class DaemonCliException : Exception
{
    public DaemonCliException(string message, string? errorCode = null, int exitCode = 1)
        : base(message)
    {
        ErrorCode = errorCode;
        ExitCode = exitCode;
    }

    public string? ErrorCode { get; }

    public int ExitCode { get; }
}

/// <summary>
/// 封装对 <c>desk-daemon.exe &lt;子命令&gt; --json</c> 的无黑框 UTF-8 异步调用。
/// 所有会修改 <c>config.json</c> 的命令成功后会立即通知 <see cref="DaemonProcessHost"/> 执行热重载。
/// </summary>
public sealed class DaemonCliClient
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExtendedTimeout = TimeSpan.FromSeconds(15);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly DaemonProcessHost? _host;

    public DaemonCliClient(DaemonProcessHost? host = null)
    {
        _host = host;
    }

    /// <summary>查询 <c>config.json</c> 绝对路径（<c>config path --json</c>）。</summary>
    public async Task<string> GetConfigPathAsync(CancellationToken cancellationToken = default)
    {
        var resp = await RunJsonAsync<DaemonConfigPathResponse>(
            new[] { "config", "path", "--json" },
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);
        return resp.ConfigPath;
    }

    /// <summary>读取当前配置（<c>config get --json</c>）。</summary>
    public Task<DaemonAppConfig> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAppConfig>(
            new[] { "config", "get", "--json" },
            DefaultTimeout,
            cancellationToken);
    }

    /// <summary>设置单个配置字段并触发 daemon 热重载（<c>config set &lt;key&gt; &lt;value&gt; --json</c>）。</summary>
    public async Task<DaemonConfigMutationResponse> SetConfigAsync(
        string key,
        string value,
        bool notifyReload = true,
        CancellationToken cancellationToken = default)
    {
        var resp = await RunJsonAsync<DaemonConfigMutationResponse>(
            new[] { "config", "set", key, value, "--json" },
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);
        if (notifyReload)
        {
            await NotifyDaemonReloadSafeAsync().ConfigureAwait(false);
        }

        return resp;
    }

    /// <summary>绑定基础层或 LT 修饰层按键动作并触发 daemon 热重载（<c>config bind</c>）。</summary>
    public async Task<DaemonConfigMutationResponse> BindButtonAsync(
        string button,
        string action,
        string? layer = null,
        bool notifyReload = true,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "config", "bind", button, action };
        if (!string.IsNullOrWhiteSpace(layer))
        {
            args.Add("--layer");
            args.Add(layer);
        }

        args.Add("--json");
        var resp = await RunJsonAsync<DaemonConfigMutationResponse>(
            args,
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);
        if (notifyReload)
        {
            await NotifyDaemonReloadSafeAsync().ConfigureAwait(false);
        }

        return resp;
    }

    /// <summary>重置全部配置为默认值并触发 daemon 热重载（<c>config reset --json</c>）。</summary>
    public async Task<DaemonConfigMutationResponse> ResetConfigAsync(
        bool notifyReload = true,
        CancellationToken cancellationToken = default)
    {
        var resp = await RunJsonAsync<DaemonConfigMutationResponse>(
            new[] { "config", "reset", "--json" },
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);
        if (notifyReload)
        {
            await NotifyDaemonReloadSafeAsync().ConfigureAwait(false);
        }

        return resp;
    }

    /// <summary>只读巡检本机 Steam 桌面布局（<c>sync-steam --inspect --json</c>）。</summary>
    public Task<DaemonSteamSyncInspectResponse> InspectSteamAsync(CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonSteamSyncInspectResponse>(
            new[] { "sync-steam", "--inspect", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>预览 Steam 桌面布局模板生成结果（<c>sync-steam --mode &lt;mapped|blank&gt; --dry-run --json</c>）。</summary>
    public Task<DaemonSteamSyncResultResponse> PreviewSteamSyncAsync(
        DaemonSteamTemplateMode mode,
        CancellationToken cancellationToken = default)
    {
        var modeArg = mode == DaemonSteamTemplateMode.BlankPassthrough ? "blank" : "mapped";
        return RunJsonAsync<DaemonSteamSyncResultResponse>(
            new[] { "sync-steam", "--mode", modeArg, "--dry-run", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>应用并写入 Steam 桌面布局模板（<c>sync-steam --mode &lt;mapped|blank&gt; --apply --json</c>）。</summary>
    public Task<DaemonSteamSyncResultResponse> ApplySteamSyncAsync(
        DaemonSteamTemplateMode mode,
        CancellationToken cancellationToken = default)
    {
        var modeArg = mode == DaemonSteamTemplateMode.BlankPassthrough ? "blank" : "mapped";
        return RunJsonAsync<DaemonSteamSyncResultResponse>(
            new[] { "sync-steam", "--mode", modeArg, "--apply", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>查询开机自启计划任务状态（<c>autostart status --exe &lt;exe&gt; --json</c>）。</summary>
    public Task<DaemonAutoStartStatusResponse> GetAutoStartStatusAsync(
        string exePath,
        CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAutoStartStatusResponse>(
            new[] { "autostart", "status", "--exe", exePath, "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>启用或关闭开机自启计划任务（<c>autostart on|off --exe &lt;exe&gt; --json</c>）。</summary>
    public Task<DaemonAutoStartStatusResponse> SetAutoStartAsync(
        bool enabled,
        string exePath,
        CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAutoStartStatusResponse>(
            new[] { "autostart", enabled ? "on" : "off", "--exe", exePath, "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>查询音频转震动驱动状态（<c>audio-haptics status --json</c>）。</summary>
    public Task<DaemonAudioHapticsStatusResponse> GetAudioHapticsStatusAsync(CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAudioHapticsStatusResponse>(
            new[] { "audio-haptics", "status", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>启动音频转震动驱动（<c>audio-haptics start --json</c>）。</summary>
    public Task<DaemonAudioHapticsStatusResponse> StartAudioHapticsAsync(CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAudioHapticsStatusResponse>(
            new[] { "audio-haptics", "start", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>停止音频转震动驱动（<c>audio-haptics stop --json</c>）。</summary>
    public Task<DaemonAudioHapticsStatusResponse> StopAudioHapticsAsync(CancellationToken cancellationToken = default)
    {
        return RunJsonAsync<DaemonAudioHapticsStatusResponse>(
            new[] { "audio-haptics", "stop", "--json" },
            ExtendedTimeout,
            cancellationToken);
    }

    /// <summary>主动通知宿主执行配置热重载。</summary>
    public async Task NotifyDaemonReloadSafeAsync()
    {
        if (_host is null || !_host.IsRunning)
        {
            return;
        }

        try
        {
            await _host.SendReloadAsync().ConfigureAwait(false);
        }
        catch
        {
            // 热重载指令发送失败不阻塞调用方。
        }
    }

    private static async Task<T> RunJsonAsync<T>(
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where T : class
    {
        var exePath = DaemonProcessHost.ResolveDaemonExecutablePath();
        var workingDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new DaemonCliException("无法启动 desk-daemon.exe 执行 CLI 命令。");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            throw new DaemonCliException(
                $"执行命令超时（>{timeout.TotalSeconds:0} 秒）：desk-daemon.exe {string.Join(" ", args)}",
                "cli_timeout");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        var exitCode = process.ExitCode;

        if (!string.IsNullOrEmpty(stdout))
        {
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("ok", out var okProp)
                    && okProp.ValueKind == JsonValueKind.False)
                {
                    var errResp = doc.RootElement.Deserialize<DaemonErrorResponse>(DaemonJson.Options);
                    var msg = string.IsNullOrWhiteSpace(errResp?.Error)
                        ? (string.IsNullOrWhiteSpace(stderr) ? $"命令执行失败（退出码 {exitCode}）。" : stderr)
                        : errResp.Error;
                    throw new DaemonCliException(msg, errResp?.ErrorCode, exitCode);
                }
            }
            catch (JsonException) when (exitCode != 0)
            {
                // 非 JSON 输出时交由下方统一报错。
            }
        }

        if (exitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
            if (string.IsNullOrWhiteSpace(detail))
            {
                detail = $"desk-daemon.exe 返回退出码 {exitCode}。";
            }

            throw new DaemonCliException(detail, "cli_failed", exitCode);
        }

        if (string.IsNullOrEmpty(stdout))
        {
            throw new DaemonCliException("desk-daemon.exe 未返回 JSON 输出。", "empty_output", exitCode);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<T>(stdout, DaemonJson.Options);
            if (parsed is null)
            {
                throw new DaemonCliException("无法解析 desk-daemon.exe 返回的 JSON。", "invalid_json", exitCode);
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            throw new DaemonCliException($"解析 desk-daemon.exe JSON 输出失败：{ex.Message}", "invalid_json", exitCode);
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 忽略进程已退出的竞态。
        }
    }
}

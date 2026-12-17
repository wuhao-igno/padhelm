using System.Text.Json;
using System.Text.Json.Serialization;
using DeskMouse.Core.Config;

namespace DeskMouse.Core.Runtime;

/// <summary>
/// 运行时状态文件的读写：默认 <c>%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json</c>，
/// 写入时复用原子替换（.tmp 刷盘后替换），CLI / Agent 可安全轮询读取。
/// </summary>
public sealed class RuntimeStatusStore
{
    /// <summary>默认状态文件名。</summary>
    public const string DefaultFileName = "runtime-status.json";

    private static readonly JsonSerializerOptions SerializerOptions = CreateOptions();
    private readonly object _gate = new();

    /// <summary>状态文件绝对路径。</summary>
    public string StatusPath { get; }

    /// <summary>默认状态文件路径：<c>%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json</c>。</summary>
    public static string DefaultPath => Path.Combine(ConfigStore.DefaultDirectory, DefaultFileName);

    /// <summary>创建状态存储；<paramref name="statusPath"/> 为空时使用 <see cref="DefaultPath"/>。</summary>
    public RuntimeStatusStore(string? statusPath = null)
    {
        StatusPath = Path.GetFullPath(statusPath ?? DefaultPath);
    }

    /// <summary>状态 JSON 的序列化选项（camelCase、枚举写字符串、中文不转义）。</summary>
    public static JsonSerializerOptions JsonOptions => SerializerOptions;

    /// <summary>原子写入状态文件（不要直接写时间戳，由调用方设置 UpdatedAtUtc）。</summary>
    public void Write(RuntimeStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var json = JsonSerializer.Serialize(status, SerializerOptions);
        lock (_gate)
        {
            AtomicFile.WriteAllText(StatusPath, json + Environment.NewLine);
        }
    }

    /// <summary>读取状态；文件不存在、为空或被截断/损坏时返回 null（不抛异常）。</summary>
    public RuntimeStatus? Read()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(StatusPath))
                {
                    return null;
                }

                var text = File.ReadAllText(StatusPath);
                return JsonSerializer.Deserialize<RuntimeStatus>(text, SerializerOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>尝试读取状态；失败时给出中文错误描述。</summary>
    public bool TryRead(out RuntimeStatus? status, out string? error)
    {
        status = null;
        error = null;
        lock (_gate)
        {
            try
            {
                if (!File.Exists(StatusPath))
                {
                    error = "运行时状态文件不存在：" + StatusPath;
                    return false;
                }

                var text = File.ReadAllText(StatusPath);
                status = JsonSerializer.Deserialize<RuntimeStatus>(text, SerializerOptions);
                if (status is null)
                {
                    error = "运行时状态文件内容为空。";
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                error = "读取运行时状态失败：" + ex.Message;
                return false;
            }
        }
    }

    /// <summary>删除状态文件（引擎优雅退出时调用，表示当前没有引擎在运行）；不存在时静默成功。</summary>
    public void Delete()
    {
        lock (_gate)
        {
            if (File.Exists(StatusPath))
            {
                File.Delete(StatusPath);
            }
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

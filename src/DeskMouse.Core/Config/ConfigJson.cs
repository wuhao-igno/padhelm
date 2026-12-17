using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskMouse.Core.Config;

/// <summary>配置文件与运行时状态共用的 JSON 序列化选项（camelCase、枚举写字符串、中文内容不转义）。</summary>
public static class ConfigJson
{
    /// <summary>配置读写用的序列化选项。</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new ActionBindingJsonConverter());
        return options;
    }

    /// <summary>序列化 <see cref="AppConfig"/>，返回带缩进的 JSON 文本。</summary>
    public static string SerializeConfig(AppConfig config) => JsonSerializer.Serialize(config, Options);

    /// <summary>反序列化 <see cref="AppConfig"/>；失败抛出 <see cref="JsonException"/> 等标准异常。</summary>
    public static AppConfig? DeserializeConfig(string json) => JsonSerializer.Deserialize<AppConfig>(json, Options);
}

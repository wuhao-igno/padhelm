using System.Globalization;
using System.Text.Json;
using DeskMouse.Core.Input;

namespace DeskMouse.Core.Config;

/// <summary>一次配置加载的结果与恢复信息。</summary>
public sealed class ConfigLoadResult
{
    /// <summary>创建加载结果。</summary>
    public ConfigLoadResult(
        AppConfig config,
        bool loadedFromDisk,
        bool createdDefaultFile = false,
        bool recoveredFromCorruptFile = false,
        string? backupPath = null,
        string? error = null,
        bool migratedFromV1 = false,
        bool migratedFromV2 = false)
    {
        Config = config;
        LoadedFromDisk = loadedFromDisk;
        CreatedDefaultFile = createdDefaultFile;
        RecoveredFromCorruptFile = recoveredFromCorruptFile;
        BackupPath = backupPath;
        Error = error;
        MigratedFromV1 = migratedFromV1;
        MigratedFromV2 = migratedFromV2;
    }

    /// <summary>最终生效的配置（合法配置或默认配置）。</summary>
    public AppConfig Config { get; }

    /// <summary>是否从磁盘读取到了合法配置。</summary>
    public bool LoadedFromDisk { get; }

    /// <summary>本次是否写出了默认配置文件（首次启动或坏文件回退）。</summary>
    public bool CreatedDefaultFile { get; }

    /// <summary>原配置损坏时备份坏文件并回退默认配置。</summary>
    public bool RecoveredFromCorruptFile { get; }

    /// <summary>坏文件备份的完整路径；未发生恢复时为 null。</summary>
    public string? BackupPath { get; }

    /// <summary>恢复时记录的解析/校验错误描述；正常时为 null。</summary>
    public string? Error { get; }

    /// <summary>是否回退到了默认配置。</summary>
    public bool UsedDefault => CreatedDefaultFile || RecoveredFromCorruptFile;

    /// <summary>本次是否把 schemaVersion=1 的旧配置无损迁移并写回为最新 schemaVersion。</summary>
    public bool MigratedFromV1 { get; }

    /// <summary>本次是否把 schemaVersion=2 的旧配置无损迁移并写回为最新 schemaVersion。</summary>
    public bool MigratedFromV2 { get; }

    /// <summary>本次是否执行了任意版本的配置迁移。</summary>
    public bool Migrated => MigratedFromV1 || MigratedFromV2;
}

/// <summary>
/// 强类型配置的加载、原子保存、坏文件恢复，并提供 UI / Agent CLI 可复用的键名与动作名校验。
/// 默认路径：<c>%LOCALAPPDATA%\SteamControllerDesk\config.json</c>；单测可传入临时路径。
/// </summary>
public sealed class ConfigStore
{
    /// <summary>配置目录名。</summary>
    public const string DefaultFolderName = "SteamControllerDesk";

    /// <summary>配置文件名。</summary>
    public const string DefaultFileName = "config.json";

    private static readonly string[] ActionNames = { "MouseButton", "Key", "SystemAction", "None" };

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>当前配置文件绝对路径。</summary>
    public string ConfigPath { get; }

    /// <summary>默认配置目录：<c>%LOCALAPPDATA%\SteamControllerDesk</c>。</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DefaultFolderName);

    /// <summary>默认配置文件路径：<c>%LOCALAPPDATA%\SteamControllerDesk\config.json</c>。</summary>
    public static string DefaultPath => Path.Combine(DefaultDirectory, DefaultFileName);

    /// <summary>创建配置存储；<paramref name="configPath"/> 为空时使用 <see cref="DefaultPath"/>。</summary>
    public ConfigStore(string? configPath = null, TimeProvider? timeProvider = null)
    {
        ConfigPath = Path.GetFullPath(configPath ?? DefaultPath);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>全部合法键盘规范键名（供 UI 下拉框与 CLI 提示）。</summary>
    public static IReadOnlyList<string> ValidKeyNames => KeyNameCatalog.CanonicalNames;

    /// <summary>全部合法动作种类名。</summary>
    public static IReadOnlyList<string> ValidActionNames => ActionNames;

    /// <summary>全部合法鼠标按键名。</summary>
    public static IReadOnlyList<string> ValidMouseButtonNames { get; } = Enum.GetNames<MouseButtonKind>();

    /// <summary>全部合法手柄按键规范名（别名也接受）。</summary>
    public static IReadOnlyList<string> ValidControllerButtonNames => ControllerButtonCatalog.CanonicalNames;

    /// <summary>校验键盘键名（规范名或别名，忽略大小写）。</summary>
    public static bool IsValidKeyName(string? keyName) => KeyNameCatalog.IsValidKeyName(keyName);

    /// <summary>校验动作种类名：MouseButton / Key / None。</summary>
    public static bool IsValidActionName(string? actionName)
    {
        if (string.IsNullOrWhiteSpace(actionName))
        {
            return false;
        }

        var trimmed = actionName.Trim();
        return ActionNames.Any(name => name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>校验 "MouseButton: Left" / "Key: Return" / "None" 形式的动作绑定文本。</summary>
    public static bool IsValidActionBinding(string? text) => TryParseActionBinding(text, out _);

    /// <summary>尝试解析动作绑定文本（仅当语义合法时返回 true）。</summary>
    public static bool TryParseActionBinding(string? text, out ActionBinding binding)
    {
        binding = ActionBinding.None;
        return ActionBinding.TryParse(text, out binding) && binding.IsValid;
    }

    /// <summary>把键盘别名规范化为标准键名（例如 rctrl → RightControl）。</summary>
    public static bool TryNormalizeKeyName(string? name, out string canonical) =>
        KeyNameCatalog.TryNormalize(name, out canonical);

    /// <summary>校验整份配置；返回逐条错误（空列表 = 合法）。</summary>
    public static IReadOnlyList<string> Validate(AppConfig? config) => ConfigValidator.Validate(config);

    /// <summary>
    /// 加载配置；首次运行（文件不存在）时写出默认配置。
    /// JSON 解析失败或语义校验失败时：把坏文件备份为 <c>config.bad-&lt;UTC时间&gt;.json</c>，
    /// 写出默认配置并返回带恢复信息的结果。
    /// </summary>
    public ConfigLoadResult LoadWithResult()
    {
        lock (_gate)
        {
            if (!File.Exists(ConfigPath))
            {
                var created = DefaultConfig.Create();
                SaveCore(created);
                return new ConfigLoadResult(created, loadedFromDisk: false, createdDefaultFile: true);
            }

            var text = File.ReadAllText(ConfigPath);
            AppConfig? parsed = null;
            string? error = null;
            var migratedFromV1 = false;
            var migratedFromV2 = false;
            try
            {
                parsed = JsonSerializer.Deserialize<AppConfig>(text, ConfigJson.Options);
                if (parsed is null)
                {
                    error = "配置文件内容为空（JSON null）。";
                }
                else
                {
                    if (parsed.SchemaVersion == 1)
                    {
                        ConfigMigrations.V1ToV2(parsed);
                        ConfigMigrations.V2ToV3(parsed);
                        migratedFromV1 = true;
                    }
                    else if (parsed.SchemaVersion == 2)
                    {
                        ConfigMigrations.V2ToV3(parsed);
                        migratedFromV2 = true;
                    }

                    var errors = ConfigValidator.Validate(parsed);
                    if (errors.Count > 0)
                    {
                        error = string.Join("；", errors);
                    }
                }
            }
            catch (JsonException ex)
            {
                error = "JSON 解析失败：" + ex.Message;
            }
            catch (NotSupportedException ex)
            {
                error = "JSON 结构不受支持：" + ex.Message;
            }

            if (error is not null || parsed is null)
            {
                var backupPath = BackupCorruptFile();
                var fallback = DefaultConfig.Create();
                SaveCore(fallback);
                return new ConfigLoadResult(
                    fallback,
                    loadedFromDisk: false,
                    createdDefaultFile: true,
                    recoveredFromCorruptFile: true,
                    backupPath: backupPath,
                    error: error ?? "配置文件无法解析。");
            }

            if (migratedFromV1 || migratedFromV2)
            {
                // 迁移结果无损且已通过校验，立即原子写回为最新版本，避免每次读取都重复迁移。
                SaveCore(parsed);
            }

            return new ConfigLoadResult(
                parsed,
                loadedFromDisk: true,
                migratedFromV1: migratedFromV1,
                migratedFromV2: migratedFromV2);
        }
    }

    /// <summary>加载配置并只返回配置对象；恢复细节请用 <see cref="LoadWithResult"/>。</summary>
    public AppConfig Load() => LoadWithResult().Config;

    /// <summary>
    /// 校验并以原子方式保存配置（先写同目录 .tmp、刷盘后再替换）。
    /// 配置非法时抛出 <see cref="ConfigValidationException"/>，不会写出半截文件。
    /// </summary>
    public void Save(AppConfig config)
    {
        ConfigValidator.ThrowIfInvalid(config);
        lock (_gate)
        {
            SaveCore(config);
        }
    }

    /// <summary>以默认配置覆盖当前配置（先经原子保存，再返回新实例）。</summary>
    public AppConfig ResetToDefault()
    {
        var defaults = DefaultConfig.Create();
        Save(defaults);
        return defaults;
    }

    private void SaveCore(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config, ConfigJson.Options);
        AtomicFile.WriteAllText(ConfigPath, json + Environment.NewLine);
    }

    private string BackupCorruptFile()
    {
        var directory = Path.GetDirectoryName(ConfigPath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(ConfigPath);
        var extension = Path.GetExtension(ConfigPath);
        var stamp = _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(directory, $"{stem}.bad-{stamp}{extension}");
        var suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{stem}.bad-{stamp}-{suffix}{extension}");
            suffix++;
        }

        File.Copy(ConfigPath, candidate, overwrite: false);
        return candidate;
    }
}

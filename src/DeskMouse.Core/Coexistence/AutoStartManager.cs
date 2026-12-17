using Microsoft.Win32;

namespace DeskMouse.Core.Coexistence;

/// <summary>开机自启注册表存储的抽象，便于离线单测（见 <see cref="InMemoryAutoStartRegistry"/>）。</summary>
public interface IAutoStartRegistry
{
    /// <summary>读取字符串值；不存在返回 null。</summary>
    string? GetValue(string valueName);

    /// <summary>写入（或覆盖）字符串值。</summary>
    void SetValue(string valueName, string data);

    /// <summary>删除值；不存在时返回 false。</summary>
    bool DeleteValue(string valueName);
}

/// <summary>纯内存实现，用于离线单测与 UI 预览。</summary>
public sealed class InMemoryAutoStartRegistry : IAutoStartRegistry
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前存储的所有键值（只读视图）。</summary>
    public IReadOnlyDictionary<string, string> Values => _values;

    /// <inheritdoc />
    public string? GetValue(string valueName) => _values.TryGetValue(valueName, out var value) ? value : null;

    /// <inheritdoc />
    public void SetValue(string valueName, string data) => _values[valueName] = data;

    /// <inheritdoc />
    public bool DeleteValue(string valueName) => _values.Remove(valueName);
}

/// <summary>
/// 管理当前用户开机自启：写 <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> 下的
/// <c>SteamControllerDesk</c> 字符串值，内容精确为 <c>"&lt;exePath&gt;" --minimized</c>。
/// 支持自定义注册表路径（测试/便携场景）或完全注入 <see cref="IAutoStartRegistry"/>。
/// </summary>
public sealed class AutoStartManager
{
    /// <summary>默认 Run 键路径（HKCU 下）。</summary>
    public const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>默认注册表值名。</summary>
    public const string DefaultValueName = "SteamControllerDesk";

    /// <summary>传入的启动参数。</summary>
    public const string MinimizedArgument = "--minimized";

    private readonly IAutoStartRegistry _registry;

    /// <summary>写入注册表的 exe 绝对路径（不带引号）。</summary>
    public string ExePath { get; }

    /// <summary>注册表里应写入的完整命令行：<c>"&lt;exePath&gt;" --minimized</c>。</summary>
    public string CommandLine { get; }

    /// <summary>使用的 Run 键路径。</summary>
    public string RunKeyPath { get; }

    /// <summary>使用的值名。</summary>
    public string ValueName { get; }

    /// <summary>使用真实 HKCU 注册表；<paramref name="runKeyPath"/> 可自定义为其他 HKCU 子键。</summary>
    public AutoStartManager(string exePath, string? runKeyPath = null)
        : this(exePath, new WindowsRunRegistry(runKeyPath ?? DefaultRunKeyPath), runKeyPath ?? DefaultRunKeyPath)
    {
    }

    /// <summary>使用自定义存储（离线单测传入 <see cref="InMemoryAutoStartRegistry"/>）。</summary>
    public AutoStartManager(string exePath, IAutoStartRegistry registry, string runKeyPath = DefaultRunKeyPath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("exePath 不能为空。", nameof(exePath));
        }

        var trimmed = exePath.Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("exePath 不能为空。", nameof(exePath));
        }

        ExePath = Path.GetFullPath(trimmed);
        CommandLine = $"\"{ExePath}\" {MinimizedArgument}";
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        RunKeyPath = runKeyPath;
        ValueName = DefaultValueName;
    }

    /// <summary>注册表里当前存的原始值（不存在为 null）。</summary>
    public string? CurrentValue => _registry.GetValue(ValueName);

    /// <summary>是否已启用且命令行与当前 exe 完全一致（路径比较忽略大小写）。</summary>
    public bool IsEnabled
    {
        get
        {
            var current = _registry.GetValue(ValueName);
            return current is not null
                   && string.Equals(current.Trim(), CommandLine, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>写入 <c>"&lt;exePath&gt;" --minimized</c>，启用开机自启。</summary>
    public void Enable()
    {
        _registry.SetValue(ValueName, CommandLine);
    }

    /// <summary>删除自启值；不存在时静默成功。</summary>
    public void Disable()
    {
        _registry.DeleteValue(ValueName);
    }

    /// <summary>按布尔值启用或禁用。</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Enable();
        }
        else
        {
            Disable();
        }
    }

    private sealed class WindowsRunRegistry : IAutoStartRegistry
    {
        private readonly string _subKeyPath;

        public WindowsRunRegistry(string subKeyPath)
        {
            _subKeyPath = subKeyPath;
        }

        public string? GetValue(string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }

        public void SetValue(string valueName, string data)
        {
            using var key = Registry.CurrentUser.CreateSubKey(_subKeyPath, writable: true);
            if (key is null)
            {
                throw new InvalidOperationException("无法打开或创建注册表键：" + _subKeyPath);
            }

            key.SetValue(valueName, data, RegistryValueKind.String);
        }

        public bool DeleteValue(string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            var existed = key.GetValue(valueName) is not null;
            key.DeleteValue(valueName, throwOnMissingValue: false);
            return existed;
        }
    }
}

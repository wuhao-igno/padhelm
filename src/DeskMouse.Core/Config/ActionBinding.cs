using System.Text.Json;
using System.Text.Json.Serialization;
using DeskMouse.Core.Input;

namespace DeskMouse.Core.Config;

/// <summary>动作绑定的种类。</summary>
public enum ActionKind
{
    /// <summary>不绑定任何动作。</summary>
    None = 0,

    /// <summary>鼠标按键（Left / Right / Middle）。</summary>
    MouseButton = 1,

    /// <summary>键盘按键，值为 <see cref="KeyNameCatalog"/> 的规范键名。</summary>
    Key = 2,

    /// <summary>内置系统动作（例如切换 Windows 触摸键盘）。</summary>
    SystemAction = 3,
}

/// <summary>内置系统动作的种类。</summary>
public enum SystemActionType
{
    /// <summary>未指定。</summary>
    None = 0,

    /// <summary>安全调起/切换 Windows 11 系统触摸键盘（TabTip）。</summary>
    ToggleTouchKeyboard = 1,
}

/// <summary>
/// 一条不可变的手柄按键动作绑定。
/// JSON 中写作字符串，例如 <c>"MouseButton: Left"</c>、<c>"Key: Return"</c>、
/// <c>"SystemAction: ToggleTouchKeyboard"</c>、<c>"None"</c>。
/// 构造请使用 <see cref="Mouse"/>、<see cref="Key(VirtualKeyCode)"/> 或 <see cref="None"/>，确保值已规范化。
/// </summary>
[JsonConverter(typeof(ActionBindingJsonConverter))]
public readonly struct ActionBinding : IEquatable<ActionBinding>
{
    private readonly ActionKind _kind;
    private readonly string? _value;

    private ActionBinding(ActionKind kind, string value)
    {
        _kind = kind;
        _value = value;
    }

    /// <summary>动作种类。</summary>
    public ActionKind Kind => _kind;

    /// <summary>规范化后的动作值：鼠标键名或键盘规范键名；None 时为空字符串。</summary>
    public string Value => _value ?? string.Empty;

    /// <summary>是否为“不绑定”。这也是结构体的默认值。</summary>
    public bool IsNone => _kind == ActionKind.None;

    /// <summary>默认的“不绑定”动作。</summary>
    public static ActionBinding None => default;

    /// <summary>绑定鼠标按键。</summary>
    public static ActionBinding Mouse(MouseButtonKind button)
    {
        if (!Enum.IsDefined(button))
        {
            throw new ArgumentOutOfRangeException(nameof(button), button, "不支持的鼠标按键。");
        }

        return new ActionBinding(ActionKind.MouseButton, button.ToString());
    }

    /// <summary>绑定键盘按键，保存其规范键名。</summary>
    public static ActionBinding Key(VirtualKeyCode key)
    {
        return new ActionBinding(ActionKind.Key, KeyNameCatalog.GetCanonicalName(key));
    }

    /// <summary>按规范键名绑定键盘按键；键名非法时抛出 <see cref="ArgumentException"/>。</summary>
    public static ActionBinding Key(string keyName)
    {
        if (!KeyNameCatalog.TryGetKey(keyName, out var key))
        {
            throw new ArgumentException("不存在的按键名：" + keyName, nameof(keyName));
        }

        return Key(key);
    }

    /// <summary>绑定内置系统动作（例如切换触摸键盘）。</summary>
    public static ActionBinding System(SystemActionType action)
    {
        if (action == SystemActionType.None || !Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "不支持的系统动作。");
        }

        return new ActionBinding(ActionKind.SystemAction, action.ToString());
    }

    /// <summary>尝试取出鼠标按键。只有 Kind 为 MouseButton 且值合法时返回 true。</summary>
    public bool TryGetMouseButton(out MouseButtonKind button)
    {
        button = default;
        if (_kind != ActionKind.MouseButton || string.IsNullOrEmpty(_value))
        {
            return false;
        }

        return Enum.TryParse(_value, ignoreCase: true, out button)
               && Enum.IsDefined(button)
               && !int.TryParse(_value, out _);
    }

    /// <summary>尝试取出键盘按键。只有 Kind 为 Key 且键名合法时返回 true。</summary>
    public bool TryGetKey(out VirtualKeyCode key)
    {
        key = default;
        return _kind == ActionKind.Key && KeyNameCatalog.TryGetKey(_value, out key);
    }

    /// <summary>尝试取出内置系统动作。只有 Kind 为 SystemAction 且值合法时返回 true。</summary>
    public bool TryGetSystemAction(out SystemActionType action)
    {
        action = SystemActionType.None;
        if (_kind != ActionKind.SystemAction || string.IsNullOrEmpty(_value) || int.TryParse(_value, out _))
        {
            return false;
        }

        return Enum.TryParse(_value, ignoreCase: true, out action)
               && action != SystemActionType.None
               && Enum.IsDefined(action);
    }

    /// <summary>该绑定是否完整合法（可以进行注入）。</summary>
    public bool IsValid
    {
        get
        {
            switch (_kind)
            {
                case ActionKind.None:
                    return string.IsNullOrEmpty(_value);
                case ActionKind.MouseButton:
                    return TryGetMouseButton(out _);
                case ActionKind.Key:
                    return TryGetKey(out _);
                case ActionKind.SystemAction:
                    return TryGetSystemAction(out _);
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// 解析 "MouseButton: Left"、"Key: Return" 或 "None" 形式的文本。
    /// 冒号与等号都可作为分隔符，种类和键名均忽略大小写；解析成功后值会规范化为标准键名。
    /// </summary>
    public static bool TryParse(string? text, out ActionBinding binding)
    {
        binding = None;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            binding = None;
            return true;
        }

        var separator = trimmed.IndexOf(':');
        if (separator < 0)
        {
            separator = trimmed.IndexOf('=');
        }

        if (separator <= 0 || separator >= trimmed.Length - 1)
        {
            return false;
        }

        var kindText = trimmed.Substring(0, separator).Trim();
        var valueText = trimmed.Substring(separator + 1).Trim();
        if (valueText.Length == 0)
        {
            return false;
        }

        if (kindText.Equals("MouseButton", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<MouseButtonKind>(valueText, ignoreCase: true, out var button)
                || !Enum.IsDefined(button)
                || int.TryParse(valueText, out _))
            {
                return false;
            }

            binding = Mouse(button);
            return true;
        }

        if (kindText.Equals("Key", StringComparison.OrdinalIgnoreCase))
        {
            if (!KeyNameCatalog.TryGetKey(valueText, out var key))
            {
                return false;
            }

            binding = Key(key);
            return true;
        }

        if (kindText.Equals("SystemAction", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<SystemActionType>(valueText, ignoreCase: true, out var action)
                || action == SystemActionType.None
                || !Enum.IsDefined(action)
                || int.TryParse(valueText, out _))
            {
                return false;
            }

            binding = System(action);
            return true;
        }

        return false;
    }

    /// <summary>构造 <see cref="ActionBinding"/> 的便捷入口；失败时抛出 <see cref="FormatException"/>。</summary>
    public static ActionBinding Parse(string? text)
    {
        if (TryParse(text, out var binding))
        {
            return binding;
        }

        throw new FormatException(
            $"无法解析动作绑定“{text}”，合法格式为 MouseButton: Left / Key: Return / SystemAction: ToggleTouchKeyboard / None。");
    }

    /// <summary>校验文本形式的动作绑定是否合法。</summary>
    public static bool IsValidText(string? text) => TryParse(text, out var binding) && binding.IsValid;

    /// <inheritdoc />
    public override string ToString()
    {
        switch (_kind)
        {
            case ActionKind.None:
                return "None";
            case ActionKind.MouseButton:
                return "MouseButton: " + Value;
            case ActionKind.Key:
                return "Key: " + Value;
            case ActionKind.SystemAction:
                return "SystemAction: " + Value;
            default:
                // 非法枚举值（例如强转得到的值）标注为无效，序列化时会得到空对象并被校验拒绝。
                return "Invalid: " + Value;
        }
    }

    /// <inheritdoc />
    public bool Equals(ActionBinding other)
    {
        return _kind == other._kind && string.Equals(Value, other.Value, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ActionBinding other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_kind, Value);

    /// <summary>== 比较。</summary>
    public static bool operator ==(ActionBinding left, ActionBinding right) => left.Equals(right);

    /// <summary>!= 比较。</summary>
    public static bool operator !=(ActionBinding left, ActionBinding right) => !left.Equals(right);
}

/// <summary>
/// 把 <see cref="ActionBinding"/> 读写为可读的 JSON 字符串，同时兼容
/// <c>{ "kind": "Key", "value": "Return" }</c> 以及 <c>{ "key": "Return" }</c> 等对象写法。
/// 解析失败会抛出 <see cref="JsonException"/>，由 <c>ConfigStore</c> 统一按坏配置处理。
/// </summary>
public sealed class ActionBindingJsonConverter : JsonConverter<ActionBinding>
{
    /// <inheritdoc />
    public override ActionBinding Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
            {
                var text = reader.GetString();
                if (ActionBinding.TryParse(text, out var binding))
                {
                    return binding;
                }

                throw new JsonException(
                    $"无法解析动作绑定“{text}”，合法格式为 MouseButton: Left / Key: Return / SystemAction: ToggleTouchKeyboard / None。");
            }

            case JsonTokenType.StartObject:
            {
                using var document = JsonDocument.ParseValue(ref reader);
                var root = document.RootElement;

                string? kind = null;
                string? value = null;
                string? keyName = null;
                string? mouseName = null;

                foreach (var property in root.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        continue;
                    }

                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new JsonException("动作绑定对象的属性值必须是字符串。");
                    }

                    var name = property.Name;
                    var text = property.Value.GetString();
                    if (name.Equals("kind", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("type", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("action", StringComparison.OrdinalIgnoreCase))
                    {
                        kind = text;
                    }
                    else if (name.Equals("value", StringComparison.OrdinalIgnoreCase))
                    {
                        value = text;
                    }
                    else if (name.Equals("key", StringComparison.OrdinalIgnoreCase))
                    {
                        keyName = text;
                    }
                    else if (name.Equals("mouseButton", StringComparison.OrdinalIgnoreCase)
                             || name.Equals("button", StringComparison.OrdinalIgnoreCase))
                    {
                        mouseName = text;
                    }
                }

                if (!string.IsNullOrWhiteSpace(keyName))
                {
                    if (KeyNameCatalog.TryGetKey(keyName, out var key))
                    {
                        return ActionBinding.Key(key);
                    }

                    throw new JsonException("未知的按键名：" + keyName);
                }

                if (!string.IsNullOrWhiteSpace(mouseName))
                {
                    if (Enum.TryParse<MouseButtonKind>(mouseName, ignoreCase: true, out var button)
                        && Enum.IsDefined(button)
                        && !int.TryParse(mouseName, out _))
                    {
                        return ActionBinding.Mouse(button);
                    }

                    throw new JsonException("未知的鼠标按键：" + mouseName);
                }

                if (kind != null && kind.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    return ActionBinding.None;
                }

                if (kind != null && value != null && ActionBinding.TryParse(kind + ": " + value, out var parsed))
                {
                    return parsed;
                }

                throw new JsonException(
                    "无法识别的动作绑定对象，请使用字符串形式 MouseButton: Left / Key: Return / SystemAction: ToggleTouchKeyboard / None。");
            }

            default:
                throw new JsonException("动作绑定必须是字符串或对象。");
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ActionBinding value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.IsNone ? "None" : value.ToString());
    }
}

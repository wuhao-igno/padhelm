using System.Collections.ObjectModel;

namespace DeskMouse.SteamSync;

/// <summary>规范键名 / 动作与 Steam VDF 之间映射的保真程度。</summary>
public enum SteamKeyMappingKind
{
    /// <summary>可 1:1 精确映射，并且反向查表能回到同一个规范名。</summary>
    Exact,

    /// <summary>Steam 可接受该写法，但回读会规范化为另一个名字（存在别名合并，属有损项）。</summary>
    Lossy,

    /// <summary>未确认合法 token 或 Steam 没有对应语义，本库拒绝写入（不支持项）。</summary>
    Unsupported
}

/// <summary>一条规范动作的映射说明。</summary>
/// <param name="CanonicalAction">规范动作，例如 <c>Key:RightControl</c> 或 <c>MouseButton:Left</c>。</param>
/// <param name="VdfBinding">可写入 VDF binding 的完整字符串；仅 Exact 与部分 Lossy 项有值。</param>
/// <param name="Kind">映射保真程度。</param>
/// <param name="Note">中文说明。</param>
public sealed record SteamKeyMapping(
    string CanonicalAction,
    string? VdfBinding,
    SteamKeyMappingKind Kind,
    string Note);

/// <summary>
/// 规范键名 ↔ Steam VDF binding 字符串的双向查表。
/// 依据本机 Steam 的 <c>controller_base</c> VDF 样本和 <c>steamclient64.dll</c> 内置键名表实查：
/// 右 Ctrl 的 token 是 <c>RIGHT_CONTROL</c>，不是 RIGHT_CTRL / RCTRL；方向键是 <c>UP_ARROW</c> 等；
/// 鼠标键是 <c>mouse_button LEFT/RIGHT/MIDDLE/BACK/FORWARD</c>，滚轮是 <c>mouse_wheel SCROLL_UP/SCROLL_DOWN</c>。
/// 不在 Exact 表里的规范动作一律视为不支持，不会猜测写入。
/// </summary>
public static class SteamKeyTokenMap
{
    private const string ExactNote = "已在本机 Steam VDF 样本 / 客户端键名表核对，可 1:1 精确映射。";
    private const string KeyPressPrefix = "key_press ";
    private const string MouseButtonPrefix = "mouse_button ";
    private const string MouseWheelPrefix = "mouse_wheel ";

    private static readonly Dictionary<string, SteamKeyMapping> MappingByCanonical;

    static SteamKeyTokenMap()
    {
        var keyPairs = new List<(string Name, string Token)>
        {
            ("Return", "RETURN"),
            ("Escape", "ESCAPE"),
            ("Backspace", "BACKSPACE"),
            ("Tab", "TAB"),
            ("Space", "SPACE"),
            ("CapsLock", "CAPSLOCK"),
            ("PrintScreen", "PRINT_SCREEN"),
            ("ScrollLock", "SCROLL_LOCK"),
            ("Break", "BREAK"),
            ("Insert", "INSERT"),
            ("Home", "HOME"),
            ("PageUp", "PAGE_UP"),
            ("Delete", "DELETE"),
            ("End", "END"),
            ("PageDown", "PAGE_DOWN"),
            ("Up", "UP_ARROW"),
            ("Down", "DOWN_ARROW"),
            ("Left", "LEFT_ARROW"),
            ("Right", "RIGHT_ARROW"),
            ("NumLock", "NUM_LOCK"),
            ("LeftControl", "LEFT_CONTROL"),
            ("LeftShift", "LEFT_SHIFT"),
            ("LeftAlt", "LEFT_ALT"),
            ("LeftWindows", "LEFT_WINDOWS"),
            ("RightControl", "RIGHT_CONTROL"),
            ("RightShift", "RIGHT_SHIFT"),
            ("RightAlt", "RIGHT_ALT"),
            ("RightWindows", "RIGHT_WINDOWS"),
            ("VolumeUp", "VOLUME_UP"),
            ("VolumeDown", "VOLUME_DOWN"),
            ("Mute", "MUTE"),
            ("Play", "PLAY"),
            ("Stop", "STOP"),
            ("NextTrack", "NEXT_TRACK"),
            ("PrevTrack", "PREV_TRACK")
        };

        for (var i = 1; i <= 12; i++)
        {
            keyPairs.Add(($"F{i}", $"F{i}"));
        }

        var keyNameToToken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tokenToKeyName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var canonicalToBinding = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bindingToCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var all = new List<SteamKeyMapping>();
        var byCanonical = new Dictionary<string, SteamKeyMapping>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, token) in keyPairs)
        {
            var canonical = "Key:" + name;
            var binding = KeyPressPrefix + token;
            keyNameToToken[name] = token;
            tokenToKeyName[token] = name;
            AddExact(canonical, binding);
        }

        foreach (var (name, token) in new[]
                 {
                     ("Left", "LEFT"), ("Right", "RIGHT"), ("Middle", "MIDDLE"),
                     // 本机 413080\controller_neptune.vdf 的 Default 预设实际使用了下面两个 mouse_button 值。
                     ("Back", "BACK"), ("Forward", "FORWARD")
                 })
        {
            AddExact("MouseButton:" + name, MouseButtonPrefix + token);
        }

        foreach (var (name, token) in new[]
                 {
                     ("ScrollUp", "SCROLL_UP"), ("ScrollDown", "SCROLL_DOWN")
                 })
        {
            AddExact("MouseWheel:" + name, MouseWheelPrefix + token);
        }

        // 明确的有损项与不支持项：不进入 Exact 反向表，只用于诊断说明。
        var nonExact = new[]
        {
            new SteamKeyMapping(
                "Key:Enter",
                KeyPressPrefix + "RETURN",
                SteamKeyMappingKind.Lossy,
                "Steam 键表同时存在 ENTER 与 RETURN；本库统一写 RETURN，回读只会得到 Key:Return，无法区分两者。"),
            new SteamKeyMapping(
                "Key:Esc",
                KeyPressPrefix + "ESCAPE",
                SteamKeyMappingKind.Lossy,
                "ESC 是 ESCAPE 的别名 token，回读统一得到 Key:Escape。"),
            new SteamKeyMapping(
                "Key:Pause",
                null,
                SteamKeyMappingKind.Unsupported,
                "本机 Steam 键名表只有 BREAK，没有确认 PAUSE token，不做猜测映射。"),
            new SteamKeyMapping(
                "Key:ContextMenu",
                null,
                SteamKeyMappingKind.Unsupported,
                "本机 Steam 键名表没有上下文菜单键的 key_press token。"),
            new SteamKeyMapping(
                "MouseWheel:Left",
                null,
                SteamKeyMappingKind.Unsupported,
                "本机 Steam 键名表只有 SCROLL_UP / SCROLL_DOWN，没有横向滚轮 token。"),
            new SteamKeyMapping(
                "MouseWheel:Right",
                null,
                SteamKeyMappingKind.Unsupported,
                "本机 Steam 键名表只有 SCROLL_UP / SCROLL_DOWN，没有横向滚轮 token。")
        };

        foreach (var entry in nonExact)
        {
            all.Add(entry);
            byCanonical[entry.CanonicalAction] = entry;
        }

        KeyNameToToken = new ReadOnlyDictionary<string, string>(keyNameToToken);
        TokenToKeyName = new ReadOnlyDictionary<string, string>(tokenToKeyName);
        CanonicalActionToBinding = new ReadOnlyDictionary<string, string>(canonicalToBinding);
        BindingToCanonicalAction = new ReadOnlyDictionary<string, string>(bindingToCanonical);
        AllMappings = all.AsReadOnly();
        NonExactMappings = all.Where(m => m.Kind != SteamKeyMappingKind.Exact).ToList().AsReadOnly();
        MappingByCanonical = byCanonical;
        return;

        void AddExact(string canonical, string binding)
        {
            var entry = new SteamKeyMapping(canonical, binding, SteamKeyMappingKind.Exact, ExactNote);
            canonicalToBinding[canonical] = binding;
            bindingToCanonical[binding] = canonical;
            all.Add(entry);
            byCanonical[canonical] = entry;
        }
    }

    /// <summary>规范键名（如 RightControl）→ Steam key_press token（如 RIGHT_CONTROL）。</summary>
    public static IReadOnlyDictionary<string, string> KeyNameToToken { get; }

    /// <summary>Steam key_press token → 规范键名。</summary>
    public static IReadOnlyDictionary<string, string> TokenToKeyName { get; }

    /// <summary>可 1:1 映射的规范动作 → 完整 VDF binding 字符串。</summary>
    public static IReadOnlyDictionary<string, string> CanonicalActionToBinding { get; }

    /// <summary>完整 VDF binding 字符串 → 可 1:1 映射的规范动作（反向表）。</summary>
    public static IReadOnlyDictionary<string, string> BindingToCanonicalAction { get; }

    /// <summary>全部映射说明，先列 Exact，再把 Lossy / Unsupported 列在末尾。</summary>
    public static IReadOnlyList<SteamKeyMapping> AllMappings { get; }

    /// <summary>所有有损 / 不支持的已知项，便于调用方展示告警。</summary>
    public static IReadOnlyList<SteamKeyMapping> NonExactMappings { get; }

    /// <summary>仅当规范动作可 1:1 精确映射时返回 true，并给出完整 VDF binding。</summary>
    public static bool TryMapAction(string? canonicalAction, out string vdfBinding)
    {
        vdfBinding = string.Empty;

        if (string.IsNullOrWhiteSpace(canonicalAction))
        {
            return false;
        }

        if (CanonicalActionToBinding.TryGetValue(canonicalAction.Trim(), out var found))
        {
            vdfBinding = found;
            return true;
        }

        return false;
    }

    /// <summary>把规范动作映射为完整 VDF binding 字符串；未知、有损或不支持时抛出 ArgumentException。</summary>
    public static string MapAction(string canonicalAction)
    {
        ArgumentNullException.ThrowIfNull(canonicalAction);

        if (TryMapAction(canonicalAction, out var binding))
        {
            return binding;
        }

        if (TryDescribe(canonicalAction, out var known))
        {
            throw new ArgumentException(
                $"规范动作 \"{canonicalAction}\" 不能 1:1 映射（{known.Kind}）：{known.Note}",
                nameof(canonicalAction));
        }

        throw new ArgumentException($"未知的规范动作 \"{canonicalAction}\"。", nameof(canonicalAction));
    }

    /// <summary>
    /// 把 VDF binding 字符串反向解析为规范动作。
    /// 允许 binding 末尾带 Steam 的显示标签（例如 <c>key_press LEFT_ALT, Alt-Tab</c>，以及
    /// 413080 实际文件里的 <c>key_press LEFT_ALT #232323 #E4E4E4</c> 颜色标注），标签不参与语义；
    /// 仅 Exact 项会命中，Lossy / Unsupported 不会命中。
    /// </summary>
    public static bool TryMapBinding(string? vdfBinding, out string canonicalAction)
    {
        canonicalAction = string.Empty;

        if (string.IsNullOrWhiteSpace(vdfBinding))
        {
            return false;
        }

        var normalized = NormalizeBinding(vdfBinding);
        if (BindingToCanonicalAction.TryGetValue(normalized, out var found))
        {
            canonicalAction = found;
            return true;
        }

        // 本机真实 413080 布局使用空格 + #RRGGBB 颜色标注作为绑定显示后缀：
        // "key_press LEFT_ALT #232323 #E4E4E4"。只剥掉 " #" 之后的部分再查 Exact 表。
        var colorAnnotation = normalized.IndexOf(" #", StringComparison.Ordinal);
        if (colorAnnotation > 0 &&
            BindingToCanonicalAction.TryGetValue(normalized[..colorAnnotation].TrimEnd(), out found))
        {
            canonicalAction = found;
            return true;
        }

        return false;
    }

    /// <summary>把 VDF binding 反向解析为规范动作；找不到时抛出 ArgumentException。</summary>
    public static string MapBinding(string vdfBinding)
    {
        ArgumentNullException.ThrowIfNull(vdfBinding);

        if (TryMapBinding(vdfBinding, out var canonical))
        {
            return canonical;
        }

        throw new ArgumentException($"无法把 VDF binding \"{vdfBinding}\" 1:1 映射为规范动作。", nameof(vdfBinding));
    }

    /// <summary>查询规范动作的映射说明（包括 Lossy / Unsupported / Exact）。</summary>
    public static bool TryDescribe(string? canonicalAction, out SteamKeyMapping mapping)
    {
        if (!string.IsNullOrWhiteSpace(canonicalAction) &&
            MappingByCanonical.TryGetValue(canonicalAction.Trim(), out var found))
        {
            mapping = found;
            return true;
        }

        mapping = null!;
        return false;
    }

    /// <summary>规范键名（可带或不带 "Key:" 前缀）→ key_press token；只查 Exact 键。</summary>
    public static bool TryGetKeyPressToken(string? canonicalKeyName, out string token)
    {
        token = string.Empty;

        if (string.IsNullOrWhiteSpace(canonicalKeyName))
        {
            return false;
        }

        var name = canonicalKeyName.Trim();
        if (name.StartsWith("Key:", StringComparison.OrdinalIgnoreCase))
        {
            name = name[4..];
        }

        if (KeyNameToToken.TryGetValue(name, out var found))
        {
            token = found;
            return true;
        }

        return false;
    }

    /// <summary>Steam key_press token → 规范键名（不带 "Key:" 前缀）；只查 Exact 键。</summary>
    public static bool TryGetCanonicalKeyName(string? steamToken, out string canonicalKeyName)
    {
        canonicalKeyName = string.Empty;

        if (string.IsNullOrWhiteSpace(steamToken))
        {
            return false;
        }

        if (TokenToKeyName.TryGetValue(steamToken.Trim(), out var found))
        {
            canonicalKeyName = found;
            return true;
        }

        return false;
    }

    private static string NormalizeBinding(string binding)
    {
        var comma = binding.IndexOf(',');
        var first = comma >= 0 ? binding[..comma] : binding;
        var parts = first.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }
}

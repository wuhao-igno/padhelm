namespace DeskMouse.Core.Input.Vhf;

/// <summary>
/// 维护当前 VHF 虚拟键盘的按下状态（8 个修饰位 + 6KRO 键码槽位），
/// 生成符合 Boot 兼容键盘描述符（Report ID = 0x01，共 9 字节）的 HID 输入报告。
/// <para>同一键重复按下保持幂等；支持按住超过 6 键时保留顺序，释放前 6 键中的任意一键后自动补位。</para>
/// </summary>
public sealed class KeyboardStateTracker
{
    private readonly List<byte> _activeUsages = new();
    private byte _modifiers;

    /// <summary>当前生效的 8-bit 修饰键位图。</summary>
    public byte Modifiers => _modifiers;

    /// <summary>当前处于按下状态的非修饰键个数。</summary>
    public int ActiveKeyCount => _activeUsages.Count;

    /// <summary>是否有任意修饰键或普通键处于按下状态。</summary>
    public bool HasAnyPressed => _modifiers != 0 || _activeUsages.Count > 0;

    /// <summary>获取当前所有按住的普通键 Usage ID（按按下顺序）。</summary>
    public IReadOnlyList<byte> GetActiveKeyUsages() => _activeUsages.ToArray();

    /// <summary>
    /// 按下或抬起一个虚拟键；仅当映射存在且报告状态实际变化时返回 true。
    /// </summary>
    public bool UpdateKey(VirtualKeyCode key, bool down)
    {
        if (!HidUsageMap.TryMap(key, out var mapping))
        {
            return false;
        }

        if (mapping.IsModifier)
        {
            var next = down
                ? (byte)(_modifiers | mapping.ModifierBit)
                : (byte)(_modifiers & ~mapping.ModifierBit);
            if (next == _modifiers)
            {
                return false;
            }

            _modifiers = next;
            return true;
        }

        if (down)
        {
            if (_activeUsages.Contains(mapping.UsageId))
            {
                return false;
            }

            _activeUsages.Add(mapping.UsageId);
            return true;
        }

        return _activeUsages.Remove(mapping.UsageId);
    }

    /// <summary>按下指定虚拟键；状态有变化时返回 true。</summary>
    public bool KeyDown(VirtualKeyCode key) => UpdateKey(key, down: true);

    /// <summary>抬起指定虚拟键；状态有变化时返回 true。</summary>
    public bool KeyUp(VirtualKeyCode key) => UpdateKey(key, down: false);

    /// <summary>清空全部按住的修饰键与普通键。</summary>
    public void ReleaseAll()
    {
        _modifiers = 0;
        _activeUsages.Clear();
    }

    /// <summary>将当前键盘状态写入 9 字节 HID 报告缓冲区（超出 6 键的部分按 6KRO 截断）。</summary>
    public void BuildReport(Span<byte> destination)
    {
        var slotCount = Math.Min(_activeUsages.Count, VhfProtocol.MaxKeyboardKeys);
        Span<byte> slots = stackalloc byte[VhfProtocol.MaxKeyboardKeys];
        for (var i = 0; i < slotCount; i++)
        {
            slots[i] = _activeUsages[i];
        }

        VhfProtocol.BuildKeyboardReport(_modifiers, slots[..slotCount], destination);
    }

    /// <summary>生成新的 9 字节 HID 键盘输入报告。</summary>
    public byte[] ToReportBytes()
    {
        var report = new byte[VhfProtocol.KeyboardReportSize];
        BuildReport(report);
        return report;
    }
}

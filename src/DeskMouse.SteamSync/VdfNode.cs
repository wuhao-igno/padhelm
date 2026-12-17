namespace DeskMouse.SteamSync;

/// <summary>
/// Valve KeyValues（KV1）文本格式的通用节点。
/// 同一父节点下的子节点用有序列表保存，所以重复键（Steam 桌面布局里大量出现的
/// group、preset、binding、Full_Press 等）以及它们的原始顺序都不会丢失。
/// </summary>
public sealed class VdfNode
{
    /// <summary>创建一个节点。<paramref name="value"/> 为 null 时表示块节点（花括号）；空字符串仍是标量。</summary>
    public VdfNode(string key, string? value = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        Key = key;
        Value = value;
    }

    /// <summary>节点键名。</summary>
    public string Key { get; set; }

    /// <summary>标量节点的值；为 null 表示块节点。</summary>
    public string? Value { get; set; }

    /// <summary>子节点，按原始出现顺序排列，允许重复键。</summary>
    public List<VdfNode> Children { get; } = new();

    /// <summary>可选的 KV1 平台条件（例如 <c>$WIN32</c>），不含外层方括号。</summary>
    public string? Condition { get; set; }

    /// <summary>是否为块节点。</summary>
    public bool IsBlock => Value is null;

    /// <summary>是否为标量节点。</summary>
    public bool IsScalar => Value is not null;

    /// <summary>追加一个已经创建好的子节点。</summary>
    public VdfNode Add(VdfNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        Children.Add(child);
        return this;
    }

    /// <summary>追加一个标量子节点。</summary>
    public VdfNode Add(string key, string value)
    {
        Children.Add(new VdfNode(key, value));
        return this;
    }

    /// <summary>追加一个空块并返回该块，便于继续链式添加子节点。</summary>
    public VdfNode AddBlock(string key)
    {
        var block = new VdfNode(key);
        Children.Add(block);
        return block;
    }

    /// <summary>按原始顺序返回键名精确等于 <paramref name="key"/> 的所有直接子节点。</summary>
    public IEnumerable<VdfNode> FindAll(string key) =>
        Children.Where(child => string.Equals(child.Key, key, StringComparison.Ordinal));

    /// <summary>返回第一个同名直接子节点；不存在时返回 null。</summary>
    public VdfNode? Find(string key) => FindAll(key).FirstOrDefault();

    /// <summary>返回第一个同名块节点；不存在时返回 null。</summary>
    public VdfNode? FindBlock(string key) => FindAll(key).FirstOrDefault(child => child.IsBlock);

    /// <summary>返回第一个同名标量节点的值；不存在或同名节点都是块时返回 null。</summary>
    public string? GetScalar(string key) =>
        FindAll(key).FirstOrDefault(child => child.IsScalar)?.Value;

    /// <summary>返回第一个同名块；不存在时在末尾追加一个新块。</summary>
    public VdfNode GetOrAddBlock(string key)
    {
        var block = FindBlock(key);
        if (block is not null)
        {
            return block;
        }

        block = new VdfNode(key);
        Children.Add(block);
        return block;
    }

    /// <summary>
    /// 设置同名标量的值：优先修改第一个同名标量，没有则追加到末尾。
    /// 这里不会删除其他同名节点，避免破坏重复键结构。
    /// </summary>
    public void SetScalar(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        var node = FindAll(key).FirstOrDefault(child => child.IsScalar);
        if (node is not null)
        {
            node.Value = value;
        }
        else
        {
            Children.Add(new VdfNode(key, value));
        }
    }

    /// <summary>深拷贝整棵子树，保留重复键、顺序和可选条件。</summary>
    public VdfNode Clone()
    {
        var copy = new VdfNode(Key, Value) { Condition = Condition };
        foreach (var child in Children)
        {
            copy.Children.Add(child.Clone());
        }

        return copy;
    }

    /// <summary>逐层比较键名、值、条件与子节点的顺序，判断两棵 AST 是否完全等价。</summary>
    public bool DeepEquals(VdfNode? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        if (!string.Equals(Key, other.Key, StringComparison.Ordinal) ||
            !string.Equals(Value, other.Value, StringComparison.Ordinal) ||
            !string.Equals(Condition, other.Condition, StringComparison.Ordinal) ||
            Children.Count != other.Children.Count)
        {
            return false;
        }

        for (var i = 0; i < Children.Count; i++)
        {
            if (!Children[i].DeepEquals(other.Children[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>深度优先枚举所有后代节点（不包含自身），顺序与文件一致。</summary>
    public IEnumerable<VdfNode> Descendants()
    {
        foreach (var child in Children)
        {
            yield return child;
            foreach (var descendant in child.Descendants())
            {
                yield return descendant;
            }
        }
    }
}

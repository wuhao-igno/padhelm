using System.Text;

namespace DeskMouse.SteamSync;

/// <summary>VDF 文本解析失败时抛出，带 1 起始的行号、列号和字符位置。</summary>
public sealed class VdfParseException : Exception
{
    public VdfParseException(string message, int line, int column, int position)
        : base($"{message}（第 {line} 行，第 {column} 列）")
    {
        Line = line;
        Column = column;
        Position = position;
    }

    /// <summary>出错位置所在行，从 1 开始。</summary>
    public int Line { get; }

    /// <summary>出错位置所在列，从 1 开始。</summary>
    public int Column { get; }

    /// <summary>出错位置在输入字符串里的字符索引，从 0 开始。</summary>
    public int Position { get; }
}

/// <summary>一个 KV1 文档。Valve 的常规文件只有一个根节点，格式本身允许 0 个或多个根节点。</summary>
public sealed class VdfDocument
{
    /// <summary>按原始出现顺序保存的根节点。</summary>
    public List<VdfNode> Roots { get; } = new();
}

/// <summary>
/// Valve KeyValues（KV1）文本格式解析器与序列化器。
/// 关键约束：使用有序树而不是字典，重复键和出现顺序在解析、往返序列化后保持不变。
/// 支持 UTF-8 BOM、反斜杠转义、<c>//</c> 行注释、<c>/* */</c> 块注释、空块、未加引号的 token
/// 以及可选的 <c>[$WIN32]</c> 条件标记。
/// </summary>
public static class VdfParser
{
    /// <summary>解析只包含一个根节点的 VDF 文本。</summary>
    public static VdfNode Parse(string text)
    {
        var document = ParseDocument(text);
        if (document.Roots.Count == 0)
        {
            throw new VdfParseException("VDF 文档为空，未找到根节点", 1, 1, 0);
        }

        if (document.Roots.Count > 1)
        {
            throw new VdfParseException(
                $"VDF 文档存在 {document.Roots.Count} 个根节点，Parse 只接受单根节点；多根请改用 ParseDocument",
                1,
                1,
                0);
        }

        return document.Roots[0];
    }

    /// <summary>解析可能包含多个根节点的 VDF 文本。</summary>
    public static VdfDocument ParseDocument(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new Cursor(text).ParseDocument();
    }

    /// <summary>以 UTF-8（自动识别 BOM）读取并解析文件；只读，不会改动文件。</summary>
    public static VdfNode ParseFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // detectEncodingFromByteOrderMarks 让 UTF-8 BOM / UTF-16 BOM 都能正确识别。
        using var reader = new StreamReader(
            path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
            detectEncodingFromByteOrderMarks: true);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>把 AST 序列化成标准缩进的 VDF 文本（使用制表符缩进，UTF-8 友好的无 BOM 字符串）。</summary>
    public static string Serialize(VdfNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var builder = new StringBuilder();
        WriteNode(builder, root, 0);
        return builder.ToString();
    }

    /// <summary>序列化一个可能包含多个根节点的文档。</summary>
    public static string SerializeDocument(VdfDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var builder = new StringBuilder();
        foreach (var root in document.Roots)
        {
            WriteNode(builder, root, 0);
        }

        return builder.ToString();
    }

    private static void WriteNode(StringBuilder builder, VdfNode node, int depth)
    {
        for (var i = 0; i < depth; i++)
        {
            builder.Append('\t');
        }

        builder.Append('"').Append(Escape(node.Key)).Append('"');

        if (node.IsScalar)
        {
            builder.Append("\t\t\"").Append(Escape(node.Value!)).Append('"');
            if (node.Condition is not null)
            {
                builder.Append(" [").Append(node.Condition).Append(']');
            }

            builder.Append('\n');
            return;
        }

        if (node.Condition is not null)
        {
            builder.Append(" [").Append(node.Condition).Append(']');
        }

        builder.Append('\n');
        for (var i = 0; i < depth; i++)
        {
            builder.Append('\t');
        }

        builder.Append("{\n");
        foreach (var child in node.Children)
        {
            WriteNode(builder, child, depth + 1);
        }

        for (var i = 0; i < depth; i++)
        {
            builder.Append('\t');
        }

        builder.Append("}\n");
    }

    private static string Escape(string value)
    {
        StringBuilder? builder = null;

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            string? replacement = c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => null
            };

            if (replacement is null)
            {
                builder?.Append(c);
                continue;
            }

            builder ??= new StringBuilder(value.Length + 8).Append(value, 0, i);
            builder.Append(replacement);
        }

        return builder?.ToString() ?? value;
    }

    private sealed class Cursor
    {
        private readonly string _text;
        private readonly int _length;
        private int _index;

        public Cursor(string text)
        {
            _text = text;
            _length = text.Length;
        }

        public VdfDocument ParseDocument()
        {
            // 容错：即使调用方没有用 StreamReader 去 BOM，字符串开头的 U+FEFF 也直接跳过。
            if (_length > 0 && _text[0] == '\uFEFF')
            {
                _index = 1;
            }

            var document = new VdfDocument();
            SkipTrivia();

            while (_index < _length)
            {
                if (_text[_index] == '}')
                {
                    throw Error("根层级出现多余的右花括号 '}'", _index);
                }

                document.Roots.Add(ParseNode());
                SkipTrivia();
            }

            return document;
        }

        private VdfNode ParseNode()
        {
            var keyPosition = _index;
            var key = ReadToken();
            SkipTrivia();

            var condition = TryReadCondition();
            if (condition is not null)
            {
                SkipTrivia();
            }

            if (_index < _length && _text[_index] == '{')
            {
                _index++;
                var block = new VdfNode(key) { Condition = condition };
                ParseBlockInto(block, keyPosition);

                SkipTrivia();
                var trailingCondition = TryReadCondition();
                if (trailingCondition is not null)
                {
                    if (block.Condition is not null)
                    {
                        throw Error($"键 \"{key}\" 出现了两个条件标记", _index);
                    }

                    block.Condition = trailingCondition;
                }

                return block;
            }

            if (_index >= _length || _text[_index] == '}')
            {
                throw Error($"键 \"{key}\" 缺少值或块", keyPosition);
            }

            var value = ReadToken();
            var scalar = new VdfNode(key, value) { Condition = condition };

            SkipTrivia();
            var tailCondition = TryReadCondition();
            if (tailCondition is not null)
            {
                if (scalar.Condition is not null)
                {
                    throw Error($"键 \"{key}\" 出现了两个条件标记", _index);
                }

                scalar.Condition = tailCondition;
            }

            return scalar;
        }

        private void ParseBlockInto(VdfNode block, int openingKeyPosition)
        {
            while (true)
            {
                SkipTrivia();

                if (_index >= _length)
                {
                    throw Error($"块 \"{block.Key}\" 缺少对应的右花括号 '}}'", openingKeyPosition);
                }

                if (_text[_index] == '}')
                {
                    _index++;
                    return;
                }

                if (_text[_index] == '{')
                {
                    throw Error("此处出现没有键名的左花括号 '{'", _index);
                }

                block.Children.Add(ParseNode());
            }
        }

        /// <summary>读取一个带引号或不带引号的 token（键名或标量值）。</summary>
        private string ReadToken()
        {
            if (_index >= _length)
            {
                throw Error("意外的文件结尾，期望键名或值", _index);
            }

            var c = _text[_index];
            if (c == '{')
            {
                throw Error("此处不应出现左花括号 '{'，缺少键名", _index);
            }

            if (c == '}')
            {
                throw Error("此处不应出现右花括号 '}'，缺少键名或值", _index);
            }

            return c == '"' ? ReadQuotedString() : ReadUnquotedToken();
        }

        private string ReadQuotedString()
        {
            var start = _index;
            _index++; // 跳过起始双引号
            var builder = new StringBuilder();

            while (_index < _length)
            {
                var c = _text[_index++];

                if (c == '"')
                {
                    return builder.ToString();
                }

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (_index >= _length)
                {
                    throw Error("反斜杠转义不完整，字符串未闭合", start);
                }

                var escaped = _text[_index++];
                switch (escaped)
                {
                    case '"':
                        builder.Append('"');
                        break;
                    case '\\':
                        builder.Append('\\');
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 'r':
                        builder.Append('\r');
                        break;
                    case 't':
                        builder.Append('\t');
                        break;
                    case '\n':
                        // 反斜杠加换行：按 KV1 文本的续行处理，丢弃换行本身。
                        break;
                    case '\r':
                        if (_index < _length && _text[_index] == '\n')
                        {
                            _index++;
                        }

                        break;
                    default:
                        // 未识别的转义保留反斜杠与字符本身，避免静默丢数据。
                        builder.Append('\\').Append(escaped);
                        break;
                }
            }

            throw Error("带引号的字符串未闭合", start);
        }

        private string ReadUnquotedToken()
        {
            var start = _index;

            while (_index < _length)
            {
                var c = _text[_index];
                if (char.IsWhiteSpace(c) || c == '{' || c == '}' || c == '"')
                {
                    break;
                }

                if (c == '/' && _index + 1 < _length &&
                    (_text[_index + 1] == '/' || _text[_index + 1] == '*'))
                {
                    break;
                }

                _index++;
            }

            if (_index == start)
            {
                throw Error("期望非空的键名或值", start);
            }

            return _text.Substring(start, _index - start);
        }

        /// <summary>读取可选的 KV1 条件标记，例如 <c>[$WIN32]</c>；返回值不含方括号。</summary>
        private string? TryReadCondition()
        {
            if (_index >= _length || _text[_index] != '[')
            {
                return null;
            }

            // 只有 '[' 后面（允许空白）跟 '$' 才识别为条件，避免把普通以 '[' 开头的值误吃。
            var lookahead = _index + 1;
            while (lookahead < _length && char.IsWhiteSpace(_text[lookahead]))
            {
                lookahead++;
            }

            if (lookahead >= _length || _text[lookahead] != '$')
            {
                return null;
            }

            var start = _index;
            _index++; // '['
            var builder = new StringBuilder();
            while (_index < _length && _text[_index] != ']')
            {
                builder.Append(_text[_index]);
                _index++;
            }

            if (_index >= _length)
            {
                throw Error("条件标记缺少右方括号 ']'", start);
            }

            _index++; // ']'
            return builder.ToString().Trim();
        }

        private void SkipTrivia()
        {
            while (_index < _length)
            {
                var c = _text[_index];

                if (c == '\uFEFF' || c == '\0' || char.IsWhiteSpace(c))
                {
                    _index++;
                    continue;
                }

                if (c == '/' && _index + 1 < _length && _text[_index + 1] == '/')
                {
                    _index += 2;
                    while (_index < _length && _text[_index] != '\n' && _text[_index] != '\r')
                    {
                        _index++;
                    }

                    continue;
                }

                if (c == '/' && _index + 1 < _length && _text[_index + 1] == '*')
                {
                    var start = _index;
                    _index += 2;
                    var closed = false;
                    while (_index + 1 < _length)
                    {
                        if (_text[_index] == '*' && _text[_index + 1] == '/')
                        {
                            _index += 2;
                            closed = true;
                            break;
                        }

                        _index++;
                    }

                    if (!closed)
                    {
                        throw Error("块注释未闭合", start);
                    }

                    continue;
                }

                break;
            }
        }

        private VdfParseException Error(string message, int position)
        {
            var line = 1;
            var column = 1;

            for (var i = 0; i < position && i < _length; i++)
            {
                if (_text[i] == '\n')
                {
                    line++;
                    column = 1;
                }
                else
                {
                    column++;
                }
            }

            return new VdfParseException(message, line, column, position);
        }
    }
}

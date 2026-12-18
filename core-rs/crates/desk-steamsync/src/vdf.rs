//! Valve KeyValues（KV1）保留重复键顺序的解析器与序列化器。
//!
//! 关键约束：使用 `Vec<VdfNode>` 有序列表存储子节点而非 `HashMap`，
//! 确保 Steam 桌面布局中大量出现的重复键（`group`、`preset`、`binding`、`Full_Press` 等）
//! 以及它们的原始顺序在解析与往返序列化后完全保留。

use std::fs;
use std::path::Path;

use crate::error::{SteamSyncError, VdfParseError};

/// KV1 文本格式的通用 AST 节点。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VdfNode {
    /// 节点键名。
    pub key: String,
    /// 标量节点的值；`None` 表示块节点（花括号），`Some("")` 仍是标量。
    pub value: Option<String>,
    /// 子节点列表，按原始出现顺序排列，允许重复键。
    pub children: Vec<VdfNode>,
    /// 可选的 KV1 平台条件（例如 `$WIN32`），不含外层方括号。
    pub condition: Option<String>,
}

impl VdfNode {
    /// 创建一个空块节点（`value == None`）。
    pub fn block(key: impl Into<String>) -> Self {
        Self {
            key: key.into(),
            value: None,
            children: Vec::new(),
            condition: None,
        }
    }

    /// 创建一个标量节点（`value == Some(...)`）。
    pub fn scalar(key: impl Into<String>, value: impl Into<String>) -> Self {
        Self {
            key: key.into(),
            value: Some(value.into()),
            children: Vec::new(),
            condition: None,
        }
    }

    /// 是否为块节点。
    pub fn is_block(&self) -> bool {
        self.value.is_none()
    }

    /// 是否为标量节点。
    pub fn is_scalar(&self) -> bool {
        self.value.is_some()
    }

    /// 追加一个已构造的子节点。
    pub fn add(&mut self, child: VdfNode) -> &mut Self {
        self.children.push(child);
        self
    }

    /// 追加一个标量子节点。
    pub fn add_scalar(&mut self, key: impl Into<String>, value: impl Into<String>) -> &mut Self {
        self.children.push(VdfNode::scalar(key, value));
        self
    }

    /// 追加一个空块节点并返回其可变引用，便于继续添加子节点。
    pub fn add_block(&mut self, key: impl Into<String>) -> &mut VdfNode {
        self.children.push(VdfNode::block(key));
        // 刚刚 push 了元素，last_mut 必然存在
        self.children.last_mut().expect("刚刚添加的子块必然存在")
    }

    /// 按原始顺序枚举键名精确等于 `key` 的所有直接子节点。
    pub fn find_all<'a>(&'a self, key: &'a str) -> impl Iterator<Item = &'a VdfNode> + 'a {
        self.children.iter().filter(move |child| child.key == key)
    }

    /// 返回第一个同名直接子节点；不存在时返回 `None`。
    pub fn find(&self, key: &str) -> Option<&VdfNode> {
        self.children.iter().find(|child| child.key == key)
    }

    /// 返回第一个同名块节点；不存在时返回 `None`。
    pub fn find_block(&self, key: &str) -> Option<&VdfNode> {
        self.children
            .iter()
            .find(|child| child.key == key && child.is_block())
    }

    /// 返回第一个同名块节点的可变引用；不存在时返回 `None`。
    pub fn find_block_mut(&mut self, key: &str) -> Option<&mut VdfNode> {
        self.children
            .iter_mut()
            .find(|child| child.key == key && child.is_block())
    }

    /// 返回第一个同名标量节点的值；不存在或同名节点都是块时返回 `None`。
    pub fn get_scalar(&self, key: &str) -> Option<&str> {
        self.children
            .iter()
            .find(|child| child.key == key && child.is_scalar())
            .and_then(|child| child.value.as_deref())
    }

    /// 返回第一个同名块的可变引用；不存在时在末尾追加一个新块并返回其可变引用。
    pub fn get_or_add_block(&mut self, key: &str) -> &mut VdfNode {
        if let Some(idx) = self
            .children
            .iter()
            .position(|child| child.key == key && child.is_block())
        {
            return &mut self.children[idx];
        }
        self.add_block(key)
    }

    /// 设置同名标量的值：优先修改第一个同名标量，没有则追加到末尾。
    /// 不会删除其他同名节点，避免破坏重复键结构。
    pub fn set_scalar(&mut self, key: impl Into<String>, value: impl Into<String>) {
        let key = key.into();
        let value = value.into();
        if let Some(node) = self
            .children
            .iter_mut()
            .find(|child| child.key == key && child.is_scalar())
        {
            node.value = Some(value);
        } else {
            self.children.push(VdfNode::scalar(key, value));
        }
    }

    /// 逐层比较键名、值、条件与子节点的顺序，判断两棵 AST 是否完全等价。
    pub fn deep_equals(&self, other: &VdfNode) -> bool {
        if self.key != other.key
            || self.value != other.value
            || self.condition != other.condition
            || self.children.len() != other.children.len()
        {
            return false;
        }
        self.children
            .iter()
            .zip(other.children.iter())
            .all(|(a, b)| a.deep_equals(b))
    }

    /// 深度优先收集所有后代节点（不包含自身），顺序与文件一致。
    pub fn descendants(&self) -> Vec<&VdfNode> {
        let mut out = Vec::new();
        collect_descendants(self, &mut out);
        out
    }
}

fn collect_descendants<'a>(node: &'a VdfNode, out: &mut Vec<&'a VdfNode>) {
    for child in &node.children {
        out.push(child);
        collect_descendants(child, out);
    }
}

/// 一个 KV1 文档。Valve 常规文件仅含一个根节点，格式本身允许 0 个或多个根节点。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct VdfDocument {
    /// 按原始出现顺序保存的根节点列表。
    pub roots: Vec<VdfNode>,
}

/// 解析只包含一个根节点的 VDF 文本。
pub fn parse(text: &str) -> Result<VdfNode, VdfParseError> {
    let mut document = parse_document(text)?;
    if document.roots.is_empty() {
        return Err(VdfParseError::new("VDF 文档为空，未找到根节点", 1, 1, 0));
    }
    if document.roots.len() > 1 {
        return Err(VdfParseError::new(
            format!(
                "VDF 文档存在 {} 个根节点，parse 只接受单根节点；多根请改用 parse_document",
                document.roots.len()
            ),
            1,
            1,
            0,
        ));
    }
    Ok(document.roots.remove(0))
}

/// 解析可能包含多个根节点的 VDF 文本。
pub fn parse_document(text: &str) -> Result<VdfDocument, VdfParseError> {
    Cursor::new(text).parse_document()
}

/// 以 UTF-8（自动识别 UTF-8 / UTF-16 BOM）只读读取并解析 VDF 文件。
pub fn parse_file(path: impl AsRef<Path>) -> Result<VdfNode, SteamSyncError> {
    let path_ref = path.as_ref();
    let bytes = fs::read(path_ref).map_err(|source| SteamSyncError::Io {
        path: path_ref.to_path_buf(),
        source,
    })?;
    let text = decode_text_with_bom(&bytes);
    Ok(parse(&text)?)
}

/// 将带或不带 BOM 的字节序列解码为字符串。
fn decode_text_with_bom(bytes: &[u8]) -> String {
    if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        return String::from_utf8_lossy(&bytes[3..]).into_owned();
    }
    if bytes.starts_with(&[0xFF, 0xFE]) && bytes.len() >= 2 {
        let u16s: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .copied()
            .map(u16::from_le_bytes)
            .collect();
        return String::from_utf16_lossy(&u16s);
    }
    if bytes.starts_with(&[0xFE, 0xFF]) && bytes.len() >= 2 {
        let u16s: Vec<u16> = bytes[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .copied()
            .map(u16::from_be_bytes)
            .collect();
        return String::from_utf16_lossy(&u16s);
    }
    String::from_utf8_lossy(bytes).into_owned()
}

/// 把 AST 序列化为标准 Steam KV1 文本（LF 换行、Tab 缩进、键值间双 Tab `\t\t`）。
pub fn serialize(root: &VdfNode) -> String {
    let mut out = String::new();
    write_node(&mut out, root, 0);
    out
}

/// 序列化可能包含多个根节点的文档。
pub fn serialize_document(document: &VdfDocument) -> String {
    let mut out = String::new();
    for root in &document.roots {
        write_node(&mut out, root, 0);
    }
    out
}

fn write_node(out: &mut String, node: &VdfNode, depth: usize) {
    for _ in 0..depth {
        out.push('\t');
    }
    out.push('"');
    push_escaped(out, &node.key);
    out.push('"');

    if let Some(val) = &node.value {
        out.push_str("\t\t\"");
        push_escaped(out, val);
        out.push('"');
        if let Some(cond) = &node.condition {
            out.push_str(" [");
            out.push_str(cond);
            out.push(']');
        }
        out.push('\n');
        return;
    }

    if let Some(cond) = &node.condition {
        out.push_str(" [");
        out.push_str(cond);
        out.push(']');
    }
    out.push('\n');

    for _ in 0..depth {
        out.push('\t');
    }
    out.push_str("{\n");
    for child in &node.children {
        write_node(out, child, depth + 1);
    }
    for _ in 0..depth {
        out.push('\t');
    }
    out.push_str("}\n");
}

fn push_escaped(out: &mut String, value: &str) {
    for ch in value.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            _ => out.push(ch),
        }
    }
}

struct Cursor<'a> {
    text: &'a str,
    pos: usize,
}

impl<'a> Cursor<'a> {
    fn new(text: &'a str) -> Self {
        Self { text, pos: 0 }
    }

    fn peek(&self) -> Option<char> {
        self.text[self.pos..].chars().next()
    }

    fn next_char(&mut self) -> Option<char> {
        let ch = self.peek()?;
        self.pos += ch.len_utf8();
        Some(ch)
    }

    fn starts_with(&self, pat: &str) -> bool {
        self.text[self.pos..].starts_with(pat)
    }

    fn parse_document(&mut self) -> Result<VdfDocument, VdfParseError> {
        // 容错：字符串开头存在 U+FEFF BOM 时直接跳过。
        if self.peek() == Some('\u{FEFF}') {
            self.next_char();
        }

        let mut document = VdfDocument::default();
        self.skip_trivia()?;

        while let Some(ch) = self.peek() {
            if ch == '}' {
                return Err(self.error("根层级出现多余的右花括号 '}'", self.pos));
            }
            document.roots.push(self.parse_node()?);
            self.skip_trivia()?;
        }

        Ok(document)
    }

    fn parse_node(&mut self) -> Result<VdfNode, VdfParseError> {
        let key_position = self.pos;
        let key = self.read_token()?;
        self.skip_trivia()?;

        let mut condition = self.try_read_condition()?;
        if condition.is_some() {
            self.skip_trivia()?;
        }

        if self.peek() == Some('{') {
            self.next_char();
            let mut block = VdfNode::block(key);
            block.condition = condition;
            self.parse_block_into(&mut block, key_position)?;

            self.skip_trivia()?;
            if let Some(trailing) = self.try_read_condition()? {
                if block.condition.is_some() {
                    return Err(self.error(
                        format!("键 \"{}\" 出现了两个条件标记", block.key),
                        self.pos,
                    ));
                }
                block.condition = Some(trailing);
            }
            return Ok(block);
        }

        match self.peek() {
            None | Some('}') => {
                return Err(self.error(format!("键 \"{key}\" 缺少值或块"), key_position));
            }
            _ => {}
        }

        let value = self.read_token()?;
        self.skip_trivia()?;
        if let Some(tail) = self.try_read_condition()? {
            if condition.is_some() {
                return Err(self.error(
                    format!("键 \"{key}\" 出现了两个条件标记"),
                    self.pos,
                ));
            }
            condition = Some(tail);
        }

        let mut scalar = VdfNode::scalar(key, value);
        scalar.condition = condition;
        Ok(scalar)
    }

    fn parse_block_into(
        &mut self,
        block: &mut VdfNode,
        opening_key_pos: usize,
    ) -> Result<(), VdfParseError> {
        loop {
            self.skip_trivia()?;
            match self.peek() {
                None => {
                    return Err(self.error(
                        format!("块 \"{}\" 缺少对应的右花括号 '}}'", block.key),
                        opening_key_pos,
                    ));
                }
                Some('}') => {
                    self.next_char();
                    return Ok(());
                }
                Some('{') => {
                    return Err(self.error("此处出现没有键名的左花括号 '{'", self.pos));
                }
                Some(_) => {
                    let child = self.parse_node()?;
                    block.children.push(child);
                }
            }
        }
    }

    fn read_token(&mut self) -> Result<String, VdfParseError> {
        match self.peek() {
            None => Err(self.error("意外的文件结尾，期望键名或值", self.pos)),
            Some('{') => Err(self.error("此处不应出现左花括号 '{'，缺少键名", self.pos)),
            Some('}') => Err(self.error("此处不应出现右花括号 '}'，缺少键名或值", self.pos)),
            Some('"') => self.read_quoted_string(),
            Some(_) => self.read_unquoted_token(),
        }
    }

    fn read_quoted_string(&mut self) -> Result<String, VdfParseError> {
        let start = self.pos;
        self.next_char(); // 跳过起始双引号
        let mut out = String::new();

        while let Some(c) = self.next_char() {
            if c == '"' {
                return Ok(out);
            }
            if c != '\\' {
                out.push(c);
                continue;
            }

            let Some(escaped) = self.next_char() else {
                return Err(self.error("反斜杠转义不完整，字符串未闭合", start));
            };

            match escaped {
                '"' => out.push('"'),
                '\\' => out.push('\\'),
                'n' => out.push('\n'),
                'r' => out.push('\r'),
                't' => out.push('\t'),
                '\n' => {
                    // 反斜杠加换行：按 KV1 文本续行处理，丢弃换行本身。
                }
                '\r' => {
                    if self.peek() == Some('\n') {
                        self.next_char();
                    }
                }
                other => {
                    // 未识别的转义保留反斜杠与字符本身，避免静默丢数据。
                    out.push('\\');
                    out.push(other);
                }
            }
        }

        Err(self.error("带引号的字符串未闭合", start))
    }

    fn read_unquoted_token(&mut self) -> Result<String, VdfParseError> {
        let start = self.pos;
        while let Some(c) = self.peek() {
            if c.is_whitespace() || c == '{' || c == '}' || c == '"' {
                break;
            }
            if c == '/' && (self.starts_with("//") || self.starts_with("/*")) {
                break;
            }
            self.next_char();
        }

        if self.pos == start {
            return Err(self.error("期望非空的键名或值", start));
        }

        Ok(self.text[start..self.pos].to_string())
    }

    fn try_read_condition(&mut self) -> Result<Option<String>, VdfParseError> {
        if self.peek() != Some('[') {
            return Ok(None);
        }

        // 只有 '[' 后面（允许空白）紧跟 '$' 才识别为 KV1 条件，避免误吞普通以 '[' 开头的值。
        let rest = &self.text[self.pos + 1..];
        let trimmed_start = rest.trim_start();
        if !trimmed_start.starts_with('$') {
            return Ok(None);
        }

        let start = self.pos;
        self.next_char(); // '['
        let mut inner = String::new();
        let mut closed = false;
        while let Some(c) = self.next_char() {
            if c == ']' {
                closed = true;
                break;
            }
            inner.push(c);
        }

        if !closed {
            return Err(self.error("条件标记缺少右方括号 ']'", start));
        }

        Ok(Some(inner.trim().to_string()))
    }

    fn skip_trivia(&mut self) -> Result<(), VdfParseError> {
        loop {
            match self.peek() {
                None => return Ok(()),
                Some(c) if c == '\u{FEFF}' || c == '\0' || c.is_whitespace() => {
                    self.next_char();
                }
                Some('/') if self.starts_with("//") => {
                    self.pos += 2;
                    while let Some(c) = self.peek() {
                        if c == '\n' || c == '\r' {
                            break;
                        }
                        self.next_char();
                    }
                }
                Some('/') if self.starts_with("/*") => {
                    let start = self.pos;
                    self.pos += 2;
                    let mut closed = false;
                    while self.pos < self.text.len() {
                        if self.starts_with("*/") {
                            self.pos += 2;
                            closed = true;
                            break;
                        }
                        self.next_char();
                    }
                    if !closed {
                        return Err(self.error("块注释未闭合", start));
                    }
                }
                _ => return Ok(()),
            }
        }
    }

    fn error(&self, message: impl Into<String>, byte_pos: usize) -> VdfParseError {
        let clamped = byte_pos.min(self.text.len());
        let mut line = 1usize;
        let mut column = 1usize;
        let mut char_pos = 0usize;

        for ch in self.text[..clamped].chars() {
            char_pos += 1;
            if ch == '\n' {
                line += 1;
                column = 1;
            } else {
                column += 1;
            }
        }

        VdfParseError::new(message, line, column, char_pos)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn duplicate_keys_comments_escapes_empty_blocks_and_roundtrip() {
        let sample = concat!(
            "// 文件头注释：解析时必须忽略\n",
            "\"controller_mappings\"\n",
            "{\n",
            "\t\"title\"\t\t\"重复键与转义测试 // 引号内不是注释\"\n",
            "\t\"binding\"\t\t\"first\"\n",
            "\t\"group\"\n",
            "\t{\n",
            "\t\t\"id\"\t\t\"0\"\n",
            "\t\t\"inputs\"\n",
            "\t\t{\n",
            "\t\t\t\"binding\"\t\t\"a\"\n",
            "\t\t\t\"binding\"\t\t\"b\"\n",
            "\t\t}\n",
            "\t}\n",
            "\t\"group\"\n",
            "\t{\n",
            "\t\t\"id\"\t\t\"1\"\n",
            "\t}\n",
            "\t\"group\"\n",
            "\t{\n",
            "\t\t\"id\"\t\t\"2\"\n",
            "\t}\n",
            "\t\"binding\"\t\t\"second\"\n",
            "\t\"binding\"\t\t\"third\"\n",
            "\t\"empty_block\"\n",
            "\t{\n",
            "\t}\n",
            "\t\"one_line_empty_block\" { }\n",
            "}\n"
        );

        let root = parse(sample).expect("应当成功解析");
        assert_eq!(root.key, "controller_mappings");
        assert_eq!(root.children.len(), 9);
        assert_eq!(
            root.get_scalar("title"),
            Some("重复键与转义测试 // 引号内不是注释")
        );

        let groups: Vec<&VdfNode> = root.find_all("group").collect();
        assert_eq!(groups.len(), 3);
        let group_ids: Vec<&str> = groups
            .iter()
            .filter_map(|g| g.get_scalar("id"))
            .collect();
        assert_eq!(group_ids, vec!["0", "1", "2"]);

        let root_bindings: Vec<&str> = root
            .find_all("binding")
            .filter_map(|b| b.value.as_deref())
            .collect();
        assert_eq!(root_bindings, vec!["first", "second", "third"]);

        let nested_bindings: Vec<&str> = groups[0]
            .find_block("inputs")
            .unwrap()
            .find_all("binding")
            .filter_map(|b| b.value.as_deref())
            .collect();
        assert_eq!(nested_bindings, vec!["a", "b"]);

        let empty_block = root.find("empty_block").unwrap();
        assert!(empty_block.is_block() && empty_block.children.is_empty());
        let one_line_empty = root.find("one_line_empty_block").unwrap();
        assert!(one_line_empty.is_block() && one_line_empty.children.is_empty());
        assert_eq!(root.get_scalar("empty_block"), None);

        let serialized = serialize(&root);
        assert!(serialized.contains("\"empty_block\"\n\t{\n\t}"));
        assert_eq!(serialized.matches("\"group\"").count(), 3);
        assert_eq!(serialized.matches("\"binding\"").count(), 5);

        let reparsed = parse(&serialized).unwrap();
        assert!(reparsed.deep_equals(&root));
        assert_eq!(serialize(&reparsed), serialized);

        let mut clone = root.clone();
        clone.children[1].value = Some("changed".to_string());
        assert_eq!(root.find_all("binding").next().unwrap().value.as_deref(), Some("first"));
        assert!(!clone.deep_equals(&root));
    }

    #[test]
    fn escapes_unquoted_tokens_bom_and_conditions() {
        let escaped_sample = concat!(
            "\"root\"\n",
            "{\n",
            "\t\"quoted\"\t\t\"say \\\"hi\\\" and \\\\ slash\"\n",
            "\t\"empty\"\t\t\"\"\n",
            "\t\"commented\"\t\t\"http://example/a // not comment\"\n",
            "\t\"unquoted\"\t\thello-world\n",
            "\t\"slashy\"\t\t\"a\\\\b\"\n",
            "\t// 这一行是注释，应该被忽略\n",
            "\t\"multi\"\t\t\"line1\\nline2\"\n",
            "\t\"block_comment_target\"\t\t\"ok\" /* 块注释 */\n",
            "\t\"cond\"\t\t\"1\" [$WIN32]\n",
            "}\n"
        );
        let root = parse(escaped_sample).unwrap();
        assert_eq!(root.get_scalar("quoted"), Some("say \"hi\" and \\ slash"));
        assert_eq!(root.get_scalar("empty"), Some(""));
        assert_eq!(
            root.get_scalar("commented"),
            Some("http://example/a // not comment")
        );
        assert_eq!(root.get_scalar("unquoted"), Some("hello-world"));
        assert_eq!(root.get_scalar("slashy"), Some("a\\b"));
        assert_eq!(root.get_scalar("multi"), Some("line1\nline2"));
        assert_eq!(root.get_scalar("block_comment_target"), Some("ok"));
        assert_eq!(
            root.find("cond").unwrap().condition.as_deref(),
            Some("$WIN32")
        );

        let serialized = serialize(&root);
        assert!(serialized.contains("\\\"hi\\\""));
        assert!(serialized.contains("[$WIN32]"));
        assert!(parse(&serialized).unwrap().deep_equals(&root));

        let bom_root = parse("\u{FEFF}\"root\" { \"k\" \"v\" }").unwrap();
        assert_eq!(bom_root.get_scalar("k"), Some("v"));

        let comment_only = parse_document("// 只有注释\n/* 还有块注释 */\n").unwrap();
        assert!(comment_only.roots.is_empty());

        let multi_root = parse_document("\"a\" { \"x\" \"1\" }\n\"b\" {}\n").unwrap();
        assert_eq!(multi_root.roots.len(), 2);
        assert_eq!(
            parse_document(&serialize_document(&multi_root))
                .unwrap()
                .roots
                .len(),
            2
        );
    }

    #[test]
    fn parse_errors_include_chinese_message_and_line_column() {
        let err = parse("\"root\" {\n\t\"a\" \"b\"\n").unwrap_err();
        assert_eq!(err.line, 1);
        assert_eq!(err.column, 1);
        assert!(err.to_string().contains("缺少对应的右花括号"));

        let err2 = parse("\"root\" { \"a\" \"未闭合 }").unwrap_err();
        assert!(err2.to_string().contains("未闭合"));

        assert!(parse("\"root\" { \"a\" \"b\" \"c\" }").is_err());
        assert!(parse("   // 只有注释\n").is_err());
        assert!(parse("\"a\" {}\n\"b\" {}").is_err());
        assert!(parse("\"root\" { } }").is_err());
        assert!(parse("/* 未闭合的块注释").is_err());
    }
}

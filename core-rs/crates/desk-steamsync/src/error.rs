//! `desk-steamsync` 统一错误类型定义（中文错误消息）。

use std::fmt;
use std::path::PathBuf;
use thiserror::Error;

/// VDF 文本解析错误，附带 1 起始行号、列号与 0 起始字符位置。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VdfParseError {
    /// 错误原因描述（不含行列后缀）。
    pub message: String,
    /// 出错位置所在行（从 1 开始）。
    pub line: usize,
    /// 出错位置所在列（从 1 开始）。
    pub column: usize,
    /// 出错位置在输入文本中的字符索引（从 0 开始）。
    pub position: usize,
}

impl VdfParseError {
    /// 创建一个解析错误实例。
    pub fn new(message: impl Into<String>, line: usize, column: usize, position: usize) -> Self {
        Self {
            message: message.into(),
            line,
            column,
            position,
        }
    }
}

impl fmt::Display for VdfParseError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}（第 {} 行，第 {} 列）", self.message, self.line, self.column)
    }
}

impl std::error::Error for VdfParseError {}

/// Steam VDF 同步、映射与只读巡检统一错误。
#[derive(Debug, Error)]
pub enum SteamSyncError {
    /// VDF 语法解析失败。
    #[error("VDF 解析失败：{0}")]
    VdfParse(#[from] VdfParseError),

    /// 文件或目录读写失败。
    #[error("文件读写失败（{path}）：{source}")]
    Io {
        /// 发生错误的文件或目录路径。
        path: PathBuf,
        /// 底层 I/O 错误。
        #[source]
        source: std::io::Error,
    },

    /// 调用参数不合法（如缺失槽位、未知按键、非法文件名等）。
    #[error("{0}")]
    InvalidArgument(String),

    /// Steam 安装目录不存在。
    #[error("Steam 安装目录不存在：{0}")]
    SteamDirNotFound(String),

    /// 未找到必需的真实基线文件（清零模式 fail-closed）。
    #[error("{0}")]
    BaselineNotFound(String),

    /// 状态或模板结构不满足要求。
    #[error("{0}")]
    InvalidState(String),

    /// 写入后回读或 AST 校验失败。
    #[error("{0}")]
    VerificationFailed(String),
}

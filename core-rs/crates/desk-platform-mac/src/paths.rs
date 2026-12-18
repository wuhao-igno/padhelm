//! macOS 路径解析：`~/Library/Application Support/SteamControllerDesk/`。

use std::env;
use std::io;
use std::path::{Path, PathBuf};

/// 默认应用目录名。
pub const APP_DIR_NAME: &str = "SteamControllerDesk";
/// 默认配置文件名。
pub const CONFIG_FILE_NAME: &str = "config.json";
/// 默认运行态文件名。
pub const STATUS_FILE_NAME: &str = "runtime-status.json";

/// 返回默认数据目录：`~/Library/Application Support/SteamControllerDesk`。
pub fn default_data_dir() -> PathBuf {
    if let Some(home) = env::var_os("HOME") {
        let p = PathBuf::from(home);
        if !p.as_os_str().is_empty() {
            return p
                .join("Library")
                .join("Application Support")
                .join(APP_DIR_NAME);
        }
    }
    env::temp_dir().join(APP_DIR_NAME)
}

/// 默认配置文件路径：`~/Library/Application Support/SteamControllerDesk/config.json`。
pub fn default_config_path() -> PathBuf {
    default_data_dir().join(CONFIG_FILE_NAME)
}

/// 默认运行态文件路径：`~/Library/Application Support/SteamControllerDesk/runtime-status.json`。
pub fn default_status_path() -> PathBuf {
    default_data_dir().join(STATUS_FILE_NAME)
}

/// 根据配置路径推导同目录的运行态文件路径。
pub fn status_path_for_config(config_path: &Path) -> PathBuf {
    config_path
        .parent()
        .map(|dir| dir.join(STATUS_FILE_NAME))
        .unwrap_or_else(default_status_path)
}

/// 规范化绝对路径。
pub fn normalize_absolute_path(path: &Path) -> PathBuf {
    std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf())
}

/// 返回当前可执行文件绝对路径。
pub fn default_executable_path() -> io::Result<PathBuf> {
    let exe = env::current_exe()?;
    Ok(normalize_absolute_path(&exe))
}

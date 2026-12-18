//! Linux / SteamOS 路径工具：遵循 XDG 规范，全部数据落在用户主目录，绝不修改 SteamOS 只读根分区。

use std::env;
use std::io;
use std::path::{Path, PathBuf};

/// 默认配置目录名。
pub const APP_DIR_NAME: &str = "steam-controller-desk";
/// 默认配置文件名。
pub const CONFIG_FILE_NAME: &str = "config.json";
/// 默认运行态文件名。
pub const STATUS_FILE_NAME: &str = "runtime-status.json";

/// 返回默认数据目录：`$XDG_CONFIG_HOME/steam-controller-desk`，缺省为 `$HOME/.config/steam-controller-desk`。
pub fn default_data_dir() -> PathBuf {
    if let Some(xdg) = env::var_os("XDG_CONFIG_HOME") {
        let p = PathBuf::from(xdg);
        if !p.as_os_str().is_empty() {
            return p.join(APP_DIR_NAME);
        }
    }
    if let Some(home) = env::var_os("HOME") {
        let p = PathBuf::from(home);
        if !p.as_os_str().is_empty() {
            return p.join(".config").join(APP_DIR_NAME);
        }
    }
    env::temp_dir().join(APP_DIR_NAME)
}

/// 默认配置文件路径：`~/.config/steam-controller-desk/config.json`。
pub fn default_config_path() -> PathBuf {
    default_data_dir().join(CONFIG_FILE_NAME)
}

/// 默认运行态文件路径：`~/.config/steam-controller-desk/runtime-status.json`。
pub fn default_status_path() -> PathBuf {
    default_data_dir().join(STATUS_FILE_NAME)
}

/// 根据配置文件路径推导同目录的运行态文件路径（隔离测试 `--config` 时自动隔离状态文件）。
pub fn status_path_for_config(config_path: &Path) -> PathBuf {
    config_path
        .parent()
        .map(|dir| dir.join(STATUS_FILE_NAME))
        .unwrap_or_else(default_status_path)
}

/// 规范化路径为绝对路径。
pub fn normalize_absolute_path(path: &Path) -> PathBuf {
    std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf())
}

/// 返回当前可执行文件绝对路径（供 `autostart` 生成 systemd ExecStart 使用）。
pub fn default_executable_path() -> io::Result<PathBuf> {
    let exe = env::current_exe()?;
    Ok(normalize_absolute_path(&exe))
}

//! 默认数据目录、配置路径与状态文件路径解析（兼容 `%LOCALAPPDATA%\SteamControllerDesk`）。

use std::env;
use std::path::{Path, PathBuf};

use desk_core::config::ConfigStore;
use desk_core::runtime::RuntimeStatusStore;

/// 返回默认数据目录：`%LOCALAPPDATA%\SteamControllerDesk`。
pub fn default_data_dir() -> PathBuf {
    if let Some(local_app_data) = env::var_os("LOCALAPPDATA") {
        if !local_app_data.is_empty() {
            return PathBuf::from(local_app_data).join(ConfigStore::DEFAULT_FOLDER_NAME);
        }
    }

    if let Some(user_profile) = env::var_os("USERPROFILE") {
        if !user_profile.is_empty() {
            return PathBuf::from(user_profile)
                .join("AppData")
                .join("Local")
                .join(ConfigStore::DEFAULT_FOLDER_NAME);
        }
    }

    PathBuf::from(".").join(ConfigStore::DEFAULT_FOLDER_NAME)
}

/// 返回默认配置文件路径：`%LOCALAPPDATA%\SteamControllerDesk\config.json`。
pub fn default_config_path() -> PathBuf {
    default_data_dir().join(ConfigStore::DEFAULT_FILE_NAME)
}

/// 返回默认运行时状态文件路径：`%LOCALAPPDATA%\SteamControllerDesk\runtime-status.json`。
pub fn default_status_path() -> PathBuf {
    default_data_dir().join(RuntimeStatusStore::DEFAULT_FILE_NAME)
}

/// 按给定配置文件路径推导同目录的 `runtime-status.json` 路径；
/// 若配置文件无父目录则回退默认数据目录。
pub fn status_path_for_config(config_path: &Path) -> PathBuf {
    let parent = config_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .map(Path::to_path_buf)
        .unwrap_or_else(default_data_dir);
    parent.join(RuntimeStatusStore::DEFAULT_FILE_NAME)
}

/// 规范化为绝对路径（纯词法 + current_dir 拼接，不要求目标文件已存在）。
pub fn normalize_absolute_path(path: &Path) -> PathBuf {
    let abs = if path.is_absolute() {
        path.to_path_buf()
    } else {
        env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join(path)
    };

    let mut normalized = PathBuf::new();
    for comp in abs.components() {
        match comp {
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                normalized.pop();
            }
            other => normalized.push(other.as_os_str()),
        }
    }
    normalized
}

/// 解析默认可执行文件路径（当前二进制路径）。
pub fn default_executable_path() -> Result<PathBuf, std::io::Error> {
    env::current_exe().map(|p| normalize_absolute_path(&p))
}

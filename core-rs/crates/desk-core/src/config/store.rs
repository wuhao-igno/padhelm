//! 配置文件加载、原子写入（同目录 `.tmp` + 替换）、坏文件备份与恢复。

use std::fs::{self, File};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use thiserror::Error;

use crate::clock::{format_utc_compact_ms, Clock, SystemClock};
use crate::config::{AppConfig, ConfigMigrations, ConfigValidationError, ConfigValidator, DefaultConfig};

/// 配置存储操作错误。
#[derive(Debug, Error)]
pub enum ConfigStoreError {
    /// 语义校验失败。
    #[error(transparent)]
    Validation(#[from] ConfigValidationError),
    /// 磁盘 I/O 失败。
    #[error("读写配置文件失败：{0}")]
    Io(#[from] std::io::Error),
    /// JSON 序列化失败。
    #[error("序列化配置 JSON 失败：{0}")]
    Serialize(#[from] serde_json::Error),
}

/// 一次配置加载的结果与恢复信息。
#[derive(Debug, Clone, PartialEq)]
pub struct ConfigLoadResult {
    /// 最终生效的配置（合法配置或默认配置）。
    pub config: AppConfig,
    /// 是否从磁盘读取到了合法配置。
    pub loaded_from_disk: bool,
    /// 本次是否写出了默认配置文件（首次启动或坏文件回退）。
    pub created_default_file: bool,
    /// 原配置损坏时备份坏文件并回退默认配置。
    pub recovered_from_corrupt_file: bool,
    /// 坏文件备份的完整路径；未发生恢复时为 `None`。
    pub backup_path: Option<PathBuf>,
    /// 恢复时记录的解析/校验错误描述；正常时为 `None`。
    pub error: Option<String>,
    /// 本次是否把 `schemaVersion=1` 的旧配置无损迁移并写回为最新 `schemaVersion`。
    pub migrated_from_v1: bool,
    /// 本次是否把 `schemaVersion=2` 的旧配置无损迁移并写回为最新 `schemaVersion`。
    pub migrated_from_v2: bool,
}

impl ConfigLoadResult {
    /// 是否回退到了默认配置。
    pub const fn used_default(&self) -> bool {
        self.created_default_file || self.recovered_from_corrupt_file
    }

    /// 本次是否执行了任意版本的配置迁移。
    pub const fn migrated(&self) -> bool {
        self.migrated_from_v1 || self.migrated_from_v2
    }
}

/// 同目录 `.tmp` 刷盘后原子替换目标文件的纯跨平台工具（配置文件与运行时状态共用）。
pub fn write_text_atomic(path: &Path, content: &str) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent)?;
        }
    }

    let tmp_path = temp_path_for(path);
    {
        let mut file = File::create(&tmp_path)?;
        file.write_all(content.as_bytes())?;
        file.sync_all()?;
    }

    // Rust std::fs::rename 在 POSIX 与现代 Windows 上均为同卷原子覆盖语义；
    // 若失败（极端文件系统差异），显式尝试清理后重试一次。
    if let Err(err) = fs::rename(&tmp_path, path) {
        if path.exists() {
            fs::remove_file(path)?;
            fs::rename(&tmp_path, path)?;
        } else {
            let _ = fs::remove_file(&tmp_path);
            return Err(err);
        }
    }

    Ok(())
}

fn temp_path_for(path: &Path) -> PathBuf {
    let mut os = path.as_os_str().to_os_string();
    os.push(".tmp");
    PathBuf::from(os)
}

/// 强类型配置的加载、原子保存与坏文件恢复。
pub struct ConfigStore {
    config_path: PathBuf,
    clock: Arc<dyn Clock>,
}

impl ConfigStore {
    /// 默认配置目录名。
    pub const DEFAULT_FOLDER_NAME: &'static str = "SteamControllerDesk";
    /// 默认配置文件名。
    pub const DEFAULT_FILE_NAME: &'static str = "config.json";

    /// 创建配置存储（使用系统时钟）。
    pub fn new(config_path: impl Into<PathBuf>) -> Self {
        Self::with_clock(config_path, Arc::new(SystemClock::new()))
    }

    /// 创建配置存储并注入自定义时钟（便于测试确定性坏文件备份时间戳）。
    pub fn with_clock(config_path: impl Into<PathBuf>, clock: Arc<dyn Clock>) -> Self {
        Self {
            config_path: config_path.into(),
            clock,
        }
    }

    /// 当前配置文件路径。
    pub fn config_path(&self) -> &Path {
        &self.config_path
    }

    /// 加载配置；首次运行（文件不存在）时写出默认配置。
    /// JSON 解析失败或语义校验失败时：把坏文件备份为 `config.bad-<UTC时间>.json`，
    /// 写出默认配置并返回带恢复信息的结果。
    pub fn load_with_result(&self) -> Result<ConfigLoadResult, ConfigStoreError> {
        if !self.config_path.exists() {
            let created = DefaultConfig::create();
            self.save_core(&created)?;
            return Ok(ConfigLoadResult {
                config: created,
                loaded_from_disk: false,
                created_default_file: true,
                recovered_from_corrupt_file: false,
                backup_path: None,
                error: None,
                migrated_from_v1: false,
                migrated_from_v2: false,
            });
        }

        let text = fs::read_to_string(&self.config_path)?;
        let mut parsed: Option<AppConfig> = None;
        let mut error: Option<String> = None;
        let mut migrated_from_v1 = false;
        let mut migrated_from_v2 = false;

        match AppConfig::from_json_str(&text) {
            Ok(mut cfg) => {
                let (v1, v2) = ConfigMigrations::migrate_to_current(&mut cfg);
                migrated_from_v1 = v1;
                migrated_from_v2 = v2;

                let errors = ConfigValidator::validate(&cfg);
                if errors.is_empty() {
                    parsed = Some(cfg);
                } else {
                    error = Some(errors.join("；"));
                }
            }
            Err(e) => {
                error = Some(e);
            }
        }

        if error.is_some() || parsed.is_none() {
            let backup_path = self.backup_corrupt_file()?;
            let fallback = DefaultConfig::create();
            self.save_core(&fallback)?;
            return Ok(ConfigLoadResult {
                config: fallback,
                loaded_from_disk: false,
                created_default_file: true,
                recovered_from_corrupt_file: true,
                backup_path: Some(backup_path),
                error: Some(error.unwrap_or_else(|| "配置文件无法解析。".to_string())),
                migrated_from_v1: false,
                migrated_from_v2: false,
            });
        }

        let cfg = parsed.expect("已确认 parsed 为 Some");
        if migrated_from_v1 || migrated_from_v2 {
            // 迁移结果无损且通过校验后，立即原子写回最新版本，避免重复迁移。
            self.save_core(&cfg)?;
        }

        Ok(ConfigLoadResult {
            config: cfg,
            loaded_from_disk: true,
            created_default_file: false,
            recovered_from_corrupt_file: false,
            backup_path: None,
            error: None,
            migrated_from_v1,
            migrated_from_v2,
        })
    }

    /// 加载配置并只返回配置对象；恢复细节请用 [`Self::load_with_result`]。
    pub fn load(&self) -> Result<AppConfig, ConfigStoreError> {
        Ok(self.load_with_result()?.config)
    }

    /// 校验并以原子方式保存配置（同目录 `.tmp` 刷盘后替换）。
    /// 配置非法时返回 [`ConfigStoreError::Validation`]，绝不改动原有文件。
    pub fn save(&self, config: &AppConfig) -> Result<(), ConfigStoreError> {
        ConfigValidator::check(config)?;
        self.save_core(config)
    }

    /// 以默认配置覆盖当前配置（先原子保存，再返回新实例）。
    pub fn reset_to_default(&self) -> Result<AppConfig, ConfigStoreError> {
        let defaults = DefaultConfig::create();
        self.save(&defaults)?;
        Ok(defaults)
    }

    fn save_core(&self, config: &AppConfig) -> Result<(), ConfigStoreError> {
        let json = config.to_json_pretty()?;
        write_text_atomic(&self.config_path, &(json + "\n"))?;
        Ok(())
    }

    fn backup_corrupt_file(&self) -> std::io::Result<PathBuf> {
        let directory = self
            .config_path
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or_else(|| Path::new("."));
        let stem = self
            .config_path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("config");
        let ext = self
            .config_path
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| format!(".{e}"))
            .unwrap_or_default();

        let stamp = format_utc_compact_ms(self.clock.utc_now_ms());
        let mut candidate = directory.join(format!("{stem}.bad-{stamp}{ext}"));
        let mut suffix = 1usize;
        while candidate.exists() {
            candidate = directory.join(format!("{stem}.bad-{stamp}-{suffix}{ext}"));
            suffix += 1;
        }

        fs::copy(&self.config_path, &candidate)?;
        Ok(candidate)
    }
}

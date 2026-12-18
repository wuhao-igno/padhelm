//! Steam Deck 桌面模式专属 `systemd --user` 自启管理。
//!
//! 关键设计：unit 绑定 `PartOf=plasma-workspace.target` 与 `WantedBy=plasma-workspace.target`，
//! 确保 **仅在 KDE Plasma 桌面模式启动**；切回 SteamOS 游戏模式（Gamescope / 大屏幕）时
//! 根本不会启动，也不残留后台进程。

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

/// 默认 `systemd --user` 服务名。
pub const DEFAULT_SERVICE_NAME: &str = "desk-mouse.service";

/// 管理 `~/.config/systemd/user/desk-mouse.service` 的桌面模式自启器。
#[derive(Debug, Clone)]
pub struct SystemdUserAutoStart {
    service_name: String,
    exe_path: PathBuf,
    unit_dir: PathBuf,
}

impl SystemdUserAutoStart {
    /// 默认任务/服务名（与 CLI `autostart` 报告字段对齐）。
    pub const DEFAULT_TASK_NAME: &'static str = DEFAULT_SERVICE_NAME;

    /// 使用默认 `~/.config/systemd/user` 创建自启管理器。
    pub fn new(exe_path: impl AsRef<Path>) -> Result<Self, String> {
        let exe = exe_path.as_ref();
        if exe.as_os_str().is_empty() {
            return Err("可执行文件路径不能为空。".to_string());
        }
        let unit_dir = default_systemd_user_dir();
        Ok(Self {
            service_name: DEFAULT_SERVICE_NAME.to_string(),
            exe_path: exe.to_path_buf(),
            unit_dir,
        })
    }

    /// 指定自定义 unit 目录（供离线单测隔离验证）。
    pub fn with_unit_dir(
        exe_path: impl AsRef<Path>,
        unit_dir: impl Into<PathBuf>,
    ) -> Result<Self, String> {
        let exe = exe_path.as_ref();
        if exe.as_os_str().is_empty() {
            return Err("可执行文件路径不能为空。".to_string());
        }
        Ok(Self {
            service_name: DEFAULT_SERVICE_NAME.to_string(),
            exe_path: exe.to_path_buf(),
            unit_dir: unit_dir.into(),
        })
    }

    /// Unit 文件路径。
    pub fn unit_file_path(&self) -> PathBuf {
        self.unit_dir.join(&self.service_name)
    }

    /// 生成 `systemd --user` unit 文本（仅在 `plasma-workspace.target` 下启动）。
    pub fn build_unit_text(&self) -> String {
        let exe_escaped = self.exe_path.to_string_lossy().replace('"', "\\\"");
        format!(
            "[Unit]\n\
Description=Steam Controller DeskMouse Daemon (Desktop Mode Only)\n\
After=plasma-workspace.target\n\
PartOf=plasma-workspace.target\n\
\n\
[Service]\n\
Type=simple\n\
ExecStart=\"{exe_escaped}\" daemon\n\
Restart=on-failure\n\
RestartSec=2\n\
\n\
[Install]\n\
WantedBy=plasma-workspace.target\n"
        )
    }

    /// 查询服务是否已启用（检查 `systemctl --user is-enabled` 或 unit 文件与 symlink）。
    pub fn is_enabled(&self) -> Result<bool, String> {
        if let Ok(output) = Command::new("systemctl")
            .args(["--user", "is-enabled", &self.service_name])
            .output()
        {
            if output.status.success() {
                let text = String::from_utf8_lossy(&output.stdout);
                return Ok(text.trim() == "enabled");
            }
            let text = String::from_utf8_lossy(&output.stdout);
            let trimmed = text.trim();
            if matches!(trimmed, "disabled" | "not-found" | "masked" | "static") {
                return Ok(false);
            }
        }
        // 无 systemd D-Bus 会话时回退检查 wants symlink
        let wants_link = self
            .unit_dir
            .join("plasma-workspace.target.wants")
            .join(&self.service_name);
        Ok(self.unit_file_path().is_file() && wants_link.exists())
    }

    /// 写入 unit 文件并启用（同时在当前桌面会话下启动/重载）。
    pub fn enable(&self) -> Result<(), String> {
        fs::create_dir_all(&self.unit_dir)
            .map_err(|e| format!("无法创建 systemd 用户目录 {}：{e}", self.unit_dir.display()))?;
        let unit_path = self.unit_file_path();
        fs::write(&unit_path, self.build_unit_text())
            .map_err(|e| format!("无法写入 unit 文件 {}：{e}", unit_path.display()))?;

        run_systemctl(&["--user", "daemon-reload"])?;
        run_systemctl(&["--user", "enable", &self.service_name])?;
        Ok(())
    }

    /// 禁用并移除 unit 文件。
    pub fn disable(&self) -> Result<(), String> {
        let _ = run_systemctl(&["--user", "disable", "--now", &self.service_name]);
        let unit_path = self.unit_file_path();
        if unit_path.exists() {
            fs::remove_file(&unit_path)
                .map_err(|e| format!("无法删除 unit 文件 {}：{e}", unit_path.display()))?;
        }
        let _ = run_systemctl(&["--user", "daemon-reload"]);
        Ok(())
    }
}

fn default_systemd_user_dir() -> PathBuf {
    if let Some(xdg) = env::var_os("XDG_CONFIG_HOME") {
        let p = PathBuf::from(xdg);
        if !p.as_os_str().is_empty() {
            return p.join("systemd").join("user");
        }
    }
    if let Some(home) = env::var_os("HOME") {
        return PathBuf::from(home)
            .join(".config")
            .join("systemd")
            .join("user");
    }
    PathBuf::from("/tmp/systemd-user")
}

fn run_systemctl(args: &[&str]) -> Result<(), String> {
    let output = Command::new("systemctl")
        .args(args)
        .output()
        .map_err(|e| format!("调用 systemctl {:?} 失败：{e}", args))?;
    if output.status.success() {
        Ok(())
    } else {
        let stderr = String::from_utf8_lossy(&output.stderr);
        let stdout = String::from_utf8_lossy(&output.stdout);
        Err(format!(
            "systemctl {:?} 退出码 {:?}：{stdout} {stderr}",
            args,
            output.status.code()
        ))
    }
}

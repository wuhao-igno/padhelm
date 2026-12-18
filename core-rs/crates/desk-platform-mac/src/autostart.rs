//! macOS 用户级 `LaunchAgent` 登录自启管理（`~/Library/LaunchAgents/io.github.wuhao-igno.deskmouse.plist`）。

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

/// LaunchAgent Label。
pub const DEFAULT_LAUNCH_AGENT_LABEL: &str = "io.github.wuhao-igno.deskmouse";
/// LaunchAgent 文件名。
pub const DEFAULT_LAUNCH_AGENT_PLIST: &str = "io.github.wuhao-igno.deskmouse.plist";

/// 管理用户级 macOS `LaunchAgent` 的自启器。
#[derive(Debug, Clone)]
pub struct LaunchAgentAutoStart {
    label: String,
    exe_path: PathBuf,
    agents_dir: PathBuf,
}

impl LaunchAgentAutoStart {
    /// 默认任务/服务标识（与 CLI `autostart` 契约对齐）。
    pub const DEFAULT_TASK_NAME: &'static str = DEFAULT_LAUNCH_AGENT_LABEL;

    /// 使用默认 `~/Library/LaunchAgents` 创建自启管理器。
    pub fn new(exe_path: impl AsRef<Path>) -> Result<Self, String> {
        let exe = exe_path.as_ref();
        if exe.as_os_str().is_empty() {
            return Err("可执行文件路径不能为空。".to_string());
        }
        Ok(Self {
            label: DEFAULT_LAUNCH_AGENT_LABEL.to_string(),
            exe_path: exe.to_path_buf(),
            agents_dir: default_launch_agents_dir(),
        })
    }

    /// 指定自定义目录（供离线单测隔离验证）。
    pub fn with_agents_dir(
        exe_path: impl AsRef<Path>,
        agents_dir: impl Into<PathBuf>,
    ) -> Result<Self, String> {
        let exe = exe_path.as_ref();
        if exe.as_os_str().is_empty() {
            return Err("可执行文件路径不能为空。".to_string());
        }
        Ok(Self {
            label: DEFAULT_LAUNCH_AGENT_LABEL.to_string(),
            exe_path: exe.to_path_buf(),
            agents_dir: agents_dir.into(),
        })
    }

    /// plist 文件绝对路径。
    pub fn plist_path(&self) -> PathBuf {
        self.agents_dir.join(DEFAULT_LAUNCH_AGENT_PLIST)
    }

    /// 生成标准的 macOS LaunchAgent XML plist 文本。
    ///
    /// 若指向 `.app` Bundle 内的 SwiftUI 宿主（非 `desk-daemon`），直接拉起 `.app` 主程序；
    /// 若指向裸 `desk-daemon` 二进制，则附带 `daemon` 子命令参数。
    pub fn build_plist_xml(&self) -> String {
        let exe_str = self.exe_path.to_string_lossy();
        let exe_escaped = escape_xml(&exe_str);
        let label_escaped = escape_xml(&self.label);
        let is_daemon = self
            .exe_path
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.eq_ignore_ascii_case("desk-daemon"));

        let args_block = if is_daemon {
            format!("        <string>{exe_escaped}</string>\n        <string>daemon</string>\n")
        } else {
            format!("        <string>{exe_escaped}</string>\n")
        };

        format!(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n\
<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n\
<plist version=\"1.0\">\n\
<dict>\n\
    <key>Label</key>\n\
    <string>{label_escaped}</string>\n\
    <key>ProgramArguments</key>\n\
    <array>\n\
{args_block}\
    </array>\n\
    <key>RunAtLoad</key>\n\
    <true/>\n\
    <key>KeepAlive</key>\n\
    <dict>\n\
        <key>SuccessfulExit</key>\n\
        <false/>\n\
    </dict>\n\
    <key>ProcessType</key>\n\
    <string>Interactive</string>\n\
</dict>\n\
</plist>\n"
        )
    }

    /// 查询 LaunchAgent 是否已安装。
    pub fn is_enabled(&self) -> Result<bool, String> {
        Ok(self.plist_path().is_file())
    }

    /// 写入 plist 并通过 `launchctl` 加载。
    pub fn enable(&self) -> Result<(), String> {
        fs::create_dir_all(&self.agents_dir)
            .map_err(|e| format!("无法创建 LaunchAgents 目录 {}：{e}", self.agents_dir.display()))?;
        let plist = self.plist_path();
        fs::write(&plist, self.build_plist_xml())
            .map_err(|e| format!("无法写入 plist {}：{e}", plist.display()))?;

        // 尽力调用 launchctl load（不因已加载而报错）
        let _ = Command::new("launchctl")
            .args(["unload", "-w"])
            .arg(&plist)
            .output();
        let output = Command::new("launchctl")
            .args(["load", "-w"])
            .arg(&plist)
            .output()
            .map_err(|e| format!("调用 launchctl load 失败：{e}"))?;
        if !output.status.success() {
            let stderr = String::from_utf8_lossy(&output.stderr);
            return Err(format!("launchctl load 失败：{stderr}"));
        }
        Ok(())
    }

    /// 卸载并删除 plist。
    pub fn disable(&self) -> Result<(), String> {
        let plist = self.plist_path();
        if plist.exists() {
            let _ = Command::new("launchctl")
                .args(["unload", "-w"])
                .arg(&plist)
                .output();
            fs::remove_file(&plist)
                .map_err(|e| format!("无法删除 plist {}：{e}", plist.display()))?;
        }
        Ok(())
    }
}

fn default_launch_agents_dir() -> PathBuf {
    if let Some(home) = env::var_os("HOME") {
        let p = PathBuf::from(home);
        if !p.as_os_str().is_empty() {
            return p.join("Library").join("LaunchAgents");
        }
    }
    env::temp_dir().join("LaunchAgents")
}

fn escape_xml(raw: &str) -> String {
    raw.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&apos;")
}

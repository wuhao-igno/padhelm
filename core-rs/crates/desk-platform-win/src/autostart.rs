//! 基于 Windows 任务计划程序（`schtasks.exe`）的提权开机自启管理器：
//! 管理 `\SteamControllerDesk\AutoStart`（`LogonTrigger` + `S-1-5-32-544` + `HighestAvailable` + `--minimized`）。
//! 与 C# `ScheduledTaskAutoStart.cs` XML 与操作语义完全对齐。

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicU64, Ordering};

use crate::paths::normalize_absolute_path;

#[cfg(windows)]
use crate::win32_ffi::CREATE_NO_WINDOW;

static TEMP_XML_SEQ: AtomicU64 = AtomicU64::new(1);

/// 外部计划任务命令执行输出。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SchtasksOutput {
    pub exit_code: i32,
    pub stdout: String,
    pub stderr: String,
}

/// 计划任务命令执行器抽象（默认调用 `schtasks.exe`，离线单元测试可注入 Mock）。
pub trait SchtasksRunner {
    /// 执行 `schtasks.exe` 并传入参数列表。
    fn run(&self, args: &[&str]) -> Result<SchtasksOutput, String>;
}

/// 默认的 Windows `schtasks.exe` 进程执行器。
#[derive(Debug, Default, Clone, Copy)]
pub struct DefaultSchtasksRunner;

impl SchtasksRunner for DefaultSchtasksRunner {
    fn run(&self, args: &[&str]) -> Result<SchtasksOutput, String> {
        let mut cmd = Command::new("schtasks.exe");
        cmd.args(args);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }

        let output = cmd
            .output()
            .map_err(|e| format!("无法启动 schtasks.exe：{e}"))?;

        Ok(SchtasksOutput {
            exit_code: output.status.code().unwrap_or(-1),
            stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
            stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
        })
    }
}

/// 基于 Windows 任务计划程序的提权开机自启管理器。
pub struct ScheduledTaskAutoStart<R: SchtasksRunner = DefaultSchtasksRunner> {
    exe_path: String,
    task_name: String,
    arguments: String,
    temp_dir: Option<PathBuf>,
    runner: R,
}

impl ScheduledTaskAutoStart<DefaultSchtasksRunner> {
    /// 默认计划任务完整名称。
    pub const DEFAULT_TASK_NAME: &'static str = r"\SteamControllerDesk\AutoStart";

    /// 本地管理员组 Well-Known SID（与系统语言无关）。
    pub const ADMINISTRATORS_GROUP_SID: &'static str = "S-1-5-32-544";

    /// 默认启动参数。
    pub const DEFAULT_ARGUMENTS: &'static str = "--minimized";

    /// 使用默认任务名、默认 `--minimized` 参数与真实 `schtasks.exe` 创建管理器。
    pub fn new(exe_path: impl AsRef<Path>) -> Result<Self, String> {
        Self::with_options(
            exe_path,
            Self::DEFAULT_TASK_NAME,
            Self::DEFAULT_ARGUMENTS,
            DefaultSchtasksRunner,
        )
    }
}

impl<R: SchtasksRunner> ScheduledTaskAutoStart<R> {
    /// 使用自定义任务名、启动参数和执行器创建管理器（用于离线单元测试）。
    pub fn with_options(
        exe_path: impl AsRef<Path>,
        task_name: impl Into<String>,
        arguments: impl Into<String>,
        runner: R,
    ) -> Result<Self, String> {
        let raw_exe = exe_path.as_ref().to_string_lossy();
        let trimmed_exe = raw_exe.trim();
        if trimmed_exe.is_empty() {
            return Err("主程序路径不能为空。".to_string());
        }

        let task_name_owned = task_name.into();
        let trimmed_task = task_name_owned.trim();
        if trimmed_task.is_empty() {
            return Err("计划任务名不能为空。".to_string());
        }

        let normalized_exe = normalize_absolute_path(Path::new(trimmed_exe))
            .to_string_lossy()
            .into_owned();

        Ok(Self {
            exe_path: normalized_exe,
            task_name: trimmed_task.to_string(),
            arguments: arguments.into(),
            temp_dir: None,
            runner,
        })
    }

    /// 覆盖临时 XML 写入目录（主要供离线测试隔离临时目录使用）。
    pub fn with_temp_dir(mut self, dir: impl Into<PathBuf>) -> Self {
        self.temp_dir = Some(dir.into());
        self
    }

    /// 计划任务完整名称。
    pub fn task_name(&self) -> &str {
        &self.task_name
    }

    /// 主程序规范化绝对路径。
    pub fn exe_path(&self) -> &str {
        &self.exe_path
    }

    /// 启动参数（默认 `--minimized`）。
    pub fn arguments(&self) -> &str {
        &self.arguments
    }

    /// 只读访问命令执行器（测试用）。
    pub fn runner(&self) -> &R {
        &self.runner
    }

    /// 查询计划任务是否已存在。
    pub fn is_enabled(&self) -> Result<bool, String> {
        let out = self.runner.run(&["/Query", "/TN", &self.task_name])?;
        Ok(out.exit_code == 0)
    }

    /// 生成供 `schtasks /Create /XML` 使用的 Task Scheduler XML 文本。
    pub fn build_task_xml(&self) -> String {
        let exe_escaped = xml_escape(&self.exe_path);
        let args_trimmed = self.arguments.trim();
        let args_line = if args_trimmed.is_empty() {
            String::new()
        } else {
            format!("\r\n      <Arguments>{}</Arguments>", xml_escape(&self.arguments))
        };

        let work_dir = Path::new(&self.exe_path)
            .parent()
            .map(|p| p.to_string_lossy().into_owned())
            .unwrap_or_default();
        let work_dir_line = if work_dir.trim().is_empty() {
            String::new()
        } else {
            format!(
                "\r\n      <WorkingDirectory>{}</WorkingDirectory>",
                xml_escape(&work_dir)
            )
        };

        format!(
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n\
<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n\
  <RegistrationInfo>\r\n\
    <Description>开机登录后静默以管理员权限启动 Steam Controller 桌面鼠到系统托盘（免 UAC 弹窗）。</Description>\r\n\
  </RegistrationInfo>\r\n\
  <Triggers>\r\n\
    <LogonTrigger>\r\n\
      <Enabled>true</Enabled>\r\n\
      <Delay>PT3S</Delay>\r\n\
    </LogonTrigger>\r\n\
  </Triggers>\r\n\
  <Principals>\r\n\
    <Principal id=\"Author\">\r\n\
      <GroupId>{sid}</GroupId>\r\n\
      <RunLevel>HighestAvailable</RunLevel>\r\n\
    </Principal>\r\n\
  </Principals>\r\n\
  <Settings>\r\n\
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n\
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n\
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n\
    <AllowHardTerminate>true</AllowHardTerminate>\r\n\
    <StartWhenAvailable>true</StartWhenAvailable>\r\n\
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n\
    <IdleSettings>\r\n\
      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n\
      <RestartOnIdle>false</RestartOnIdle>\r\n\
    </IdleSettings>\r\n\
    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n\
    <Enabled>true</Enabled>\r\n\
    <Hidden>false</Hidden>\r\n\
    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n\
    <WakeToRun>false</WakeToRun>\r\n\
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n\
    <Priority>5</Priority>\r\n\
  </Settings>\r\n\
  <Actions Context=\"Author\">\r\n\
    <Exec>\r\n\
      <Command>{exe_escaped}</Command>{args_line}{work_dir_line}\r\n\
    </Exec>\r\n\
  </Actions>\r\n\
</Task>",
            sid = ScheduledTaskAutoStart::<DefaultSchtasksRunner>::ADMINISTRATORS_GROUP_SID,
        )
    }

    /// 注册或覆盖提权开机自启任务（需要管理员权限）。
    pub fn enable(&self) -> Result<(), String> {
        let xml = self.build_task_xml();
        let temp_xml = create_temp_xml_path(self.temp_dir.as_deref());
        write_utf16_le_with_bom(&temp_xml, &xml)
            .map_err(|e| format!("写入临时计划任务 XML 失败：{e}"))?;

        let temp_str = temp_xml.to_string_lossy().into_owned();
        let res = self
            .runner
            .run(&["/Create", "/TN", &self.task_name, "/XML", &temp_str, "/F"]);

        let _ = fs::remove_file(&temp_xml);

        let out = res?;
        if out.exit_code != 0 {
            let detail = if out.stderr.trim().is_empty() {
                out.stdout.trim()
            } else {
                out.stderr.trim()
            };
            return Err(format!(
                "注册提权开机自启任务失败（退出码 {}，请确认当前具有管理员权限）：{detail}",
                out.exit_code
            ));
        }

        Ok(())
    }

    /// 删除开机自启计划任务（不存在时视为幂等成功）。
    pub fn disable(&self) -> Result<(), String> {
        if !self.is_enabled()? {
            return Ok(());
        }

        let out = self
            .runner
            .run(&["/Delete", "/TN", &self.task_name, "/F"])?;
        if out.exit_code != 0 {
            let detail = if out.stderr.trim().is_empty() {
                out.stdout.trim()
            } else {
                out.stderr.trim()
            };
            return Err(format!(
                "移除开机自启任务失败（退出码 {}）：{detail}",
                out.exit_code
            ));
        }

        Ok(())
    }

    /// 按布尔开关启用或禁用计划任务。
    pub fn set_enabled(&self, enabled: bool) -> Result<(), String> {
        if enabled {
            self.enable()
        } else {
            self.disable()
        }
    }
}

/// 对 XML 文本做最小标准转义（对齐 .NET `SecurityElement.Escape`）。
pub fn xml_escape(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for ch in input.chars() {
        match ch {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            _ => out.push(ch),
        }
    }
    out
}

fn create_temp_xml_path(custom_dir: Option<&Path>) -> PathBuf {
    let seq = TEMP_XML_SEQ.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let base = custom_dir
        .map(Path::to_path_buf)
        .unwrap_or_else(std::env::temp_dir);
    base.join(format!("sc-desk-task-{pid}-{seq}.xml"))
}

fn write_utf16_le_with_bom(path: &Path, text: &str) -> std::io::Result<()> {
    let mut bytes = Vec::with_capacity(2 + text.len() * 2);
    bytes.push(0xFF);
    bytes.push(0xFE);
    for unit in text.encode_utf16() {
        bytes.extend_from_slice(&unit.to_le_bytes());
    }
    fs::write(path, &bytes)
}

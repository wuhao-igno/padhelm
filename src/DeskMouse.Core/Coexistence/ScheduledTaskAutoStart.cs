using System.Diagnostics;
using System.Security;
using System.Text;

namespace DeskMouse.Core.Coexistence;

/// <summary>
/// 基于 Windows 任务计划程序的提权开机自启管理器。
/// <para>使用 <c>LogonTrigger</c>（交互式用户登录触发，延迟 3 秒等待托盘与无线接收器就绪）
/// 配合 <c>BUILTIN\Administrators (S-1-5-32-544)</c> 与 <c>HighestAvailable</c>，
/// 实现开机登录后免 UAC 弹窗静默以管理员高权限启动到系统托盘。</para>
/// </summary>
public sealed class ScheduledTaskAutoStart
{
    /// <summary>默认计划任务完整名称。</summary>
    public const string DefaultTaskName = @"\SteamControllerDesk\AutoStart";

    /// <summary>本地管理员组 Well-Known SID（与系统语言无关）。</summary>
    public const string AdministratorsGroupSid = "S-1-5-32-544";

    private readonly Func<string, string, (int ExitCode, string StdOut, string StdErr)> _processRunner;

    /// <summary>任务完整路径名。</summary>
    public string TaskName { get; }

    /// <summary>主程序绝对路径。</summary>
    public string ExePath { get; }

    /// <summary>启动参数（默认 <c>--minimized</c>）。</summary>
    public string Arguments { get; }

    /// <summary>创建计划任务自启管理器。</summary>
    public ScheduledTaskAutoStart(
        string exePath,
        string taskName = DefaultTaskName,
        string arguments = "--minimized",
        Func<string, string, (int ExitCode, string StdOut, string StdErr)>? processRunner = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("主程序路径不能为空。", nameof(exePath));
        }

        if (string.IsNullOrWhiteSpace(taskName))
        {
            throw new ArgumentException("计划任务名不能为空。", nameof(taskName));
        }

        ExePath = Path.GetFullPath(exePath.Trim());
        TaskName = taskName.Trim();
        Arguments = arguments ?? string.Empty;
        _processRunner = processRunner ?? RunSchtasksProcess;
    }

    /// <summary>查询该计划任务是否已存在。</summary>
    public bool IsEnabled()
    {
        var (exitCode, _, _) = _processRunner("schtasks.exe", $"/Query /TN \"{TaskName}\"");
        return exitCode == 0;
    }

    /// <summary>生成供 <c>schtasks /Create /XML</c> 使用的 UTF-16 Task Scheduler XML 文本。</summary>
    public string BuildTaskXml()
    {
        var exeEscaped = SecurityElement.Escape(ExePath) ?? ExePath;
        var argsEscaped = SecurityElement.Escape(Arguments) ?? string.Empty;
        var workDir = Path.GetDirectoryName(ExePath) ?? string.Empty;
        var workDirEscaped = SecurityElement.Escape(workDir) ?? string.Empty;

        var argsLine = string.IsNullOrWhiteSpace(argsEscaped)
            ? string.Empty
            : $"\r\n      <Arguments>{argsEscaped}</Arguments>";
        var workDirLine = string.IsNullOrWhiteSpace(workDirEscaped)
            ? string.Empty
            : $"\r\n      <WorkingDirectory>{workDirEscaped}</WorkingDirectory>";

        return
$"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>开机登录后静默以管理员权限启动 Steam Controller 桌面鼠到系统托盘（免 UAC 弹窗）。</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT3S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <GroupId>{AdministratorsGroupSid}</GroupId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{exeEscaped}</Command>{argsLine}{workDirLine}
    </Exec>
  </Actions>
</Task>
""";
    }

    /// <summary>注册或覆盖提权开机自启任务（需要管理员权限）。</summary>
    public void Enable()
    {
        var tempXml = Path.Combine(Path.GetTempPath(), $"sc-desk-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, BuildTaskXml(), Encoding.Unicode);
            var (exitCode, stdOut, stdErr) = _processRunner(
                "schtasks.exe",
                $"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");

            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
                throw new InvalidOperationException(
                    $"注册提权开机自启任务失败（退出码 {exitCode}，请确认当前具有管理员权限）：{detail.Trim()}");
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml))
                {
                    File.Delete(tempXml);
                }
            }
            catch
            {
                // 忽略临时文件清理异常。
            }
        }
    }

    /// <summary>删除开机自启计划任务（不存在时视为幂等成功）。</summary>
    public void Disable()
    {
        if (!IsEnabled())
        {
            return;
        }

        var (exitCode, stdOut, stdErr) = _processRunner(
            "schtasks.exe",
            $"/Delete /TN \"{TaskName}\" /F");

        if (exitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
            throw new InvalidOperationException(
                $"移除开机自启任务失败（退出码 {exitCode}）：{detail.Trim()}");
        }
    }

    /// <summary>按开关启用或禁用计划任务。</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Enable();
        }
        else
        {
            Disable();
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSchtasksProcess(string fileName, string arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动 {fileName}。");

        var stdOut = process.StandardOutput.ReadToEnd();
        var stdErr = process.StandardError.ReadToEnd();
        process.WaitForExit(10_000);
        return (process.ExitCode, stdOut, stdErr);
    }
}

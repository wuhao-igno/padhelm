using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.DynamicDependency;

namespace DeskMouse.App;

/// <summary>
/// 应用入口：单实例互斥、--minimized 静默驻留、Windows App SDK Bootstrap 初始化与启动日志。
/// 使用 WinUI 3 自定义启动入口（不使用 XAML 自动生成的 Main）。
/// </summary>
public static class Program
{
    /// <summary>单实例互斥体名称（当前用户会话内唯一）。</summary>
    public const string SingleInstanceMutexName = "SteamControllerDesk-SingleInstance";

    /// <summary>唤醒已运行实例主窗口的自定义广播消息名。</summary>
    public const string ShowWindowMessageName = "SteamControllerDesk_ShowWindow";

    /// <summary>Windows App Runtime 1.8 的 Bootstrap 版本号（高 16 位主版本 / 低 16 位次版本）。</summary>
    private const uint WindowsAppSdkMajorMinorVersion = 0x00010008;

    private const uint HwndBroadcast = 0xFFFF;

    private static readonly object LogGate = new();

    /// <summary>本次启动是否携带 --minimized（开机自启时只驻留托盘，不弹主窗口）。</summary>
    public static bool StartMinimized { get; private set; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    public static void Main(string[] args)
    {
        StartMinimized = args.Any(arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));
        WriteEarlyLog("Program.Main 开始；参数：" + (args.Length == 0 ? "（无）" : string.Join(" ", args)));

        // 单实例互斥：若已有实例在运行，不显示多余的 MessageBox，直接广播唤醒消息后退出。
        using var singleInstance = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            if (StartMinimized)
            {
                WriteEarlyLog("已有实例在运行（本次带 --minimized），静默退出。");
                return;
            }

            try
            {
                var showMessage = RegisterWindowMessageW(ShowWindowMessageName);
                if (showMessage != 0)
                {
                    PostMessageW(new IntPtr(HwndBroadcast), showMessage, IntPtr.Zero, IntPtr.Zero);
                    WriteEarlyLog("已有实例在运行，已广播 SteamControllerDesk_ShowWindow 唤醒主窗口并退出。");
                }
                else
                {
                    WriteEarlyLog("已有实例在运行，但注册唤醒消息失败（Win32 错误码 " + Marshal.GetLastWin32Error() + "），直接退出。");
                }
            }
            catch (Exception ex)
            {
                WriteEarlyLog("已有实例在运行，广播唤醒消息异常：" + ex.Message);
            }

            return;
        }

        try
        {
            Bootstrap.Initialize(WindowsAppSdkMajorMinorVersion);
            WriteEarlyLog("Windows App SDK Bootstrap 初始化完成（1.8）。");
        }
        catch (Exception ex)
        {
            WriteEarlyLog("Bootstrap 初始化失败：" + ex);
            ShowFatalError(
                "启动失败",
                "Windows App Runtime 1.8 初始化失败。\n\n请先安装 Windows App Runtime 1.8 后重试。\n\n" + ex.Message);
            return;
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(callbackParams =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
            WriteEarlyLog("Application.Start 已退出。");
        }
        catch (Exception ex)
        {
            WriteEarlyLog("Application.Start 异常：" + ex);
            ShowFatalError("启动失败", "Steam Controller 桌面鼠启动失败。\n\n" + ex.Message + "\n\n详细信息见 startup.log。");
        }
        finally
        {
            try
            {
                Bootstrap.Shutdown();
            }
            catch
            {
                // 退出阶段忽略 Bootstrap 关闭异常。
            }
        }
    }

    /// <summary>显示原生错误提示框（只在非重复实例的致命启动失败时使用）。</summary>
    internal static void ShowFatalError(string caption, string message)
    {
        try
        {
            MessageBoxW(IntPtr.Zero, message, caption, 0x00000010);
        }
        catch
        {
            // 连提示框都无法显示时只能忽略，日志里已有记录。
        }
    }

    /// <summary>
    /// 写启动日志到 %LOCALAPPDATA%\SteamControllerDesk\startup.log；
    /// 本地目录不可写时回退到临时目录，绝不因日志失败影响启动。
    /// </summary>
    internal static void WriteEarlyLog(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
        lock (LogGate)
        {
            try
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SteamControllerDesk");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "startup.log"), line, new UTF8Encoding(false));
                return;
            }
            catch
            {
                // 继续尝试临时目录。
            }

            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "DeskMouse-startup.log"),
                    line,
                    new UTF8Encoding(false));
            }
            catch
            {
                // 日志彻底不可用时忽略。
            }
        }
    }
}

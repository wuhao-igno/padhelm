using Microsoft.UI.Xaml;

namespace DeskMouse.App;

/// <summary>WinUI 3 应用对象：创建主窗口并按 --minimized 决定是否显示。</summary>
public partial class App : Application
{
    private Window? _window;

    public App()
    {
        Program.WriteEarlyLog("App 构造开始。");
        try
        {
            InitializeComponent();
            Program.WriteEarlyLog("App XAML 初始化完成。");
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("App XAML 初始化失败：" + ex);
            throw;
        }

        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Program.WriteEarlyLog("OnLaunched 开始。");
        try
        {
            var mainWindow = new MainWindow();
            _window = mainWindow;
            if (Program.StartMinimized)
            {
                Program.WriteEarlyLog("以 --minimized 启动：仅驻留系统托盘，不激活主窗口。");
            }
            else
            {
                mainWindow.ShowMainWindow();
                Program.WriteEarlyLog("主窗口已激活。");
            }
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("创建或显示主窗口失败：" + ex);
            LogExceptionDetails(ex);
            Program.ShowFatalError(
                "启动失败",
                "Steam Controller 桌面鼠启动失败：\n" + ex.Message + "\n\n详细信息已写入 startup.log。");
            Exit();
        }
    }

    /// <summary>把异常的 HResult、Message 与可反射到的字段写入启动日志，便于排查 WinUI 启动异常。</summary>
    private static void LogExceptionDetails(Exception ex)
    {
        var current = ex;
        for (var depth = 0; current is not null && depth < 5; depth++)
        {
            Program.WriteEarlyLog(
                "异常详情[" + depth + "]：类型=" + current.GetType().FullName
                + "，HResult=0x" + current.HResult.ToString("X8")
                + "，Message=" + current.Message);
            try
            {
                foreach (var property in current.GetType().GetProperties())
                {
                    if (property.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    try
                    {
                        var value = property.GetValue(current);
                        if (value is not null)
                        {
                            Program.WriteEarlyLog("  属性 " + property.Name + " = " + value);
                        }
                    }
                    catch
                    {
                        // 无法读取的投影属性忽略。
                    }
                }
            }
            catch
            {
                // 反射枚举属性失败时忽略。
            }

            current = current.InnerException;
        }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        Program.WriteEarlyLog("界面线程未处理异常：" + args.Exception);
    }

    private static void OnDomainUnhandledException(object? sender, System.UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception ex)
        {
            Program.WriteEarlyLog("应用域未处理异常：" + ex);
        }
    }
}

using DeskMouse.Core.Config;

namespace DeskMouse.Core.Input;

/// <summary>注入的鼠标按键种类。</summary>
public enum MouseButtonKind
{
    /// <summary>鼠标左键。</summary>
    Left = 0,

    /// <summary>鼠标右键。</summary>
    Right = 1,

    /// <summary>鼠标中键（滚轮按下）。</summary>
    Middle = 2,
}

/// <summary>
/// 输入注入抽象：真实实现是 <see cref="Win32InputInjector"/>，离线单测使用 Mock。
/// 坐标与滚轮单位约定见各方法说明。
/// </summary>
public interface IInputInjector
{
    /// <summary>发送相对鼠标移动；dx 正值向右，dy 正值向下，单位为屏幕像素。</summary>
    void MoveMouse(int dx, int dy);

    /// <summary>按下或抬起一个鼠标按键。</summary>
    void MouseButton(MouseButtonKind btn, bool down);

    /// <summary>
    /// 发送滚轮刻度：verticalDelta 正值 = 向上滚动一格（Win32 WHEEL_DELTA 正值），
    /// horizontalDelta 正值 = 向右滚动一格。0 表示该方向不滚动。
    /// </summary>
    void MouseWheel(int verticalDelta, int horizontalDelta);

    /// <summary>按下或抬起一个键盘虚拟键。</summary>
    void Key(VirtualKeyCode key, bool down);

    /// <summary>
    /// 触发一个内置系统动作（例如切换 Windows 触摸键盘）。必须快速返回，绝不阻塞输入线程；
    /// 内部实现需要异步执行并吞掉/记录异常。
    /// </summary>
    void SystemAction(SystemActionType action);

    /// <summary>无条件释放本注入器发出的所有按键（防粘键的最后一道保险）。</summary>
    void ReleaseAll();

    /// <summary>前台窗口进程的完整性级别是否高于当前进程（为 true 时 Trigger/输入可能被 UIPI 拦截）。</summary>
    bool IsForegroundElevated();
}

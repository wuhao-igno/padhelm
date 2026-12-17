//! VHF 虚拟 HID 驱动传输抽象，供 Windows 真实驱动客户端与离线单测 Fake 传输实现。

use crate::input::vhf::VhfVersionInfo;

/// VHF 虚拟 HID 驱动传输抽象。
pub trait VhfHidTransport {
    /// 当前是否已打开驱动控制句柄并完成版本握手。
    fn is_connected(&self) -> bool;

    /// 最近一次成功握手取得的驱动版本信息；未连接时为 `None`。
    fn driver_version(&self) -> Option<VhfVersionInfo>;

    /// 最近一次探测或传输失败的中文原因；成功时为 `None`。
    fn last_error(&self) -> Option<&str>;

    /// 取出待处理的异步断链故障原因（若有）。
    fn take_fault(&mut self) -> Option<String> {
        None
    }

    /// 确保已连接到驱动控制接口；若尚未连接则尝试打开句柄并完成版本握手。
    fn try_ensure_connected(&mut self) -> bool;

    /// 下发 9 字节键盘输入报告（Report ID = 0x01）。
    fn submit_keyboard_report(&mut self, report: &[u8]) -> bool;

    /// 下发 8 字节相对鼠标 + 2D 滚轮输入报告（Report ID = 0x02）。
    fn submit_mouse_report(&mut self, report: &[u8]) -> bool;

    /// 请求驱动释放全部虚拟按键与鼠键（`IOCTL_DESKMOUSE_VHF_RELEASE_ALL`）。
    fn release_all(&mut self) -> bool;

    /// 主动断开并关闭当前驱动控制句柄（若存在）。
    fn disconnect(&mut self);
}

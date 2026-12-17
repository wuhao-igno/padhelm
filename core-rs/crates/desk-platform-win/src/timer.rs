//! Windows 高精度定时器分辨率 RAII 守卫（`timeBeginPeriod(1)` / `timeEndPeriod(1)`）。

#[cfg(windows)]
use crate::win32_ffi;

/// 在作用域内请求把 Windows 系统定时器精度提升到 `period_ms`（通常为 1ms），
/// 确保 125Hz（8ms）轮询休眠节拍稳定；离开作用域时自动配对调用 `timeEndPeriod`。
pub struct HighResolutionTimerGuard {
    period_ms: u32,
    active: bool,
}

impl HighResolutionTimerGuard {
    /// 尝试启用指定毫秒精度（通常传 `1`）；在受限环境失败时返回 `None`，不阻断运行。
    pub fn try_begin(period_ms: u32) -> Option<Self> {
        if period_ms == 0 {
            return None;
        }

        #[cfg(windows)]
        {
            let rc = unsafe { win32_ffi::timeBeginPeriod(period_ms) };
            if rc == 0 {
                return Some(Self {
                    period_ms,
                    active: true,
                });
            }
            None
        }

        #[cfg(not(windows))]
        {
            let _ = period_ms;
            None
        }
    }

    /// 便捷入口：请求 1ms 高精度定时器。
    pub fn begin_1ms() -> Option<Self> {
        Self::try_begin(1)
    }

    /// 返回请求成功的定时器精度（毫秒）。
    pub const fn period_ms(&self) -> u32 {
        self.period_ms
    }
}

impl Drop for HighResolutionTimerGuard {
    fn drop(&mut self) {
        if !self.active {
            return;
        }
        self.active = false;

        #[cfg(windows)]
        unsafe {
            win32_ffi::timeEndPeriod(self.period_ms);
        }
    }
}

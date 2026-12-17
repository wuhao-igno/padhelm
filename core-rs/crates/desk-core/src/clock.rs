//! 单调时钟与 UTC 时间戳工具，支持离线单测注入确定性时间。

use std::sync::atomic::{AtomicI64, AtomicU64, Ordering};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// 时钟抽象：同时提供单调毫秒数（用于去抖、节流、冷却窗）和 UTC 毫秒时间戳（用于状态快照与坏配置备份命名）。
pub trait Clock: Send + Sync {
    /// 返回单调递增的毫秒时间戳。
    fn now_ms(&self) -> u64;

    /// 返回自 Unix 纪元（1970-01-01T00:00:00Z）以来的 UTC 毫秒数。
    fn utc_now_ms(&self) -> i64;
}

/// 基于操作系统单调时钟与系统 UTC 时间的默认实现。
#[derive(Debug)]
pub struct SystemClock {
    origin: Instant,
}

impl SystemClock {
    /// 创建一个新的系统时钟实例，以当前时刻作为单调计时起点。
    pub fn new() -> Self {
        Self {
            origin: Instant::now(),
        }
    }
}

impl Default for SystemClock {
    fn default() -> Self {
        Self::new()
    }
}

impl Clock for SystemClock {
    fn now_ms(&self) -> u64 {
        self.origin.elapsed().as_millis() as u64
    }

    fn utc_now_ms(&self) -> i64 {
        match SystemTime::now().duration_since(UNIX_EPOCH) {
            Ok(d) => d.as_millis() as i64,
            Err(e) => -(e.duration().as_millis() as i64),
        }
    }
}

/// 可手动推进的确定性时钟（用于离线单元测试）。
#[derive(Debug)]
pub struct ManualClock {
    mono_ms: AtomicU64,
    utc_ms: AtomicI64,
}

impl ManualClock {
    /// 以指定初始 UTC 毫秒时间戳构造手动时钟（单调时间从 0 开始）。
    pub fn new(start_utc_ms: i64) -> Self {
        Self {
            mono_ms: AtomicU64::new(0),
            utc_ms: AtomicI64::new(start_utc_ms),
        }
    }

    /// 以 2026-01-01T00:00:00.000Z 为起点构造手动时钟。
    pub fn at_2026_epoch() -> Self {
        // 2026-01-01T00:00:00Z = 1767225600000 ms
        Self::new(1_767_225_600_000)
    }

    /// 将单调时间与 UTC 时间同时向前推进指定毫秒数。
    pub fn advance_ms(&self, delta_ms: u64) {
        self.mono_ms.fetch_add(delta_ms, Ordering::SeqCst);
        self.utc_ms.fetch_add(delta_ms as i64, Ordering::SeqCst);
    }

    /// 将时间向前推进指定秒数。
    pub fn advance_secs(&self, secs: u64) {
        self.advance_ms(secs.saturating_mul(1000));
    }
}

impl Default for ManualClock {
    fn default() -> Self {
        Self::at_2026_epoch()
    }
}

impl Clock for ManualClock {
    fn now_ms(&self) -> u64 {
        self.mono_ms.load(Ordering::SeqCst)
    }

    fn utc_now_ms(&self) -> i64 {
        self.utc_ms.load(Ordering::SeqCst)
    }
}

/// 将 UTC 毫秒时间戳拆解为 `(year, month, day, hour, minute, second, millis)`。
pub fn decompose_utc_ms(utc_ms: i64) -> (i32, u32, u32, u32, u32, u32, u32) {
    let total_secs = utc_ms.div_euclid(1000);
    let millis = utc_ms.rem_euclid(1000) as u32;

    let days = total_secs.div_euclid(86_400);
    let secs_of_day = total_secs.rem_euclid(86_400) as u32;

    let hour = secs_of_day / 3600;
    let minute = (secs_of_day % 3600) / 60;
    let second = secs_of_day % 60;

    // Howard Hinnant 的 civil_from_days 算法（纯整数运算，支持公历闰年）。
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u32; // [0, 146096]
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365; // [0, 399]
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100); // [0, 365]
    let mp = (5 * doy + 2) / 153; // [0, 11]
    let d = doy - (153 * mp + 2) / 5 + 1; // [1, 31]
    let m = if mp < 10 { mp + 3 } else { mp - 9 }; // [1, 12]
    let year = (y + if m <= 2 { 1 } else { 0 }) as i32;

    (year, m, d, hour, minute, second, millis)
}

/// 将指定公历 UTC 日期时间转换为自 Unix 纪元以来的毫秒数（方便测试构造精确时间）。
pub fn utc_millis_from_ymdhms(
    year: i32,
    month: u32,
    day: u32,
    hour: u32,
    minute: u32,
    second: u32,
    millis: u32,
) -> i64 {
    let y = year as i64 - if month <= 2 { 1 } else { 0 };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = (y - era * 400) as u32;
    let m_adj = if month > 2 { month - 3 } else { month + 9 };
    let doy = (153 * m_adj + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + (doe as i64) - 719_468;
    let secs = days * 86_400 + (hour as i64) * 3600 + (minute as i64) * 60 + (second as i64);
    secs * 1000 + (millis as i64)
}

/// 格式化为 ISO 8601 UTC 字符串，例如 `2026-03-04T05:06:07.000Z`。
pub fn format_utc_iso8601(utc_ms: i64) -> String {
    let (year, month, day, hour, minute, second, millis) = decompose_utc_ms(utc_ms);
    format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{millis:03}Z")
}

/// 格式化为紧凑 UTC 毫秒戳（用于损坏配置文件备份命名），例如 `20260203T040506000Z`。
pub fn format_utc_compact_ms(utc_ms: i64) -> String {
    let (year, month, day, hour, minute, second, millis) = decompose_utc_ms(utc_ms);
    format!("{year:04}{month:02}{day:02}T{hour:02}{minute:02}{second:02}{millis:03}Z")
}

//! Windows Steam 进程与注册表探测（Toolhelp32 + `HKCU\Software\Valve\Steam`）。

use desk_core::coexistence::{SteamProbe, SteamProbeResult, SteamRegValue, SteamWatcher};
use desk_steamsync::SteamRegistryHint;

use crate::process::is_process_name_running;

#[cfg(windows)]
use crate::win32_ffi::{
    self, OwnedRegKey, RegQueryValueExW, DWORD, REG_DWORD, REG_EXPAND_SZ, REG_QWORD, REG_SZ,
};

const STEAM_REG_SUBKEY: &str = r"Software\Valve\Steam";

/// Windows 平台真实 Steam 运行状态探测实现：
/// 1. 通过 Toolhelp32 检测 `steam.exe` 进程是否存在；
/// 2. **严格只读取** `HKCU\Software\Valve\Steam\RunningAppID` 判断是否在游戏中（绝不扫描 `Apps\*\Running`）。
#[derive(Debug, Default, Clone, Copy)]
pub struct WinSteamProcessProbe;

impl SteamProbe for WinSteamProcessProbe {
    fn probe(&mut self) -> SteamProbeResult {
        let steam_running = is_steam_process_running();
        let game_running = steam_running && is_steam_game_running();
        SteamProbeResult::new(steam_running, game_running)
    }
}

/// 通过 Toolhelp32 探测 `steam.exe` 是否正在运行。
pub fn is_steam_process_running() -> bool {
    is_process_name_running("steam.exe")
}

/// 严格只读取 `HKCU\Software\Valve\Steam\RunningAppID` 判定是否正在运行游戏。
pub fn is_steam_game_running() -> bool {
    #[cfg(windows)]
    {
        let Some(key) = OwnedRegKey::open_hkcu(STEAM_REG_SUBKEY) else {
            return false;
        };
        SteamWatcher::<WinSteamProcessProbe>::is_steam_game_running_from(|value_name| {
            read_reg_steam_value(&key, value_name)
        })
    }

    #[cfg(not(windows))]
    {
        false
    }
}

/// 读取 `HKCU\Software\Valve\Steam` 下的 `SteamPath` 与 `SteamExe`，供 `desk-steamsync` 定位 Steam 安装目录。
pub fn read_steam_registry_hint() -> SteamRegistryHint {
    #[cfg(windows)]
    {
        let Some(key) = OwnedRegKey::open_hkcu(STEAM_REG_SUBKEY) else {
            return SteamRegistryHint::default();
        };
        SteamRegistryHint {
            steam_path: read_reg_string(&key, "SteamPath"),
            steam_exe: read_reg_string(&key, "SteamExe"),
        }
    }

    #[cfg(not(windows))]
    {
        SteamRegistryHint::default()
    }
}

#[cfg(windows)]
fn read_reg_steam_value(key: &OwnedRegKey, value_name: &str) -> Option<SteamRegValue> {
    let wide_name = win32_ffi::to_wide_null(value_name);
    let mut reg_type: DWORD = 0;
    let mut data_len: DWORD = 0;

    let rc = unsafe {
        RegQueryValueExW(
            key.as_raw(),
            wide_name.as_ptr(),
            std::ptr::null_mut(),
            &mut reg_type,
            std::ptr::null_mut(),
            &mut data_len,
        )
    };
    if rc != 0 || data_len == 0 {
        return None;
    }

    let mut buf = vec![0u8; data_len as usize];
    let rc2 = unsafe {
        RegQueryValueExW(
            key.as_raw(),
            wide_name.as_ptr(),
            std::ptr::null_mut(),
            &mut reg_type,
            buf.as_mut_ptr(),
            &mut data_len,
        )
    };
    if rc2 != 0 {
        return None;
    }
    buf.truncate(data_len as usize);

    match reg_type {
        REG_DWORD if buf.len() >= 4 => {
            let v = u32::from_le_bytes(buf[..4].try_into().ok()?);
            Some(SteamRegValue::Integer(u64::from(v)))
        }
        REG_QWORD if buf.len() >= 8 => {
            let v = u64::from_le_bytes(buf[..8].try_into().ok()?);
            Some(SteamRegValue::Integer(v))
        }
        REG_SZ | REG_EXPAND_SZ => {
            let text = decode_utf16_reg_bytes(&buf);
            Some(SteamRegValue::Text(text))
        }
        _ => None,
    }
}

#[cfg(windows)]
fn read_reg_string(key: &OwnedRegKey, value_name: &str) -> Option<String> {
    let wide_name = win32_ffi::to_wide_null(value_name);
    let mut reg_type: DWORD = 0;
    let mut data_len: DWORD = 0;

    let rc = unsafe {
        RegQueryValueExW(
            key.as_raw(),
            wide_name.as_ptr(),
            std::ptr::null_mut(),
            &mut reg_type,
            std::ptr::null_mut(),
            &mut data_len,
        )
    };
    if rc != 0 || data_len == 0 || (reg_type != REG_SZ && reg_type != REG_EXPAND_SZ) {
        return None;
    }

    let mut buf = vec![0u8; data_len as usize];
    let rc2 = unsafe {
        RegQueryValueExW(
            key.as_raw(),
            wide_name.as_ptr(),
            std::ptr::null_mut(),
            &mut reg_type,
            buf.as_mut_ptr(),
            &mut data_len,
        )
    };
    if rc2 != 0 {
        return None;
    }
    buf.truncate(data_len as usize);

    let text = decode_utf16_reg_bytes(&buf);
    if text.trim().is_empty() {
        None
    } else {
        Some(text)
    }
}

#[cfg(windows)]
fn decode_utf16_reg_bytes(bytes: &[u8]) -> String {
    let units: Vec<u16> = bytes
        .chunks_exact(2)
        .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
        .collect();
    win32_ffi::wide_slice_to_string(&units)
}

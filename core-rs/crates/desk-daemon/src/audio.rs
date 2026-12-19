//! CLI 和手柄共用同一条音频切换路径，始终以系统实时读数为准。
use desk_core::audio::{next_microphone, Microphone};
#[cfg(target_os = "macos")]
use desk_platform_mac::audio as backend;
#[cfg(windows)]
use desk_platform_win::audio as backend;

#[cfg(not(any(windows, target_os = "macos")))]
mod backend {
    pub fn list() -> Result<Vec<super::Microphone>, String> {
        Err("当前平台不支持切换麦克风".into())
    }
    pub fn set_default(_: &str) -> Result<(), String> {
        Err("当前平台不支持切换麦克风".into())
    }
}

pub fn list() -> Result<Vec<Microphone>, String> {
    backend::list()
}

pub fn cycle(ids: &[String]) -> Result<Microphone, String> {
    let devices = list()?;
    let target = next_microphone(ids, &devices)?;
    backend::set_default(&target.id)?;
    for _ in 0..10 {
        if let Some(device) = list()?
            .into_iter()
            .find(|d| d.id == target.id && d.is_default)
        {
            return Ok(device);
        }
        std::thread::sleep(std::time::Duration::from_millis(40));
    }
    Err(format!("系统未确认切换到 {}", target.name))
}

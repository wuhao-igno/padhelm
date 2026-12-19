//! Core Audio HAL 输入设备。持久化 UID，系统重连后重新解析临时 AudioObjectID。
use crate::mac_ffi::CFRelease;
use desk_core::audio::Microphone;
use std::{
    ffi::{c_void, CStr},
    mem::size_of,
    ptr,
};

#[repr(C)]
struct Address {
    selector: u32,
    scope: u32,
    element: u32,
}

const SYSTEM: u32 = 1;
const INPUT: u32 = u32::from_be_bytes(*b"inpt");
const fn global(key: &[u8; 4]) -> Address {
    Address {
        selector: u32::from_be_bytes(*key),
        scope: u32::from_be_bytes(*b"glob"),
        element: 0,
    }
}
const DEFAULT: Address = global(b"dIn ");

#[link(name = "CoreAudio", kind = "framework")]
extern "C" {
    fn AudioObjectGetPropertyDataSize(
        obj: u32,
        addr: &Address,
        n: u32,
        q: *const c_void,
        size: &mut u32,
    ) -> i32;
    fn AudioObjectGetPropertyData(
        obj: u32,
        addr: &Address,
        n: u32,
        q: *const c_void,
        size: &mut u32,
        data: *mut c_void,
    ) -> i32;
    fn AudioObjectSetPropertyData(
        obj: u32,
        addr: &Address,
        n: u32,
        q: *const c_void,
        size: u32,
        data: *const c_void,
    ) -> i32;
}
#[link(name = "CoreFoundation", kind = "framework")]
extern "C" {
    fn CFStringGetCString(s: *const c_void, buffer: *mut i8, size: isize, encoding: u32) -> u8;
}

fn check(status: i32) -> Result<(), String> {
    if status == 0 {
        Ok(())
    } else {
        Err(format!("Core Audio 操作失败（{status}）"))
    }
}
fn bytes(obj: u32, addr: &Address) -> Result<u32, String> {
    let mut size = 0;
    check(unsafe { AudioObjectGetPropertyDataSize(obj, addr, 0, ptr::null(), &mut size) })?;
    Ok(size)
}
fn read(obj: u32, addr: &Address, buffer: &mut [u32]) -> Result<usize, String> {
    let mut size = std::mem::size_of_val(buffer) as u32;
    check(unsafe {
        AudioObjectGetPropertyData(
            obj,
            addr,
            0,
            ptr::null(),
            &mut size,
            buffer.as_mut_ptr().cast(),
        )
    })?;
    Ok(size as usize / size_of::<u32>())
}
fn text(obj: u32, key: &[u8; 4]) -> Option<String> {
    let mut value: *const c_void = ptr::null();
    let mut size = size_of::<*const c_void>() as u32;
    unsafe {
        check(AudioObjectGetPropertyData(
            obj,
            &global(key),
            0,
            ptr::null(),
            &mut size,
            ptr::addr_of_mut!(value).cast(),
        ))
        .ok()?;
        if value.is_null() {
            return None;
        }
        let mut buf = [0i8; 4096];
        let ok = CFStringGetCString(value, buf.as_mut_ptr(), buf.len() as isize, 0x08000100);
        CFRelease(value);
        (ok != 0).then(|| CStr::from_ptr(buf.as_ptr()).to_string_lossy().into_owned())
    }
}

fn inputs() -> Result<Vec<(u32, Microphone)>, String> {
    let devices = global(b"dev#");
    let streams = Address {
        scope: INPUT,
        ..global(b"stm#")
    };
    let mut current = [0];
    read(SYSTEM, &DEFAULT, &mut current)?;
    let mut ids = vec![0; bytes(SYSTEM, &devices)? as usize / size_of::<u32>()];
    if ids.is_empty() {
        return Ok(vec![]);
    }
    let count = read(SYSTEM, &devices, &mut ids)?;
    let mut result = Vec::new();
    for obj in ids.into_iter().take(count) {
        let mut alive = [0];
        if bytes(obj, &streams).unwrap_or(0) == 0
            || read(obj, &global(b"livn"), &mut alive).is_err()
            || alive[0] == 0
        {
            continue;
        }
        let Some(id) = text(obj, b"uid ") else {
            continue;
        };
        let name = text(obj, b"lnam").unwrap_or_else(|| id.clone());
        result.push((
            obj,
            Microphone {
                id,
                name,
                is_default: obj == current[0],
            },
        ));
    }
    Ok(result)
}

pub fn list() -> Result<Vec<Microphone>, String> {
    Ok(inputs()?.into_iter().map(|(_, device)| device).collect())
}

pub fn set_default(id: &str) -> Result<(), String> {
    let (obj, _) = inputs()?
        .into_iter()
        .find(|(_, d)| d.id == id)
        .ok_or("输入设备已离线")?;
    check(unsafe {
        AudioObjectSetPropertyData(
            SYSTEM,
            &DEFAULT,
            0,
            ptr::null(),
            size_of::<u32>() as u32,
            ptr::addr_of!(obj).cast(),
        )
    })
}

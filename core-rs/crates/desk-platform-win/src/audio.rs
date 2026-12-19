//! Windows Core Audio 录音端点。只枚举活动的输入设备，不打开录音流。
use desk_core::audio::Microphone;
use windows::{
    core::{IUnknown_Vtbl, Interface, GUID, HRESULT, PCWSTR, PWSTR},
    Win32::{
        Devices::FunctionDiscovery::PKEY_Device_FriendlyName,
        Media::Audio::*,
        System::Com::{
            StructuredStorage::{PropVariantClear, PropVariantToStringAlloc},
            *,
        },
    },
};

// IPolicyConfig 是非公开接口。固定到这个 IID 的布局，前十个方法不用。
// https://github.com/amate/SetDefaultAudioDevice/blob/master/PolicyConfig.h
windows::core::imp::define_interface!(
    PolicyConfig,
    PolicyVtbl,
    0xf8679f50_850a_41cf_9c72_430f290290c8
);
#[repr(C)]
pub struct PolicyVtbl {
    base: IUnknown_Vtbl,
    unused: [usize; 10],
    set_default: unsafe extern "system" fn(*mut std::ffi::c_void, PCWSTR, ERole) -> HRESULT,
}
const POLICY_CLIENT: GUID = GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9);

struct Apartment;
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { CoUninitialize() }
    }
}

fn with_audio<T>(
    f: impl FnOnce(IMMDeviceEnumerator) -> windows::core::Result<T>,
) -> Result<T, String> {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED)
            .ok()
            .map_err(|e| e.to_string())?;
        let _guard = Apartment;
        CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
            .and_then(f)
            .map_err(|e| format!("Windows 音频设备操作失败：{e}"))
    }
}

unsafe fn take_string(ptr: PWSTR) -> String {
    let s = ptr.to_string().unwrap_or_default();
    CoTaskMemFree(Some(ptr.0.cast()));
    s
}

unsafe fn default_id(audio: &IMMDeviceEnumerator, role: ERole) -> windows::core::Result<String> {
    Ok(take_string(
        audio.GetDefaultAudioEndpoint(eCapture, role)?.GetId()?,
    ))
}

pub fn list() -> Result<Vec<Microphone>, String> {
    with_audio(|audio| unsafe {
        let current = default_id(&audio, eConsole).unwrap_or_default();
        let collection = audio.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE)?;
        let mut devices = Vec::new();
        for index in 0..collection.GetCount()? {
            let device = collection.Item(index)?;
            let id = take_string(device.GetId()?);
            let name = device
                .OpenPropertyStore(STGM_READ)
                .and_then(|props| props.GetValue(&PKEY_Device_FriendlyName))
                .and_then(|mut value| {
                    let text = PropVariantToStringAlloc(&value);
                    let _ = PropVariantClear(&mut value);
                    text
                })
                .map(|ptr| take_string(ptr))
                .unwrap_or_else(|_| id.clone());
            devices.push(Microphone {
                is_default: id == current,
                id,
                name,
            });
        }
        Ok(devices)
    })
}

/// 更新常规、媒体和通信输入；若中途失败，尽力还原之前各角色的端点。
pub fn set_default(id: &str) -> Result<(), String> {
    with_audio(|audio| unsafe {
        let policy: PolicyConfig = CoCreateInstance(&POLICY_CLIENT, None, CLSCTX_ALL)?;
        let set = |id: &str, role| {
            let wide: Vec<u16> = id.encode_utf16().chain([0]).collect();
            (policy.vtable().set_default)(policy.as_raw(), PCWSTR(wide.as_ptr()), role).ok()
        };
        let previous = [eConsole, eMultimedia, eCommunications]
            .map(|role| (role, default_id(&audio, role).ok()));
        for (role, _) in &previous {
            if let Err(err) = set(id, *role) {
                for (r, old) in &previous {
                    if let Some(old) = old {
                        let _ = set(old, *r);
                    }
                }
                return Err(err);
            }
        }
        Ok(())
    })
}

//! 系统录音端点与跨平台轮换规则。
use serde::Serialize;

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Microphone {
    pub id: String,
    pub name: String,
    pub is_default: bool,
}

/// 保留配置顺序，忽略离线设备。默认输入不在列表中时从第一个在线设备开始。
pub fn next_microphone<'a>(
    ids: &[String],
    devices: &'a [Microphone],
) -> Result<&'a Microphone, String> {
    if ids.is_empty() {
        return Err("请先在 RT 轮盘中勾选麦克风".into());
    }
    let start = ids
        .iter()
        .position(|id| devices.iter().any(|d| d.is_default && d.id == *id))
        .map_or(0, |index| index + 1);
    ids.iter()
        .cycle()
        .skip(start)
        .take(ids.len())
        .find_map(|id| devices.iter().find(|d| d.id == *id && !d.is_default))
        .ok_or_else(|| "没有其他已勾选且在线的麦克风".into())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ordered_cycle_skips_offline_and_never_uses_unselected_devices() {
        let ids = ["usb".into(), "offline".into(), "mini".into()];
        let mut devices = ["virtual", "mini", "usb"].map(|id| Microphone {
            id: id.into(),
            name: "同名".into(),
            is_default: id == "virtual",
        });
        assert_eq!(next_microphone(&ids, &devices).unwrap().id, "usb");
        devices[0].is_default = false;
        devices[2].is_default = true;
        assert_eq!(next_microphone(&ids, &devices).unwrap().id, "mini");
        assert!(next_microphone(&ids[..2], &devices).is_err());
        devices[2].is_default = false;
        devices[1].is_default = true;
        assert_eq!(next_microphone(&ids, &devices).unwrap().id, "usb");
        assert!(next_microphone(&[], &devices).is_err());
        assert!(next_microphone(&ids, &[]).is_err());
    }
}

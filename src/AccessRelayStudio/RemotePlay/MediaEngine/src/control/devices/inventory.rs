//! Resolve only a configured hardware identity. Virtual parents and ambiguous matches are refused.
use super::{Binding, Hardware};
use crate::platform::wide;
use windows::core::GUID;
#[repr(C)]
struct Property {
    fmt: GUID,
    pid: u32,
}
const CONTAINER: Property = Property {
    fmt: GUID::from_u128(0x8c7ed206_3f8a_4827_b3ab_ae9e1faefc6c),
    pid: 2,
};
const HID: GUID = GUID::from_u128(0x4d1e55b2_f16f_11cf_88cb_001111000030);
#[link(name = "cfgmgr32")]
unsafe extern "system" {
    fn CM_Locate_DevNodeW(node: *mut u32, id: *const u16, flags: u32) -> u32;
    fn CM_Get_DevNode_PropertyW(
        node: u32,
        key: *const Property,
        ty: *mut u32,
        data: *mut u8,
        size: *mut u32,
        flags: u32,
    ) -> u32;
    fn CM_Get_Device_IDW(node: u32, id: *mut u16, len: u32, flags: u32) -> u32;
    fn CM_Get_Parent(parent: *mut u32, node: u32, flags: u32) -> u32;
    fn CM_Get_Device_ID_List_SizeW(length: *mut u32, filter: usize, flags: u32) -> u32;
    fn CM_Get_Device_ID_ListW(filter: usize, out: *mut u16, length: u32, flags: u32) -> u32;
    fn CM_Get_Device_Interface_List_SizeW(
        length: *mut u32,
        kind: *const GUID,
        id: usize,
        flags: u32,
    ) -> u32;
    fn CM_Get_Device_Interface_ListW(
        kind: *const GUID,
        id: usize,
        out: *mut u16,
        length: u32,
        flags: u32,
    ) -> u32;
}
fn list(hid: bool) -> Vec<String> {
    let mut len = 0;
    unsafe {
        let status = if hid {
            CM_Get_Device_Interface_List_SizeW(&mut len, &HID, 0, 0)
        } else {
            CM_Get_Device_ID_List_SizeW(&mut len, 0, 256)
        };
        if status != 0 || !(2..=4_194_304).contains(&len) {
            return vec![];
        }
        let mut buf = vec![0u16; len as usize];
        let status = if hid {
            CM_Get_Device_Interface_ListW(&HID, 0, buf.as_mut_ptr(), len, 0)
        } else {
            CM_Get_Device_ID_ListW(0, buf.as_mut_ptr(), len, 256)
        };
        if status != 0 {
            return vec![];
        }
        buf.split(|&x| x == 0)
            .filter(|s| !s.is_empty())
            .map(|s| String::from_utf16_lossy(s).to_ascii_uppercase())
            .collect()
    }
}
fn virtual_id(id: &str) -> bool {
    id.starts_with("SWD\\")
        || [
            "HIDMAESTRO",
            "VIGEM",
            "VJOY",
            "USBIP",
            "SYNTHETICGAMEPAD",
            "VIRTUAL",
        ]
        .iter()
        .any(|s| id.contains(s))
}
fn node(id: &str) -> Option<u32> {
    let mut node = 0;
    (unsafe { CM_Locate_DevNodeW(&mut node, wide(id).as_ptr(), 0) } == 0).then_some(node)
}
fn container(node: u32) -> Option<[u8; 16]> {
    let (mut kind, mut bytes, mut out) = (0, 16, [0u8; 16]);
    let ok = unsafe {
        CM_Get_DevNode_PropertyW(node, &CONTAINER, &mut kind, out.as_mut_ptr(), &mut bytes, 0)
    } == 0;
    (ok && kind == 13
        && bytes == 16
        && out != [0; 16]
        && out
            != [
                0, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255,
            ])
    .then_some(out)
}
fn physical(mut node: u32) -> Option<bool> {
    let (mut usb, mut bluetooth, mut bus) = (false, false, false);
    for _ in 0..32 {
        let mut data = [0u16; 512];
        if unsafe { CM_Get_Device_IDW(node, data.as_mut_ptr(), 512, 0) } != 0 {
            return None;
        }
        let id = String::from_utf16_lossy(&data[..data.iter().position(|&n| n == 0)?])
            .to_ascii_uppercase();
        if virtual_id(&id) {
            return Some(false);
        }
        usb |= id.starts_with("USB\\ROOT_HUB");
        bluetooth |= id.starts_with("BTH");
        bus |= id.starts_with("PCI\\VEN_") || id.starts_with("ACPI\\");
        let mut parent = 0;
        if unsafe { CM_Get_Parent(&mut parent, node, 0) } != 0 {
            return (usb || bluetooth && bus).then_some(true);
        }
        node = parent;
    }
    None
}
fn hardware(id: &str) -> Option<Hardware> {
    let field = id.split_once("VID")?.1;
    let (vid, tail) = field.split_once("PID")?;
    let vid = vid.trim_end_matches(['_', '&']);
    let pid = tail.trim_start_matches(['_', '&']);
    Some(Hardware {
        vendor: u16::from_str_radix(vid.get(vid.len().checked_sub(4)?..)?, 16).ok()?,
        product: u16::from_str_radix(pid.get(..4)?, 16).ok()?,
    })
}
pub fn matches(path: &str, container_id: [u8; 16]) -> bool {
    let path = path.to_ascii_uppercase();
    if !path.starts_with("\\\\?\\") || path.ends_with("\\KBD") || virtual_id(&path) {
        return false;
    }
    let Some((id, _)) = path[4..].rsplit_once("#{") else {
        return false;
    };
    node(&id.replace('#', "\\"))
        .is_some_and(|n| container(n) == Some(container_id) && physical(n) == Some(true))
}
pub fn interfaces(binding: &Binding) -> Vec<String> {
    list(true)
        .into_iter()
        .filter(|s| matches(s, binding.container))
        .collect()
}
#[derive(Clone, Copy, Default)]
pub struct Presence {
    pub present: bool,
    pub unique: bool,
}
pub fn scan(bindings: [&Binding; 2]) -> [Presence; 2] {
    let mut seen = [false; 2];
    let mut ambiguous = [false; 2];
    for id in list(false) {
        let Some(hw) = hardware(&id) else {
            continue;
        };
        for (idx, b) in bindings.iter().enumerate() {
            if hw != b.id || !b.enabled() {
                continue;
            }
            let Some(n) = node(&id) else {
                continue;
            };
            match physical(n) {
                Some(true) => {
                    if let Some(c) = container(n) {
                        if c == b.container {
                            seen[idx] = true;
                        } else {
                            ambiguous[idx] = true;
                        }
                    }
                }
                Some(false) => ambiguous[idx] = true,
                None => {}
            }
        }
    }
    std::array::from_fn(|i| Presence {
        present: seen[i],
        unique: seen[i] && !ambiguous[i],
    })
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn refuses_virtual_ancestors() {
        for name in [
            r"ROOT\VIGEMBUS",
            r"USB\ACCESSRELAY-VIRTUALXBOX",
            r"USBIP\ROOT",
            r"SWD\HID",
        ] {
            assert!(virtual_id(name));
        }
        assert_eq!(
            hardware(r"HID\VID_045E&PID_0B00&IG_00\7").unwrap().product,
            0x0b00
        );
    }
}

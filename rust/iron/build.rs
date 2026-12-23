//! Puts IRON's icon and version information into iron.exe (Explorer, Task Manager), as the WPF Iron.App.exe has them.
//! The resource file is written here and given to the linker, so no resource compiler or extra crate is needed.

use std::path::Path;

const ICON: &str = "../../src/Iron.App/Assets/iron.ico";

/// One resource in the .res format: language neutral for icons, Korean for the version information.
fn resource(out: &mut Vec<u8>, kind: u16, id: u16, language: u16, data: &[u8]) {
    out.extend((data.len() as u32).to_le_bytes());
    out.extend(32u32.to_le_bytes());
    for v in [0xFFFF, kind, 0xFFFF, id] {
        out.extend(v.to_le_bytes());
    }
    out.extend([0; 4]); // data version
    out.extend(0x1030u16.to_le_bytes()); // moveable, pure, discardable
    out.extend(language.to_le_bytes());
    out.extend([0; 8]); // version, characteristics
    out.extend(data);
    pad(out);
}

fn pad(out: &mut Vec<u8>) {
    while !out.len().is_multiple_of(4) {
        out.push(0);
    }
}

fn utf16(s: &str) -> Vec<u8> {
    s.encode_utf16().chain([0]).flat_map(u16::to_le_bytes).collect()
}

/// A block of the version resource: length, value length, type (1 = text), key, value, children.
fn block(key: &str, text: bool, value: &[u8], children: &[Vec<u8>]) -> Vec<u8> {
    let mut out = vec![0, 0];
    out.extend(((if text { value.len() / 2 } else { value.len() }) as u16).to_le_bytes());
    out.extend(u16::from(text).to_le_bytes());
    out.extend(utf16(key));
    pad(&mut out);
    out.extend(value);
    for c in children {
        pad(&mut out);
        out.extend(c);
    }
    let len = (out.len() as u16).to_le_bytes();
    out[..2].copy_from_slice(&len);
    out
}

fn version_info(version: &str) -> Vec<u8> {
    let mut n = version.split('.').map(|p| p.parse::<u32>().expect("a numeric version")).chain(std::iter::repeat(0));
    let mut next = || n.next().unwrap_or(0);
    let (high, low) = (next() << 16 | next(), next() << 16);
    let mut fixed = Vec::new();
    // signature, structure version, file version, product version, flags mask, flags, NT, application, subtype, date
    for v in [0xFEEF_04BD, 0x1_0000, high, low, high, low, 0x3F, 0, 0x4_0004, 1, 0, 0, 0] {
        fixed.extend(u32::to_le_bytes(v));
    }
    let strings: Vec<_> = [
        ("CompanyName", "PC Control Center contributors"),
        ("FileDescription", "IRON (Rust)"),
        ("FileVersion", version),
        ("InternalName", "iron"),
        ("OriginalFilename", "iron.exe"),
        ("ProductName", "IRON"),
        ("ProductVersion", version),
    ]
    .iter()
    .map(|(k, v)| block(k, true, &utf16(v), &[]))
    .collect();
    let table = block("041204B0", true, &[], &strings); // Korean, UTF-16
    let translation = block("Translation", false, &[0x12, 0x04, 0xB0, 0x04], &[]);
    block("VS_VERSION_INFO", false, &fixed, &[block("StringFileInfo", true, &[], &[table]), block("VarFileInfo", true, &[], &[translation])])
}

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed={ICON}");
    let env = |k: &str| std::env::var(k).unwrap_or_default();
    if env("CARGO_CFG_TARGET_OS") != "windows" || env("CARGO_CFG_TARGET_ENV") != "msvc" {
        return;
    }
    let ico = std::fs::read(ICON).expect("iron.ico");
    let mut res = Vec::new();
    resource(&mut res, 0, 0, 0, &[]); // the empty entry every 32-bit .res starts with
    res[16..32].fill(0);
    // the group lists the images as the .ico does, with a resource id in place of the file offset
    let mut group = ico[..6].to_vec();
    for i in 0..u16::from_le_bytes([ico[4], ico[5]]) {
        let e = &ico[6 + 16 * i as usize..][..16];
        let at = |o: usize| u32::from_le_bytes([e[o], e[o + 1], e[o + 2], e[o + 3]]) as usize;
        resource(&mut res, 3, i + 1, 0, &ico[at(12)..at(12) + at(8)]);
        group.extend(&e[..12]);
        group.extend((i + 1).to_le_bytes());
    }
    resource(&mut res, 14, 1, 0, &group);
    resource(&mut res, 16, 1, 0x0412, &version_info(&env("CARGO_PKG_VERSION")));
    let file = Path::new(&env("OUT_DIR")).join("iron.res");
    std::fs::write(&file, res).expect("iron.res");
    println!("cargo:rustc-link-arg-bins={}", file.display());
}

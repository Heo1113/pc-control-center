//! NVMe temperature as Windows' storage driver reports it (IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceTemperatureProperty)
//! and IRON's rule for the SSD temperature shown (Iron.Stage2 StorageTemperature and Composer.SsdTemperature). Pure: the
//! Windows reads are in sensors.rs.

use crate::model::SourceState;

pub const STORAGE_DEVICE_TEMPERATURE_PROPERTY: u32 = 52;
pub const BUS_TYPE_NVME: u32 = 17;
const HEADER: usize = 24;
const INFO: usize = 16;
const MIN_PLAUSIBLE_C: f64 = -40.0;
const MAX_PLAUSIBLE_C: f64 = 150.0;

/// STORAGE_TEMPERATURE_DATA_DESCRIPTOR: the composite temperature (the entry with index 0) or why there is none, and how
/// many entries the driver reported. Values 0 and -1 mean "not reported"; values outside -40..150 °C are not shown.
pub fn parse_temperature(data: &[u8]) -> (Option<f64>, Option<String>, usize) {
    if data.len() < HEADER {
        return (None, Some(format!("드라이버 응답이 너무 짧음 ({}바이트 < {HEADER})", data.len())), 0);
    }
    let size = u32::from_le_bytes([data[4], data[5], data[6], data[7]]) as usize;
    let count = u16::from_le_bytes([data[12], data[13]]) as usize;
    if count == 0 {
        return (None, Some("드라이버가 온도 센서를 보고하지 않음 (InfoCount 0)".into()), 0);
    }
    if size != 0 && size < HEADER {
        return (None, Some(format!("드라이버 응답 크기 필드가 올바르지 않음 (Size {size})")), count);
    }
    // only the entries really in the buffer, and inside the size the driver declared when it declared one
    let limit = if size == 0 { data.len() } else { size.min(data.len()) };
    let present = count.min(limit.saturating_sub(HEADER) / INFO);
    if present == 0 {
        return (None, Some(format!("드라이버 응답에 센서 항목 없음 (InfoCount {count}, {}바이트)", data.len())), count);
    }
    for i in 0..present {
        let e = &data[HEADER + i * INFO..HEADER + (i + 1) * INFO];
        if u16::from_le_bytes([e[0], e[1]]) != 0 {
            continue;
        }
        let t = i16::from_le_bytes([e[2], e[3]]);
        if t == 0 || t == -1 {
            return (None, Some(format!("센서 값 {t} — 보고되지 않은 값으로 취급")), count);
        }
        let c = t as f64;
        if !(MIN_PLAUSIBLE_C..=MAX_PLAUSIBLE_C).contains(&c) {
            return (None, Some(format!("범위 밖 값 {t}°C (허용 -40…150)")), count);
        }
        return (Some(c), None, count);
    }
    (None, Some(format!("복합 온도(Index 0) 항목 없음 (센서 {count}개)")), count)
}

/// A failed temperature query as a reason the user can act on.
pub fn win32_reason(error: u32) -> String {
    match error {
        1 | 50 => format!("드라이버가 온도 질의를 지원하지 않음 (Win32 오류 {error})"),
        5 => "권한 없음 — 관리자 권한 없이 읽을 수 없음 (Win32 오류 5)".into(),
        87 => "드라이버가 이 질의 형식을 받지 않음 (Win32 오류 87)".into(),
        _ => format!("온도 질의 실패 (Win32 오류 {error})"),
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NvmeDisk {
    pub number: u32,
    pub model: Option<String>,
    pub temp_c: Option<f64>,
    pub reason: Option<String>,
}

/// One read of every NVMe disk. `error`: nothing could be read; `note`: something limits the result although it ran.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct NvmeReading {
    pub disks: Vec<NvmeDisk>,
    pub error: Option<String>,
    pub note: Option<String>,
}

impl NvmeReading {
    pub fn valid(&self) -> usize {
        self.disks.iter().filter(|d| d.temp_c.is_some()).count()
    }

    pub fn max_c(&self) -> Option<f64> {
        self.disks.iter().filter_map(|d| d.temp_c).reduce(f64::max)
    }

    fn missing(&self) -> Vec<String> {
        self.disks
            .iter()
            .filter(|d| d.temp_c.is_none())
            .map(|d| format!("디스크 {}: {}", d.number, d.reason.as_deref().unwrap_or("값 없음")))
            .collect()
    }

    /// The diagnostics line (StorageTemperature.Status).
    pub fn status(&self) -> (SourceState, String) {
        if let Some(e) = &self.error {
            return (SourceState::Offline, e.clone());
        }
        let note = self.note.as_ref().map(|n| format!(" · {n}")).unwrap_or_default();
        if self.disks.is_empty() {
            return (SourceState::Unavailable, format!("NVMe 디스크 없음 (버스 형식이 NVMe인 디스크가 없음){note}"));
        }
        let missing = self.missing();
        if self.valid() == 0 {
            return (SourceState::Unavailable, format!("NVMe {}개 모두 온도 없음 — {}{note}", self.disks.len(), missing.join("; ")));
        }
        if missing.is_empty() {
            (SourceState::Live, format!("NVMe {}개{note}", self.disks.len()))
        } else {
            (SourceState::Partial, format!("NVMe {}/{}개 — {}{note}", self.valid(), self.disks.len(), missing.join("; ")))
        }
    }
}

/// The SSD temperature shown, its source and the detail: Windows' driver when at least one NVMe disk gave a value (the
/// highest), otherwise HWiNFO's highest confirmed NVMe drive, otherwise N/A with both reasons. Never mixed in one value.
pub fn ssd_temperature(native: Option<&NvmeReading>, hwinfo_max_c: Option<f64>, hwinfo_read: bool) -> (Option<f64>, Option<String>, String) {
    if let Some(n) = native
        && let Some(c) = n.max_c()
    {
        let missing = n.missing();
        let mut detail = format!("Windows 저장장치 드라이버 · NVMe {}/{}개 중 최고", n.valid(), n.disks.len());
        if !missing.is_empty() {
            detail += &format!(" · 값 없음 — {}", missing.join("; "));
        }
        if let Some(note) = &n.note {
            detail += &format!(" · {note}");
        }
        return (Some(c), Some("Windows 저장장치 드라이버".into()), detail);
    }
    let why = match native {
        None => Some("사용 안 함 또는 값 없음".to_string()),
        Some(NvmeReading { error: Some(e), .. }) => Some(e.clone()),
        Some(n) if n.disks.is_empty() => Some(format!("NVMe 디스크 없음{}", n.note.as_ref().map(|x| format!(" · {x}")).unwrap_or_default())),
        Some(n) => Some(format!("온도를 준 NVMe 디스크 없음 — {}", n.missing().join("; "))),
    };
    if let Some(h) = hwinfo_max_c {
        let tail = why.map(|w| format!(" · Windows 질의: {w}")).unwrap_or_default();
        return (Some(h), Some("HWiNFO".into()), format!("HWiNFO S.M.A.R.T. (확인된 NVMe 드라이브 중 최고){tail}"));
    }
    let head = why.map(|w| format!("Windows 질의: {w} · ")).unwrap_or_default();
    (None, None, format!("{head}{}", if hwinfo_read { "HWiNFO: NVMe 온도 매핑 없음" } else { "HWiNFO 값 없음" }))
}

/// STORAGE_DEVICE_DESCRIPTOR: the model (vendor dropped when it is only "ATA" or "NVMe") and the bus type.
pub fn parse_device(data: &[u8]) -> (Option<String>, Option<u32>) {
    let (model, _, bus) = parse_device_with_serial(data);
    (model, bus)
}

/// The same with the serial number, used only to match a HWiNFO drive group to its disk (never shown or stored).
pub fn parse_device_with_serial(data: &[u8]) -> (Option<String>, Option<String>, Option<u32>) {
    if data.len() < 32 {
        return (None, None, None);
    }
    let at = |field: usize| -> Option<String> {
        let off = u32::from_le_bytes(data[field..field + 4].try_into().ok()?) as usize;
        if off == 0 || off >= data.len() {
            return None;
        }
        let end = data[off..].iter().position(|&b| b == 0).map_or(data.len(), |p| off + p);
        let s = String::from_utf8_lossy(&data[off..end]).trim().to_string();
        (!s.is_empty()).then_some(s)
    };
    let (vendor, product, serial) = (at(12), at(16), at(24));
    let bus = u32::from_le_bytes([data[28], data[29], data[30], data[31]]);
    let model = match (vendor, product) {
        (Some(v), p) if v.eq_ignore_ascii_case("ATA") || v.eq_ignore_ascii_case("NVMe") => p,
        (None, p) => p,
        (Some(v), None) => Some(v),
        (Some(v), Some(p)) => Some(format!("{v} {p}")),
    };
    (model, serial, Some(bus))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn descriptor(entries: &[(u16, i16)], size: Option<u32>) -> Vec<u8> {
        let mut d = vec![0u8; HEADER + entries.len() * INFO];
        let total = size.unwrap_or(d.len() as u32);
        d[4..8].copy_from_slice(&total.to_le_bytes());
        d[12..14].copy_from_slice(&(entries.len() as u16).to_le_bytes());
        for (i, (index, t)) in entries.iter().enumerate() {
            let o = HEADER + i * INFO;
            d[o..o + 2].copy_from_slice(&index.to_le_bytes());
            d[o + 2..o + 4].copy_from_slice(&t.to_le_bytes());
        }
        d
    }

    #[test]
    fn composite_is_index_zero_and_implausible_values_are_refused() {
        assert_eq!(parse_temperature(&descriptor(&[(1, 70), (0, 45)], None)).0, Some(45.0));
        assert_eq!(parse_temperature(&descriptor(&[(1, 70)], None)).0, None);
        assert_eq!(parse_temperature(&descriptor(&[(0, -1)], None)).0, None);
        assert_eq!(parse_temperature(&descriptor(&[(0, 0)], None)).0, None);
        assert_eq!(parse_temperature(&descriptor(&[(0, 200)], None)).0, None);
        assert_eq!(parse_temperature(&[0u8; 10]).0, None);
        // the declared size cuts the second entry off
        assert_eq!(parse_temperature(&descriptor(&[(1, 70), (0, 45)], Some((HEADER + INFO) as u32))).0, None);
        assert_eq!(parse_temperature(&descriptor(&[], None)).1.as_deref(), Some("드라이버가 온도 센서를 보고하지 않음 (InfoCount 0)"));
    }

    #[test]
    fn ssd_rule_prefers_the_driver_and_never_mixes() {
        let n = NvmeReading {
            disks: vec![
                NvmeDisk { number: 0, temp_c: Some(41.0), ..Default::default() },
                NvmeDisk { number: 1, temp_c: Some(48.0), ..Default::default() },
                NvmeDisk { number: 2, reason: Some("x".into()), ..Default::default() },
            ],
            ..Default::default()
        };
        let (c, src, detail) = ssd_temperature(Some(&n), Some(60.0), true);
        assert_eq!((c, src.as_deref()), (Some(48.0), Some("Windows 저장장치 드라이버")));
        assert!(detail.contains("2/3") && detail.contains("디스크 2: x"));
        let none = NvmeReading::default();
        assert_eq!(ssd_temperature(Some(&none), Some(60.0), true).0, Some(60.0));
        let (c, _, detail) = ssd_temperature(Some(&none), None, false);
        assert_eq!(c, None);
        assert!(detail.contains("NVMe 디스크 없음") && detail.contains("HWiNFO 값 없음"));
    }

    #[test]
    fn device_descriptor_model_and_bus() {
        let mut d = vec![0u8; 64];
        d[12..16].copy_from_slice(&40u32.to_le_bytes());
        d[16..20].copy_from_slice(&45u32.to_le_bytes());
        d[28..32].copy_from_slice(&BUS_TYPE_NVME.to_le_bytes());
        d[40..44].copy_from_slice(b"NVMe");
        d[45..56].copy_from_slice(b"Samsung 990");
        assert_eq!(parse_device(&d), (Some("Samsung 990".into()), Some(17)));
    }
}

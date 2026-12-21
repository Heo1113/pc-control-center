//! What IRON's power and devices pages say (ShellViewModel.ApplyPower and the NVML comparison, WireViewViewModel.Apply,
//! FluxViewModel's preview), as text the pages draw. Pure, so it is tested on every platform.

use crate::alerts::{pin_level, PinLevel, StatusKind};
use crate::model::Snapshot;
use crate::settings::Settings;

/// WireViewViewModel.PinScaleA: the pin meters' full scale.
pub const PIN_SCALE_A: f64 = 9.5;

/// Fmt.Int: rounded, "—" when missing.
fn int(v: Option<f64>) -> String {
    v.filter(|v| v.is_finite()).map_or_else(|| "—".into(), |v| format!("{}", v.round() + 0.0))
}

/// Fmt.Krw: grouped thousands.
fn krw(v: f64) -> String {
    let whole = v.round() as i64;
    let digits = whole.abs().to_string();
    let mut out = String::from(if whole < 0 { "-" } else { "" });
    for (i, c) in digits.chars().enumerate() {
        if i > 0 && (digits.len() - i).is_multiple_of(3) {
            out.push(',');
        }
        out.push(c);
    }
    out
}

/// ProcessRowViewModel.Short: "RTX 5080" → "5080".
fn short_adapter(name: &str) -> String {
    if let Some(rest) = name.strip_prefix("RTX ") {
        rest.to_string()
    } else if name.contains("Basic Render") {
        "SW".into()
    } else {
        name.to_string()
    }
}

/// What the power page says, worked out as IRON's ShellViewModel (ApplyPower, the NVML comparison) and
/// WireViewViewModel.Apply do. The port never holds the WireView's USB port (HWiNFO reads it), so it is always "active".
#[derive(Debug, PartialEq)]
pub struct PowerTexts {
    pub reading: bool,
    pub alert: bool,
    pub title: String,
    pub subtitle: &'static str,
    pub source: &'static str,
    pub state: (StatusKind, &'static str),
    pub power: String,
    pub rating: Option<f64>,
    pub rating_text: String,
    pub voltage: String,
    pub connector: String,
    pub fan: String,
    pub delta: String,
    pub confirm: Option<String>,
    pub threshold: String,
    /// P1..P6: the current shown (None when inactive) and its level.
    pub pins: [(Option<f64>, PinLevel); 6],
    pub board_label: String,
    pub board: String,
    pub slot: String,
    pub trend_label: String,
    pub total: String,
    pub cost: String,
    pub partial: bool,
    pub note: String,
    /// The GPU whose NVML power is compared and charted (IRON's AttachedGpuIndex).
    pub attached: Option<usize>,
}

pub fn power_texts(s: &Snapshot, settings: &Settings, loading: bool, pin_alert: bool, pin_over: usize) -> PowerTexts {
    // IRON's mock puts the simulated WireView on GPU 00; HWiNFO does not say which card it sits on
    let attached = (s.mock && !s.gpus.is_empty()).then_some(0);
    let gpu = attached.and_then(|i| s.gpus.get(i));
    let name = gpu.map(|g| crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone()));
    let w = s.wireview.as_ref();
    let reading = w.is_some();
    let alert = reading && pin_alert;
    let limit = settings.pin_current_limit_a;
    let state = if loading {
        (StatusKind::Loading, "확인 중...")
    } else if !reading {
        (
            StatusKind::Disconnected,
            match s.wireview_usb {
                Some(true) => "USB 장치 감지됨 · HWiNFO 값 없음",
                Some(false) => "미연결 · USB 장치 없음",
                None => "미연결",
            },
        )
    } else if alert {
        (StatusKind::Alert, "핀 불균형 주의 (3회 연속 확인)")
    } else {
        (StatusKind::Online, "연결됨 · 읽기 전용")
    };
    let rating = w.and_then(|w| match (w.power_w, w.cable_rating_w) {
        (Some(p), Some(r)) if r > 0 => Some(p / r as f64),
        _ => None,
    });
    let rating_text = match (rating, w.and_then(|w| w.cable_rating_w)) {
        (Some(r), Some(c)) => format!("정격 {c} W의 {}%", int(Some(r * 100.0))),
        _ => "정격 대비 —".into(),
    };
    let pins_a = w.map_or(&[][..], |w| &w.pins_a[..]);
    let mut pins = [(None, PinLevel::Inactive); 6];
    for (i, p) in pins.iter_mut().enumerate() {
        if let Some(a) = pins_a.get(i).copied() {
            let level = pin_level(a, limit, reading);
            *p = ((level != PinLevel::Inactive).then_some(a), level);
        }
    }
    let delta = match (pins_a.iter().copied().reduce(f64::max), pins_a.iter().copied().reduce(f64::min)) {
        (Some(hi), Some(lo)) => format!("{:.2} A", hi - lo),
        _ => "—".into(),
    };
    let measuring = !s.gpus.is_empty();
    let board = match gpu {
        Some(g) if measuring => g.power_w.map_or_else(|| "N/A".into(), |p| format!("{p:.0} W")),
        _ => "—".into(),
    };
    let slot = match (gpu.and_then(|g| g.power_w), w.and_then(|w| w.power_w)) {
        (Some(nv), Some(wv)) if measuring => format!("{:.1} W", nv as f64 - wv),
        _ => "—".into(),
    };
    // PowerTotal: every GPU counts; one without power makes the sum partial, never 0 W
    let reported: Vec<f64> = s.gpus.iter().filter_map(|g| g.power_w.map(f64::from)).filter(|w| w.is_finite() && *w >= 0.0).collect();
    let (total, cost, partial, note) = if !measuring {
        let note = if loading { "센서 초기화 중입니다." } else { "GPU 센서가 연결되지 않아 전력을 표시하지 않습니다." };
        ("—".into(), "—".into(), false, note.to_string())
    } else if reported.len() == s.gpus.len() {
        let sum: f64 = reported.iter().sum();
        let rate = settings.tariff_krw_per_kwh.filter(|r| *r >= 0.0);
        let cost = rate.map_or_else(|| "단가 미설정".to_string(), |r| format!("{} ₩/h", krw(sum / 1000.0 * r)));
        let note = if rate.is_none() {
            "전기요금 단가가 설정되지 않아 시간당 요금을 계산하지 않습니다."
        } else {
            "시간당 요금은 GPU 보드 전력 × 단가로 낸 추정치입니다 (PC 전체 전력 아님)."
        };
        (format!("{} W", int(Some(sum))), cost, false, note.to_string())
    } else {
        let n = s.gpus.len();
        ("일부 미확인".into(), "미합산".into(), true, format!("GPU {n}개 중 {}개의 전력 값이 없어 합계 전력과 요금을 계산하지 않습니다.", n - reported.len()))
    };
    PowerTexts {
        reading,
        alert,
        title: format!("WireView Pro II · {}", name.as_deref().unwrap_or("연결 GPU 미확인")),
        subtitle: if s.mock {
            "12V-2x6 커넥터 실측 · 읽기 전용 조회 · 펌웨어 v05 · USB 상세 정보는 '외부 장치'에"
        } else {
            "12V-2x6 커넥터 실측 · HWiNFO 경유 · 펌웨어 확인 안 됨 · 직접 USB 미구현"
        },
        source: if s.mock { "출처: WIREVIEW USB" } else { "출처: HWiNFO REST" },
        state,
        power: w.and_then(|w| w.power_w).map_or_else(|| "—".into(), |p| format!("{p:.1}")),
        rating,
        rating_text,
        voltage: w.and_then(|w| w.voltage_v).map_or_else(|| "—".into(), |v| format!("{v:.2} V")),
        connector: w.map_or_else(|| "—".into(), |w| format!("{}/{}°C", int(w.connector_in_c), int(w.connector_out_c))),
        fan: w.map_or_else(|| "—".into(), |w| format!("{}% · {}W", int(w.fan_duty_pct), w.cable_rating_w.map_or_else(|| "—".into(), |r| r.to_string()))),
        delta,
        confirm: (reading && !alert && pin_over > 0).then(|| format!("주의 기준 초과 확인 중 {pin_over}/3")),
        threshold: format!("주의 기준 {limit:.1} A (설정) · 최대 {PIN_SCALE_A:.1} A/핀"),
        pins,
        board_label: name.as_ref().map_or_else(|| "보드 전력 (연결 GPU 미확인)".into(), |n| format!("{n} 보드 전력")),
        board,
        slot,
        trend_label: name.as_ref().map_or_else(|| "NVML (연결 GPU 미확인)".into(), |n| format!("{} NVML", short_adapter(n))),
        total,
        cost,
        partial,
        note,
        attached,
    }
}


/// The devices page's texts (DevicesView.xaml's bindings).
#[derive(Debug, PartialEq)]
pub struct DeviceTexts {
    pub flux_status: String,
    pub preview: String,
    pub badge: &'static str,
    pub card: String,
    pub firmware: &'static str,
    pub port_owner: &'static str,
    pub state: &'static str,
    pub footnote: &'static str,
}

pub fn device_texts(s: &Snapshot, loading: bool, pin_alert: bool) -> DeviceTexts {
    let wire = power_texts(s, &Settings::default(), loading, pin_alert, 0);
    let gpu = s.gpus.iter().find(|g| g.index == 0);
    let caption = gpu.map_or_else(|| "GPU 00".to_string(), |g| format!("GPU 00 · {}", crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone())));
    let temp = gpu.and_then(|g| g.temp_c).map_or_else(|| "N/A".into(), |t| format!("{:.1}°C", f64::from(t)));
    let card = match wire.attached.and_then(|i| s.gpus.get(i)) {
        Some(g) => crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone()),
        None => "연결 GPU 미확인 (HWiNFO 경유)".into(),
    };
    DeviceTexts {
        flux_status: s.flux.as_ref().map_or_else(|| "실측 모드와 --cpu-pawnio 필요".to_string(), |f| f.state.clone()),
        preview: format!("표시 미리보기 · {caption}  {temp}"),
        badge: if s.mock { "읽기 전용" } else { "HWiNFO 경유" },
        card,
        firmware: if s.mock { "v05 · 읽기 전용 조회" } else { "확인 안 됨 — IRON은 장치와 직접 통신하지 않음 (직접 USB 통신 미구현)" },
        port_owner: if s.mock { "IRON 조회 중 (읽기 전용)" } else { "IRON은 COM 포트를 열지 않음 — HWiNFO가 읽음 (소유 프로그램 확인 안 됨)" },
        state: wire.state.1,
        footnote: if s.mock {
            "Stage 1: 실제 USB 장치(Antec FLUX PRO, WireView Pro II)에 접근하지 않습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요."
        } else {
            "실측 모드: FLUX PRO 송신은 설정에서 별도로 켭니다. WireView는 직접 USB 통신 미구현 상태입니다. WireView 값은 HWiNFO REST로만 읽습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요."
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn demo_reads_like_irons_mock() {
        let s = crate::model::demo(0);
        let t = power_texts(&s, &Settings::default(), false, false, 0);
        assert!(t.reading);
        assert_eq!(t.source, "출처: WIREVIEW USB");
        assert_eq!(t.state, (StatusKind::Online, "연결됨 · 읽기 전용"));
        assert_eq!(t.attached, Some(0));
        assert!(t.board_label.ends_with(" 보드 전력"));
        assert!(t.trend_label.ends_with(" NVML") && !t.trend_label.starts_with("RTX "));
        assert_eq!(t.threshold, "주의 기준 7.0 A (설정) · 최대 9.5 A/핀");
        assert!(t.pins.iter().all(|(a, l)| a.is_some() && *l != PinLevel::Inactive));
        assert_eq!(t.cost, "단가 미설정");
        assert!(t.total.ends_with(" W"));
    }

    #[test]
    fn real_data_does_not_guess_the_card() {
        let mut s = crate::model::demo(0);
        s.mock = false;
        let settings = Settings { tariff_krw_per_kwh: Some(150.0), ..Settings::default() };
        let t = power_texts(&s, &settings, false, false, 0);
        assert_eq!(t.attached, None);
        assert_eq!(t.board, "—");
        assert_eq!(t.slot, "—");
        assert_eq!(t.title, "WireView Pro II · 연결 GPU 미확인");
        assert!(t.cost.ends_with(" ₩/h"));
        // a GPU without power: no sum, never 0 W
        s.gpus[1].power_w = None;
        let t = power_texts(&s, &settings, false, false, 0);
        assert_eq!((t.total.as_str(), t.cost.as_str(), t.partial), ("일부 미확인", "미합산", true));
        // no WireView values
        s.wireview = None;
        s.wireview_usb = Some(false);
        let t = power_texts(&s, &settings, false, false, 0);
        assert_eq!(t.state, (StatusKind::Disconnected, "미연결 · USB 장치 없음"));
        assert_eq!((t.power.as_str(), t.delta.as_str(), t.rating_text.as_str()), ("—", "—", "정격 대비 —"));
    }

    #[test]
    fn devices_say_what_iron_knows() {
        let mut s = crate::model::demo(0);
        let t = device_texts(&s, false, false);
        assert_eq!(t.badge, "읽기 전용");
        assert!(t.preview.starts_with("표시 미리보기 · GPU 00 · ") && t.preview.ends_with("°C"));
        s.mock = false;
        s.gpus.clear();
        let t = device_texts(&s, false, false);
        assert_eq!((t.badge, t.card.as_str()), ("HWiNFO 경유", "연결 GPU 미확인 (HWiNFO 경유)"));
        assert_eq!(t.preview, "표시 미리보기 · GPU 00  N/A");
    }

    #[test]
    fn numbers_format_like_iron() {
        assert_eq!(int(Some(41.5)), "42");
        assert_eq!(int(Some(-0.2)), "0");
        assert_eq!(krw(1234567.4), "1,234,567");
        assert_eq!(short_adapter("RTX 5080"), "5080");
    }
}

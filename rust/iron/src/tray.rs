//! IRON's tray popup (Views/TrayView.xaml and .cs): the dark head with the wordmark, the state and the close key; the
//! two labels; per GPU the popup slab and its top-process line; the CPU · RAM · SSD strip; WireView when external
//! devices are shown; the source dots, the trend key and "열기  →".

use crate::alerts::StatusKind;
use crate::ink::*;
use crate::instruments::{self, Reading, ALLOCATION, BRIGHT, QUIET, SECONDARY};
use crate::screens::View;
use crate::shell::{self, ACCENT, FG, HEAD, INK, SELECTED, SHADE};
use crate::ui::{Hit, Tip};

pub const WIDTH: f64 = 408.0;
const HI: windows_sys::Win32::Foundation::COLORREF = hex(0xf8f5e9);
const LEADER_RULE: windows_sys::Win32::Foundation::COLORREF = instruments::RULE;

fn compact(gpus: usize) -> bool {
    gpus > 2
}

/// The popup's height: IRON's grid rows (43, 33, the devices, the strip, WireView, 46).
pub fn height(gpus: usize, external: bool) -> f64 {
    let n = gpus.max(1) as f64;
    let c = compact(gpus);
    let (device, leader, gap) = if c { (68.0, 28.0, 5.0) } else { (89.0, 32.0, 7.0) };
    let devices = if gpus == 0 { 40.0 } else { n * (device + leader) + (n - 1.0) * gap };
    43.0 + 33.0 + devices + 8.0 + 35.0 + if external { 6.0 + 18.0 } else { 0.0 } + 46.0
}

/// One reading for the strip: "CPU  21%" ("N/A" while measuring without a value).
fn reading(label: &str, value: Option<f64>, unit: &str, tenths: bool) -> String {
    format!("{label}  {}", value.filter(|v| v.is_finite()).map_or_else(|| "N/A".into(), |v| if tenths { format!("{v:.1}{unit}") } else { format!("{v:.0}{unit}") }))
}

/// A TrayButton: transparent (or `fill`), 2-DIP border only on hover; returns nothing, records the hit.
fn button(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, fill: Option<windows_sys::Win32::Foundation::COLORREF>, hit: Hit) {
    if let Some(f) = fill {
        ink.round_rect(x + 2.0, y + 2.0, w - 4.0, h - 4.0, 2.0, f); // inside the 2 DIP border
    }
    if ink.over(x, y, w, h) {
        ink.frame(ACCENT, x, y, w, h, 2.0);
    }
    ink.hit(x, y, w, h, hit);
}

pub fn draw(ink: &mut Ink, w: f64, v: &View) {
    let s = v.snap;
    let (nvml, wddm, signal) = shell::signals(s);
    // ---- head (43): padding 15,5,8,5
    ink.fill(HEAD, 0.0, 0.0, w, 43.0);
    let mid = 21.5;
    let geo = Geometry::parse(shell::WORDMARK);
    let scale = (85.0 / 159.0f64).min(19.0 / 36.0);
    ink.fill_geometry(&geo, 15.0 + (85.0 - 159.0 * scale) / 2.0, mid - 36.0 * scale / 2.0, scale, INK);
    if s.mock {
        let tw = ink.measure("모의", UI_SEMI, 11.0);
        let bh = ink.line_height(UI_SEMI, 11.0) + 2.0;
        ink.fill(SELECTED, 15.0 + 85.0 + 9.0, mid - bh / 2.0, tw + 10.0, bh);
        ink.text("모의", UI_SEMI, 11.0, INK, 15.0 + 85.0 + 9.0 + 5.0, mid, tw + 1.0, Align::Left);
    }
    let close_l = w - 8.0 - 32.0;
    ink.stroke_geometry(&Geometry::parse("M0,0L10,10M10,0L0,10"), close_l + 11.0, mid - 5.0, 1.0, HI, 1.25);
    button(ink, close_l, 5.0, 32.0, 33.0, None, Hit::ClosePopup);
    let alert = v.status.kind == StatusKind::Alert;
    let label = if alert { v.status.short.to_string() } else { signal.name().to_string() };
    let color = shell::state_color(alert, signal);
    let tw = ink.measure(&label, UI_SEMI, 12.0);
    let sw = 2.0 + 7.0 + 16.0 + 6.0 + tw + 7.0 + 2.0;
    let sl = close_l - sw;
    ink.stroke_geometry(&Geometry::parse("M0,6H4L6,1L9,11L11,6H16"), sl + 9.0, mid - 6.0, 1.0, color, 1.2);
    ink.text(&label, UI_SEMI, 12.0, color, sl + 9.0 + 22.0, mid, tw + 1.0, Align::Left);
    button(ink, sl, 5.0, sw, 33.0, None, Hit::Status);
    // ---- labels (33)
    // both at the top of one row, which is as tall as the larger of them and centred
    let (tall, low) = (ink.line_height(UI_BOLD, 13.0), ink.line_height(UI, 12.0));
    let top = 43.0 + ((33.0 - tall) / 2.0).floor();
    ink.text("NVML · VRAM 사용량", UI_BOLD, 13.0, FG, 14.0, top + tall / 2.0, w / 2.0, Align::Left);
    ink.text("WDDM · GPU별 전용 1위", UI, 12.0, FG, w - 14.0, top + low / 2.0, w / 2.0 - 20.0, Align::Right);
    // ---- devices
    let x = 12.0;
    let dw = w - 24.0;
    let mut y = 76.0;
    let c = compact(s.gpus.len());
    let (device_h, leader_h, gap) = if c { (68.0, 28.0, 5.0) } else { (89.0, 32.0, 7.0) };
    if s.gpus.is_empty() {
        ink.text(s.nvml_note.as_deref().unwrap_or("NVIDIA GPU 없음"), UI, 13.0, FG, x + 2.0, y + 20.0, dw, Align::Left);
        y += 40.0;
    }
    for (i, g) in s.gpus.iter().enumerate() {
        if i > 0 {
            y += gap;
        }
        let d = Reading::of(s, i, v.gpu_hot.get(i).copied().unwrap_or(false), None, None);
        instruments::popup_device(ink, x, y, dw, device_h, &d);
        if d.can_navigate {
            instruments::hover(ink, x, y, dw, device_h, ACCENT);
            ink.hit(x, y, dw, device_h, Hit::OpenGpu(g.index));
        }
        ink.tip(x, y, dw, device_h, Tip::PopupGpu(i));
        y += device_h;
        leader(ink, x, y, dw, leader_h, s, &d);
        ink.tip(x, y, dw, leader_h, Tip::Leader(i));
        y += leader_h;
    }
    // ---- CPU · RAM · SSD (margin 12,8,12,0; padding 11,0; 35)
    y += 8.0;
    ink.fill(SHADE, 12.0, y, w - 24.0, 35.0);
    let m = y + 17.5;
    let ram = (s.ram_total > 0).then(|| crate::model::gb(s.ram_used, 1));
    let face = Face(Family::Data, 600);
    ink.text(&reading("CPU", s.cpu_pct.map(f64::from), "%", false), face, 13.0, FG, 23.0, m, w / 3.0, Align::Left);
    ink.text(&reading("RAM", ram, " GB", true), face, 13.0, FG, w / 2.0, m, w / 3.0, Align::Center);
    ink.text(&reading("SSD", s.storage.temp_c, "°C", false), face, 13.0, FG, w - 23.0, m, w / 3.0, Align::Right);
    y += 35.0;
    // ---- WireView (external devices)
    if v.settings.show_external_devices {
        y += 6.0;
        let m = y + 9.0;
        let lw = ink.text("WireView  ", UI_SEMI, 12.0, FG, 15.0, m, w, Align::Left);
        // IRON: "{power} W · {connector °C}" while reading, else the source state
        let text = match s.wireview.as_ref().filter(|wv| wv.power_w.is_some()) {
            Some(wv) => format!(
                "{:.1} W · {}",
                wv.power_w.unwrap_or_default(),
                wv.connector_in_c.map_or_else(|| "—".into(), |c| format!("{c:.0}°C"))
            ),
            None => "연결 안 됨".into(),
        };
        ink.text(&text, UI, 12.0, FG, 15.0 + lw, m, w - 30.0 - lw, Align::Left);
        y += 18.0;
    }
    // ---- buttons (46, margin 12,7)
    let by = y + 7.0;
    let bh = 32.0;
    let bm = by + bh / 2.0;
    let open_w = ink.measure("열기  →", UI_SEMI, 12.0) + 14.0 + 4.0;
    let open_l = w - 12.0 - open_w;
    button(ink, open_l, by, open_w, bh, Some(SELECTED), Hit::OpenWindow);
    ink.text("열기  →", UI_SEMI, 12.0, INK, open_l + open_w / 2.0, bm, open_w, Align::Center);
    let trend_l = open_l - 36.0;
    ink.stroke_geometry(&Geometry::parse("M0,1V13H16M2,10L7,5L11,8L16,2"), trend_l + 10.0, bm - 7.0, 1.0, FG, 1.4);
    button(ink, trend_l, by, 36.0, bh, None, Hit::OpenTrends);
    let mut dx = 12.0 + 3.0;
    for (sig, label) in [(nvml, "NVML"), (wddm, "WDDM")] {
        if label == "WDDM" {
            dx += 12.0 - 3.0;
        }
        ink.fill(shell::dot_color(sig), dx, bm - 3.0, 6.0, 6.0);
        dx += 6.0 + 5.0;
        dx += ink.text(&format!("{label} {}", sig.name()), UI, 11.5, FG, dx, bm, trend_l - dx, Align::Left);
    }
    ink.tip(15.0, by, dx - 15.0, bh, Tip::Sources);
}

/// What InstrumentLeader says: the process, the line, and whether a click can open it.
pub struct Leader<'a> {
    pub row: Option<(&'a crate::wddm::ProcessRow, &'a crate::wddm::AdapterShare)>,
    pub message: String,
    pub confirmed: bool,
}

pub fn leader_of<'a>(s: &'a crate::model::Snapshot, d: &Reading) -> Leader<'a> {
    let slots = crate::procview::slots(&s.procs);
    let slot = slots.iter().find(|sl| sl.name.eq_ignore_ascii_case(&d.name));
    let row = if d.current && d.mapped {
        slot.and_then(|sl| {
            s.procs
                .iter()
                .filter_map(|r| r.usages().find(|u| u.luid == sl.luid && !u.software).map(|u| (r, u)))
                .filter(|(_, u)| u.dedicated.is_some_and(|b| b > 0))
                .max_by_key(|(r, u)| (u.dedicated, std::cmp::Reverse(r.pid)))
        })
    } else {
        None
    };
    let confirmed = d.can_navigate && row.is_some_and(|(r, _)| s.mock || r.identity.as_ref().is_some_and(|i| i.created > 0));
    let message = match row {
        _ if !d.current => format!("WDDM {} · 순위 숨김", shell::signals(s).1.name()),
        _ if !d.mapped => "WDDM · 어댑터 매핑 미확인".into(),
        None => "WDDM · 전용 할당 기록 없음".into(),
        Some((r, _)) => format!("{}{}", r.name, if confirmed { "" } else if !d.can_navigate { " · GPU 확인 대기" } else { " · 식별 대기" }),
    };
    Leader { row, message, confirmed }
}

/// InstrumentLeader: the GPU's largest dedicated-memory process, or why there is none.
#[allow(clippy::too_many_arguments)]
fn leader(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, s: &crate::model::Snapshot, d: &Reading) {
    ink.fill(SELECTED, x, y, w, h);
    ink.fill(LEADER_RULE, x, y, w, 1.0);
    let mid = y + h / 2.0;
    let Leader { row, message, confirmed } = leader_of(s, d);
    let Some((r, u)) = row else {
        ink.text(&message, MONO, 12.0, QUIET, x + 13.0, mid, w - 26.0, Align::Left);
        return;
    };
    let icon = r.identity.as_ref().and_then(|i| i.icon);
    if !crate::pane::draw_icon(ink, x + 13.0, mid - 8.0, 16.0, icon) {
        ink.text(">_", MONO, 12.0, SECONDARY, x + 13.0, mid, 30.0, Align::Left);
    }
    let mut end = x + w - 13.0;
    if confirmed {
        end -= ink.text("→", UI, 14.0, BRIGHT, end, mid, 18.0, Align::Right) + 8.0;
        instruments::hover(ink, x, y, w, h, ACCENT);
        ink.hit(x, y, w, h, Hit::OpenProcess(r.pid, u.luid));
    }
    let gb = u.dedicated.map_or_else(|| "—".into(), |b| format!("{:.2} GB", crate::model::gb(b, 2)));
    end -= ink.text(&gb, MONO_BOLD, 13.0, ALLOCATION, end, mid, 110.0, Align::Right) + 8.0;
    ink.text(&message, MONO, 13.0, BRIGHT, x + 36.0, mid, end - (x + 36.0), Align::Left);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn height_is_irons() {
        assert_eq!(height(2, false), 414.0);
        assert_eq!(height(4, false), 76.0 + 4.0 * 96.0 + 15.0 + 43.0 + 46.0);
    }
}

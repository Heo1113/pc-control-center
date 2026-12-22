//! The window chrome of IRON's ShellView: the graphite bar (wordmark, signature, the three tabs, then state, layout, tray
//! and settings at the right), the optional row for the external-device tabs, and the footer with the NVML and WDDM
//! dots and the keys. Every size follows ShellView.ResizeBar from the window's width and height in DIP.

use crate::ink::*;
use crate::model::{Snapshot, SourceState};
use crate::ui::{Hit, Tab, Tip};
use windows_sys::Win32::Foundation::COLORREF;

pub const WORDMARK: &str = "F0 M0 1H11V35H0ZM24 1H44C53 1 58 5 58 12C58 17 55.6 20 51.2 22L60 35H47.4L40.6 24H35V35H24ZM35 9V16H43C45.6 16 47 15 47 12.5S45.6 9 43 9ZM88 0C100.8 0 107 6.4 107 18S100.8 36 88 36S69 29.6 69 18S75.2 0 88 0ZM88 8.6C82.7 8.6 80.5 11.6 80.5 18S82.7 27.4 88 27.4S95.5 24.4 95.5 18S93.3 8.6 88 8.6ZM119 1H130L148 20V1H159V35H148.5L130 16V35H119Z";
const SETTINGS_ICON: &str = "M0,3 H4 M7,3 H16 M0,8 H10 M13,8 H16 M0,13 H6 M9,13 H16 M5,0 V6 M11,5 V11 M7,10 V16";
const TRAY_ICON: &str = "M0,12 L3,2 H13 L16,12 Z M1,8 H5 L6,10 H10 L11,8 H15";
const LAYOUT_ICON: &str = "M0,0 H15 V12 H0 Z M7.5,0 V12";
const PULSE_ICON: &str = "M0,6 H4 L6,1 L9,11 L11,6 H16";

// Theme/Final.xaml
pub const BG: COLORREF = hex(0xe4e3d9);
pub const PAPER: COLORREF = hex(0xf2f1e9);
pub const SHADE: COLORREF = hex(0xd1d1c5);
pub const FG: COLORREF = hex(0x20251f);
pub const INK: COLORREF = hex(0xfff9eb);
pub const HEAD: COLORREF = hex(0x232923);
pub const MUTED: COLORREF = hex(0x53594f);
pub const RULE: COLORREF = hex(0xa7ac9f);
pub const ACCENT: COLORREF = hex(0xef803c);
pub const MARKER: COLORREF = hex(0x993b0a);
pub const SELECTED: COLORREF = hex(0x313a31);
pub const G1: COLORREF = hex(0x316957);
pub const OK: COLORREF = hex(0xb8da84);
pub const LAG: COLORREF = hex(0xf4c66a);
pub const DANGER: COLORREF = hex(0xff8c80);
pub const QUIET: COLORREF = hex(0xbbc4b8);

/// A data source's state as the header shows it.
pub type Signal = SourceState;

impl SourceState {
    /// MonitorSession.SignalName.
    pub fn name(self) -> &'static str {
        match self {
            Signal::Live => "정상",
            Signal::Stale => "수집 지연",
            Signal::Off => "비활성",
            Signal::Offline => "읽기 실패",
            Signal::Unavailable => "미지원·사용 불가",
            Signal::Partial => "일부 N/A",
            Signal::Synthetic => "모의",
            Signal::Connecting => "연결 중",
        }
    }

    /// MonitorSession.Rank: the highest is the header's state.
    fn rank(self) -> u8 {
        match self {
            Signal::Offline => 6,
            Signal::Stale => 5,
            Signal::Unavailable => 4,
            Signal::Partial => 3,
            Signal::Connecting => 2,
            Signal::Live => 1,
            Signal::Off | Signal::Synthetic => 0,
        }
    }
}

/// NVML, WDDM and the overall signal (MonitorSession.UpdateSignal): the worst source, and at least "일부 N/A" while a source
/// is degraded or a GPU or system figure shows N/A. A source that is switched off counts for nothing.
pub fn signals(s: &Snapshot) -> (Signal, Signal, Signal) {
    let phase = if s.mock { Signal::Live } else { Signal::Connecting };
    let find = |prefix: &str| s.sources.iter().find(|r| r.name.starts_with(prefix)).map_or(phase, |r| r.state);
    let (nvml, wddm) = (find("NVML"), find("WDDM"));
    let mut state = if nvml.rank() >= wddm.rank() { nvml } else { wddm };
    for r in &s.sources {
        if r.state.rank() > state.rank() {
            state = r.state;
        }
    }
    if missing_values(s) && state.rank() < Signal::Partial.rank() {
        state = Signal::Partial;
    }
    (nvml, wddm, state)
}

/// ShellViewModel.HasMissingValues (only once there are GPUs: before that the phase says it).
fn missing_values(s: &Snapshot) -> bool {
    let cpu_source = s.sources.iter().any(|r| r.name == crate::pawnio::CPU_SOURCE);
    !s.gpus.is_empty()
        && (s.sources.iter().any(|r| r.state.degraded())
            || s.gpus.iter().any(|g| g.temp_c.is_none() || g.power_w.is_none() || g.util_pct.is_none() || g.mem_used.is_none() || g.mem_total.is_none())
            || s.cpu_pct.is_none()
            || s.cpu.tctl_c.is_none()
            || (cpu_source && s.cpu.package_power_w.is_none())
            || s.ram_total == 0
            || s.storage.temp_c.is_none()
            || s.storage.read_mbps.is_none())
}

/// The sizes ShellView.ResizeBar gives the chrome for a window of `w` × `h` DIP.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Chrome {
    pub w: f64,
    pub h: f64,
    pub tight: bool,
    pub compact: bool,
    pub inset: f64,
    pub gap: f64,
    pub header: f64,
    pub pad_y: f64,
    pub logo_w: f64,
    pub signature: bool,
    pub signature_size: f64,
    pub show_layout: bool,
    pub state_max: f64,
    pub bar_font: f64,
    pub first_margin: f64,
    pub tab_pad: f64,
    pub footer: f64,
    pub footer_font: f64,
    /// The optional row (external devices) is 36 DIP when shown.
    pub optional: f64,
}

pub fn window_inset(w: f64) -> f64 {
    (w * 0.0125).round().clamp(12.0, 30.0)
}

impl Chrome {
    pub fn new(w: f64, h: f64, external: bool) -> Chrome {
        let tight = h > 0.0 && h < 625.0;
        let compact = w < 970.0;
        let header = if tight {
            39.0
        } else if compact {
            46.0
        } else {
            (w * 0.045).round().clamp(54.0, 70.0).min((h * 0.062).round().max(46.0))
        };
        Chrome {
            w,
            h,
            tight,
            compact,
            inset: window_inset(w),
            gap: if tight { 5.0 } else { (w * 0.007).min(h * 0.008).round().clamp(6.0, 14.0) },
            header,
            pad_y: if tight {
                4.0
            } else if compact {
                5.0
            } else if header < 54.0 {
                6.0
            } else {
                8.0
            },
            logo_w: if compact { 88.0 } else { (w * 0.103).clamp(110.0, 158.0) },
            signature: w >= 1030.0,
            signature_size: (w * 0.010).clamp(11.0, 15.0),
            show_layout: w >= 800.0,
            state_max: if compact { 103.0 } else { 160.0 },
            bar_font: if compact { 12.0 } else { (w * 0.011).clamp(13.0, 17.0) },
            first_margin: if compact { 14.0 } else { 24.0 },
            tab_pad: if compact { 11.0 } else { (w * 0.018).clamp(16.0, 36.0) },
            footer: if tight {
                22.0
            } else if compact {
                27.0
            } else {
                (w * 0.026).clamp(31.0, 41.0).min((h * 0.034).round().max(26.0))
            },
            footer_font: (w * 0.0095).clamp(11.0, 14.0),
            optional: if external { 36.0 } else { 0.0 },
        }
    }

    /// The content area (ShellView's ContentArea with its margin): x, y, width, height in DIP.
    pub fn body(&self) -> (f64, f64, f64, f64) {
        let top = self.header + self.optional + self.gap;
        let bottom = self.h - self.footer - self.gap;
        (self.inset, top, (self.w - 2.0 * self.inset).max(0.0), (bottom - top).max(0.0))
    }
}

pub struct ChromeState<'a> {
    pub snap: &'a Snapshot,
    pub tab: Tab,
    pub external: bool,
    pub alert: bool,
    /// The alert's short text (shown in place of the signal name while an alert is on).
    pub alert_short: &'a str,
}

pub fn state_color(alert: bool, s: Signal) -> COLORREF {
    if alert {
        return DANGER;
    }
    match s {
        Signal::Live => OK,
        Signal::Stale | Signal::Partial | Signal::Offline => LAG,
        _ => QUIET,
    }
}

pub fn dot_color(s: Signal) -> COLORREF {
    match s {
        Signal::Live => G1,
        Signal::Stale | Signal::Offline | Signal::Partial => MARKER,
        _ => MUTED,
    }
}

/// A RailButton (margin 1, border 2, its padding): the width it takes for content `content` wide.
fn rail(content: f64, pad: f64) -> f64 {
    (content + 2.0 * pad + 4.0).max(32.0)
}

pub fn keys(trend: bool, work: bool, width: f64) -> &'static str {
    if trend {
        "← →  시점     End  현재     G  복귀     T  트레이"
    } else if work {
        if width < 930.0 {
            "/ 검색   [ ] GPU   ↵ 상세   G 추세   T 트레이"
        } else {
            "/  검색      [ ]  GPU      ↑↓  이동      ↵  상세      G  추세      T  트레이      Ctrl+0  기본 크기"
        }
    } else {
        "Esc  계측      G  추세      T  트레이"
    }
}

/// Draws the bar, the optional row and the footer; returns nothing (the body is `Chrome::body`).
pub fn draw(ink: &mut Ink, c: &Chrome, st: &ChromeState) {
    let (nvml, wddm, signal) = signals(st.snap);
    // ---- bar
    ink.fill(HEAD, 0.0, 0.0, c.w, c.header);
    let (bx, by, bh) = (c.inset, c.pad_y, c.header - 2.0 * c.pad_y);
    let mid = by + bh / 2.0;
    let geo = Geometry::parse(WORDMARK);
    let logo_h = c.logo_w / 4.5;
    let scale = (c.logo_w / 159.0).min(logo_h / 36.0);
    let drawn = 159.0 * scale;
    ink.fill_geometry(&geo, bx + (c.logo_w - drawn) / 2.0, mid - 36.0 * scale / 2.0, scale, INK);
    let mut x = bx + c.logo_w;
    if c.signature {
        x += 20.0;
        x += ink.text("HARDWARE INSTRUMENTS", MONO, c.signature_size, QUIET, x, mid, f64::INFINITY, Align::Left);
        x += 20.0;
    }
    // right side first (DockPanel docks the right buttons before the tabs fill)
    let mut right = c.w - c.inset;
    let icon_button = |ink: &mut Ink, right: &mut f64, path: &str, w: f64, h: f64, color: COLORREF, active: bool, hit: Hit| {
        let bw = rail(w, 6.0);
        let left = *right - 1.0 - bw;
        if active {
            ink.fill(ACCENT, left + 2.0, by + 2.0, bw - 4.0, bh - 4.0); // inside the 2 DIP border
        }
        ink.stroke_geometry(&Geometry::parse(path), left + (bw - w) / 2.0, mid - h / 2.0, 1.0, color, 1.4);
        if ink.over(left, by, bw, bh) {
            ink.frame(QUIET, left, by, bw, bh, 2.0);
        }
        ink.hit(left, by, bw, bh, hit);
        *right = left - 1.0;
    };
    let settings_active = st.tab == Tab::Settings;
    icon_button(ink, &mut right, SETTINGS_ICON, 16.0, 16.0, if settings_active { FG } else { INK }, settings_active, Hit::Tab(Tab::Settings));
    icon_button(ink, &mut right, TRAY_ICON, 16.0, 12.0, INK, false, Hit::HideToTray);
    if c.show_layout {
        icon_button(ink, &mut right, LAYOUT_ICON, 15.0, 12.0, QUIET, false, Hit::LayoutCycle);
    }
    // state: pulse icon, 6 DIP, the signal name (or the alert's short text)
    let color = state_color(st.alert, signal);
    let label = if st.alert { st.alert_short.to_string() } else { signal.name().to_string() };
    let tw = ink.measure(&label, UI_SEMI, c.bar_font).min(c.state_max);
    let bw = rail(16.0 + 6.0 + tw, 5.0);
    let left = right - 1.0 - bw;
    ink.stroke_geometry(&Geometry::parse(PULSE_ICON), left + 7.0, mid - 5.5, 1.0, color, 1.3);
    ink.text(&label, UI_SEMI, c.bar_font, color, left + 7.0 + 22.0, mid, c.state_max, Align::Left);
    if ink.over(left, by, bw, bh) {
        ink.frame(QUIET, left, by, bw, bh, 2.0);
    }
    ink.hit(left, by, bw, bh, Hit::Status);
    let right_edge = left - 1.0;
    // the three tabs
    let tabs = [(Tab::Overview, "01  계측"), (Tab::Processes, "02  프로세스"), (Tab::Trends, "03  추세 분석")];
    for (i, (t, label)) in tabs.iter().enumerate() {
        let w = rail(ink.measure(label, UI_SEMI, c.bar_font), c.tab_pad);
        let l = x + if i == 0 { c.first_margin } else { 1.0 };
        if l + w > right_edge {
            break; // WPF's DockPanel clips the last child; nothing is drawn under the right buttons
        }
        let active = st.tab == *t;
        if active {
            ink.fill(ACCENT, l + 2.0, by + 2.0, w - 4.0, bh - 4.0);
        }
        ink.text(label, UI_SEMI, c.bar_font, if active { FG } else { INK }, l + w / 2.0, mid, w, Align::Center);
        if ink.over(l, by, w, bh) {
            ink.frame(QUIET, l, by, w, bh, 2.0);
        }
        ink.hit(l, by, w, bh, Hit::Tab(*t));
        x = l + w + if i == 0 { 2.0 } else { 1.0 };
    }
    // ---- optional row
    if c.optional > 0.0 {
        let y = c.header;
        ink.fill(SELECTED, 0.0, y, c.w, c.optional);
        let mut x = 0.0;
        for (t, label) in [(Tab::Power, "전력 · WireView"), (Tab::Devices, "외부 장치")] {
            let w = rail(ink.measure(label, UI_SEMI, 12.0), 9.0);
            let l = x + 1.0;
            let active = st.tab == t;
            if active {
                ink.fill(ACCENT, l + 2.0, y + 2.0, w - 4.0, c.optional - 4.0);
            }
            ink.text(label, UI_SEMI, 12.0, if active { FG } else { INK }, l + w / 2.0, y + c.optional / 2.0, w, Align::Center);
            if ink.over(l, y, w, c.optional) {
                ink.frame(QUIET, l, y, w, c.optional, 2.0);
            }
            ink.hit(l, y, w, c.optional, Hit::Tab(t));
            x = l + w + 1.0;
        }
    }
    // ---- footer
    let fy = c.h - c.footer;
    ink.fill(RULE, c.inset, fy, c.w - 2.0 * c.inset, 1.0);
    let fm = fy + 1.0 + (c.footer - 1.0) / 2.0;
    let mut x = c.inset + 4.0;
    let f = c.footer_font;
    if st.snap.mock {
        // SemiBold in IRON, but WPF's screenshots show this one in the bold Hangul face
        x += ink.text("모의", UI_BOLD, f, MARKER, x, fm, f64::INFINITY, Align::Left) + 12.0;
    }
    for (i, (state, name)) in [(nvml, "NVML"), (wddm, "WDDM")].into_iter().enumerate() {
        ink.ellipse(x, fm - 3.5, 7.0, 7.0, dot_color(state));
        x += 13.0;
        x += ink.text(&format!("{name} {}", state.name()), UI, f, FG, x, fm, f64::INFINITY, Align::Left);
        if i == 0 {
            x += 17.0;
        }
    }
    ink.tip(c.inset + 4.0, fy + 1.0, x - c.inset - 4.0, c.footer - 1.0, Tip::Status);
    let trend = st.tab == Tab::Trends;
    let work = matches!(st.tab, Tab::Overview | Tab::Processes);
    let keys_right = c.w - c.inset - 4.0;
    ink.text(keys(trend, work, c.w), UI, f, FG, keys_right, fm, (keys_right - x - 8.0).max(0.0), Align::Right);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{HWINFO_SOURCE, NVML_SOURCE, WDDM_SOURCE};

    #[test]
    fn chrome_follows_resize_bar() {
        // the 4K 175 % half-width window: 1097 × 1186 DIP
        let c = Chrome::new(1097.0, 1186.0, false);
        assert!(!c.compact && !c.tight);
        assert_eq!(c.header, 54.0); // round(1097 × .045) = 49 → 54
        assert_eq!(c.inset, 14.0);
        assert!(c.signature, "shown from 1030 DIP");
        let n = Chrome::new(720.0, 560.0, true);
        assert!(n.tight && n.compact);
        assert_eq!((n.header, n.footer, n.gap, n.optional), (39.0, 22.0, 5.0, 36.0));
        assert!(!n.show_layout);
        let wide = Chrome::new(1920.0, 1040.0, false);
        assert!(wide.signature);
        assert_eq!(wide.header, 64.0);
    }

    #[test]
    fn keys_follow_the_page() {
        assert!(keys(true, false, 1200.0).starts_with("← →"));
        assert!(keys(false, true, 900.0).starts_with("/ 검색   [ ]"));
        assert!(keys(false, true, 1200.0).contains("Ctrl+0"));
        assert!(keys(false, false, 1200.0).starts_with("Esc"));
    }

    #[test]
    fn signals_rank_like_iron() {
        let mut s = crate::model::demo(0);
        let (n, w, all) = signals(&s);
        assert_eq!((n, w, all), (Signal::Live, Signal::Live, Signal::Live));
        let row = |name, state| crate::model::SourceRow { name, state, text: String::new() };
        // IRON-DIMM.cmd: HWiNFO switched off is not a fault
        s.sources = vec![row(NVML_SOURCE, Signal::Live), row(WDDM_SOURCE, Signal::Live), row(HWINFO_SOURCE, Signal::Off)];
        assert_eq!(signals(&s).2, Signal::Live);
        s.sources[2].state = Signal::Connecting;
        assert_eq!(signals(&s).2, Signal::Connecting);
        s.sources[2].state = Signal::Offline;
        assert_eq!(signals(&s).2, Signal::Offline);
        s.sources[2].state = Signal::Off;
        s.storage.temp_c = None;
        assert_eq!(signals(&s).2, Signal::Partial, "an N/A on the page");
        s.mock = false;
        s.sources.remove(1);
        assert_eq!(signals(&s).1, Signal::Connecting);
    }
}

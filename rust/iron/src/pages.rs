//! IRON's settings and power pages.
//!
//! Settings (Views/SettingsView.xaml with NumericField and the Iron.* control styles): dark bezel panels side by side
//! (stacked when narrow), orange section titles, switches, typed numbers (real edit boxes the window places where
//! `Output::fields` says), bezel buttons, and the diagnostics expander.
//!
//! Power (Views/PowerView.xaml): the WireView strip, connector power beside the six pin meters, the handover line, and
//! the GPU power total with the tariff beside the 60 s chart. Both pages scroll like IRON's ScrollViewer.

use crate::alerts::{PinLevel, StatusKind};
use crate::ink::*;
use crate::model::SourceState;
use crate::numeric::Field;
use crate::screens::View;
use crate::ui::{Hit, SettingAction};
use windows_sys::Win32::Foundation::COLORREF;

pub const BEZEL: COLORREF = hex(0x232923);
const BEZEL_EDGE: COLORREF = hex(0x3a3f39); // IronBezelBevel's average over the edge
const DIVIDER: COLORREF = hex(0x485047);
const BARS: COLORREF = hex(0xf18a46);
pub const INK_BEZEL: COLORREF = hex(0xfff9eb);
pub const INK_MUTED: COLORREF = hex(0xbbc4b8);
const INK_STRONG: COLORREF = hex(0xf4f2ea);
const AMBER: COLORREF = hex(0xe5a84b);
const ERROR_INK: COLORREF = hex(0xe56b59);
const ERROR_EDGE: COLORREF = hex(0xc83e2b);
pub const INPUT_BG: COLORREF = hex(0x2a2d2a);
const INPUT_EDGE: COLORREF = hex(0x4c504b);
const ACCENT: COLORREF = hex(0xef803c);
const ACCENT_EDGE: COLORREF = hex(0xa84a16);
const SEGMENT_OFF: COLORREF = hex(0x3a3d39);
const BUTTON_EDGE: COLORREF = hex(0x4a4e49);
const ALLOC: COLORREF = hex(0xcada9f);
const ONLINE: COLORREF = hex(0x6f8743);
const THUMB: COLORREF = hex(0x8a887e);
/// Iron.TextBox as WPF lays it out (measured on its screenshots): the box is the line plus 16 DIP tall (border, Padding 7,4
/// and the text host's own margins), and the text starts 17 DIP in.
const BOX_EXTRA: f64 = 16.0;
const TEXT_INSET: f64 = 17.0;
/// IRON's scrollbar, kept beside a page taller than the view.
const SCROLL_ROOM: f64 = 10.0;

/// The layout metrics (Theme/Metrics.Full / Compact / Narrow).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Metrics {
    pub label: f64,
    pub small: f64,
    pub title: f64,
    pub gap: f64,
    pub two: bool,
    /// Iron.PanelPad (x, y), Iron.BodyPad (left, top, right, bottom), Iron.RowGap's bottom.
    pub pad: (f64, f64),
    pub body: [f64; 4],
    pub row: f64,
    /// Iron.FontValue, FontTileValue, FontHero, FontHeroUnit, FontPin, SegHeight, SegGap.
    pub value: f64,
    pub tile: f64,
    pub hero: f64,
    pub hero_unit: f64,
    pub pin: f64,
    pub seg_h: f64,
    pub seg_gap: f64,
    /// Iron.FontGpuName (26 / 19 / 18).
    pub gpu_name: f64,
}

impl Metrics {
    pub fn of(window_w: f64) -> Metrics {
        if window_w >= 1200.0 {
            Metrics {
                label: 15.0,
                small: 12.5,
                title: 16.0,
                gap: 14.0,
                two: true,
                pad: (18.0, 14.0),
                body: [20.0, 16.0, 20.0, 18.0],
                row: 14.0,
                value: 22.0,
                tile: 27.0,
                hero: 64.0,
                hero_unit: 22.0,
                pin: 15.0,
                seg_h: 26.0,
                seg_gap: 4.0,
                gpu_name: 26.0,
            }
        } else {
            Metrics {
                label: 13.0,
                small: 11.5,
                title: 14.0,
                gap: 10.0,
                two: window_w >= 960.0,
                pad: (14.0, 11.0),
                body: [12.0, 10.0, 12.0, 12.0],
                row: 10.0,
                value: 17.0,
                tile: 19.0,
                hero: 40.0,
                hero_unit: 16.0,
                pin: 13.0,
                seg_h: 15.0,
                seg_gap: 3.0,
                gpu_name: if window_w >= 960.0 { 19.0 } else { 18.0 },
            }
        }
    }
}

/// What the window needs back: where the edit boxes go (DIP), and how tall the page is.
#[derive(Default)]
pub struct Output {
    pub fields: [Option<(f64, f64, f64, f64)>; 4],
    pub content: f64,
}

/// A column of a panel, laid out top-down; draws only when `paint` (the first pass measures).
struct Flow<'a, 'b> {
    ink: &'a mut Ink<'b>,
    paint: bool,
    x: f64,
    w: f64,
    y: f64,
    m: Metrics,
}

impl Flow<'_, '_> {
    fn text_h(&self, face: Face, size: f64) -> f64 {
        self.ink.line_height(face, size)
    }

    fn title(&mut self, text: &str) {
        let h = self.text_h(UI_BOLD, self.m.title);
        if self.paint {
            self.ink.text(text, UI_BOLD, self.m.title, BARS, self.x, self.y + h / 2.0, self.w, Align::Left);
        }
        self.y += h + 10.0;
    }

    fn para(&mut self, text: &str, face: Face, size: f64, color: COLORREF, top: f64, pitch: Option<f64>) {
        self.y += top;
        self.y += if self.paint { self.ink.para(text, face, size, color, self.x, self.y, self.w, pitch) } else { self.ink.para_height(text, face, size, self.w, pitch) };
    }

    fn note(&mut self, text: &str, top: f64) {
        self.para(text, UI, self.m.small, INK_MUTED, top, None);
    }

    fn divider(&mut self, top: f64, bottom: f64) {
        self.y += top;
        if self.paint {
            self.ink.fill(DIVIDER, self.x, self.y, self.w, 1.0);
        }
        self.y += 1.0 + bottom;
    }

    /// Iron.Switch: the label wraps beside a 40 × 20 track; padding 0,7.
    /// Iron.Switch; `hit` None = disabled (IsEnabled false: drawn the same, not clickable).
    fn switch(&mut self, label: &str, on: bool, top: f64, hit: Option<Hit>) {
        self.y += top + 7.0;
        let tw = self.w - 14.0 - 40.0;
        let text = self.ink.para_height(label, UI, self.m.label, tw, None);
        let h = text.max(20.0);
        if self.paint {
            self.ink.para(label, UI, self.m.label, INK_BEZEL, self.x, self.y + (h - text) / 2.0, tw, None);
            let (tx, ty) = (self.x + self.w - 40.0, self.y + (h - 20.0) / 2.0);
            self.ink.fill(if on { ACCENT_EDGE } else { BUTTON_EDGE }, tx, ty, 40.0, 20.0);
            self.ink.fill(if on { ACCENT } else { SEGMENT_OFF }, tx + 1.0, ty + 1.0, 38.0, 18.0);
            let kx = if on { tx + 40.0 - 1.0 - 2.0 - 14.0 } else { tx + 1.0 + 2.0 };
            self.ink.fill(if on { INK_STRONG } else { INK_MUTED }, kx, ty + 3.0, 14.0, 14.0);
            if let Some(hit) = hit {
                self.ink.hit(self.x, self.y - 7.0, self.w, h + 14.0, hit);
            }
        }
        self.y += h + 7.0;
    }

    /// Iron.Button.Bezel, left aligned.
    fn button(&mut self, label: &str, top: f64, hit: Hit) {
        self.y += top;
        let face = MONO_BOLD;
        let h = self.text_h(face, self.m.small) + 10.0 + 2.0;
        let w = self.ink.measure(label, face, self.m.small) + 20.0 + 2.0;
        if self.paint {
            self.ink.fill(BUTTON_EDGE, self.x, self.y, w, h);
            self.ink.fill(INPUT_BG, self.x + 1.0, self.y + 1.0, w - 2.0, h - 2.0);
            self.ink.text(label, face, self.m.small, INK_BEZEL, self.x + w / 2.0, self.y + h / 2.0, w, Align::Center);
            self.ink.hit(self.x, self.y, w, h, hit);
        }
        self.y += h;
    }

    /// NumericField: the label, the box (92 DIP) with its unit, "미설정", the range, and the error under it.
    fn numeric(&mut self, f: Field, v: &View, out: &mut Output) {
        let spec = f.spec();
        self.para(spec.label, LABEL, self.m.small, INK_MUTED, 0.0, None);
        self.y += 4.0;
        let line = self.text_h(MONO, self.m.label);
        let h = line + BOX_EXTRA;
        let i = f.index();
        let error = v.field_errors.get(i).and_then(|e| e.as_deref());
        if self.paint {
            let edge = if error.is_some() { ERROR_EDGE } else if v.focused_field == Some(i) { ACCENT } else { INPUT_EDGE };
            self.ink.fill(edge, self.x, self.y, 92.0, h);
            self.ink.fill(INPUT_BG, self.x + 1.0, self.y + 1.0, 90.0, h - 2.0);
            let mid = self.y + h / 2.0;
            if v.draw_field_text {
                self.ink.text(&f.text(v.settings), MONO, self.m.label, hex(0xffffff), self.x + TEXT_INSET, mid, 92.0 - TEXT_INSET - 8.0, Align::Left);
            }
            let mut x = self.x + 92.0 + 8.0;
            x += self.ink.text(spec.unit, MONO, self.m.small, INK_MUTED, x, mid, f64::INFINITY, Align::Left);
            if spec.optional && f.current(v.settings).is_none() {
                x += 12.0;
                x += self.ink.text("미설정", MONO, self.m.small, AMBER, x, mid, f64::INFINITY, Align::Left);
            }
            x += 12.0;
            self.ink.text(&format!("허용 {}", spec.range_text()), MONO, self.m.small, INK_MUTED, x, mid, (self.x + self.w - x).max(0.0), Align::Left);
        }
        out.fields[i] = Some((self.x + TEXT_INSET - 1.0, self.y + (h - line) / 2.0, 92.0 - TEXT_INSET - 7.0, line));
        self.y += h;
        if let Some(e) = error {
            self.para(e, UI, self.m.small, ERROR_INK, 4.0, None);
        }
    }
}

/// A bezel panel (Iron.Bezel): background and edge.
fn bezel(ink: &Ink, x: f64, y: f64, w: f64, h: f64) {
    ink.fill(BEZEL_EDGE, x, y, w, h);
    ink.fill(BEZEL, x + 1.0, y + 1.0, w - 2.0, h - 2.0);
}

fn general(f: &mut Flow, v: &View, out: &mut Output) {
    let s = v.settings;
    f.title("01   일반");
    f.switch("창 닫기(✕) 시 트레이로 숨기기", s.close_to_tray, 0.0, Some(Hit::Setting(SettingAction::CloseToTray)));
    f.note(
        "켜면 ✕를 눌러도 IRON이 트레이에서 계속 실행됩니다. 창이 숨겨져 있는 동안에는 3초마다 갱신하고, 창을 열면 바로 최신 값으로 바뀝니다. 끄면 ✕로 IRON이 종료됩니다.",
        4.0,
    );
    f.note("시작 프로그램 등록은 지원하지 않습니다 (IRON은 레지스트리·작업 스케줄러를 바꾸지 않음)", 8.0);
    f.divider(12.0, 12.0);
    f.numeric(Field::Interval, v, out);
    f.note("화면을 다시 그리는 간격입니다. 센서는 각자 주기로 읽습니다 (GPU·Windows 1초, 프로세스 메모리 2초, HWiNFO 1초). 그래프는 이 값과 관계없이 최근 60초입니다.", 6.0);
    f.divider(14.0, 14.0);
    f.title("Antec FLUX PRO");
    f.switch("케이스에 CPU · GPU 00 온도 표시", s.flux_enabled, 0.0, v.flux_available.then_some(Hit::Setting(SettingAction::Flux)));
    // IRON's FluxStatus: the fixed hint until PawnIO makes the output available, then the output's own state
    let status = if v.flux_available {
        v.snap.flux.as_ref().map_or_else(|| if s.flux_enabled { "온도 확인 중".to_string() } else { "꺼짐".to_string() }, |x| x.state.clone())
    } else {
        "실측 모드와 --cpu-pawnio 필요".to_string()
    };
    f.note(&status, 4.0);
    f.note("약 1초 간격 · iUnity 실행 시 송신 보류 · 외부 장치 정보 표시와 독립", 4.0);
    f.divider(14.0, 14.0);
    f.title("외부 장치");
    f.switch("외부 장치 정보 표시", s.show_external_devices, 0.0, Some(Hit::Setting(SettingAction::ShowExternal)));
    f.note("전력과 외부 장치 탭을 표시합니다. WireView2는 기존 공식 앱을 그대로 사용합니다.", 4.0);
    if s.show_external_devices {
        f.y += 12.0;
        f.numeric(Field::PinLimit, v, out);
        f.note(
            "기준 이상인 핀 막대는 바로 적색으로, '핀 불균형 주의' LED는 서로 다른 측정 3회 연속일 때만 켜집니다. 값이 끊기면 즉시 지워집니다. WireView 장치 자체의 보호 동작은 바꾸지 않습니다.",
            4.0,
        );
        f.y += 8.0;
        f.button("핀 기본값 7.0 A", 0.0, Hit::Setting(SettingAction::PinLimitDefault));
    }
}

fn limits(f: &mut Flow, v: &View, out: &mut Output) {
    f.title("02   표시 · 주의 기준");
    f.numeric(Field::GpuLimit, v, out);
    f.note("이 온도 이상인 GPU를 화면에 강조합니다. 하드웨어 동작에는 영향을 주지 않습니다.", 4.0);
    f.y += 8.0;
    f.button("온도 기본값 72°C", 0.0, Hit::Setting(SettingAction::GpuLimitDefault));
    f.divider(14.0, 10.0);
    f.numeric(Field::Tariff, v, out);
    f.note("입력한 단가가 있을 때만 시간당 요금을 계산합니다(GPU 보드 전력 합계 기준 추정). 비워 두면 '단가 미설정'으로 표시합니다.", 4.0);
    f.y += 8.0;
    f.button("단가 지우기", 0.0, Hit::Setting(SettingAction::TariffClear));
    f.divider(16.0, 8.0);
    // GPU 보드 전력 · 시간당 추정
    let power = v.snap.gpu_power_total();
    let h = f.text_h(UI_BOLD, f.m.label);
    if f.paint {
        let mid = f.y + h / 2.0;
        let mut x = f.x;
        x += f.ink.text("GPU 보드 전력    ", UI, f.m.small, INK_MUTED, x, mid, f64::INFINITY, Align::Left);
        let total = power.map_or_else(|| "N/A".into(), |p| format!("{p:.0} W"));
        x += f.ink.text(&total, UI_BOLD, f.m.small + 0.5, INK_BEZEL, x, mid, f64::INFINITY, Align::Left);
        x += f.ink.text("     시간당 추정    ", UI, f.m.small, INK_MUTED, x, mid, f64::INFINITY, Align::Left);
        let cost = crate::ui::hourly_cost(power, v.settings.tariff_krw_per_kwh).unwrap_or_else(|| "단가 미설정".into());
        f.ink.text(&cost, UI_BOLD, f.m.small + 0.5, ALLOC, x, mid, (f.x + f.w - x).max(0.0), Align::Left);
    }
    f.y += h;
}

fn diagnostics(f: &mut Flow, v: &View) {
    let open = v.ui.diagnostics_open;
    let h = f.text_h(UI_BOLD, f.m.title).max(24.0);
    if f.paint {
        let mid = f.y + h / 2.0;
        let aw = f.ink.text(if open { "▼" } else { "▶" }, UI, 11.0, INK_MUTED, f.x, mid, 20.0, Align::Left);
        f.ink.text("03   진단 · 데이터 출처", UI_BOLD, f.m.title, BARS, f.x + aw + 8.0, mid, f.w - aw - 8.0, Align::Left);
        f.ink.hit(f.x, f.y, f.w, h, Hit::Setting(SettingAction::Diagnostics));
    }
    f.y += h;
    if !open {
        return;
    }
    // the body: margin 18,10,0,0
    f.x += 18.0;
    f.w -= 18.0;
    f.y += 10.0;
    let mono = f.m.small;
    // RealTelemetrySource.Describe
    let description = if v.snap.mock {
        "모의 데이터 (실측 아님)".to_string()
    } else {
        v.snap.sources.iter().fold("실측 데이터 (Stage 2)".to_string(), |d, r| {
            d + &format!("\n{}: {}{}{}", r.name, r.state.text(), if r.text.is_empty() { "" } else { " — " }, r.text)
        })
    };
    f.para(&description, MONO, mono, INK_MUTED, 0.0, None);
    f.y += 8.0;
    for src in &v.snap.sources {
        f.y += 3.0;
        let line = f.text_h(MONO, mono);
        let state = src.state.text();
        let sw = f.ink.measure(state, MONO_BOLD, mono);
        let dx = 9.0 + 10.0 + 200.0 + sw + 12.0;
        let dw = (f.w - dx).max(40.0);
        let dh = f.ink.para_height(&src.text, MONO, mono, dw, None).max(line);
        if f.paint {
            let mid = f.y + line / 2.0;
            f.ink.ellipse(f.x, mid - 4.5, 9.0, 9.0, source_led(src.state));
            f.ink.text(src.name, MONO, mono, INK_STRONG, f.x + 19.0, mid, 200.0, Align::Left);
            f.ink.text(state, MONO_BOLD, mono, INK_MUTED, f.x + 219.0, mid, sw + 1.0, Align::Left);
            f.ink.para(&src.text, MONO, mono, INK_MUTED, f.x + dx, f.y, dw, None);
        }
        f.y += dh + 3.0;
    }
    f.para("측정 방식", LABEL, f.m.small, INK_MUTED, 14.0, None);
    f.y += 4.0;
    f.note("GPU 온도·사용률·VRAM·보드 전력·클럭: NVIDIA 드라이버(NVML)에서 읽습니다. 값이 없으면 N/A로 표시합니다.", 0.0);
    f.note("CPU 사용률·RAM: Windows 성능 카운터에서 읽습니다.", 3.0);
    f.note("CPU 온도·패키지 전력: HWiNFO(REST)가 실행 중일 때만 읽습니다. 없으면 N/A로 표시합니다.", 3.0);
    f.note("SSD 온도: Windows 저장장치 드라이버(NVMe)에서 먼저 읽고, 없으면 HWiNFO(REST) 값을 씁니다.", 3.0);
    f.note("프로세스별 GPU 메모리: Windows GPU 성능 카운터에서 읽습니다. GPU 카드의 VRAM 값과 합산하지 않습니다.", 3.0);
    f.switch("소프트웨어 어댑터(Microsoft Basic Render 등) 프로세스도 표시", v.settings.show_software_adapter, 10.0, Some(Hit::Setting(SettingAction::ShowSoftware)));
    f.para("설정 파일", LABEL, f.m.small, INK_MUTED, 14.0, None);
    f.y += 4.0;
    f.para(&v.settings_path, MONO, mono, INK_BEZEL, 0.0, None);
    for n in v.notes {
        f.para(n, UI, f.m.small, AMBER, 4.0, None);
    }
    f.para("Ctrl + 숫자   탭 이동   ·   /   검색   ·   G   추세 분석   ·   T   트레이   ·   Esc   복귀", MONO, mono, INK_MUTED, 10.0, Some(19.0));
}

/// The settings page in the body (x, y, w, h), scrolled by `v.ui.page_scroll`.
pub fn settings(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, window_w: f64, v: &View) -> Output {
    let m = Metrics::of(window_w);
    let mut out = Output::default();
    let measure = |ink: &mut Ink, w: f64| -> f64 {
        let mut o = Output::default();
        let col_w = if m.two { (w - m.gap) / 2.0 } else { w };
        let mut a = Flow { ink, paint: false, x: 0.0, w: col_w - 40.0, y: 0.0, m };
        general(&mut a, v, &mut o);
        let ga = a.y;
        let mut b = Flow { ink: a.ink, paint: false, x: 0.0, w: col_w - 40.0, y: 0.0, m };
        limits(&mut b, v, &mut o);
        let gb = b.y;
        let mut d = Flow { ink: b.ink, paint: false, x: 0.0, w: w - 40.0, y: 0.0, m };
        diagnostics(&mut d, v);
        let panels = if m.two { ga.max(gb) + 32.0 } else { ga + 32.0 + m.gap + gb + 32.0 };
        panels + 14.0 + d.y + 28.0
    };
    let mut content = measure(ink, w);
    let scrolls = content > h;
    let w = if scrolls { w - SCROLL_ROOM - 4.0 } else { w };
    if scrolls {
        content = measure(ink, w);
    }
    let scroll = v.ui.page_scroll.clamp(0.0, (content - h).max(0.0));
    let top = y - scroll;
    let col_w = if m.two { (w - m.gap) / 2.0 } else { w };
    // heights first (the two panels share their row's height)
    let (ga, gb) = {
        let mut o = Output::default();
        let mut a = Flow { ink, paint: false, x: 0.0, w: col_w - 40.0, y: 0.0, m };
        general(&mut a, v, &mut o);
        let ga = a.y + 32.0;
        let mut b = Flow { ink: a.ink, paint: false, x: 0.0, w: col_w - 40.0, y: 0.0, m };
        limits(&mut b, v, &mut o);
        (ga, b.y + 32.0)
    };
    let (ax, ay, bx, by) = if m.two { (x, top, x + col_w + m.gap, top) } else { (x, top, x, top + ga + m.gap) };
    let (ha, hb) = if m.two { (ga.max(gb), ga.max(gb)) } else { (ga, gb) };
    bezel(ink, ax, ay, col_w, ha);
    bezel(ink, bx, by, col_w, hb);
    let mut a = Flow { ink, paint: true, x: ax + 20.0, w: col_w - 40.0, y: ay + 16.0, m };
    general(&mut a, v, &mut out);
    let mut b = Flow { ink: a.ink, paint: true, x: bx + 20.0, w: col_w - 40.0, y: by + 16.0, m };
    limits(&mut b, v, &mut out);
    let dy = by + hb + 14.0;
    let ink = b.ink;
    let dh = {
        let mut d = Flow { ink, paint: false, x: 0.0, w: w - 40.0, y: 0.0, m };
        diagnostics(&mut d, v);
        d.y + 28.0
    };
    bezel(ink, x, dy, w, dh);
    let mut d = Flow { ink, paint: true, x: x + 20.0, w: w - 40.0, y: dy + 14.0, m };
    diagnostics(&mut d, v);
    if scrolls {
        scrollbar(d.ink, x + w + 4.0, y, h, content, scroll);
    }
    finish(out, y, h, content)
}

/// IRON's ScrollViewer thumb, `SCROLL_ROOM` wide at `x`.
fn scrollbar(ink: &Ink, x: f64, y: f64, h: f64, content: f64, scroll: f64) {
    let thumb = (h * h / content).max(16.0);
    let ty = y + (h - thumb) * scroll / (content - h).max(1.0);
    ink.fill(THUMB, x + 2.0, ty + 2.0, SCROLL_ROOM - 4.0, thumb - 4.0);
}

/// Hides the edit boxes outside the view and records the page's height.
fn finish(mut out: Output, y: f64, h: f64, content: f64) -> Output {
    for f in out.fields.iter_mut() {
        if let Some((_, fy, _, fh)) = *f
            && (fy < y || fy + fh > y + h)
        {
            *f = None;
        }
    }
    out.content = content;
    out
}

// ---- 전력 · WireView (Views/PowerView.xaml) ----

const CHASSIS: COLORREF = hex(0xd1d1c5);
const CHASSIS_EDGE: COLORREF = hex(0xa7ac9f); // IronChassisBevel's middle stop
const INK_CHASSIS: COLORREF = hex(0x20251f);
const INK_CHASSIS_MUTED: COLORREF = hex(0x53594f);
const ORANGE_ON_BEZEL: COLORREF = hex(0xea985a);
const NVML_INK: COLORREF = hex(0xa6c8e8);
const NVML_EDGE: COLORREF = hex(0x5e7a93);
const CHART_GRID: COLORREF = hex(0x333733);
const THRESHOLD: COLORREF = hex(0x8c6a3a);
const PIN_TRACK: COLORREF = hex(0x3b3e3a);
const PIN_SCALE: COLORREF = hex(0x5a5e58);
const LED_OFF: COLORREF = hex(0x666963);
const AMBER_ACCENT: COLORREF = hex(0xf4c66a);

/// ShellViewModel.SourceLed through StatusBrush.
fn source_led(s: SourceState) -> COLORREF {
    match s {
        SourceState::Live => ONLINE,
        SourceState::Partial | SourceState::Connecting | SourceState::Stale | SourceState::Synthetic => AMBER_ACCENT,
        _ => LED_OFF,
    }
}
use crate::power::{device_texts, power_texts, DeviceTexts, PowerTexts, PIN_SCALE_A};
const HANDOVER: &str = "읽기 전용   /   기존 WireView2 유지   ·   IRON은 USB 포트를 직접 열지 않습니다.";
const EMPTY_CHART: &str = "측정값 없음 — 센서 미연결 또는 초기화 중";

type Rect = (f64, f64, f64, f64);

/// "0.#" (InvariantCulture).
fn one_hash(v: f64) -> String {
    let r = (v * 10.0).round() / 10.0;
    if r.fract() == 0.0 { format!("{}", r + 0.0) } else { format!("{r:.1}") }
}

/// A stone strip (Iron.Module's surface with the chassis bevel).
fn chassis(ink: &Ink, x: f64, y: f64, w: f64, h: f64) {
    ink.fill(CHASSIS_EDGE, x, y, w, h);
    ink.fill(CHASSIS, x + 1.0, y + 1.0, w - 2.0, h - 2.0);
}

/// RatioSplitPanel with FirstShare 0.46: side by side, or stacked with the second keeping `second_min`.
fn split(x: f64, y: f64, w: f64, h: f64, m: Metrics, second_min: f64) -> (Rect, Rect) {
    if m.two {
        let avail = (w - m.gap).max(0.0);
        let first = (avail * 0.46).round();
        ((x, y, first, h), (x + first + m.gap, y, (avail - first).max(0.0), h))
    } else {
        let total = (h - m.gap).max(0.0);
        let top = (total * 0.46).min((total - second_min).max(0.0)).round();
        ((x, y, w, top), (x, y + top + m.gap, w, (total - top).max(0.0)))
    }
}

/// A bezel panel's content box (Iron.Bezel: 1 px edge and Iron.PanelPad): left, width, top, bottom.
fn inside(r: Rect, m: Metrics) -> (f64, f64, f64, f64) {
    let (x, y, w, h) = r;
    (x + 1.0 + m.pad.0, (w - 2.0 - 2.0 * m.pad.0).max(0.0), y + 1.0 + m.pad.1, y + h - 1.0 - m.pad.1)
}

/// A one-device-pixel line (scale lines and thresholds).
fn hair(ink: &Ink, color: COLORREF, x: f64, y: f64, w: f64, thickness_px: i32) {
    let r = ink.rect(x, y, w, 0.0);
    let top = ink.px(y);
    ink.fill_px(color, windows_sys::Win32::Foundation::RECT { left: r.left, top, right: r.right, bottom: top + thickness_px.max(1) });
}

/// SegmentBar: whole cells lit by the rounded ratio.
#[allow(clippy::too_many_arguments)]
fn segments(ink: &Ink, x: f64, y: f64, w: f64, h: f64, n: usize, gap: f64, ratio: Option<f64>, on: COLORREF, off: COLORREF) {
    if w <= 0.0 || h <= 0.0 {
        return;
    }
    let cell = (w - gap * (n - 1) as f64) / n as f64;
    let lit = ratio.filter(|r| r.is_finite()).map_or(0, |r| (r.clamp(0.0, 1.0) * n as f64).round_ties_even() as usize);
    for i in 0..n {
        ink.fill(if i < lit { on } else { off }, x + i as f64 * (cell + gap), y, cell, h);
    }
}

/// The device strip; returns its height (draws only when `paint`).
fn device_strip(ink: &mut Ink, x: f64, y: f64, w: f64, m: Metrics, t: &PowerTexts, paint: bool) -> f64 {
    let state_w = ink.measure(t.state.1, MONO_BOLD, m.small);
    let right_w = 10.0 + 8.0 + state_w;
    let text_w = (w - 2.0 - 32.0 - right_w - 12.0).max(40.0);
    let title_h = ink.line_height(UI_BOLD, m.title);
    let sub_h = ink.para_height(t.subtitle, UI, m.small, text_w, None);
    let h = 2.0 + 20.0 + (title_h + 2.0 + sub_h).max(ink.line_height(MONO_BOLD, m.small).max(10.0));
    if paint {
        chassis(ink, x, y, w, h);
        let (l, top) = (x + 17.0, y + 11.0);
        ink.text(&t.title, UI_BOLD, m.title, INK_CHASSIS, l, top + title_h / 2.0, text_w, Align::Left);
        ink.para(t.subtitle, UI, m.small, INK_CHASSIS_MUTED, l, top + title_h + 2.0, text_w, None);
        let mid = y + h / 2.0;
        let rx = x + w - 17.0 - right_w;
        let color = match t.state.0 {
            StatusKind::Online => ONLINE,
            StatusKind::Alert => ERROR_EDGE,
            StatusKind::Loading => AMBER_ACCENT,
            StatusKind::Disconnected => LED_OFF,
        };
        ink.ellipse(rx, mid - 5.0, 10.0, 10.0, color);
        ink.text(t.state.1, MONO_BOLD, m.small, INK_CHASSIS, rx + 18.0, mid, state_w + 1.0, Align::Left);
    }
    h
}

/// "커넥터 실측 전력": the badge, the hero reading, the rating bar, voltage / connector / fan, and the NVML comparison.
fn connector(ink: &mut Ink, r: Rect, m: Metrics, t: &PowerTexts) {
    bezel(ink, r.0, r.1, r.2, r.3);
    let (l, w, top, bot) = inside(r, m);
    let lab_h = ink.line_height(LABEL, m.label);
    let badge_h = ink.line_height(MONO, m.small) + 4.0 + 2.0;
    let head_h = lab_h.max(badge_h);
    let mid = top + head_h / 2.0;
    let lw = ink.text("커넥터 실측 전력", LABEL, m.label, INK_MUTED, l, mid, w, Align::Left);
    let sw = ink.measure(t.source, MONO, m.small);
    let bx = l + lw + 10.0;
    if bx + sw + 16.0 <= l + w {
        ink.frame(ACCENT, bx, mid - badge_h / 2.0, sw + 16.0, badge_h, 1.0);
        ink.text(t.source, MONO, m.small, ORANGE_ON_BEZEL, bx + 8.0, mid, sw + 1.0, Align::Left);
    }
    // bottom: the NVML board power of the card the WireView sits on, and the difference
    let lab_s = ink.line_height(LABEL, m.small);
    let nvml_h = ink.line_height(MONO, 11.0) + 2.0;
    let val_h = ink.line_height(MONO_BOLD, m.value);
    let line1 = lab_s.max(nvml_h);
    let by = bot - (1.0 + 10.0 + (line1 + 3.0 + val_h).max(lab_s + 3.0 + val_h));
    ink.fill(DIVIDER, l, by, w, 1.0);
    let cw = (w - 12.0) / 2.0;
    let ry = by + 11.0;
    let nw = ink.measure("NVML", MONO, 11.0) + 12.0;
    let bl = ink.text(&t.board_label, LABEL, m.small, INK_MUTED, l, ry + line1 / 2.0, (cw - nw - 8.0).max(6.0), Align::Left);
    ink.frame(NVML_EDGE, l + bl + 8.0, ry + line1 / 2.0 - nvml_h / 2.0, nw, nvml_h, 1.0);
    ink.text("NVML", MONO, 11.0, NVML_INK, l + bl + 14.0, ry + line1 / 2.0, nw, Align::Left);
    ink.text(&t.board, MONO_BOLD, m.value, NVML_INK, l, ry + line1 + 3.0 + val_h / 2.0, cw, Align::Left);
    let x2 = l + cw + 12.0;
    ink.text("Δ PCIe 슬롯 + 오차", LABEL, m.small, INK_MUTED, x2, ry + lab_s / 2.0, cw, Align::Left);
    ink.text(&t.slot, MONO_BOLD, m.value, INK_STRONG, x2, ry + lab_s + 3.0 + val_h / 2.0, cw, Align::Left);
    // the reading
    let mut y = top + head_h + 8.0;
    let hero_h = ink.line_height(MONO_BOLD, m.hero);
    let pw = ink.text(&t.power, MONO_BOLD, m.hero, INK_STRONG, l, y + hero_h / 2.0, w, Align::Left);
    let unit_h = ink.line_height(MONO, m.hero_unit);
    ink.text("W", MONO, m.hero_unit, ORANGE_ON_BEZEL, l + pw + 8.0, y + hero_h - 8.0 - unit_h / 2.0, 40.0, Align::Left);
    y += hero_h + 10.0;
    let rw = ink.measure(&t.rating_text, MONO, m.small);
    let row_h = m.seg_h.max(ink.line_height(MONO, m.small));
    let bar_w = (w - 12.0 - rw).max(0.0);
    segments(ink, l, y + (row_h - m.seg_h) / 2.0, bar_w, m.seg_h, 24, m.seg_gap, t.rating, ACCENT, SEGMENT_OFF);
    ink.text(&t.rating_text, MONO, m.small, INK_MUTED, l + bar_w + 12.0, y + row_h / 2.0, rw + 1.0, Align::Left);
    y += row_h + 16.0;
    let c3 = (w - 24.0) / 3.0;
    let connector_ink = if t.alert { ERROR_INK } else { INK_STRONG };
    for (i, (label, value, color)) in [("전압", &t.voltage, INK_STRONG), ("커넥터 IN/OUT", &t.connector, connector_ink), ("팬 듀티 · 케이블 정격", &t.fan, INK_STRONG)].into_iter().enumerate() {
        let cx = l + i as f64 * (c3 + 12.0);
        ink.text(label, LABEL, m.small, INK_MUTED, cx, y + lab_s / 2.0, c3, Align::Left);
        ink.text(value, MONO_BOLD, m.value, color, cx, y + lab_s + 3.0 + val_h / 2.0, c3, Align::Left);
    }
}

/// PinMeter: track, engraved 2 A scale lines, the current from the bottom, and the threshold tick.
#[allow(clippy::too_many_arguments)]
fn pin_meter(ink: &Ink, x: f64, y: f64, w: f64, h: f64, value: Option<f64>, threshold: f64, level: PinLevel) {
    ink.fill(PIN_TRACK, x, y, w, h);
    let mut a = 2.0;
    while a < PIN_SCALE_A {
        hair(ink, PIN_SCALE, x, y + h - h * a / PIN_SCALE_A, w * 0.18, 1);
        a += 2.0;
    }
    if let Some(v) = value.filter(|v| v.is_finite() && *v > 0.0) {
        let fill = h * (v / PIN_SCALE_A).clamp(0.0, 1.0);
        let color = match level {
            PinLevel::Over => ERROR_EDGE,
            PinLevel::Approaching => AMBER_ACCENT,
            PinLevel::Normal => ACCENT,
            PinLevel::Inactive => SEGMENT_OFF,
        };
        ink.fill(color, x, y + h - fill, w, fill);
    }
    if threshold > 0.0 && threshold < PIN_SCALE_A {
        hair(ink, THRESHOLD, x - 3.0, y + h - h * threshold / PIN_SCALE_A, w + 6.0, ink.s.round() as i32);
    }
}

/// "핀 전류 · 12V 6핀 (A)": MAX−MIN Δ, the six meters, and the threshold lines under them.
fn pins(ink: &mut Ink, r: Rect, m: Metrics, t: &PowerTexts, limit: f64) {
    bezel(ink, r.0, r.1, r.2, r.3);
    let (l, w, top, bot) = inside(r, m);
    let lab_h = ink.line_height(LABEL, m.label);
    let mid = top + lab_h / 2.0;
    let dw = ink.measure(&t.delta, MONO_BOLD, m.small);
    let prefix = "MAX−MIN Δ ";
    let pw = ink.measure(prefix, MONO, m.small);
    ink.text(&t.delta, MONO_BOLD, m.small, if t.alert { ERROR_INK } else { INK_BEZEL }, l + w - dw, mid, dw + 1.0, Align::Left);
    ink.text(prefix, MONO, m.small, INK_MUTED, l + w - dw - pw, mid, pw + 1.0, Align::Left);
    ink.text("핀 전류 · 12V 6핀 (A)", LABEL, m.label, INK_MUTED, l, mid, (w - dw - pw - 8.0).max(6.0), Align::Left);
    let ml = ink.line_height(MONO, m.small);
    let block = 10.0 + t.confirm.as_ref().map_or(0.0, |_| ml + 4.0) + ml + 2.0 + ml;
    let mut y = bot - block + 10.0;
    if let Some(c) = &t.confirm {
        ink.text(c, MONO, m.small, AMBER, l, y + ml / 2.0, w, Align::Left);
        y += ml + 4.0;
    }
    ink.text(&t.threshold, MONO, m.small, INK_MUTED, l, y + ml / 2.0, w, Align::Left);
    y += ml + 2.0;
    ink.text("무CRC 방어(Stage 2): 응답 길이 · 물리 범위 · 3회 연속 확인 후 경고", MONO, m.small, INK_MUTED, l, y + ml / 2.0, w, Align::Left);
    // the meters: GapGrid of 6, gap 12, stretched to the room left
    let gy = top + lab_h + 14.0;
    let room = bot - block - gy;
    let cw = ((w - 60.0) / 6.0).max(0.0);
    let val_h = ink.line_height(MONO_BOLD, m.pin);
    let meter_h = (room - ml - 6.0 - 8.0 - val_h).max(80.0);
    for (i, (value, level)) in t.pins.iter().enumerate() {
        let center = l + i as f64 * (cw + 12.0) + cw / 2.0;
        ink.text(&format!("P{}", i + 1), MONO, m.small, INK_MUTED, center, gy + ml / 2.0, cw, Align::Center);
        let mw = cw.min(58.0);
        let my = gy + ml + 6.0;
        pin_meter(ink, center - mw / 2.0, my, mw, meter_h, *value, limit, *level);
        let color = match level {
            PinLevel::Over => ERROR_INK,
            PinLevel::Inactive => INK_MUTED,
            _ => INK_BEZEL,
        };
        let text = value.map_or_else(|| "—".into(), |a| format!("{a:.2}"));
        ink.text(&text, MONO_BOLD, m.pin, color, center, my + meter_h + 8.0 + val_h / 2.0, cw + 12.0, Align::Center);
    }
}

/// "GPU 전력 합계 · 전기요금": total, hourly estimate, the tariff (a NumericField without its range), and the note.
fn totals(ink: &mut Ink, r: Rect, m: Metrics, t: &PowerTexts, v: &View, out: &mut Output) {
    bezel(ink, r.0, r.1, r.2, r.3);
    let (l, w, top, bot) = inside(r, m);
    let lab_h = ink.line_height(LABEL, m.label);
    ink.text("GPU 전력 합계 · 전기요금 (NVML 보드 합계)", LABEL, m.label, INK_MUTED, l, top + lab_h / 2.0, w, Align::Left);
    let note_h = ink.para_height(&t.note, MONO, m.small, w, None);
    ink.para(&t.note, MONO, m.small, if t.partial { AMBER } else { INK_MUTED }, l, bot - note_h, w, None);
    let c3 = (w - 28.0) / 3.0;
    let lab_s = ink.line_height(LABEL, m.small);
    let tile_h = ink.line_height(MONO_BOLD, m.tile);
    let f = Field::Tariff;
    let spec = f.spec();
    let i = f.index();
    let error = v.field_errors.get(i).and_then(|e| e.as_deref());
    let label_h = ink.para_height(spec.label, LABEL, m.small, c3, None);
    let line = ink.line_height(MONO, m.label);
    let box_h = line + BOX_EXTRA;
    let err_h = error.map_or(0.0, |e| 4.0 + ink.para_height(e, UI, m.small, c3, None));
    let gh = (lab_s + 4.0 + tile_h).max(label_h + 4.0 + box_h + err_h);
    let avail_top = top + lab_h;
    let avail = bot - note_h - avail_top;
    let gy = avail_top + 14.0 + ((avail - 24.0 - gh) / 2.0).max(0.0);
    let cells = [
        ("합계 GPU 전력", &t.total, if t.partial { ERROR_INK } else { INK_STRONG }),
        ("시간당 추정", &t.cost, if t.partial { ERROR_INK } else { ORANGE_ON_BEZEL }),
    ];
    for (k, (label, value, color)) in cells.into_iter().enumerate() {
        let cx = l + k as f64 * (c3 + 14.0);
        ink.text(label, LABEL, m.small, INK_MUTED, cx, gy + lab_s / 2.0, c3, Align::Left);
        ink.text(value, MONO_BOLD, m.tile, color, cx, gy + lab_s + 4.0 + tile_h / 2.0, c3, Align::Left);
    }
    // the tariff, clipped to its cell as IRON's StackPanel is
    let cx = l + 2.0 * (c3 + 14.0);
    let right = cx + c3;
    ink.para(spec.label, LABEL, m.small, INK_MUTED, cx, gy, c3, None);
    let by = gy + label_h + 4.0;
    let bw = 92.0_f64.min(c3);
    let edge = if error.is_some() { ERROR_EDGE } else if v.focused_field == Some(i) { ACCENT } else { INPUT_EDGE };
    ink.fill(edge, cx, by, bw, box_h);
    ink.fill(INPUT_BG, cx + 1.0, by + 1.0, bw - 2.0, box_h - 2.0);
    let mid = by + box_h / 2.0;
    if v.draw_field_text {
        ink.text(&f.text(v.settings), MONO, m.label, hex(0xffffff), cx + TEXT_INSET, mid, bw - TEXT_INSET - 8.0, Align::Left);
    }
    out.fields[i] = Some((cx + TEXT_INSET - 1.0, by + (box_h - line) / 2.0, bw - TEXT_INSET - 7.0, line));
    let mut x = cx + bw + 8.0;
    let uw = ink.measure(spec.unit, MONO, m.small);
    if x + uw <= right {
        ink.text(spec.unit, MONO, m.small, INK_MUTED, x, mid, uw + 1.0, Align::Left);
        x += uw + 12.0;
        let hw = ink.measure("미설정", MONO, m.small);
        if spec.optional && f.current(v.settings).is_none() && x + hw <= right {
            ink.text("미설정", MONO, m.small, AMBER, x, mid, hw + 1.0, Align::Left);
        }
    }
    if let Some(e) = error {
        ink.para(e, UI, m.small, ERROR_INK, cx, by + box_h + 4.0, c3, None);
    }
}

/// TrendChart with the power view's two fixed series: the attached card's NVML power (solid) and the WireView (dashed).
#[allow(clippy::too_many_arguments)]
fn chart(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, nvml: &[Option<f64>], wire: &[Option<f64>], maximum: f64) {
    if w <= 40.0 || h <= 30.0 {
        return;
    }
    let size = 12.0;
    if !nvml.iter().chain(wire).any(|v| v.is_some()) {
        ink.text(EMPTY_CHART, MONO, size, INK_MUTED, x + w / 2.0, y + h / 2.0, w, Align::Center);
        return;
    }
    let lh = ink.line_height(MONO, size);
    let pad_l = ink.measure(&one_hash(maximum), MONO, size) + 10.0;
    let pad_b = lh + 6.0;
    let pad_t = lh / 2.0 + 2.0;
    let cw = w - pad_l - 4.0;
    let ch = h - pad_t - pad_b;
    let k = ink.s;
    let snap = |d: f64| ((d * k).round() + 0.5) / k;
    for i in 0..=4 {
        let value = maximum * i as f64 / 4.0;
        let gy = snap(y + pad_t + ch - ch * i as f64 / 4.0);
        ink.dashed(&[(x + pad_l, gy), (x + w - 4.0, gy)], CHART_GRID, 1.0 / ink.s, &[2.0, 3.0]);
        ink.text(&one_hash(value), MONO, size, INK_MUTED, x + pad_l - 6.0, gy, pad_l, Align::Right);
    }
    ink.text("-60초", MONO, size, INK_MUTED, x + pad_l, y + h - lh / 2.0, cw / 2.0, Align::Left);
    ink.text("지금 (W)", MONO, size, INK_MUTED, x + w - 4.0, y + h - lh / 2.0, cw / 2.0, Align::Right);
    if maximum <= 0.0 {
        return;
    }
    // Capacity 60 slots across the width; the snapshot has 61 values, newest at the right edge
    let slots = 60.0;
    for (series, color, thickness, dash) in [(nvml, NVML_INK, 2.0, None), (wire, ACCENT, 1.8, Some([3.0f32, 1.5]))] {
        let offset = slots - series.len() as f64;
        let mut run: Vec<(f64, f64)> = Vec::new();
        let flush = |run: &mut Vec<(f64, f64)>, ink: &mut Ink| {
            match dash {
                Some(p) => ink.dashed(run, color, thickness, &p),
                None => ink.polyline(run, color, thickness, false),
            }
            run.clear();
        };
        for (i, v) in series.iter().enumerate() {
            match v.filter(|v| v.is_finite()) {
                Some(v) => run.push((x + pad_l + cw * (offset + i as f64) / (slots - 1.0), y + pad_t + ch - ch * (v / maximum).clamp(0.0, 1.0))),
                None => flush(&mut run, ink),
            }
        }
        flush(&mut run, ink);
    }
}

/// "전력 추세 · 최근 60초" with its legend and chart.
fn trend(ink: &mut Ink, r: Rect, m: Metrics, t: &PowerTexts, v: &View) {
    bezel(ink, r.0, r.1, r.2, r.3);
    let (l, w, top, bot) = inside(r, m);
    let lab_h = ink.line_height(LABEL, m.label);
    let mid = top + lab_h / 2.0;
    let wire_label = "WireView 12V-2x6";
    let nw = ink.measure(&t.trend_label, MONO, m.small);
    let ww = ink.measure(wire_label, MONO, m.small);
    let legend = 22.0 + nw + 14.0 + 22.0 + ww;
    let mut x = l + w - legend;
    ink.text("전력 추세 · 최근 60초", LABEL, m.label, INK_MUTED, l, mid, (x - l - 8.0).max(6.0), Align::Left);
    ink.fill(NVML_INK, x, mid - 1.0, 16.0, 2.0);
    ink.text(&t.trend_label, MONO, m.small, INK_MUTED, x + 22.0, mid, nw + 1.0, Align::Left);
    x += 22.0 + nw + 14.0;
    ink.fill(ACCENT, x, mid - 1.0, 16.0, 2.0);
    ink.text(wire_label, MONO, m.small, INK_MUTED, x + 22.0, mid, ww + 1.0, Align::Left);
    let nvml = match t.attached {
        Some(i) => crate::timeline::slots(v.hist.gpu.get(i).map(|g| &g.power)),
        None => vec![None; crate::model::HISTORY],
    };
    let wire = crate::timeline::slots(Some(&v.hist.wire_power));
    let maximum = crate::timeline::maximum_of(crate::ui::Metric::Power, v.snap, v.hist);
    let cy = top + lab_h + 8.0;
    chart(ink, l, cy, w, bot - cy, &nvml, &wire, maximum);
}

/// The power page in the body (x, y, w, h): MinHeight 760 (1320 narrow), so it scrolls in a short window.
pub fn power(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, window_w: f64, v: &View) -> Output {
    let m = Metrics::of(window_w);
    let content = h.max(if m.two { 760.0 } else { 1320.0 });
    let scrolls = content > h;
    let w = if scrolls { w - SCROLL_ROOM - 4.0 } else { w };
    let scroll = v.ui.page_scroll.clamp(0.0, (content - h).max(0.0));
    let t = power_texts(v.snap, v.settings, v.status.kind == StatusKind::Loading, v.pin_alert, v.pin_over);
    let mut out = Output::default();
    let [bl, bt, br, bb] = m.body;
    let (ix, iw) = (x + bl, (w - bl - br).max(0.0));
    let mut top = y - scroll + bt;
    let bottom = y - scroll + content - bb;
    let strip_h = device_strip(ink, ix, top, iw, m, &t, false);
    let hand_h = 22.0 + ink.para_height(HANDOVER, LABEL, m.label, iw - 34.0, None);
    let low_h = if m.two { 250.0 } else { 520.0 };
    let split_h = (bottom - top - strip_h - hand_h - low_h - 3.0 * m.row).max(0.0);
    device_strip(ink, ix, top, iw, m, &t, true);
    top += strip_h + m.row;
    let (a, b) = split(ix, top, iw, split_h, m, 300.0);
    connector(ink, a, m, &t);
    pins(ink, b, m, &t, v.settings.pin_current_limit_a);
    top += split_h + m.row;
    chassis(ink, ix, top, iw, hand_h);
    ink.para(HANDOVER, LABEL, m.label, INK_CHASSIS, ix + 17.0, top + 11.0, iw - 34.0, None);
    top += hand_h + m.row;
    let (a, b) = split(ix, top, iw, low_h, m, 0.0);
    totals(ink, a, m, &t, v, &mut out);
    trend(ink, b, m, &t, v);
    if scrolls {
        scrollbar(ink, x + w + 4.0, y, h, content, scroll);
    }
    finish(out, y, h, content)
}

// ---- 외부 장치 (Views/DevicesView.xaml) ----

const CHASSIS_HI: COLORREF = hex(0xe3e1d8);
const BUTTON_BORDER: COLORREF = hex(0x8e8c80);
const OK_ON_BEZEL: COLORREF = hex(0x9ac066);
const LAG: COLORREF = hex(0xf4c66a);
const DEVICE_TITLE: COLORREF = hex(0xf3f1ea);

/// Antec FLUX PRO: name, the output state, what it does, and the preview line. Returns the height (Padding 22,18).
fn flux_panel(f: &mut Flow, t: &DeviceTexts) {
    let h = f.text_h(UI_BOLD, f.m.gpu_name);
    if f.paint {
        f.ink.text("Antec FLUX PRO", UI_BOLD, f.m.gpu_name, INK_BEZEL, f.x, f.y + h / 2.0, f.w, Align::Left);
    }
    f.y += h;
    f.para(&t.flux_status, LABEL, f.m.label, LAG, 16.0, None);
    f.para("설정에서 케이스 온도 표시를 켤 수 있습니다. iUnity 실행 시에는 송신을 보류합니다.", UI, f.m.label, INK_BEZEL, 6.0, None);
    f.divider(14.0, 14.0);
    f.para(&t.preview, MONO, f.m.small, INK_MUTED, 0.0, None);
    f.y += 8.0;
}

/// Thermal Grizzly WireView Pro II: kind and name with the badge, the facts grid, "6핀 상세 →", and the note.
fn wireview_panel(f: &mut Flow, t: &DeviceTexts) {
    let m = f.m;
    // header: two lines on the left, the badge top right (Padding 7,2,8,2)
    let bw = f.ink.measure(t.badge, MONO, m.small) + 15.0 + 2.0;
    let bh = f.text_h(MONO, m.small) + 4.0 + 2.0;
    let left_w = (f.w - bw - 8.0).max(40.0);
    let kind_h = f.text_h(LABEL, m.small);
    let name_h = f.text_h(UI_BOLD, m.gpu_name);
    if f.paint {
        f.ink.text("전력 계측기 · 12V-2x6", LABEL, m.small, INK_MUTED, f.x, f.y + kind_h / 2.0, left_w, Align::Left);
        f.ink.text("Thermal Grizzly WireView Pro II", UI_BOLD, m.gpu_name, DEVICE_TITLE, f.x, f.y + kind_h + 4.0 + name_h / 2.0, left_w, Align::Left);
        let bx = f.x + f.w - bw;
        f.ink.frame(ACCENT, bx, f.y, bw, bh, 1.0);
        f.ink.text(t.badge, MONO, m.small, ORANGE_ON_BEZEL, bx + 8.0, f.y + bh / 2.0, bw, Align::Left);
    }
    f.y += (kind_h + 4.0 + name_h).max(bh) + 16.0;
    // the facts: labels (auto width) and values, mono FontLabel, margin 0,0,16,9
    let rows: [(&str, &str, COLORREF, Face); 5] = [
        ("대상 GPU", &t.card, INK_STRONG, MONO_BOLD),
        ("펌웨어", t.firmware, INK_STRONG, MONO_BOLD),
        ("하드웨어 보호", "장치 펌웨어에서 독립 동작 (IRON은 차단을 대신하지 않음)", OK_ON_BEZEL, MONO_BOLD),
        ("포트 소유", t.port_owner, OK_ON_BEZEL, MONO_BOLD),
        ("현재 상태", t.state, INK_STRONG, MONO),
    ];
    let label_w = rows.iter().map(|r| f.ink.measure(r.0, MONO, m.label)).fold(0.0, f64::max) + 16.0;
    let vx = f.x + label_w;
    let vw = (f.w - label_w - 16.0).max(40.0);
    let line = f.text_h(MONO, m.label);
    for (label, value, color, face) in rows {
        let vh = f.ink.para_height(value, face, m.label, vw, None).max(line);
        if f.paint {
            f.ink.text(label, MONO, m.label, INK_MUTED, f.x, f.y + line / 2.0, label_w, Align::Left);
            f.ink.para(value, face, m.label, color, vx, f.y, vw, None);
        }
        f.y += vh + 9.0;
    }
    // Iron.Button.Secondary, Padding 16,9
    f.y += 8.0;
    let label = "6핀 상세 →";
    let h = f.text_h(MONO_BOLD, m.small) + 18.0 + 2.0;
    let w = f.ink.measure(label, MONO_BOLD, m.small) + 32.0 + 2.0;
    if f.paint {
        f.ink.fill(BUTTON_BORDER, f.x, f.y, w, h);
        f.ink.fill(CHASSIS_HI, f.x + 1.0, f.y + 1.0, w - 2.0, h - 2.0);
        f.ink.text(label, MONO_BOLD, m.small, INK_CHASSIS, f.x + w / 2.0, f.y + h / 2.0, w, Align::Center);
        f.ink.hit(f.x, f.y, w, h, Hit::Tab(crate::ui::Tab::Power));
    }
    f.y += h + 10.0;
    f.divider(6.0, 12.0);
    f.para("공식 WireView2가 장치 기록과 보호를 계속 담당합니다. IRON은 HWiNFO에 표시된 값만 읽습니다.", MONO, m.small, INK_MUTED, 0.0, None);
}

/// The devices page in the body (x, y, w, h): the two device panels side by side (stacked when narrow), and the footnote.
pub fn devices(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, window_w: f64, v: &View) -> Output {
    let m = Metrics::of(window_w);
    let t = device_texts(v.snap, v.status.kind == StatusKind::Loading, v.pin_alert);
    let [bl, bt, br, bb] = m.body;
    let heights = |ink: &mut Ink, w: f64| -> (f64, f64, f64, f64) {
        let iw = (w - bl - br).max(0.0);
        let col = if m.two { (iw - m.gap) / 2.0 } else { iw };
        let mut a = Flow { ink, paint: false, x: 0.0, w: col - 46.0, y: 0.0, m };
        flux_panel(&mut a, &t);
        let ha = a.y + 38.0;
        let mut b = Flow { ink: a.ink, paint: false, x: 0.0, w: col - 46.0, y: 0.0, m };
        wireview_panel(&mut b, &t);
        let hb = b.y + 38.0;
        let foot = 14.0 + b.ink.para_height(t.footnote, UI, m.small, iw - 2.0, None);
        let panels = if m.two { ha.max(hb) } else { ha + m.gap + hb };
        (ha, hb, foot, bt + panels + foot + bb)
    };
    let (mut ha, mut hb, mut foot, mut content) = heights(ink, w);
    let scrolls = content > h;
    let w = if scrolls { w - SCROLL_ROOM - 4.0 } else { w };
    if scrolls {
        (ha, hb, foot, content) = heights(ink, w);
    }
    let _ = foot;
    let scroll = v.ui.page_scroll.clamp(0.0, (content - h).max(0.0));
    let iw = (w - bl - br).max(0.0);
    let col = if m.two { (iw - m.gap) / 2.0 } else { iw };
    let top = y - scroll + bt;
    let (ra, rb) = if m.two {
        let row = ha.max(hb);
        ((x + bl, top, col, row), (x + bl + col + m.gap, top, col, row))
    } else {
        ((x + bl, top, col, ha), (x + bl, top + ha + m.gap, col, hb))
    };
    bezel(ink, ra.0, ra.1, ra.2, ra.3);
    bezel(ink, rb.0, rb.1, rb.2, rb.3);
    let mut a = Flow { ink, paint: true, x: ra.0 + 23.0, w: col - 46.0, y: ra.1 + 19.0, m };
    flux_panel(&mut a, &t);
    let mut b = Flow { ink: a.ink, paint: true, x: rb.0 + 23.0, w: col - 46.0, y: rb.1 + 19.0, m };
    wireview_panel(&mut b, &t);
    let fy = rb.1 + rb.3 + 14.0;
    b.ink.para(t.footnote, UI, m.small, INK_CHASSIS_MUTED, x + bl + 2.0, fy, iw - 2.0, None);
    if scrolls {
        scrollbar(b.ink, x + w + 4.0, y, h, content, scroll);
    }
    finish(Output::default(), y, h, content)
}

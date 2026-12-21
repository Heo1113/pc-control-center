//! IRON's settings page (Views/SettingsView.xaml with NumericField and the Iron.* control styles): dark bezel panels side
//! by side (stacked when narrow), orange section titles, switches, typed numbers (real edit boxes the window places
//! where `Output::fields` says), bezel buttons, and the diagnostics expander. The page scrolls like IRON's ScrollViewer.

use crate::ink::*;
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

/// The layout metrics (Theme/Metrics.Full / Compact / Narrow).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Metrics {
    pub label: f64,
    pub small: f64,
    pub title: f64,
    pub gap: f64,
    pub two: bool,
}

impl Metrics {
    pub fn of(window_w: f64) -> Metrics {
        if window_w >= 1200.0 {
            Metrics { label: 15.0, small: 12.5, title: 16.0, gap: 14.0, two: true }
        } else {
            Metrics { label: 13.0, small: 11.5, title: 14.0, gap: 10.0, two: window_w >= 960.0 }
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
    fn switch(&mut self, label: &str, on: bool, top: f64, hit: Hit) {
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
            self.ink.hit(self.x, self.y - 7.0, self.w, h + 14.0, hit);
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
        self.para(spec.label, UI_SEMI, self.m.small, INK_MUTED, 0.0, None);
        self.y += 4.0;
        let line = self.text_h(MONO, self.m.label);
        let h = line + 8.0 + 2.0;
        let i = f.index();
        let error = v.field_errors.get(i).and_then(|e| e.as_deref());
        if self.paint {
            let edge = if error.is_some() { ERROR_EDGE } else if v.focused_field == Some(i) { ACCENT } else { INPUT_EDGE };
            self.ink.fill(edge, self.x, self.y, 92.0, h);
            self.ink.fill(INPUT_BG, self.x + 1.0, self.y + 1.0, 90.0, h - 2.0);
            let mid = self.y + h / 2.0;
            if v.draw_field_text {
                self.ink.text(&f.text(v.settings), MONO, self.m.label, hex(0xffffff), self.x + 8.0, mid, 76.0, Align::Left);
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
        out.fields[i] = Some((self.x + 1.0 + 7.0, self.y + 1.0 + 4.0, 92.0 - 2.0 - 14.0, line));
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
    f.switch("창 닫기(✕) 시 트레이로 숨기기", s.close_to_tray, 0.0, Hit::Setting(SettingAction::CloseToTray));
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
    f.switch("케이스에 CPU · GPU 00 온도 표시", s.flux_enabled, 0.0, Hit::Setting(SettingAction::Flux));
    let status = v.snap.flux.as_ref().map_or_else(|| "실측 모드와 --cpu-pawnio 필요".to_string(), |x| x.state.clone());
    f.note(&status, 4.0);
    f.note("약 1초 간격 · iUnity 실행 시 송신 보류 · 외부 장치 정보 표시와 독립", 4.0);
    f.divider(14.0, 14.0);
    f.title("외부 장치");
    f.switch("외부 장치 정보 표시", s.show_external_devices, 0.0, Hit::Setting(SettingAction::ShowExternal));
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
    let description = if v.snap.mock { "모의 데이터 (실측 아님)".to_string() } else { v.refresh.clone() };
    f.para(&description, MONO, mono, INK_MUTED, 0.0, None);
    f.y += 8.0;
    for src in &v.snap.sources {
        f.y += 3.0;
        let line = f.text_h(MONO, mono);
        let state = if src.ok { "정상" } else { "실패" };
        let sw = f.ink.measure(state, MONO_BOLD, mono);
        let dx = 9.0 + 10.0 + 200.0 + sw + 12.0;
        let dw = (f.w - dx).max(40.0);
        let dh = f.ink.para_height(&src.text, MONO, mono, dw, None).max(line);
        if f.paint {
            let mid = f.y + line / 2.0;
            f.ink.ellipse(f.x, mid - 4.5, 9.0, 9.0, if src.ok { ONLINE } else { ERROR_EDGE });
            f.ink.text(src.name, MONO, mono, INK_STRONG, f.x + 19.0, mid, 200.0, Align::Left);
            f.ink.text(state, MONO_BOLD, mono, INK_MUTED, f.x + 219.0, mid, sw + 1.0, Align::Left);
            f.ink.para(&src.text, MONO, mono, INK_MUTED, f.x + dx, f.y, dw, None);
        }
        f.y += dh + 3.0;
    }
    f.para("측정 방식", UI_SEMI, f.m.small, INK_MUTED, 14.0, None);
    f.y += 4.0;
    f.note("GPU 온도·사용률·VRAM·보드 전력·클럭: NVIDIA 드라이버(NVML)에서 읽습니다. 값이 없으면 N/A로 표시합니다.", 0.0);
    f.note("CPU 사용률·RAM: Windows 성능 카운터에서 읽습니다.", 3.0);
    f.note("CPU 온도·패키지 전력: HWiNFO(REST)가 실행 중일 때만 읽습니다. 없으면 N/A로 표시합니다.", 3.0);
    f.note("SSD 온도: Windows 저장장치 드라이버(NVMe)에서 먼저 읽고, 없으면 HWiNFO(REST) 값을 씁니다.", 3.0);
    f.note("프로세스별 GPU 메모리: Windows GPU 성능 카운터에서 읽습니다. GPU 카드의 VRAM 값과 합산하지 않습니다.", 3.0);
    f.switch("소프트웨어 어댑터(Microsoft Basic Render 등) 프로세스도 표시", v.settings.show_software_adapter, 10.0, Hit::Setting(SettingAction::ShowSoftware));
    f.para("설정 파일", UI_SEMI, f.m.small, INK_MUTED, 14.0, None);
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
    let scroll_room = 10.0; // IRON's scrollbar, kept when the page is taller than the view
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
    let w = if scrolls { w - scroll_room - 4.0 } else { w };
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
        let track = h;
        let thumb = (track * h / content).max(16.0);
        let ty = y + (track - thumb) * scroll / (content - h).max(1.0);
        d.ink.fill(THUMB, x + w + 4.0 + 2.0, ty + 2.0, scroll_room - 4.0, thumb - 4.0);
    }
    // edit boxes outside the view are hidden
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

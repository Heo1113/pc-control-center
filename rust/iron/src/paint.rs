//! GDI drawing primitives shared by every screen: IRON's light theme colors (Theme/Final.xaml), fonts per DPI, and a
//! canvas that records click targets as it draws.

use crate::model::{Series, HISTORY};
use crate::ui::{Hit, Target};
use windows_sys::Win32::Foundation::{COLORREF, POINT, RECT, SIZE};
use windows_sys::Win32::Graphics::Gdi::*;

pub const fn rgb(r: u8, g: u8, b: u8) -> COLORREF {
    r as u32 | (g as u32) << 8 | (b as u32) << 16
}

pub const BG: COLORREF = rgb(0xe4, 0xe3, 0xd9);
pub const PAPER: COLORREF = rgb(0xf2, 0xf1, 0xe9);
pub const SHADE: COLORREF = rgb(0xd1, 0xd1, 0xc5);
pub const FG: COLORREF = rgb(0x20, 0x25, 0x1f);
pub const INK: COLORREF = rgb(0xff, 0xf9, 0xeb);
pub const HEAD: COLORREF = rgb(0x23, 0x29, 0x23);
pub const HEAD2: COLORREF = rgb(0x34, 0x3b, 0x33);
pub const MUTED: COLORREF = rgb(0x53, 0x59, 0x4f);
pub const RULE: COLORREF = rgb(0xa7, 0xac, 0x9f);
pub const ACCENT: COLORREF = rgb(0xef, 0x80, 0x3c);
pub const MARKER: COLORREF = rgb(0x99, 0x3b, 0x0a);
pub const HOT: COLORREF = rgb(0x9d, 0x25, 0x1b);
pub const OK: COLORREF = rgb(0x31, 0x69, 0x57);
pub const SELECT: COLORREF = rgb(0xf6, 0xd9, 0xbf);
/// Series colors: GPU 0, GPU 1, …, then CPU and others.
pub const SERIES: [COLORREF; 6] = [rgb(0xa4, 0x43, 0x0b), rgb(0x31, 0x69, 0x57), rgb(0x75, 0x53, 0x9a), rgb(0x2a, 0x5d, 0x8f), rgb(0x8a, 0x6d, 0x12), rgb(0x5d, 0x5d, 0x5d)];

/// Fonts for one DPI; rebuilt when the window moves to a monitor with another DPI.
pub struct Fonts {
    pub dpi: u32,
    pub small: HFONT,
    pub normal: HFONT,
    pub bold: HFONT,
    pub big: HFONT,
    pub huge: HFONT,
    /// The settings' number boxes (IRON's TextBox: the data font).
    pub mono: HFONT,
    /// IRON's three families at any size (ink.rs).
    pub cache: crate::ink::FontCache,
}

impl Fonts {
    pub fn new(dpi: u32) -> Fonts {
        let make = |dip: i32, weight: i32| {
            let face: Vec<u16> = "Segoe UI".encode_utf16().chain(std::iter::once(0)).collect();
            // SAFETY: a NUL-terminated face name; the font is deleted in Drop.
            unsafe { CreateFontW(-(dip * dpi as i32 / 96), 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, face.as_ptr()) }
        };
        let cache = crate::ink::FontCache::new();
        // SAFETY: the cache's NUL-terminated face name; the font is deleted in Drop.
        let mono = unsafe {
            CreateFontW(-(14 * dpi as i32 / 96), 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, cache.data_face().as_ptr())
        };
        Fonts { dpi, small: make(12, 400), normal: make(14, 400), bold: make(14, 600), big: make(26, 600), huge: make(40, 600), mono, cache }
    }
}

impl Drop for Fonts {
    fn drop(&mut self) {
        for f in [self.small, self.normal, self.bold, self.big, self.huge, self.mono] {
            // SAFETY: fonts made in new() and not selected into any DC after a paint ends.
            unsafe { DeleteObject(f as HGDIOBJ) };
        }
    }
}

pub const LEFT: DRAW_TEXT_FORMAT = DT_LEFT;
pub const RIGHT: DRAW_TEXT_FORMAT = DT_RIGHT;
pub const CENTER: DRAW_TEXT_FORMAT = DT_CENTER;

pub fn rect(l: i32, t: i32, r: i32, b: i32) -> RECT {
    RECT { left: l, top: t, right: r, bottom: b }
}

/// Draws on one DC and collects click targets.
pub struct Canvas<'a> {
    pub hdc: HDC,
    pub fonts: &'a Fonts,
    s: f32,
    pub targets: Vec<Target>,
}

impl<'a> Canvas<'a> {
    pub fn new(hdc: HDC, fonts: &'a Fonts) -> Self {
        // SAFETY: the DC is valid for the canvas's life.
        unsafe { SetBkMode(hdc, TRANSPARENT as i32) };
        Canvas { hdc, fonts, s: fonts.dpi as f32 / 96.0, targets: Vec::new() }
    }

    pub fn px(&self, dip: f32) -> i32 {
        (dip * self.s).round() as i32
    }

    pub fn hit(&mut self, r: RECT, h: Hit) {
        self.targets.push(((r.left, r.top, r.right, r.bottom), h));
    }

    pub fn fill(&self, r: RECT, color: COLORREF) {
        if r.right <= r.left || r.bottom <= r.top {
            return;
        }
        // SAFETY: a brush made and deleted here, on the DC being painted.
        unsafe {
            let brush = CreateSolidBrush(color);
            FillRect(self.hdc, &r, brush);
            DeleteObject(brush as HGDIOBJ);
        }
    }

    pub fn frame(&self, r: RECT, color: COLORREF) {
        self.fill(rect(r.left, r.top, r.right, r.top + 1), color);
        self.fill(rect(r.left, r.bottom - 1, r.right, r.bottom), color);
        self.fill(rect(r.left, r.top, r.left + 1, r.bottom), color);
        self.fill(rect(r.right - 1, r.top, r.right, r.bottom), color);
    }

    /// A card: paper with a rule (or the hot color) around it.
    pub fn card(&self, r: RECT, hot: bool) {
        self.fill(r, PAPER);
        self.frame(r, if hot { HOT } else { RULE });
    }

    pub fn text(&self, font: HFONT, color: COLORREF, r: RECT, s: &str, flags: DRAW_TEXT_FORMAT) {
        if s.is_empty() {
            return;
        }
        let mut w: Vec<u16> = s.encode_utf16().collect();
        let mut rc = r;
        // SAFETY: the font is valid for this paint; the text length is passed explicitly.
        unsafe {
            let old = SelectObject(self.hdc, font as HGDIOBJ);
            SetTextColor(self.hdc, color);
            DrawTextW(self.hdc, w.as_mut_ptr(), w.len() as i32, &mut rc, flags | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS | DT_VCENTER);
            SelectObject(self.hdc, old);
        }
    }

    /// Text that wraps inside the rectangle (top aligned); returns the height it took.
    pub fn para(&self, font: HFONT, color: COLORREF, r: RECT, s: &str) -> i32 {
        let mut w: Vec<u16> = s.encode_utf16().collect();
        let mut rc = r;
        // SAFETY: as in text(); DT_CALCRECT first measures, then the text is drawn in the measured box.
        unsafe {
            let old = SelectObject(self.hdc, font as HGDIOBJ);
            SetTextColor(self.hdc, color);
            DrawTextW(self.hdc, w.as_mut_ptr(), w.len() as i32, &mut rc, DT_WORDBREAK | DT_NOPREFIX | DT_CALCRECT);
            rc.right = r.right;
            DrawTextW(self.hdc, w.as_mut_ptr(), w.len() as i32, &mut rc, DT_WORDBREAK | DT_NOPREFIX);
            SelectObject(self.hdc, old);
        }
        rc.bottom - rc.top
    }

    /// A program icon (small, large handles) fitted in `r`, or its letter mark when there is none.
    pub fn icon(&self, r: RECT, icon: Option<(usize, usize)>, letter: &str) {
        let size = (r.right - r.left).min(r.bottom - r.top);
        if let Some((small, large)) = icon {
            let h = if size <= 16 { small } else { large };
            // SAFETY: a valid icon handle kept by the identity reader for the whole run.
            let ok = unsafe {
                windows_sys::Win32::UI::WindowsAndMessaging::DrawIconEx(self.hdc, r.left, r.top, h as _, size, size, 0, std::ptr::null_mut(), windows_sys::Win32::UI::WindowsAndMessaging::DI_NORMAL)
            };
            if ok != 0 {
                return;
            }
        }
        let b = rect(r.left, r.top, r.left + size, r.top + size);
        self.fill(b, SHADE);
        self.text(self.fonts.small, MUTED, b, letter, DT_CENTER);
    }

    pub fn width(&self, font: HFONT, s: &str) -> i32 {
        let w: Vec<u16> = s.encode_utf16().collect();
        let mut size = SIZE { cx: 0, cy: 0 };
        // SAFETY: the font is valid; the length is passed explicitly.
        unsafe {
            let old = SelectObject(self.hdc, font as HGDIOBJ);
            GetTextExtentPoint32W(self.hdc, w.as_ptr(), w.len() as i32, &mut size);
            SelectObject(self.hdc, old);
        }
        size.cx
    }

    /// A horizontal bar: the track, then `share` (0–1) of it in `color`.
    pub fn bar(&self, r: RECT, share: Option<f64>, color: COLORREF) {
        self.fill(r, SHADE);
        if let Some(v) = share {
            let w = ((r.right - r.left) as f64 * v.clamp(0.0, 1.0)).round() as i32;
            self.fill(rect(r.left, r.top, r.left + w, r.bottom), color);
        }
    }

    /// A small filled dot (status LEDs).
    pub fn dot(&self, cx: i32, cy: i32, radius: i32, color: COLORREF) {
        // SAFETY: a brush and pen made and deleted here.
        unsafe {
            let brush = CreateSolidBrush(color);
            let pen = CreatePen(PS_SOLID, 1, color);
            let ob = SelectObject(self.hdc, brush as HGDIOBJ);
            let op = SelectObject(self.hdc, pen as HGDIOBJ);
            Ellipse(self.hdc, cx - radius, cy - radius, cx + radius + 1, cy + radius + 1);
            SelectObject(self.hdc, ob);
            SelectObject(self.hdc, op);
            DeleteObject(brush as HGDIOBJ);
            DeleteObject(pen as HGDIOBJ);
        }
    }

    /// A series as a line across the box, oldest at the left, scaled from `lo` to `hi`; gaps (None) break the line.
    pub fn line(&self, series: &Series, area: RECT, lo: f32, hi: f32, color: COLORREF, width: i32) {
        let RECT { left: l, top: t, right: r, bottom: b } = area;
        if series.is_empty() || r <= l || b <= t || hi <= lo {
            return;
        }
        let step = (r - l) as f32 / (HISTORY - 1) as f32;
        let start = HISTORY.saturating_sub(series.len());
        // SAFETY: a pen made and deleted here; points are a local buffer.
        unsafe {
            let pen = CreatePen(PS_SOLID, width, color);
            let old = SelectObject(self.hdc, pen as HGDIOBJ);
            let mut run: Vec<POINT> = Vec::with_capacity(HISTORY);
            let flush = |run: &mut Vec<POINT>| {
                if run.len() > 1 {
                    Polyline(self.hdc, run.as_ptr(), run.len() as i32);
                } else if let Some(p) = run.first() {
                    Polyline(self.hdc, [*p, POINT { x: p.x + 1, y: p.y }].as_ptr(), 2);
                }
                run.clear();
            };
            for (i, v) in series.iter().enumerate() {
                match v {
                    Some(v) => run.push(POINT {
                        x: l + ((start + i) as f32 * step).round() as i32,
                        y: b - (((v.clamp(lo, hi) - lo) / (hi - lo)) * (b - t) as f32).round() as i32,
                    }),
                    None => flush(&mut run),
                }
            }
            flush(&mut run);
            SelectObject(self.hdc, old);
            DeleteObject(pen as HGDIOBJ);
        }
    }

    /// A button-like label with a frame, registered as a target.
    pub fn button(&mut self, r: RECT, label: &str, hit: Hit, active: bool) {
        self.fill(r, if active { HEAD } else { PAPER });
        self.frame(r, if active { HEAD } else { RULE });
        self.text(self.fonts.small, if active { INK } else { FG }, r, label, CENTER);
        self.hit(r, hit);
    }

    /// A checkbox row: the box, then the label; the whole row is the target.
    pub fn checkbox(&mut self, x: i32, y: i32, right: i32, checked: bool, label: &str, hit: Hit) -> i32 {
        let h = self.px(26.0);
        let bs = self.px(14.0);
        let by = y + (h - bs) / 2;
        let b = rect(x, by, x + bs, by + bs);
        self.fill(b, if checked { HEAD } else { PAPER });
        self.frame(b, if checked { HEAD } else { MUTED });
        if checked {
            self.text(self.fonts.small, INK, b, "✓", CENTER);
        }
        self.text(self.fonts.normal, FG, rect(x + bs + self.px(10.0), y, right, y + h), label, LEFT);
        self.hit(rect(x, y, right, y + h), hit);
        h
    }
}

/// A chart: frame, horizontal guides with labels at `lo`, the middle and `hi`, the series, and a legend underneath.
pub struct Chart<'s> {
    pub title: String,
    pub unit: &'static str,
    pub lo: f32,
    pub hi: f32,
    pub series: Vec<(&'s Series, COLORREF, String)>,
}

impl Chart<'_> {
    /// `hi` grown to fit the data (for power), rounded up to a step.
    pub fn fit(mut self, step: f32) -> Self {
        let max = self.series.iter().flat_map(|(s, _, _)| s.iter().flatten().copied()).fold(self.hi, f32::max);
        self.hi = (max / step).ceil().max(1.0) * step;
        self
    }

    pub fn draw(&self, c: &mut Canvas, r: RECT) {
        c.card(r, false);
        let pad = c.px(12.0);
        c.text(c.fonts.bold, FG, rect(r.left + pad, r.top + c.px(6.0), r.right - pad, r.top + c.px(28.0)), &self.title, LEFT);
        c.text(c.fonts.small, MUTED, rect(r.left + pad, r.top + c.px(6.0), r.right - pad, r.top + c.px(28.0)), "최근 60초", RIGHT);
        let legend_h = c.px(20.0);
        let label_w = c.px(44.0);
        let area = rect(r.left + pad + label_w, r.top + c.px(36.0), r.right - pad, r.bottom - pad - legend_h);
        for i in 0..=2 {
            let v = self.lo + (self.hi - self.lo) * i as f32 / 2.0;
            let y = area.bottom - ((area.bottom - area.top) as f32 * i as f32 / 2.0).round() as i32;
            c.fill(rect(area.left, y, area.right, y + 1), if i == 0 { RULE } else { SHADE });
            c.text(c.fonts.small, MUTED, rect(r.left + pad, y - c.px(8.0), area.left - c.px(6.0), y + c.px(8.0)), &format!("{v:.0}{}", self.unit), RIGHT);
        }
        for (s, color, _) in &self.series {
            c.line(s, area, self.lo, self.hi, *color, c.px(1.6).max(1));
        }
        let mut x = area.left;
        let y = r.bottom - pad - legend_h;
        for (s, color, name) in &self.series {
            let last = s.back().copied().flatten().map_or("—".to_string(), |v| format!("{v:.0}{}", self.unit));
            let label = format!("{name} {last}");
            let w = c.width(c.fonts.small, &label) + c.px(26.0);
            if x + w > r.right - pad {
                break;
            }
            c.fill(rect(x, y + c.px(8.0), x + c.px(12.0), y + c.px(11.0)), *color);
            c.text(c.fonts.small, FG, rect(x + c.px(16.0), y, x + w, y + legend_h), &label, LEFT);
            x += w + c.px(8.0);
        }
    }
}

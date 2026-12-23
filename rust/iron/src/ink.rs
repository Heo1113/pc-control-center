//! IRON's drawing vocabulary (Views/InstrumentFace.cs) on GDI and GDI+: coordinates in DIP, three font families with
//! IRON's fallbacks (a run of characters a font lacks is drawn in Malgun Gothic, as WPF's family lists do), text that
//! shrinks and then trims to fit, numbers with a smaller baseline-aligned unit, segmented bars, and antialiased paths
//! (the wordmark, icons, chart lines) through GDI+.

use std::cell::RefCell;
use std::collections::HashMap;
use std::sync::OnceLock;
use windows_sys::Win32::Foundation::{COLORREF, LPARAM, RECT, SIZE};
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::Graphics::GdiPlus as gp;

pub const fn hex(rgb: u32) -> COLORREF {
    ((rgb >> 16) & 0xff) | (rgb & 0xff00) | ((rgb & 0xff) << 16)
}

/// The three families of Theme/Final.xaml.
#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum Family {
    /// UiFont: Segoe UI Variable, Segoe UI, Malgun Gothic.
    Ui,
    /// DataFont: Cascadia Mono, Consolas, Malgun Gothic.
    Data,
    /// ReadoutFont: Bahnschrift, Arial Narrow, Segoe UI.
    Readout,
    /// IronTokens' IronDisplayFont (Segoe UI, Malgun Gothic): the bezel pages' label styles (the same faces as `Ui`).
    Display,
}

/// A family and a weight (400 normal, 500 medium, 600 semibold, 700 bold).
#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct Face(pub Family, pub u16);

pub const UI: Face = Face(Family::Ui, 400);
pub const UI_SEMI: Face = Face(Family::Ui, 600);
pub const UI_BOLD: Face = Face(Family::Ui, 700);
pub const MONO: Face = Face(Family::Data, 400);
pub const MONO_BOLD: Face = Face(Family::Data, 700);
pub const DISPLAY: Face = Face(Family::Readout, 700);
pub const UNIT: Face = Face(Family::Readout, 500);
/// Iron.Text.BezelLabel and the other SemiBold IronDisplayFont styles.
pub const LABEL: Face = Face(Family::Display, 600);

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Align {
    Left,
    Right,
    Center,
}

struct Font {
    handle: HFONT,
    /// The line as WPF measures it.
    ascent: i32,
    height: i32,
    /// GDI's own line, which an edit box writes in.
    gdi: (i32, i32),
}

/// Fonts per DPI, made on first use and kept (bounded) for the window's life.
pub struct FontCache {
    names: [Vec<u16>; 4],
    /// The families' semibold faces, where installed: GDI lists them as families of their own and would take the bold.
    semibold: [Option<Vec<u16>>; 4],
    fallback: Vec<u16>,
    /// The weights the fallback family is installed in.
    fallback_weights: Vec<i32>,
    fonts: RefCell<HashMap<(Face, u32, bool), Font>>,
}

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Whether a face name is installed: GDI substitutes a missing face silently, so the name it selected is compared.
fn installed(hdc: HDC, name: &str) -> bool {
    let face = wide(name);
    // SAFETY: a font made, selected, read and deleted here.
    unsafe {
        let f = CreateFontW(-12, 0, 0, 0, 400, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, 0, 0, face.as_ptr());
        if f.is_null() {
            return false;
        }
        let old = SelectObject(hdc, f as HGDIOBJ);
        let mut buf = [0u16; 64];
        let n = GetTextFaceW(hdc, buf.len() as i32, buf.as_mut_ptr());
        SelectObject(hdc, old);
        DeleteObject(f as HGDIOBJ);
        n > 0 && String::from_utf16_lossy(&buf[..(n as usize).saturating_sub(1)]).eq_ignore_ascii_case(name)
    }
}

/// The weights a family is installed in (GDI lists only real faces, not the ones it would make up).
fn weights(hdc: HDC, name: &str) -> Vec<i32> {
    unsafe extern "system" fn each(font: *const LOGFONTW, _: *const TEXTMETRICW, _: u32, list: LPARAM) -> i32 {
        // SAFETY: GDI passes a valid record, and `list` is the vector below, alive for the whole enumeration.
        unsafe { (*(list as *mut Vec<i32>)).push((*font).lfWeight) };
        1
    }
    let mut out: Vec<i32> = Vec::new();
    // SAFETY: a zeroed LOGFONTW with a name shorter than its field; the callback only runs during the call.
    unsafe {
        let mut f: LOGFONTW = std::mem::zeroed();
        f.lfCharSet = DEFAULT_CHARSET;
        for (dst, src) in f.lfFaceName.iter_mut().take(31).zip(name.encode_utf16()) {
            *dst = src;
        }
        EnumFontFamiliesExW(hdc, &f, Some(each), &mut out as *mut Vec<i32> as LPARAM, 0);
    }
    out.sort_unstable();
    out.dedup();
    out
}

fn nearest(weights: &[i32], want: i32) -> i32 {
    weights.iter().copied().min_by_key(|w| (w - want).abs()).unwrap_or(400)
}

fn first_installed(hdc: HDC, names: &[&str]) -> Vec<u16> {
    let pick = names.iter().find(|n| installed(hdc, n)).unwrap_or(&names[names.len() - 1]);
    wide(pick)
}

/// How much larger than drawn a line's outline is worked out.
const FINE: f32 = 16.0;

/// Draws a path with a pen `FINE` times its width, and deletes both. GDI+ draws a pen thinner than about 1.5 px as one
/// pixel; WPF spreads 1.4 px over the pixels it covers, so the line's outline is filled instead.
///
/// SAFETY: a valid graphics, pen and path, not used afterwards.
unsafe fn stroke(g: *mut gp::GpGraphics, pen: *mut gp::GpPen, path: *mut gp::GpPath, color: COLORREF) {
    unsafe {
        let (mut up, mut down, mut brush) = (std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut());
        gp::GdipCreateMatrix2(FINE, 0.0, 0.0, FINE, 0.0, 0.0, &mut up);
        gp::GdipCreateMatrix2(1.0 / FINE, 0.0, 0.0, 1.0 / FINE, 0.0, 0.0, &mut down);
        gp::GdipTransformPath(path, up);
        if gp::GdipWidenPath(path, pen, std::ptr::null_mut(), 1.0) == gp::Ok {
            gp::GdipTransformPath(path, down);
            gp::GdipSetPathFillMode(path, gp::FillModeWinding);
            gp::GdipCreateSolidFill(argb(color), &mut brush);
            gp::GdipFillPath(g, brush.cast(), path);
            gp::GdipDeleteBrush(brush.cast());
        }
        gp::GdipDeleteMatrix(up);
        gp::GdipDeleteMatrix(down);
        gp::GdipDeletePen(pen);
        gp::GdipDeletePath(path);
    }
}

impl FontCache {
    pub fn new() -> FontCache {
        // SAFETY: a screen DC used only to ask which faces exist, then released.
        let hdc = unsafe { GetDC(std::ptr::null_mut()) };
        let names = [
            // WPF does not resolve "Segoe UI Variable" (GDI lists it only by optical size), so IRON's UiFont falls back to
            // Segoe UI; the same face is used here.
            first_installed(hdc, &["Segoe UI", "Malgun Gothic"]),
            first_installed(hdc, &["Cascadia Mono", "Consolas", "Malgun Gothic"]),
            first_installed(hdc, &["Bahnschrift", "Arial Narrow", "Segoe UI"]),
            first_installed(hdc, &["Segoe UI", "Malgun Gothic"]),
        ];
        let semibold = names.each_ref().map(|n| {
            let name = String::from_utf16_lossy(&n[..n.len() - 1]) + " Semibold";
            installed(hdc, &name).then(|| wide(&name))
        });
        let fallback_weights = weights(hdc, "Malgun Gothic");
        // SAFETY: the DC from GetDC above.
        unsafe { ReleaseDC(std::ptr::null_mut(), hdc) };
        FontCache { names, semibold, fallback: wide("Malgun Gothic"), fallback_weights, fonts: RefCell::new(HashMap::new()) }
    }

    /// The data family's face name (NUL-terminated), for the window's edit boxes.
    pub fn data_face(&self) -> &[u16] {
        &self.names[1]
    }

    fn gdi_line(&self, hdc: HDC, face: Face, px10: u32) -> (i32, i32) {
        self.get(hdc, face, px10, false);
        self.fonts.borrow().get(&(face, px10, false)).map_or((0, 0), |f| f.gdi)
    }

    fn get(&self, hdc: HDC, face: Face, px10: u32, fallback: bool) -> (HFONT, i32, i32) {
        let mut fonts = self.fonts.borrow_mut();
        if fonts.len() > 160 {
            for (_, f) in fonts.drain() {
                // SAFETY: fonts are only selected for the length of one draw call, so none is selected now.
                unsafe { DeleteObject(f.handle as HGDIOBJ) };
            }
        }
        let f = fonts.entry((face, px10, fallback)).or_insert_with(|| {
            let name = match &self.semibold[face.0 as usize] {
                _ if fallback => &self.fallback,
                Some(n) if (500..=600).contains(&face.1) => n, // WPF takes the semibold for a medium too
                _ => &self.names[face.0 as usize],
            };
            let height = -((px10 as f64 / 10.0).round().max(1.0) as i32);
            // Malgun Gothic has no semibold: WPF takes the nearest weight that is installed, which is bold for 600 on a PC
            // with malgunbd.ttf and regular without it (GDI would make up a bold then)
            let weight = if fallback && face.1 < 700 { nearest(&self.fallback_weights, face.1 as i32) } else { face.1 as i32 };
            // SAFETY: a NUL-terminated face name; the font is deleted in Drop or when the cache is cleared.
            unsafe {
                let handle = CreateFontW(height, 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, name.as_ptr());
                let old = SelectObject(hdc, handle as HGDIOBJ);
                let mut tm: TEXTMETRICW = std::mem::zeroed();
                GetTextMetricsW(hdc, &mut tm);
                // a font that asks for its typographic metrics (Cascadia) gets them in WPF, never in GDI
                let mut o: OUTLINETEXTMETRICW = std::mem::zeroed();
                let size = size_of::<OUTLINETEXTMETRICW>() as u32;
                let typographic = GetOutlineTextMetricsW(hdc, size, &mut o) != 0 && o.otmfsSelection & 0x80 != 0;
                SelectObject(hdc, old);
                let gdi = (tm.tmAscent, tm.tmHeight);
                // the line gap goes half above and half below (Bahnschrift has one)
                let gap = o.otmLineGap as i32;
                let (ascent, height) = if typographic { (o.otmAscent + (gap + 1) / 2, o.otmAscent + o.otmDescent.abs() + gap) } else { gdi };
                Font { handle, ascent, height, gdi }
            }
        });
        (f.handle, f.ascent, f.height)
    }
}

impl Default for FontCache {
    fn default() -> Self {
        FontCache::new()
    }
}

impl Drop for FontCache {
    fn drop(&mut self) {
        for (_, f) in self.fonts.get_mut().drain() {
            // SAFETY: as in get(): no font is selected between draw calls.
            unsafe { DeleteObject(f.handle as HGDIOBJ) };
        }
    }
}

fn gdiplus() -> bool {
    static STARTED: OnceLock<bool> = OnceLock::new();
    *STARTED.get_or_init(|| {
        let input = gp::GdiplusStartupInput { GdiplusVersion: 1, ..Default::default() };
        let mut token = 0usize;
        // SAFETY: plain startup with default input; GDI+ stays loaded for the process's life.
        unsafe { gp::GdiplusStartup(&mut token, &input, std::ptr::null_mut()) == gp::Ok }
    })
}

/// One parsed path figure list (WPF path markup: M L H V C S Z, absolute, "F0" for even-odd).
pub struct Geometry {
    pub even_odd: bool,
    /// Figures: a start point, then segments (a line to a point, or a cubic Bézier with two controls).
    pub figures: Vec<(bool, Vec<Seg>)>,
}

#[derive(Clone, Copy, Debug)]
pub enum Seg {
    Move(f32, f32),
    Line(f32, f32),
    Cubic(f32, f32, f32, f32, f32, f32),
}

impl Geometry {
    pub fn parse(s: &str) -> Geometry {
        let mut even_odd = true; // WPF's default fill rule for path markup is EvenOdd unless F1
        let mut tokens: Vec<String> = Vec::new();
        let mut cur = String::new();
        for ch in s.chars() {
            if ch.is_ascii_alphabetic() {
                if !cur.is_empty() {
                    tokens.push(std::mem::take(&mut cur));
                }
                tokens.push(ch.to_string());
            } else if ch == ',' || ch.is_whitespace() {
                if !cur.is_empty() {
                    tokens.push(std::mem::take(&mut cur));
                }
            } else if ch == '-' && !cur.is_empty() && !cur.ends_with('e') {
                tokens.push(std::mem::take(&mut cur));
                cur.push(ch);
            } else {
                cur.push(ch);
            }
        }
        if !cur.is_empty() {
            tokens.push(cur);
        }
        let mut figures: Vec<(bool, Vec<Seg>)> = Vec::new();
        let (mut x, mut y) = (0f32, 0f32);
        let mut last_ctrl: Option<(f32, f32)> = None;
        let mut cmd = 'M';
        let mut i = 0;
        let num = |i: &mut usize| -> f32 {
            let v = tokens.get(*i).and_then(|t| t.parse::<f32>().ok()).unwrap_or(0.0);
            *i += 1;
            v
        };
        while i < tokens.len() {
            let t = &tokens[i];
            if t.len() == 1 && t.chars().next().is_some_and(|c| c.is_ascii_alphabetic()) {
                cmd = t.chars().next().unwrap_or('M');
                i += 1;
                if cmd == 'F' {
                    even_odd = num(&mut i) == 0.0;
                    continue;
                }
                if cmd == 'Z' || cmd == 'z' {
                    if let Some(f) = figures.last_mut() {
                        f.0 = true;
                    }
                    continue;
                }
            }
            match cmd {
                'M' => {
                    x = num(&mut i);
                    y = num(&mut i);
                    figures.push((false, vec![Seg::Move(x, y)]));
                    cmd = 'L';
                    last_ctrl = None;
                }
                'L' => {
                    x = num(&mut i);
                    y = num(&mut i);
                    push(&mut figures, Seg::Line(x, y), x, y);
                    last_ctrl = None;
                }
                'H' => {
                    x = num(&mut i);
                    push(&mut figures, Seg::Line(x, y), x, y);
                    last_ctrl = None;
                }
                'V' => {
                    y = num(&mut i);
                    push(&mut figures, Seg::Line(x, y), x, y);
                    last_ctrl = None;
                }
                'C' => {
                    let (a, b, c, d, e, f) = (num(&mut i), num(&mut i), num(&mut i), num(&mut i), num(&mut i), num(&mut i));
                    push(&mut figures, Seg::Cubic(a, b, c, d, e, f), x, y);
                    last_ctrl = Some((c, d));
                    x = e;
                    y = f;
                }
                'S' => {
                    let (c, d, e, f) = (num(&mut i), num(&mut i), num(&mut i), num(&mut i));
                    let (a, b) = last_ctrl.map_or((x, y), |(px, py)| (2.0 * x - px, 2.0 * y - py));
                    push(&mut figures, Seg::Cubic(a, b, c, d, e, f), x, y);
                    last_ctrl = Some((c, d));
                    x = e;
                    y = f;
                }
                _ => i += 1,
            }
        }
        Geometry { even_odd, figures }
    }

    /// The bounds of every point (controls included, as WPF's Stretch uses the geometry's bounds).
    pub fn bounds(&self) -> (f32, f32, f32, f32) {
        let (mut l, mut t, mut r, mut b) = (f32::MAX, f32::MAX, f32::MIN, f32::MIN);
        let mut add = |x: f32, y: f32| {
            l = l.min(x);
            t = t.min(y);
            r = r.max(x);
            b = b.max(y);
        };
        for (_, segs) in &self.figures {
            for s in segs {
                match *s {
                    Seg::Move(x, y) | Seg::Line(x, y) => add(x, y),
                    Seg::Cubic(_, _, _, _, x, y) => add(x, y),
                }
            }
        }
        (l, t, r, b)
    }
}

fn push(figures: &mut Vec<(bool, Vec<Seg>)>, s: Seg, x: f32, y: f32) {
    if figures.is_empty() {
        figures.push((false, vec![Seg::Move(x, y)]));
    }
    if let Some(f) = figures.last_mut() {
        f.1.push(s);
    }
}

fn argb(c: COLORREF) -> u32 {
    0xff00_0000 | ((c & 0xff) << 16) | (c & 0xff00) | ((c >> 16) & 0xff)
}

/// Draws in DIP on one DC.
pub struct Ink<'a> {
    pub hdc: HDC,
    pub s: f64,
    fonts: &'a FontCache,
    graphics: *mut gp::GpGraphics,
    /// Click targets in device pixels, in drawing order.
    pub targets: Vec<crate::ui::Target>,
    /// Tooltip areas, likewise.
    pub tips: Vec<crate::ui::TipArea>,
    /// The mouse pointer in device pixels, while it is over the window.
    pub pointer: Option<(i32, i32)>,
    /// Every text drawn and where, when a screen reader asked for them (acc.rs).
    pub words: RefCell<Option<Vec<crate::acc::Word>>>,
}

impl<'a> Ink<'a> {
    pub fn new(hdc: HDC, dpi: u32, fonts: &'a FontCache) -> Self {
        // SAFETY: the DC is valid for the ink's life.
        unsafe { SetBkMode(hdc, TRANSPARENT as i32) };
        Ink { hdc, s: dpi as f64 / 96.0, fonts, graphics: std::ptr::null_mut(), targets: Vec::new(), tips: Vec::new(), pointer: None, words: RefCell::new(None) }
    }

    fn g(&mut self) -> *mut gp::GpGraphics {
        if self.graphics.is_null() && gdiplus() {
            // SAFETY: a GDI+ graphics on the same DC, deleted in Drop.
            unsafe {
                if gp::GdipCreateFromHDC(self.hdc, &mut self.graphics) == gp::Ok {
                    gp::GdipSetSmoothingMode(self.graphics, gp::SmoothingModeAntiAlias);
                    gp::GdipSetPixelOffsetMode(self.graphics, gp::PixelOffsetModeHalf);
                } else {
                    self.graphics = std::ptr::null_mut();
                }
            }
        }
        self.graphics
    }

    /// Registers a click target (DIP rectangle).
    pub fn hit(&mut self, x: f64, y: f64, w: f64, h: f64, hit: crate::ui::Hit) {
        let r = self.rect(x, y, w, h);
        self.targets.push(((r.left, r.top, r.right, r.bottom), hit));
    }

    /// Registers a tooltip (DIP rectangle).
    pub fn tip(&mut self, x: f64, y: f64, w: f64, h: f64, tip: crate::ui::Tip) {
        let r = self.rect(x, y, w, h);
        self.tips.push(((r.left, r.top, r.right, r.bottom), tip));
    }

    /// The pointer is in this DIP rectangle (WPF's IsMouseOver).
    pub fn over(&self, x: f64, y: f64, w: f64, h: f64) -> bool {
        let r = self.rect(x, y, w, h);
        self.pointer.is_some_and(|(px, py)| px >= r.left && px < r.right && py >= r.top && py < r.bottom)
    }

    pub fn px(&self, dip: f64) -> i32 {
        (dip * self.s).round() as i32
    }

    pub fn dip(&self, px: i32) -> f64 {
        px as f64 / self.s
    }

    /// A rectangle in device pixels from DIP.
    pub fn rect(&self, x: f64, y: f64, w: f64, h: f64) -> RECT {
        let l = self.px(x);
        let t = self.px(y);
        let mut r = self.px(x + w);
        let mut b = self.px(y + h);
        if w > 0.0 && r == l {
            r = l + 1;
        }
        if h > 0.0 && b == t {
            b = t + 1;
        }
        RECT { left: l, top: t, right: r, bottom: b }
    }

    pub fn fill(&self, color: COLORREF, x: f64, y: f64, w: f64, h: f64) {
        if w <= 0.0 || h <= 0.0 {
            return;
        }
        self.fill_px(color, self.rect(x, y, w, h));
    }

    pub fn fill_px(&self, color: COLORREF, r: RECT) {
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

    /// A 1-DIP outline inside the rectangle.
    pub fn frame(&self, color: COLORREF, x: f64, y: f64, w: f64, h: f64, t: f64) {
        self.fill(color, x, y, w, t);
        self.fill(color, x, y + h - t, w, t);
        self.fill(color, x, y, t, h);
        self.fill(color, x + w - t, y, t, h);
    }

    fn font(&self, face: Face, size: f64, fallback: bool) -> (HFONT, i32, i32) {
        self.fonts.get(self.hdc, face, (size * self.s * 10.0).round() as u32, fallback)
    }

    /// Splits text into runs the primary font has glyphs for and runs it lacks (drawn with the fallback).
    fn runs(&self, face: Face, size: f64, text: &[u16]) -> Vec<(bool, std::ops::Range<usize>)> {
        let (primary, _, _) = self.font(face, size, false);
        let mut glyphs = vec![0u16; text.len()];
        // SAFETY: the font is valid; buffers are as long as the text.
        unsafe {
            let old = SelectObject(self.hdc, primary as HGDIOBJ);
            GetGlyphIndicesW(self.hdc, text.as_ptr(), text.len() as i32, glyphs.as_mut_ptr(), GGI_MARK_NONEXISTING_GLYPHS);
            SelectObject(self.hdc, old);
        }
        let mut out: Vec<(bool, std::ops::Range<usize>)> = Vec::new();
        for (i, g) in glyphs.iter().enumerate() {
            // surrogates follow the run they sit in; a space is the primary font's, also between Hangul, as in WPF
            let missing = *g == 0xffff && !(0xd800..0xe000).contains(&text[i]);
            match out.last_mut() {
                Some((m, r)) if *m == missing => r.end = i + 1,
                _ => out.push((missing, i..i + 1)),
            }
        }
        out
    }

    fn run_width(&self, face: Face, size: f64, text: &[u16], runs: &[(bool, std::ops::Range<usize>)]) -> i32 {
        let mut total = 0;
        for (fb, r) in runs {
            let (f, _, _) = self.font(face, size, *fb);
            let mut sz = SIZE { cx: 0, cy: 0 };
            // SAFETY: the font is valid; the slice is inside the text.
            unsafe {
                let old = SelectObject(self.hdc, f as HGDIOBJ);
                GetTextExtentPoint32W(self.hdc, text[r.clone()].as_ptr(), r.len() as i32, &mut sz);
                SelectObject(self.hdc, old);
            }
            total += sz.cx;
        }
        total
    }

    /// Width in DIP of the text in this face and size.
    pub fn measure(&self, text: &str, face: Face, size: f64) -> f64 {
        let w: Vec<u16> = text.encode_utf16().collect();
        if w.is_empty() {
            return 0.0;
        }
        let runs = self.runs(face, size, &w);
        self.run_width(face, size, &w, &runs) as f64 / self.s
    }

    /// An edit box that writes on the baseline of `text`: how far above the line's top it starts and its height, in DIP.
    pub fn edit_line(&self, face: Face, size: f64) -> (f64, f64) {
        let ascent = self.font(face, size, false).1;
        let (a, h) = self.fonts.gdi_line(self.hdc, face, (size * self.s * 10.0).round() as u32);
        ((a - ascent) as f64 / self.s, h as f64 / self.s)
    }

    /// Line height in DIP (the font's ascent plus descent).
    pub fn line_height(&self, face: Face, size: f64) -> f64 {
        self.font(face, size, false).2 as f64 / self.s
    }

    /// For a screen reader: the whole text, also where it is drawn shortened.
    fn word(&self, text: &str, left: f64, width: f64, top: i32, height: i32) {
        if let Some(list) = self.words.borrow_mut().as_mut() {
            let text = text.trim();
            if !text.is_empty() {
                list.push(((self.px(left), top, self.px(left + width), top + height), text.to_string()));
            }
        }
    }

    fn draw_runs(&self, face: Face, size: f64, color: COLORREF, text: &[u16], runs: &[(bool, std::ops::Range<usize>)], x: i32, baseline: i32) {
        let mut x = x;
        // SAFETY: fonts are valid; slices are inside the text.
        unsafe {
            SetTextColor(self.hdc, color);
            let align = SetTextAlign(self.hdc, TA_BASELINE | TA_LEFT);
            for (fb, r) in runs {
                let (f, _, _) = self.font(face, size, *fb);
                let old = SelectObject(self.hdc, f as HGDIOBJ);
                let slice = &text[r.clone()];
                ExtTextOutW(self.hdc, x, baseline, 0, std::ptr::null(), slice.as_ptr(), slice.len() as u32, std::ptr::null());
                let mut sz = SIZE { cx: 0, cy: 0 };
                GetTextExtentPoint32W(self.hdc, slice.as_ptr(), slice.len() as i32, &mut sz);
                SelectObject(self.hdc, old);
                x += sz.cx;
            }
            SetTextAlign(self.hdc, align);
        }
    }

    /// InstrumentFace.Text: one line centred on `middle`, shrunk (not below 11 DIP) and then trimmed with an ellipsis to
    /// fit `max`; anchored at `x` by `align`. Returns the width drawn, in DIP.
    #[allow(clippy::too_many_arguments)]
    pub fn text(&self, text: &str, face: Face, size: f64, color: COLORREF, x: f64, middle: f64, max: f64, align: Align) -> f64 {
        if max < 6.0 || text.is_empty() {
            return 0.0;
        }
        let mut w: Vec<u16> = text.encode_utf16().collect();
        let mut size = size;
        let mut runs = self.runs(face, size, &w);
        let mut width = self.run_width(face, size, &w, &runs) as f64 / self.s;
        if width > max {
            let smaller = (size.min(11.0)).max((size * max / width * 9.9).floor() / 10.0);
            size = smaller;
            runs = self.runs(face, size, &w);
            width = self.run_width(face, size, &w, &runs) as f64 / self.s;
            if width > max {
                // trim characters until the text and an ellipsis fit
                let ell: Vec<u16> = "…".encode_utf16().collect();
                while !w.is_empty() {
                    w.pop();
                    while w.last().is_some_and(|c| (0xd800..0xdc00).contains(c)) {
                        w.pop();
                    }
                    let mut t = w.clone();
                    t.extend_from_slice(&ell);
                    let r = self.runs(face, size, &t);
                    let tw = self.run_width(face, size, &t, &r) as f64 / self.s;
                    if tw <= max {
                        w = t;
                        runs = r;
                        width = tw;
                        break;
                    }
                }
                if w.is_empty() {
                    return 0.0;
                }
            }
        }
        let (_, ascent, height) = self.font(face, size, false);
        let left = match align {
            Align::Left => x,
            Align::Right => x - width,
            Align::Center => x - width / 2.0,
        };
        let top = self.px(middle - height as f64 / self.s / 2.0);
        self.word(text, left, width, top, height);
        self.draw_runs(face, size, color, &w, &runs, self.px(left), top + ascent);
        width
    }

    /// Lines of `text` that fit `width`, broken as WPF breaks them: after spaces and between Hangul syllables
    /// (linebreak.rs); a piece wider than the line is broken by characters.
    pub fn wrap(&self, text: &str, face: Face, size: f64, width: f64) -> Vec<String> {
        let mut lines = Vec::new();
        for para in text.split('\n') {
            let mut line = String::new();
            for piece in crate::linebreak::pieces(para) {
                let candidate = format!("{line}{piece}");
                if line.is_empty() || self.measure(candidate.trim_end(), face, size) <= width {
                    line = candidate;
                } else {
                    lines.push(line.trim_end().to_string());
                    line = piece.trim_start().to_string();
                }
                // a piece alone too wide: by characters
                while self.measure(line.trim_end(), face, size) > width && line.trim_end().chars().count() > 1 {
                    let mut part = String::new();
                    let mut rest = String::new();
                    for c in line.chars() {
                        if rest.is_empty() {
                            part.push(c);
                            if self.measure(&part, face, size) > width && part.chars().count() > 1 {
                                part.pop();
                                rest.push(c);
                            }
                        } else {
                            rest.push(c);
                        }
                    }
                    if rest.is_empty() {
                        break;
                    }
                    lines.push(part);
                    line = rest;
                }
            }
            lines.push(line.trim_end().to_string());
        }
        lines
    }

    /// Wrapped text from `top` (lines `pitch` DIP apart, or the font's line height); returns the height used.
    #[allow(clippy::too_many_arguments)]
    pub fn para(&self, text: &str, face: Face, size: f64, color: COLORREF, x: f64, top: f64, width: f64, pitch: Option<f64>) -> f64 {
        if width <= 0.0 || text.is_empty() {
            return 0.0;
        }
        let pitch = pitch.unwrap_or_else(|| self.line_height(face, size));
        let lines = self.wrap(text, face, size, width);
        for (i, l) in lines.iter().enumerate() {
            self.text(l, face, size, color, x, top + pitch * (i as f64 + 0.5), width + 1.0, Align::Left);
        }
        pitch * lines.len() as f64
    }

    /// The height `para` would use.
    pub fn para_height(&self, text: &str, face: Face, size: f64, width: f64, pitch: Option<f64>) -> f64 {
        if width <= 0.0 || text.is_empty() {
            return 0.0;
        }
        pitch.unwrap_or_else(|| self.line_height(face, size)) * self.wrap(text, face, size, width).len() as f64
    }

    /// InstrumentFace.Value: a readout number with a smaller unit on the same baseline; fitted together into `max`.
    #[allow(clippy::too_many_arguments)]
    pub fn value(&self, number: &str, unit: &str, size: f64, color: COLORREF, x: f64, middle: f64, max: f64, right: bool, unit_ratio: f64) -> f64 {
        let align = if right { Align::Right } else { Align::Left };
        if number == "N/A" || number == "—" {
            return self.text(number, DISPLAY, size, color, x, middle, max, align);
        }
        let mut size = size;
        let mut nw = self.measure(number, DISPLAY, size);
        let mut uw = self.measure(unit, UNIT, size * unit_ratio);
        let mut gap = size * unit_ratio * 0.13;
        let width = nw + gap + uw;
        let ratio = (max / width).min(1.0);
        if ratio < 1.0 {
            let fit = (size * ratio * 9.95).floor() / 10.0;
            if fit < 11.0 || fit * unit_ratio < 8.0 {
                return self.text(&format!("{number}{unit}"), DISPLAY, size, color, x, middle, max, align);
            }
            size = fit;
            nw = self.measure(number, DISPLAY, size);
            uw = self.measure(unit, UNIT, size * unit_ratio);
            gap = size * unit_ratio * 0.13;
        }
        let width = nw + gap + uw;
        let left = if right { x - width } else { x };
        let (_, ascent, height) = self.font(DISPLAY, size, false);
        let top = self.px(middle - height as f64 / self.s / 2.0);
        let baseline = top + ascent;
        self.word(&format!("{number} {unit}"), left, width, top, height);
        let n: Vec<u16> = number.encode_utf16().collect();
        let nr = self.runs(DISPLAY, size, &n);
        self.draw_runs(DISPLAY, size, color, &n, &nr, self.px(left), baseline);
        let u: Vec<u16> = unit.encode_utf16().collect();
        if !u.is_empty() {
            let ur = self.runs(UNIT, size * unit_ratio, &u);
            self.draw_runs(UNIT, size * unit_ratio, color, &u, &ur, self.px(left + nw + gap), baseline);
        }
        width
    }

    /// InstrumentFace.Bar: `count` segments with `gap` between them, each filled by its share of `ratio`.
    #[allow(clippy::too_many_arguments)]
    pub fn bar(&self, x: f64, y: f64, width: f64, height: f64, ratio: f64, count: usize, gap: f64, fill: COLORREF, track: COLORREF) {
        if width <= 0.0 || height <= 0.0 {
            return;
        }
        let (count, gap) = if width < count as f64 * (gap + 1.0) { (1, 0.0) } else { (count.max(1), gap) };
        let stride = (width + gap) / count as f64;
        let top = self.px(y);
        let mut bottom = self.px(y + height);
        if bottom == top {
            bottom = top + 1;
        }
        for i in 0..count {
            let left = self.px(x + i as f64 * stride);
            let right = self.px(x + (i + 1) as f64 * stride - gap).max(left + 1);
            let fraction = (ratio * count as f64 - i as f64).clamp(0.0, 1.0);
            self.fill_px(if fraction == 1.0 { fill } else { track }, RECT { left, top, right, bottom });
            if fraction > 0.0 && fraction < 1.0 {
                let w = ((right - left) as f64 * fraction).round() as i32;
                self.fill_px(fill, RECT { left, top, right: left + w, bottom });
            }
        }
    }

    fn path(&self, geo: &Geometry, x: f64, y: f64, scale: f64) -> *mut gp::GpPath {
        let mut path = std::ptr::null_mut();
        let fm = if geo.even_odd { gp::FillModeAlternate } else { gp::FillModeWinding };
        // SAFETY: a GDI+ path filled here and deleted by the caller.
        unsafe {
            if gp::GdipCreatePath(fm, &mut path) != gp::Ok {
                return std::ptr::null_mut();
            }
            let k = (scale * self.s) as f32;
            let ox = (x * self.s) as f32;
            let oy = (y * self.s) as f32;
            let p = |a: f32, b: f32| (ox + a * k, oy + b * k);
            for (closed, segs) in &geo.figures {
                gp::GdipStartPathFigure(path);
                let mut cur = (0f32, 0f32);
                for s in segs {
                    match *s {
                        Seg::Move(a, b) => cur = p(a, b),
                        Seg::Line(a, b) => {
                            let n = p(a, b);
                            gp::GdipAddPathLine(path, cur.0, cur.1, n.0, n.1);
                            cur = n;
                        }
                        Seg::Cubic(a, b, c, d, e, f) => {
                            let (c1, c2, n) = (p(a, b), p(c, d), p(e, f));
                            gp::GdipAddPathBezier(path, cur.0, cur.1, c1.0, c1.1, c2.0, c2.1, n.0, n.1);
                            cur = n;
                        }
                    }
                }
                if *closed {
                    gp::GdipClosePathFigure(path);
                }
            }
        }
        path
    }

    /// Fills a geometry placed at (x, y) and scaled by `scale` (geometry units to DIP).
    pub fn fill_geometry(&mut self, geo: &Geometry, x: f64, y: f64, scale: f64, color: COLORREF) {
        let g = self.g();
        if g.is_null() {
            return;
        }
        let path = self.path(geo, x, y, scale);
        if path.is_null() {
            return;
        }
        // SAFETY: GDI+ objects made and deleted here.
        unsafe {
            let mut brush = std::ptr::null_mut();
            gp::GdipCreateSolidFill(argb(color), &mut brush);
            gp::GdipFillPath(g, brush as *mut gp::GpBrush, path);
            gp::GdipDeleteBrush(brush as *mut gp::GpBrush);
            gp::GdipDeletePath(path);
        }
    }

    /// Strokes a geometry (icons) with a pen `thickness` DIP wide.
    pub fn stroke_geometry(&mut self, geo: &Geometry, x: f64, y: f64, scale: f64, color: COLORREF, thickness: f64) {
        let g = self.g();
        if g.is_null() {
            return;
        }
        let path = self.path(geo, x, y, scale);
        if path.is_null() {
            return;
        }
        // SAFETY: GDI+ objects made and deleted here.
        unsafe {
            let mut pen = std::ptr::null_mut();
            gp::GdipCreatePen1(argb(color), (thickness * self.s) as f32 * FINE, gp::UnitPixel, &mut pen);
            stroke(g, pen, path, color);
        }
    }

    /// A polyline in DIP points (chart lines); `dash` draws it dashed.
    pub fn polyline(&mut self, points: &[(f64, f64)], color: COLORREF, thickness: f64, dash: bool) {
        self.lines(points, color, thickness, if dash { Some(&[]) } else { None });
    }

    /// A polyline with WPF's DashStyle pattern (dash and gap lengths in pen widths).
    pub fn dashed(&mut self, points: &[(f64, f64)], color: COLORREF, thickness: f64, pattern: &[f32]) {
        self.lines(points, color, thickness, Some(pattern));
    }

    /// `dash`: None solid, Some(&[]) GDI+'s dash, else the pattern.
    fn lines(&mut self, points: &[(f64, f64)], color: COLORREF, thickness: f64, dash: Option<&[f32]>) {
        if points.len() < 2 {
            return;
        }
        let g = self.g();
        if g.is_null() {
            return;
        }
        let pts: Vec<gp::PointF> = points.iter().map(|(x, y)| gp::PointF { X: (x * self.s) as f32, Y: (y * self.s) as f32 }).collect();
        // SAFETY: GDI+ objects made and deleted here; the point buffer outlives the call.
        unsafe {
            let mut pen = std::ptr::null_mut();
            gp::GdipCreatePen1(argb(color), (thickness * self.s) as f32 * FINE, gp::UnitPixel, &mut pen);
            gp::GdipSetPenLineJoin(pen, gp::LineJoinRound);
            match dash {
                Some([]) => {
                    gp::GdipSetPenDashStyle(pen, gp::DashStyleDash);
                }
                Some(p) => {
                    gp::GdipSetPenDashArray(pen, p.as_ptr(), p.len() as i32);
                }
                None => {}
            }
            let mut path = std::ptr::null_mut();
            gp::GdipCreatePath(gp::FillModeWinding, &mut path);
            gp::GdipAddPathLine2(path, pts.as_ptr(), pts.len() as i32);
            stroke(g, pen, path, color);
        }
    }

    /// A filled polygon in DIP points (chart areas).
    pub fn polygon(&mut self, points: &[(f64, f64)], color: COLORREF, alpha: u8) {
        if points.len() < 3 {
            return;
        }
        let g = self.g();
        if g.is_null() {
            return;
        }
        let pts: Vec<gp::PointF> = points.iter().map(|(x, y)| gp::PointF { X: (x * self.s) as f32, Y: (y * self.s) as f32 }).collect();
        // SAFETY: as in polyline().
        unsafe {
            let mut brush = std::ptr::null_mut();
            gp::GdipCreateSolidFill((argb(color) & 0x00ff_ffff) | ((alpha as u32) << 24), &mut brush);
            gp::GdipFillPolygon(g, brush as *mut gp::GpBrush, pts.as_ptr(), pts.len() as i32, gp::FillModeAlternate);
            gp::GdipDeleteBrush(brush as *mut gp::GpBrush);
        }
    }

    /// A filled ellipse in DIP (status dots).
    pub fn ellipse(&mut self, x: f64, y: f64, w: f64, h: f64, color: COLORREF) {
        let g = self.g();
        if g.is_null() {
            return;
        }
        // SAFETY: as in fill_geometry().
        unsafe {
            let mut brush = std::ptr::null_mut();
            gp::GdipCreateSolidFill(argb(color), &mut brush);
            gp::GdipFillEllipse(g, brush as *mut gp::GpBrush, (x * self.s) as f32, (y * self.s) as f32, (w * self.s) as f32, (h * self.s) as f32);
            gp::GdipDeleteBrush(brush as *mut gp::GpBrush);
        }
    }

    /// A filled rectangle with rounded corners (radius in DIP), antialiased.
    pub fn round_rect(&mut self, x: f64, y: f64, w: f64, h: f64, r: f64, color: COLORREF) {
        let k = 0.5523;
        let (l, t, rr, b) = (x, y, x + w, y + h);
        let geo = Geometry {
            even_odd: false,
            figures: vec![(
                true,
                vec![
                    Seg::Move((l + r) as f32, t as f32),
                    Seg::Line((rr - r) as f32, t as f32),
                    Seg::Cubic((rr - r + r * k) as f32, t as f32, rr as f32, (t + r - r * k) as f32, rr as f32, (t + r) as f32),
                    Seg::Line(rr as f32, (b - r) as f32),
                    Seg::Cubic(rr as f32, (b - r + r * k) as f32, (rr - r + r * k) as f32, b as f32, (rr - r) as f32, b as f32),
                    Seg::Line((l + r) as f32, b as f32),
                    Seg::Cubic((l + r - r * k) as f32, b as f32, l as f32, (b - r + r * k) as f32, l as f32, (b - r) as f32),
                    Seg::Line(l as f32, (t + r) as f32),
                    Seg::Cubic(l as f32, (t + r - r * k) as f32, (l + r - r * k) as f32, t as f32, (l + r) as f32, t as f32),
                ],
            )],
        };
        self.fill_geometry(&geo, 0.0, 0.0, 1.0, color);
    }

    /// A straight line in DIP.
    pub fn line(&mut self, x1: f64, y1: f64, x2: f64, y2: f64, color: COLORREF, thickness: f64) {
        self.polyline(&[(x1, y1), (x2, y2)], color, thickness, false);
    }
}

impl Drop for Ink<'_> {
    fn drop(&mut self) {
        if !self.graphics.is_null() {
            // SAFETY: the graphics made in g().
            unsafe { gp::GdipDeleteGraphics(self.graphics) };
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn colors_are_bgr() {
        assert_eq!(hex(0x232923), 0x232923);
        assert_eq!(hex(0xef803c), 0x3c80ef);
        assert_eq!(argb(hex(0xef803c)), 0xffef803c);
    }

    #[test]
    fn wordmark_parses_to_four_letters() {
        let g = Geometry::parse(crate::shell::WORDMARK);
        assert!(g.even_odd);
        // I, R (outer + counter), O (outer + counter), N
        assert_eq!(g.figures.len(), 6);
        let (l, t, r, b) = g.bounds();
        assert_eq!((l, t, r, b), (0.0, 0.0, 159.0, 36.0));
    }

    #[test]
    fn icon_paths_keep_separate_strokes() {
        let g = Geometry::parse("M0,3 H4 M7,3 H16");
        assert_eq!(g.figures.len(), 2);
        assert!(matches!(g.figures[1].1[1], Seg::Line(x, y) if x == 16.0 && y == 3.0));
    }
}


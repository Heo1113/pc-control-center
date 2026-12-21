//! Every screen of the window and the tray popup, drawn with GDI. What is shown follows the WPF IRON's views
//! (Overview, Processes, Trends, Power, Devices, Settings, Tray) and their layout.

use crate::alerts::{Status, StatusKind};
use crate::model::{History, Snapshot};
use crate::paint::Fonts;
use crate::procview;
use crate::settings::Settings;
use crate::ui::{Tab, Target, Ui};
use windows_sys::Win32::Foundation::RECT;
use windows_sys::Win32::Graphics::Gdi::HDC;

pub struct View<'a> {
    pub snap: &'a Snapshot,
    pub hist: &'a History,
    pub ui: &'a Ui,
    pub settings: &'a Settings,
    pub status: Status,
    pub gpu_hot: Vec<bool>,
    pub pin_alert: bool,
    pub pin_over: usize,
    /// "1초 갱신" and the like, or "스크린샷".
    pub refresh: String,
    pub settings_path: String,
    pub notes: &'a [String],
    /// Why each typed number (numeric::FIELDS order) is not applied; None when it is.
    pub field_errors: [Option<String>; 4],
    /// The number box with the keyboard focus.
    pub focused_field: Option<usize>,
    /// A screenshot has no edit boxes: the page draws their text itself.
    pub draw_field_text: bool,
    /// The FLUX PRO output can be switched on (real data with PawnIO); otherwise its switch does nothing.
    pub flux_available: bool,
}

/// What the window needs back from a paint.
#[derive(Default)]
pub struct Frame {
    pub targets: Vec<Target>,
    /// Where the search box goes (processes tab only).
    pub search: Option<RECT>,
    /// The table's PIDs in order, and how many rows fit.
    pub table_pids: Vec<u32>,
    pub visible_rows: usize,
    /// The row shown as selected (IRON selects the first row when the selection is gone).
    pub selected: Option<u32>,
    /// Where the settings' number boxes go (numeric::FIELDS order); None hides one.
    pub fields: [Option<RECT>; 4],
    /// The settings page's height and the view's, in DIP (for the wheel).
    pub page: (f64, f64),
}




pub fn draw(hdc: HDC, width: i32, height: i32, fonts: &Fonts, v: &View) -> Frame {
    let mut frame = Frame::default();
    let mut ink = crate::ink::Ink::new(hdc, fonts.dpi, &fonts.cache);
    ink.fill_px(crate::shell::BG, RECT { left: 0, top: 0, right: width, bottom: height });
    let (w, h) = (ink.dip(width), ink.dip(height));
    let chrome = crate::shell::Chrome::new(w, h, v.settings.show_external_devices);
    let alert = v.status.kind == StatusKind::Alert;
    let (bx, by, bw, bh) = chrome.body();
    let k = ink.s;
    let px = move |x: f64, y: f64, w: f64, h: f64| {
        let p = |d: f64| (d * k).round() as i32;
        RECT { left: p(x), top: p(y), right: p(x + w), bottom: p(y + h) }
    };
    let hosts = crate::instruments::hosts(v.snap);
    match v.ui.tab {
        Tab::Overview | Tab::Processes => {
            let table = crate::pane::table(v.snap, v.ui, v.settings.show_software_adapter);
            let filter = v.ui.filter.and_then(|l| procview::slots(&v.snap.procs).into_iter().find(|s| s.luid == l)).map(|s| s.name);
            let readings: Vec<_> = (0..v.snap.gpus.len())
                .map(|i| crate::instruments::Reading::of(v.snap, i, v.gpu_hot.get(i).copied().unwrap_or(false), table.selected, filter.as_deref()))
                .collect();
            let layout = crate::instruments::Layout::fit(w, h, readings.len(), v.ui.tab == Tab::Processes);
            let used = crate::instruments::deck(&mut ink, bx, by, bw, &layout, &readings, &hosts, true);
            let top = by + used + chrome.gap;
            let input = crate::pane::Input { snap: v.snap, hist: v.hist, ui: v.ui, show_software: v.settings.show_software_adapter, window_w: w, window_h: h };
            let out = crate::pane::draw(&mut ink, bx, top, bw, (by + bh - top).max(0.0), &input, &table);
            frame.search = out.search.map(|(x, y, w, h)| px(x, y, w, h));
            frame.table_pids = out.pids;
            frame.visible_rows = out.visible_rows;
            frame.selected = out.selected;
        }
        Tab::Trends => {
            let layout = crate::instruments::Layout::fit(w, h, v.snap.gpus.len(), false);
            let y = by + bh - layout.host;
            crate::instruments::deck(&mut ink, bx, y, bw, &layout, &[], &hosts, false);
            crate::timeline::draw(&mut ink, bx, by, bw, (bh - layout.host - 9.0).max(0.0), v.snap, v.hist, v.ui);
        }
        Tab::Settings | Tab::Power | Tab::Devices => {
            let out = match v.ui.tab {
                Tab::Power => crate::pages::power(&mut ink, bx, by, bw, bh, w, v),
                Tab::Devices => crate::pages::devices(&mut ink, bx, by, bw, bh, w, v),
                _ => crate::pages::settings(&mut ink, bx, by, bw, bh, w, v),
            };
            // the page scrolls under the chrome: cover what lies outside the body, keep only the body's targets
            ink.fill(crate::shell::BG, 0.0, 0.0, w, by);
            ink.fill(crate::shell::BG, 0.0, by + bh, w, h - by - bh);
            let body = px(bx, by, bw, bh);
            ink.targets.retain(|((l, t, r, b), _)| *t < body.bottom && *b > body.top && *l < body.right && *r > body.left);
            for (i, f) in out.fields.iter().enumerate() {
                frame.fields[i] = f.map(|(x, y, w, h)| px(x, y, w, h));
            }
            frame.page = (out.content, bh);
        }
    }
    // the chrome last: over a scrolled page, and its targets on top
    crate::shell::draw(&mut ink, &chrome, &crate::shell::ChromeState { snap: v.snap, tab: v.ui.tab, external: v.settings.show_external_devices, alert, alert_short: v.status.short });
    let targets = std::mem::take(&mut ink.targets);
    frame.targets = targets;
    frame
}


// ---- tray popup ----

/// The tray popup (IRON's TrayView), `width` × `height` pixels.
pub fn draw_popup(hdc: HDC, width: i32, height: i32, fonts: &Fonts, v: &View) -> Vec<Target> {
    let mut ink = crate::ink::Ink::new(hdc, fonts.dpi, &fonts.cache);
    ink.fill_px(crate::shell::BG, RECT { left: 0, top: 0, right: width, bottom: height });
    let w = ink.dip(width);
    crate::tray::draw(&mut ink, w, v);
    std::mem::take(&mut ink.targets)
}

/// The popup's size in DIP for this sample (IRON's width; the height of its content).
pub fn popup_size_dip(s: &Snapshot, settings: &Settings) -> (f32, f32) {
    (crate::tray::WIDTH as f32, crate::tray::height(s.gpus.len(), settings.show_external_devices) as f32)
}

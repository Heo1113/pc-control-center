//! IRON's process pane (Views/ProcessesView.xaml and .cs): the tool row (title, count, GPU keys, the "최대 전용" order,
//! the source label, search and the inspector key), the column header, the ledger rows with a column pair per GPU,
//! and the inspector beside the table (or under it when the pane is narrow). Sizes follow ArrangeMatrix.

use crate::ink::*;
use crate::matrix::{self, Map};
use crate::procview::{self, Field, Sort};
use crate::shell::{ACCENT, FG, INK, MARKER, MUTED, PAPER, RULE, SELECTED, SHADE};
use crate::ui::{Hit, Tip, Ui};
use crate::wddm::ProcessRow;
use windows_sys::Win32::Foundation::COLORREF;

const ROW_RULE: COLORREF = hex(0xcdd0c4);
const CELL_RULE: COLORREF = hex(0xa9ae9f); // #90978A80 over the paper
const SEARCH_BG: COLORREF = hex(0xe7e7df);
const INSPECTOR: COLORREF = hex(0xd8dbce);
const INSPECTOR_EDGE: COLORREF = hex(0xa4a997);
const INSPECTOR_RULE: COLORREF = hex(0xb1b7a8);
const META_INK: COLORREF = hex(0x43503f);
const HEAD_INK: COLORREF = hex(0x4b5345);
const SELECTED_HI: COLORREF = hex(0xffb67f);
const THUMB: COLORREF = hex(0x8a887e);
// ProcessBar
const BAR_IDLE: COLORREF = hex(0x73815e);
const BAR_ACTIVE: COLORREF = hex(0xf18a46);
const BAR_INSET: COLORREF = hex(0x993b0a);
const BAR_LIGHT: COLORREF = hex(0xdddfd3);
const BAR_DARK: COLORREF = hex(0x56614e);
const BAR_DETAIL: COLORREF = hex(0xbfc6b6);
// ProcessTrace: the marker at 21/255 and 62/255 over the inspector
const TRACE_FILL: COLORREF = hex(0xd1cdbe);
const TRACE_GRID: COLORREF = hex(0xbdab98);

const SCROLLBAR_RESERVE: f64 = 17.0; // SystemParameters.VerticalScrollBarWidth in ArrangeMatrix
const SCROLLBAR: f64 = 10.0; // IRON's ScrollBar style

/// ProcessSizing.InspectorWidth.
pub fn inspector_width(content: f64, gap: f64) -> f64 {
    let preferred = (content * 0.275).clamp(272.0, 470.0);
    let available = content - 672.0 - 2.0 - gap;
    if available < 272.0 { 0.0 } else { preferred.min(available) }
}

/// ProcessSizing.FitRows: the row height and the list height that show whole rows only.
pub fn fit_rows(viewport: f64, scale: f64, target: f64) -> (f64, f64, usize) {
    let pixels = (viewport * scale).round().max(0.0) as i64;
    let minimum = ((target - 1.0) * scale).ceil().max(1.0) as i64;
    let desired = (pixels as f64 / (target * scale)).round() as i64;
    let count = desired.min(pixels / minimum).max(1);
    let row = (pixels / count).clamp(minimum, ((target + 3.0) * scale).round() as i64);
    (row as f64 / scale, (pixels.min(row * count)) as f64 / scale, count as usize)
}

/// What the pane needs from the window.
pub struct Input<'a> {
    pub snap: &'a crate::model::Snapshot,
    pub hist: &'a crate::model::History,
    pub ui: &'a Ui,
    pub show_software: bool,
    /// The window's width and height in DIP (ShellViewModel.LayoutWidth and ClientHeight).
    pub window_w: f64,
    pub window_h: f64,
}

/// What the window needs back.
#[derive(Default)]
pub struct Output {
    /// Where the search box's edit control goes: x, y, width, height in DIP.
    pub search: Option<(f64, f64, f64, f64)>,
    /// Its text size.
    pub search_size: f64,
    pub pids: Vec<u32>,
    pub visible_rows: usize,
    /// The row the pane shows as selected (IRON selects the first row when the selection is gone).
    pub selected: Option<u32>,
}

/// The table rows and selection, before drawing (the instrument deck needs the selection first).
pub struct Table {
    pub rows: Vec<ProcessRow>,
    pub map: Map,
    pub columns: Vec<i32>,
    pub selected: Option<u32>,
    pub filtered: bool,
    pub show_filters: bool,
}

const GB: f64 = 1024.0 * 1024.0 * 1024.0;

pub fn table(snap: &crate::model::Snapshot, ui: &Ui, show_software: bool) -> Table {
    let names: Vec<String> = snap.gpus.iter().map(|g| crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone())).collect();
    let vram: Vec<Option<f64>> = snap.gpus.iter().map(|g| g.mem_total.map(|b| b as f64 / GB)).collect();
    let map = Map::new(names, vram, &snap.procs);
    let show_filters = !procview::slots(&snap.procs).is_empty();
    let t = procview::table(&snap.procs, ui.filter, &ui.search, show_software, procview::DEFAULT_SORT);
    let mut rows = t.rows;
    let filtered = ui.filter.is_some();
    matrix::sort(&mut rows, ui.sort, &map, filtered, show_software);
    let columns = matrix::columns(&map, &snap.procs, filtered, show_software, show_filters);
    let selected = ui.selected.filter(|p| rows.iter().any(|r| r.pid == *p)).or_else(|| rows.first().map(|r| r.pid));
    Table { rows, map, columns, selected, filtered, show_filters }
}

fn bytes_gb(b: Option<u64>) -> String {
    b.map_or_else(|| "N/A".into(), |b| format!("{:.2}", b as f64 / GB))
}

/// ProcessBar: twelve segments (one when narrow), the fill by `fraction`.
fn process_bar(ink: &Ink, x: f64, y: f64, w: f64, h: f64, fraction: Option<f64>, selected: bool, inspector: bool) {
    let Some(ratio) = fraction else { return };
    if w < 12.0 || h < 1.0 {
        return;
    }
    let fill = if selected { if inspector { BAR_INSET } else { BAR_ACTIVE } } else { BAR_IDLE };
    let track = if inspector { BAR_DETAIL } else if selected { BAR_DARK } else { BAR_LIGHT };
    let s = ink.s;
    let count = if w < 33.0 { 1 } else { 12 };
    let pitch = w * s / count as f64;
    let gap = if count > 1 { (s * 1.3).round().max(1.0) } else { 0.0 };
    let top = ink.px(y);
    let bottom = ink.px(y + h).max(top + 1);
    let x0 = ink.px(x);
    for i in 0..count {
        let start = (i as f64 * pitch).round();
        let width = (((i + 1) as f64 * pitch).round() - gap - start).max(0.0);
        let part = (ratio * count as f64 - i as f64).clamp(0.0, 1.0);
        let l = x0 + start as i32;
        if part < 1.0 {
            ink.fill_px(track, windows_sys::Win32::Foundation::RECT { left: l, top, right: l + width as i32, bottom });
        }
        if part > 0.0 {
            ink.fill_px(fill, windows_sys::Win32::Foundation::RECT { left: l, top, right: l + (width * part).round() as i32, bottom });
        }
    }
}

/// A program icon (small, large handles) at `size` DIP; false when there is none or it does not draw.
pub fn draw_icon(ink: &Ink, x: f64, y: f64, size: f64, icon: Option<(usize, usize)>) -> bool {
    let Some((small, large)) = icon else { return false };
    let r = ink.rect(x, y, size, size);
    let px = (r.right - r.left).min(r.bottom - r.top);
    let h = if px <= 16 { small } else { large };
    // SAFETY: a valid icon handle kept by the identity reader for the whole run.
    unsafe {
        windows_sys::Win32::UI::WindowsAndMessaging::DrawIconEx(ink.hdc, r.left, r.top, h as _, px, px, 0, std::ptr::null_mut(), windows_sys::Win32::UI::WindowsAndMessaging::DI_NORMAL) != 0
    }
}

/// ProcessLabel: the identified name, else the executable name, else its stem, else the stem cut with an ellipsis.
/// Returns the text and whether it is not the full name.
fn fit_label(ink: &Ink, full: &str, fallback: &str, face: Face, size: f64, width: f64) -> (String, bool) {
    let fits = |s: &str| ink.measure(s, face, size) + 2.0 <= width;
    if fits(full) {
        return (full.to_string(), false);
    }
    let short = if fallback.trim().is_empty() { full } else { fallback };
    if fits(short) {
        return (short.to_string(), short != full);
    }
    let stem = if short.to_lowercase().ends_with(".exe") { &short[..short.len() - 4] } else { short };
    if fits(stem) {
        return (stem.to_string(), true);
    }
    let chars: Vec<char> = stem.chars().collect();
    let (mut low, mut high) = (0usize, chars.len());
    while low + 1 < high {
        let mid = (low + high) / 2;
        let t: String = chars[..mid].iter().collect::<String>() + "…";
        if fits(&t) {
            low = mid;
        } else {
            high = mid;
        }
    }
    let t: String = chars[..low].iter().collect::<String>() + "…";
    if fits(&t) { (t, true) } else { (String::new(), true) }
}

const SEARCH_HINT: &str = "이름 / PID";

/// The hint again, on the empty edit control that covers the one below it (`h`: the control's height in pixels).
pub fn search_hint(ink: &Ink, h: i32, size: f64) {
    ink.text(SEARCH_HINT, UI, size, MUTED, 2.0, ink.dip(h) / 2.0, f64::INFINITY, Align::Left);
}

/// LedgerButton under the pointer.
const KEY_HOVER: COLORREF = hex(0xc7cdbc);

/// A key of the tool row (SwitchKey): `on` draws it dark.
#[allow(clippy::too_many_arguments)]
fn key(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, label: &str, face: Face, size: f64, on: bool, hit: Hit) {
    let over = ink.over(x, y, w, h);
    if over || on {
        ink.fill(if over { KEY_HOVER } else { hex(0x232923) }, x, y, w, h);
    }
    ink.frame(RULE, x, y, w, h, 1.0);
    ink.text(label, face, size, if on && !over { INK } else { FG }, x + w / 2.0, y + h / 2.0, w - 2.0, Align::Center);
    ink.hit(x, y, w, h, hit);
}

pub fn draw(ink: &mut Ink, x0: f64, y0: f64, w: f64, h: f64, input: &Input, t: &Table) -> Output {
    let mut out = Output { selected: t.selected, ..Default::default() };
    if w <= 0.0 || h <= 0.0 {
        return out;
    }
    let ui = input.ui;
    let width = input.window_w;
    let tiny = h < 242.0;
    let gap = (w * 0.0085).round().clamp(7.0, 14.0);
    let inspector_w = inspector_width(w, gap);
    let side = inspector_w > 0.0;
    let detail = if ui.detail_open && side { inspector_w + gap } else { 0.0 };
    let body = (width * 0.0112).round().clamp(13.0, 17.0);
    let meta = (width * 0.0098).round().clamp(12.0, 15.0);
    let sheet = (w - detail - 2.0).max(460.0);
    let compact = sheet < 750.0;
    let target_row = if tiny { 28.0 } else { (input.window_h * 0.041).round().clamp(32.0, 42.0) };
    let key_h = if tiny { 26.0 } else { (body * 2.12).round() };
    let tool_h = if tiny { 34.0 } else { (input.window_h * 0.051).round().clamp(40.0, 64.0) };
    let head_h = if tiny { 26.0 } else { (input.window_h * 0.037).round().clamp(29.0, 42.0) };
    let title_size = (width * 0.0142).round().clamp(15.0, 24.0);
    let search_h = (tool_h - 7.0).min((tool_h * 0.7).clamp(29.0, 40.0));
    let search_w = (sheet * 0.265).clamp(143.0, 300.0);
    // IRON's keys follow the GPUs' order (NVML), then the adapters no GPU name matches
    let mut slots = procview::slots(&input.snap.procs);
    let key_index = |name: &str| t.map.gpu_names.iter().position(|g| g.eq_ignore_ascii_case(name) && t.map.can_map(g));
    slots.sort_by_key(|sl| key_index(&sl.name).unwrap_or(usize::MAX));
    let key_count = if t.show_filters { slots.len() } else { 0 };
    let space = sheet - search_w - (1 + key_count) as f64 * (key_h + 5.0) - 10.5 * body - 96.0;
    let n = t.columns.len();
    let show_maximum = n > 1 && space > 13.0 * meta;
    let show_source = space > 6.0 * meta;

    // the inspector's place: beside (side) or under the sheet
    let margin = if !side { if tiny { 4.0 } else { 7.0 } } else { (h * 0.035).min(inspector_w * 0.045).clamp(9.0, 24.0) };
    let row_h = if side { (h * 0.08).clamp(24.0, 45.0) } else if tiny { 20.0 } else { 22.0 };
    let row_head = if side { 32.0f64.min(row_h * 0.8) } else if tiny { 18.0 } else { 20.0 };
    let gpu_count = input.snap.gpus.len();
    let needed = row_h * gpu_count.clamp(2, 4) as f64;
    let available = h - tool_h - head_h - target_row - margin * 2.0 - row_head - gap - 6.0;
    let alloc_h = if side { row_h.max(h - margin * 3.0 - 61.0 - row_head) } else { needed.min(row_h.max(available)) };
    let below = if !side && ui.detail_open { alloc_h + row_head + margin * 2.0 + 2.0 + gap } else { 0.0 };
    let paper_w = w - detail;
    let paper_h = h - below;

    // ---- the paper (sheet)
    ink.fill(PAPER, x0, y0, paper_w, paper_h);
    ink.frame(RULE, x0, y0, paper_w, paper_h, 1.0);
    let ix = x0 + 1.0;
    let iw = paper_w - 2.0;
    // tool row
    let ty = y0 + 1.0;
    let tm = ty + (tool_h - 1.0) / 2.0;
    ink.fill(RULE, ix, ty + tool_h - 1.0, iw, 1.0);
    let mut x = ix + 10.0;
    ink.fill_geometry(&Geometry::parse("M5,0 H10 L5,18 H0 Z"), x, tm - 9.0, 1.0, ACCENT);
    x += 10.0 + 9.0;
    x += ink.text("프로세스", UI_BOLD, title_size, FG, x, tm, f64::INFINITY, Align::Left) + 7.0;
    let cw = ink.text(&format!("{:02}", t.rows.len()), MONO_BOLD, body, MARKER, x, tm, f64::INFINITY, Align::Left);
    ink.tip(x, tm - body * 0.7, cw, body * 1.4, Tip::Count);
    x += cw + 13.0;
    let ky = tm - key_h / 2.0;
    let all_w = (ink.measure("전체", UI_SEMI, body) + 18.0 + 2.0).max(key_h);
    key(ink, x, ky, all_w, key_h, "전체", UI_SEMI, body, ui.filter.is_none(), Hit::Filter(None));
    x += all_w + 5.0;
    if t.show_filters {
        for sl in &slots {
            let idx = key_index(&sl.name);
            let label = idx.map_or_else(|| sl.name.clone(), |i| i.to_string());
            let kw = (ink.measure(&label, Face(Family::Data, 600), body) + 12.0 + 2.0).max(key_h);
            key(ink, x, ky, kw, key_h, &label, Face(Family::Data, 600), body, ui.filter == Some(sl.luid), Hit::Filter(Some(sl.luid)));
            x += kw + 5.0;
        }
    }
    let left_end = x;
    // right side: the inspector key, the search box, then the order and source label
    let mut right = ix + iw - 10.0;
    let dk = key_h;
    let on = ui.detail_open;
    let over = ink.over(right - dk, ky, dk, key_h);
    if over || on {
        ink.fill(if over { KEY_HOVER } else { hex(0x232923) }, right - dk, ky, dk, key_h);
    }
    ink.frame(RULE, right - dk, ky, dk, key_h, 1.0);
    ink.stroke_geometry(&Geometry::parse("M0,0 H14 V12 H0 Z M7,0 V12"), right - dk + (dk - 14.0) / 2.0, tm - 6.0, 1.0, if on && !over { INK } else { FG }, 1.0);
    ink.hit(right - dk, ky, dk, key_h, Hit::ToggleDetail);
    right -= dk + 6.0;
    let sx = right - search_w;
    let sy = tm - search_h / 2.0;
    ink.fill(SEARCH_BG, sx, sy, search_w, search_h);
    ink.frame(RULE, sx, sy, search_w, search_h, 1.0);
    ink.stroke_geometry(&Geometry::parse("M9,9 L13,13 M10,5 C10,7.76 7.76,10 5,10 C2.24,10 0,7.76 0,5 C0,2.24 2.24,0 5,0 C7.76,0 10,2.24 10,5 Z"), sx + 9.0, tm - 6.5, 1.0, MUTED, 1.2);
    let hint_x = sx + search_w - 9.0 - 20.0;
    ink.tip(sx + 28.0, sy, hint_x - (sx + 28.0), search_h, Tip::Text(crate::tips::SEARCH));
    if ui.search.is_empty() {
        ink.text("/", MONO, body, FG, hint_x + 10.0, tm, 20.0, Align::Center);
        ink.text(SEARCH_HINT, UI, body, MUTED, sx + 9.0 + 13.0 + 6.0 + 2.0, tm, hint_x - sx - 30.0, Align::Left);
    } else {
        if ink.over(hint_x, sy, 20.0, search_h) {
            ink.fill(KEY_HOVER, hint_x, sy + 1.0, 20.0, search_h - 2.0);
        }
        ink.text("×", UI, body, FG, hint_x + 10.0, tm, 20.0, Align::Center);
        ink.hit(hint_x, sy, 20.0, search_h, Hit::ClearSearch);
    }
    out.search = Some((sx + 9.0 + 13.0 + 6.0, sy + 3.0, hint_x - (sx + 28.0), search_h - 6.0));
    out.search_size = body;
    right = sx;
    if show_source {
        let size = if compact { 11.0 } else { meta };
        right -= 10.0;
        right -= ink.text("WDDM · GB", MONO, size, MUTED, right, tm, right - left_end, Align::Right) + 6.0;
    }
    if show_maximum {
        let max = ui.sort.field == Field::Dedicated && ui.sort.gpu < 0;
        let label = format!("최대 전용{}", if max { if ui.sort.ascending { " ↑" } else { " ↓" } } else { "" });
        let lw = ink.measure(&label, UI_SEMI, meta) + 10.0;
        if right - lw > left_end {
            let over = ink.over(right - lw, ky, lw, key_h);
            if over {
                ink.fill(KEY_HOVER, right - lw, ky, lw, key_h);
            }
            ink.tip(right - lw, ky, lw, key_h, Tip::Text(crate::tips::MAXIMUM));
            ink.text(&label, UI_SEMI, meta, if max { MARKER } else { MUTED }, right - 5.0, tm, lw, Align::Right);
            ink.hit(right - lw, ky, lw, key_h, Hit::Header(Field::Dedicated, -1));
        }
    }

    // ---- columns (ArrangeMatrix)
    let show_ids = n > 1 || gpu_count >= 2 || input.show_software;
    let show_shared = n == 1 || (n == 2 && sheet >= 670.0) || sheet >= (360.0 + n as f64 * 184.0).max(body * (29.0 + n as f64 * 13.4));
    let show_engine = sheet
        >= (480.0 + n as f64 * if show_shared { 190.0 } else { 120.0 })
            .max(body * if n > 1 { 40.0 + n as f64 * if show_shared { 13.4 } else { 8.4 } } else { 51.0 });
    let r = |v: f64| (v * ink.s).round() / ink.s;
    let pid_w = r(body * 4.85);
    let ids_w = if show_ids { r(body * if n > 2 || gpu_count > 2 { 6.4 } else { 4.5 }) } else { 0.0 };
    let shared_w = if show_shared { r(body * if sheet < 728.0 { 4.3 } else { 4.95 }) } else { 0.0 };
    let pct_w = r(body * 5.0);
    let engine_w = if show_engine { r(body * if sheet < 728.0 { 7.3 } else { 8.7 }) } else { 0.0 };
    let remainder = sheet - pid_w - ids_w - n as f64 * shared_w - pct_w - engine_w - SCROLLBAR_RESERVE - 8.0;
    let ded_w = r(74f64.max(((remainder - 202.0) / n as f64).min(remainder / (n as f64 + 1.55))));

    // ---- rows: fit whole rows into the viewport
    let list_top = ty + tool_h + head_h;
    let viewport = (y0 + paper_h - 1.0 - list_top).max(0.0);
    let (row, _list, fit) = fit_rows(viewport, ink.s, target_row);
    let total = t.rows.len();
    let scroll = ui.scroll.min(total.saturating_sub(fit));
    let scrollbar = total > fit;
    // header (shade, bottom rule); the head grid leaves the scrollbar's width when one shows
    let hy = ty + tool_h;
    ink.fill(SHADE, ix, hy, iw, head_h - 1.0);
    ink.fill(RULE, ix, hy + head_h - 1.0, iw, 1.0);
    let hm = hy + (head_h - 1.0) / 2.0;
    let head_right = ix + iw - if scrollbar { SCROLLBAR } else { 0.0 };
    let fixed = pid_w + ids_w + n as f64 * (ded_w + shared_w) + pct_w + engine_w;
    let name_w = (head_right - (ix + 8.0) - fixed).max(0.0);
    let mut cols: Vec<(String, f64, Field, i32, Align, bool)> = vec![("프로세스".into(), name_w, Field::Name, -1, Align::Left, false), ("PID".into(), pid_w, Field::Pid, -1, Align::Right, false)];
    if show_ids {
        cols.push(("GPU".into(), ids_w, Field::Gpu, -1, Align::Center, false));
    }
    for &c in &t.columns {
        let label = if c < 0 {
            "전용 GB".to_string()
        } else if c < 4 && ded_w < 94.0 {
            format!("G{c} 전용")
        } else {
            format!("{} 전용", matrix::column_label(c))
        };
        cols.push((label, ded_w, Field::Dedicated, c, Align::Right, true));
        if show_shared {
            cols.push((if c < 0 { "공유 GB".into() } else { "공유".into() }, shared_w, Field::Shared, c, Align::Right, false));
        }
    }
    cols.push((if n > 1 { "최대 %".into() } else { "GPU %".into() }, pct_w, Field::Load, -1, Align::Right, false));
    if show_engine {
        cols.push(("엔진".into(), engine_w, Field::Engine, -1, Align::Left, false));
    }
    let mut cx = ix + 8.0;
    for (label, cw, field, gpu, align, rule) in &cols {
        let sorted = ui.sort == Sort { field: *field, gpu: *gpu, ascending: ui.sort.ascending } && ui.sort.field == *field && ui.sort.gpu == *gpu;
        let text = format!("{label}{}", if sorted { if ui.sort.ascending { " ↑" } else { " ↓" } } else { "" });
        let size = if *cw > 0.0 && *cw < 96.0 { 12.0 } else { meta };
        if ink.over(cx, hy, *cw, head_h - 1.0) {
            ink.fill(KEY_HOVER, cx, hy, *cw, head_h - 1.0);
        }
        if *rule {
            ink.fill(RULE, cx, hy, 1.0, head_h - 1.0);
        }
        let (tx, max) = match align {
            Align::Left => (cx + 3.0, cw - 3.0 - 8.0),
            Align::Right => (cx + cw - 8.0, cw - 11.0),
            Align::Center => (cx + cw / 2.0, cw - 6.0),
        };
        ink.text(&text, UI_SEMI, size, if sorted { MARKER } else { FG }, tx, hm, max, *align);
        ink.hit(cx, hy, *cw, head_h - 1.0, Hit::Header(*field, *gpu));
        cx += cw;
    }
    // ledger rows
    if total == 0 {
        let msg = if !input.ui.search.is_empty() { "일치하는 프로세스가 없습니다." } else { "이 조건에 맞는 프로세스가 없습니다." };
        let msg = input.snap.proc_note.as_deref().unwrap_or(msg);
        ink.text(msg, UI, body, MUTED, ix + iw / 2.0, list_top + viewport / 2.0, iw - 16.0, Align::Center);
    }
    let row_right = ix + iw - if scrollbar { SCROLLBAR } else { 0.0 };
    for (k, rw) in t.rows.iter().skip(scroll).take(fit).enumerate() {
        let ry = list_top + k as f64 * row;
        let sel = t.selected == Some(rw.pid);
        let p = matrix::project(&t.map, rw, &t.columns, t.filtered, input.show_software);
        if sel {
            ink.fill(SELECTED, ix, ry, row_right - ix, row - 1.0);
            ink.fill(ACCENT, ix, ry, 5.0, row - 1.0);
        } else if ink.over(ix, ry, row_right - ix, row) {
            ink.fill(hex(0xe1e5d8), ix, ry, row_right - ix, row - 1.0);
        }
        ink.fill(ROW_RULE, ix, ry + row - 1.0, row_right - ix, 1.0);
        let fore = if sel { INK } else { FG };
        let reading = if sel { INK } else { MUTED };
        let hi = if sel { SELECTED_HI } else { FG };
        let mid = ry + (row - 1.0) / 2.0;
        // name cell: content margin 8, cell margin 5
        let nx = ix + 8.0 + 5.0;
        let mark_color = if sel { SELECTED_HI } else { MARKER };
        let ident = rw.identity.as_deref();
        if !draw_icon(ink, nx, mid - 8.0, 16.0, ident.and_then(|i| i.icon)) {
            ink.frame(mark_color, nx, mid - 8.0, 16.0, 16.0, 1.0);
            let letter = ident.map_or_else(|| rw.name.chars().find(|c| c.is_alphanumeric()).map_or("?".into(), |c| c.to_uppercase().collect()), |i| i.monogram());
            ink.text(&letter, MONO, 10.0, fore, nx + 8.0, mid, 14.0, Align::Center);
        }
        if ident.is_some_and(|i| i.shared_host) {
            ink.fill(PAPER, nx + 16.0 + 4.0 - 9.0, mid + 8.0 + 3.0 - 9.0, 9.0, 9.0);
            ink.stroke_geometry(&Geometry::parse("M1,3 H6 V8 H1 Z M3,1 H8 V6"), nx + 11.0, mid + 2.0, 1.0, FG, 1.0);
        }
        let tx = nx + 16.0 + 8.0;
        let room = (ix + 8.0 + name_w - 2.0) - tx;
        let full = ident.map_or_else(|| rw.name.clone(), |i| i.cell_name());
        let inferred = ident.is_some_and(|i| i.inferred());
        let mark_w = if inferred { 2.0 + ink.measure("~", MONO_BOLD, meta) } else { 0.0 };
        let face = if sel { MONO_BOLD } else { MONO };
        let (shown, abbreviated) = fit_label(ink, &full, &rw.name, face, body, room - mark_w);
        let used = ink.text(&shown, face, body, fore, tx, mid, room - mark_w, Align::Left);
        let mut after = tx + used;
        if inferred {
            ink.text("~", MONO_BOLD, meta, mark_color, after + 2.0, mid, f64::INFINITY, Align::Left);
            after += mark_w;
        }
        if !abbreviated
            && let Some(d) = ident.and_then(|i| i.cell_detail())
            && !d.eq_ignore_ascii_case(&shown)
        {
            let dw = ink.measure(&d, MONO, meta);
            if after + 8.0 + dw <= tx + room {
                ink.text(&d, MONO, meta, if sel { hex(0xd0cbc0) } else { hex(0x55594f) }, after + 8.0, mid, dw + 1.0, Align::Left);
            }
        }
        // the numbers
        let mut cx = ix + 8.0 + name_w;
        ink.tip(nx, ry, cx - 2.0 - nx, row, Tip::Identity(rw.pid));
        ink.tip(cx, ry, row_right - cx, row, Tip::Adapter(rw.pid));
        ink.text(&rw.pid.to_string(), MONO, body, reading, cx + pid_w - 8.0, mid, pid_w - 12.0, Align::Right);
        cx += pid_w;
        if show_ids {
            ink.text(&p.device_ids, MONO_BOLD, body, hi, cx + ids_w / 2.0, mid, ids_w - 2.0, Align::Center);
            cx += ids_w;
        }
        for (i, cell) in p.cells.iter().enumerate() {
            ink.tip(cx, ry, ded_w + if show_shared { shared_w } else { 0.0 }, row, Tip::Cell(rw.pid, i));
            ink.fill(CELL_RULE, cx, ry, 1.0, row - 1.0);
            let (ded, shared) = match &cell.usage {
                None => ("—".to_string(), "—".to_string()),
                Some(u) => (bytes_gb(u.dedicated), bytes_gb(u.shared)),
            };
            let inner_l = cx + 1.0 + 6.0;
            let inner_r = cx + ded_w - 8.0;
            let dw = ink.text(&ded, MONO_BOLD, body, hi, inner_r, mid, inner_r - inner_l, Align::Right);
            process_bar(ink, inner_l, mid - 4.5, (inner_r - dw - 5.0 - inner_l).max(0.0), 9.0, cell.fraction, sel, false);
            cx += ded_w;
            if show_shared {
                ink.text(&shared, MONO, body, reading, cx + shared_w - 8.0, mid, shared_w - 12.0, Align::Right);
                cx += shared_w;
            }
        }
        ink.text(&p.peak, MONO, body, fore, cx + pct_w - 8.0, mid, pct_w - 10.0, Align::Right);
        cx += pct_w;
        if show_engine {
            ink.text(rw.shown.engine, MONO, body, reading, cx + 4.0, mid, engine_w - 12.0, Align::Left);
        }
        ink.hit(ix, ry, row_right - ix, row, Hit::Row(rw.pid));
        out.pids.push(rw.pid);
    }
    out.pids = t.rows.iter().map(|r| r.pid).collect();
    out.visible_rows = fit;
    if scrollbar {
        let track_h = fit as f64 * row;
        let thumb_h = (track_h * fit as f64 / total as f64).max(16.0);
        let thumb_y = list_top + (track_h - thumb_h) * scroll as f64 / (total - fit).max(1) as f64;
        ink.fill(THUMB, row_right + 2.0, thumb_y + 2.0, SCROLLBAR - 4.0, thumb_h - 4.0);
    }

    // ---- the inspector
    if ui.detail_open {
        let (ax, ay, aw, ah) = if side { (x0 + paper_w + gap, y0, inspector_w, h) } else { (x0, y0 + paper_h + gap, w, below - gap) };
        inspector(ink, ax, ay, aw, ah, side, margin, row_h, row_head, alloc_h, body, meta, width, input, t);
    }
    out
}

#[allow(clippy::too_many_arguments)]
fn inspector(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, side: bool, margin: f64, row_h: f64, row_head: f64, alloc_h: f64, body: f64, meta: f64, width: f64, input: &Input, t: &Table) {
    ink.fill(INSPECTOR, x, y, w, h);
    ink.frame(INSPECTOR_EDGE, x, y, w, h, 1.0);
    let pad_x = if side { margin } else { 13.0 };
    let (cx, cy, cw, ch) = (x + 1.0 + pad_x, y + 1.0 + margin, w - 2.0 - 2.0 * pad_x, h - 2.0 - 2.0 * margin);
    let Some(row) = t.selected.and_then(|p| t.rows.iter().find(|r| r.pid == p)) else {
        ink.text("표에서 프로세스를 선택하세요.", MONO, body, MUTED, cx + cw / 2.0, cy + ch / 2.0, cw, Align::Center);
        return;
    };
    let p = matrix::project(&t.map, row, &t.columns, t.filtered, input.show_software);
    // identification
    let id_w = if side { cw } else { cw * 36.0 / 100.0 - 12.0 };
    let meta_h = ink.line_height(MONO, meta);
    let name_size = if side { (width * 0.0155).clamp(17.0, 27.0) } else { 15.0 };
    let name_h = ink.line_height(DISPLAY, name_size).max(20.0);
    let ident_h = meta_h + 6.0 + name_h;
    let iy = if side { cy } else { cy + (ch - ident_h) / 2.0 };
    let mm = iy + meta_h / 2.0;
    ink.tip(cx, iy, id_w, ident_h, Tip::Identity(row.pid));
    ink.fill(MARKER, cx, mm - 4.0, 8.0, 8.0);
    let mut mx = cx + 16.0;
    mx += ink.text(&format!("PID {}", row.pid), MONO, meta, META_INK, mx, mm, f64::INFINITY, Align::Left);
    ink.fill(RULE, mx + 9.0, iy + 1.0, 1.0, meta_h - 2.0);
    mx += 19.0;
    let engine = if row.shown.engine.is_empty() { "N/A" } else { row.shown.engine };
    ink.text(engine, MONO, meta, META_INK, mx, mm, cx + id_w - mx, Align::Left);
    let ny = iy + meta_h + 6.0 + name_h / 2.0;
    if !draw_icon(ink, cx, ny - 10.0, 20.0, row.identity.as_deref().and_then(|i| i.icon)) {
        ink.stroke_geometry(&Geometry::parse("M2,4 L8,10 L2,16 M9,16 H17"), cx, ny - 10.0, 1.0, FG, 1.6);
    }
    let (name, _) = fit_label(ink, &row.name, &row.name, DISPLAY, name_size, id_w - 28.0);
    ink.text(&name, DISPLAY, name_size, FG, cx + 28.0, ny, id_w - 28.0, Align::Left);
    // allocations: below the identity when beside, at the right when under the table
    let (alx, aly, alw) = if side { (cx, iy + ident_h + margin, cw) } else { (cx + cw * 36.0 / 100.0, cy, cw * 64.0 / 100.0) };
    let colx = |k: usize| -> f64 {
        let shares = [17.0, 37.0, 24.0, 22.0];
        alx + alw * shares[..k].iter().sum::<f64>() / 100.0
    };
    let hm = aly + row_head / 2.0;
    ink.fill(RULE, alx, aly + row_head - 1.0, alw, 1.0);
    ink.text("GPU", UI, meta, HEAD_INK, colx(0), hm, colx(1) - colx(0), Align::Left);
    ink.text("전용 GB", UI, meta, HEAD_INK, colx(2), hm, colx(2) - colx(1), Align::Right);
    ink.text("공유 GB", UI, meta, HEAD_INK, colx(3), hm, colx(3) - colx(2), Align::Right);
    ink.tip(colx(2), aly, colx(3) - colx(2), row_head, Tip::Text(crate::tips::SHARED));
    ink.text("사용률", UI, meta, HEAD_INK, alx + alw, hm, alx + alw - colx(3), Align::Right);
    let mut ry = aly + row_head;
    let rows_fit = ((alloc_h / row_h).floor() as usize).max(1);
    for (i, d) in p.details.iter().take(rows_fit).enumerate() {
        if ink.over(alx, ry, alw, row_h) {
            ink.fill(KEY_HOVER, alx, ry, alw, row_h - 1.0);
        }
        ink.tip(alx, ry, alw, row_h, Tip::Detail(row.pid, i));
        let color = if d.primary { MARKER } else { FG };
        let m = ry + (row_h - 1.0) / 2.0;
        ink.fill(INSPECTOR_RULE, alx, ry + row_h - 1.0, alw, 1.0);
        let u = d.usage.as_ref();
        ink.text(&d.label, MONO_BOLD, body, color, colx(0), m, colx(1) - colx(0), Align::Left);
        let ded = u.map_or("—".into(), |u| bytes_gb(u.dedicated));
        let dw = ink.text(&ded, MONO_BOLD, body, color, colx(2), m, colx(2) - colx(1), Align::Right);
        process_bar(ink, colx(1), m - 4.0, (colx(2) - dw - 7.0 - colx(1)).max(0.0), 8.0, d.fraction, d.primary, true);
        ink.text(&u.map_or("—".into(), |u| bytes_gb(u.shared)), MONO, body, color, colx(3), m, colx(3) - colx(2), Align::Right);
        ink.text(&matrix::percent(u.and_then(|u| u.util)), MONO, body, color, alx + alw, m, alx + alw - colx(3), Align::Right);
        if let Some(u) = u {
            ink.hit(alx, ry, alw, row_h, Hit::OpenProcess(row.pid, u.luid));
        }
        ry += row_h;
    }
    if !side {
        return;
    }
    // the engine trace
    let legend = h >= 335.0;
    let graph = h >= 255.0;
    let legend_h = if legend { 12.0 + ink.line_height(UI, meta) } else { 0.0 };
    if graph {
        let gy = ry + 12.0;
        let gm = gy + meta_h / 2.0;
        ink.text(&matrix::percent(row.shown.util), MONO_BOLD, body, MARKER, cx + cw, gm, cw * 0.4, Align::Right);
        ink.text(&format!("{} · 엔진 사용률", p.engine_device), MONO, meta, FG, cx, gm, cw * 0.6, Align::Left);
        let top = gy + meta_h + 7.0;
        let bottom = cy + ch - legend_h - meta_h - 6.0;
        if bottom - top >= 8.0 {
            trace(ink, cx, top, cw, bottom - top, input.hist.proc_util.get(&row.pid));
        }
        let by = bottom + 6.0 + meta_h / 2.0;
        ink.text("−60 s", MONO, meta, FG, cx, by, cw / 2.0, Align::Left);
        ink.text("현재", MONO, meta, FG, cx + cw, by, cw / 2.0, Align::Right);
    }
    if legend {
        ink.text("WDDM 공유량 ≠ 물리 RAM 점유량", UI, meta, META_INK, cx, cy + ch - (legend_h - 12.0) / 2.0, cw, Align::Left);
    }
}

/// ProcessTrace: a 12 × 4 dotted grid, then the load area and line (0–100 %).
fn trace(ink: &mut Ink, x: f64, y: f64, w: f64, h: f64, values: Option<&crate::model::Series>) {
    if w < 8.0 || h < 8.0 {
        return;
    }
    for j in 0..=12 {
        let gx = x + w * j as f64 / 12.0;
        ink.polyline(&[(gx, y), (gx, y + h)], TRACE_GRID, 1.0, true);
    }
    for j in 0..=4 {
        let gy = y + h * j as f64 / 4.0;
        ink.polyline(&[(x, gy), (x + w, gy)], TRACE_GRID, 1.0, true);
    }
    let Some(values) = values else { return };
    let n = crate::model::HISTORY;
    if n < 2 {
        return;
    }
    let start = n.saturating_sub(values.len());
    let mut run: Vec<(f64, f64)> = Vec::new();
    let flush = |ink: &mut Ink, run: &mut Vec<(f64, f64)>| {
        if run.len() == 1 {
            let (px, py) = run[0];
            ink.ellipse(px - 1.8, py - 1.8, 3.6, 3.6, BAR_INSET);
        } else if run.len() > 1 {
            let mut area = run.clone();
            area.push((run[run.len() - 1].0, y + h));
            area.push((run[0].0, y + h));
            ink.polygon(&area, TRACE_FILL, 255);
            ink.polyline(run, BAR_INSET, 1.75, false);
        }
        run.clear();
    };
    for (i, v) in values.iter().enumerate() {
        let px = x + w * (start + i) as f64 / (n - 1) as f64;
        match v {
            Some(v) if v.is_finite() => run.push((px, y + 2.0 + (h - 4.0) * (1.0 - (*v as f64 / 100.0).clamp(0.0, 1.0)))),
            _ => flush(ink, &mut run),
        }
    }
    flush(ink, &mut run);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inspector_goes_beside_only_with_room() {
        assert_eq!(inspector_width(900.0, 8.0), 0.0);
        assert_eq!(inspector_width(1072.0, 9.0), 294.8);
        assert_eq!(inspector_width(2000.0, 14.0), 470.0);
    }

    #[test]
    fn rows_fill_whole_pixels() {
        let (row, list, count) = fit_rows(400.0, 1.0, 34.0);
        assert_eq!(count, 12);
        assert_eq!(row, 33.0);
        assert_eq!(list, 396.0);
        let (row, _, count) = fit_rows(20.0, 1.0, 34.0);
        assert_eq!((row, count), (33.0, 1));
    }
}

//! The window, the tray icon and popup, input, settings autosave and the screenshot mode.

use crate::acc::{self, Item};
use crate::alerts::{self, Phase, PinMonitor, PinStep, StatusKind};
use crate::collector::Collector;
use crate::model::{demo, History, Snapshot, HISTORY};
use crate::paint::Fonts;
/// IRON's search box (#E7E7DF).
const SEARCH_BG: windows_sys::Win32::Foundation::COLORREF = crate::ink::hex(0xe7e7df);
use crate::screens::{self, Frame, View};
use crate::sensors::{SensorOptions, Sensors};
use crate::settings::{self, Settings, Store};
use crate::ui::{self, Hit, Tab, Target, TipArea, Ui};
use crate::{procview, trayicon, Layout, Options};
use std::cell::RefCell;
use std::path::PathBuf;
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{GetLastError, ERROR_ALREADY_EXISTS, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::System::Com::{CoInitializeEx, COINIT_APARTMENTTHREADED};
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Threading::CreateMutexW;
use windows_sys::Win32::UI::HiDpi::{GetDpiForSystem, GetDpiForWindow, SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2};
use windows_sys::Win32::UI::Controls::{EM_SETLIMITTEXT, EM_SETMARGINS, EM_SETSEL, WM_MOUSELEAVE};
use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;
use windows_sys::Win32::UI::Shell::{
    DefSubclassProc, SetWindowSubclass, Shell_NotifyIconGetRect, Shell_NotifyIconW, NIF_ICON, NIF_INFO, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE,
    NIM_MODIFY, NOTIFYICONDATAW, NOTIFYICONIDENTIFIER,
};
use windows_sys::Win32::UI::WindowsAndMessaging::*;

const MAIN_CLASS: &str = "IronRust.Main";
const POPUP_CLASS: &str = "IronRust.Popup";
const BUBBLE_CLASS: &str = "IronRust.Tip";
const TRAY_MESSAGE: u32 = WM_APP + 1;
const SHOW_MESSAGE: u32 = WM_APP + 2; // from a second start: bring the window up
const SAMPLE_MESSAGE: u32 = WM_APP + 3; // from the sampling thread: new samples are waiting
const ACTION_MESSAGE: u32 = WM_APP + 4; // from acc.rs: a client pressed something (App.action)
const SAVE_TIMER: usize = 1;
/// --exit-after: closes the window (smoke test).
const EXIT_TIMER: usize = 2;
/// The tooltip under the pointer is due.
const BUBBLE_TIMER: usize = 3;
/// WPF's ToolTipService defaults: InitialShowDelay, and BetweenShowDelay (the next one shows at once within it).
const BUBBLE_DELAY: u32 = 1000;
const BUBBLE_BETWEEN: Duration = Duration::from_millis(100);
const MENU_OPEN: usize = 1;
const MENU_POPUP: usize = 2;
const MENU_EXIT: usize = 4;
const SEARCH_ID: usize = 100;
/// The settings' number boxes: FIELD_ID + numeric::FIELDS index.
const FIELD_ID: usize = 110;

/// ShellViewModel.WindowCaption.
fn caption(tab: Tab, demo: bool) -> String {
    let page = match tab {
        Tab::Overview => "하드웨어 모니터",
        Tab::Processes => "프로세스",
        Tab::Trends => "추세 분석",
        Tab::Settings => "설정",
        Tab::Power => "전력",
        Tab::Devices => "외부 장치",
    };
    format!("IRON   /   {page}{}", if demo { "    ·    모의 데이터" } else { "" })
}

static APP_ICON: &[u8] = include_bytes!("../../../src/Iron.App/Assets/iron.ico");
/// TrayIcon.HintText: said once, the first time the window hides to the notification area.
const HINT: &str = "IRON이 트레이에서 계속 실행 중입니다. 끄려면 트레이 아이콘 메뉴의 '완전 종료'를 누르세요.";

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

struct App {
    collector: Option<Collector>,
    demo: bool,
    snap: Snapshot,
    sampled: bool,
    hist: History,
    fonts: Fonts,
    main: HWND,
    shown: bool,
    popup: HWND,
    popup_targets: Vec<Target>,
    popup_tips: Vec<TipArea>,
    /// The tab the window's caption names.
    captioned: Option<Tab>,
    /// A screen reader or automation tool asked for the windows (acc.rs): what they show, and what it pressed last.
    accessible: bool,
    items: Vec<Item>,
    popup_items: Vec<Item>,
    action: Option<Hit>,
    /// The mouse pointer: the window it is in (main or popup) and where; and what lies under it.
    pointer: Option<(HWND, i32, i32)>,
    hot: Hot,
    /// The tooltip window (made when the first one shows), its text while it shows, and when the last one closed.
    bubble: HWND,
    bubble_text: Option<String>,
    bubble_closed: Option<Instant>,
    search: HWND,
    /// Its font: size in pixels, line height, handle (made by place_search for the size the pane was drawn with).
    search_font: (i32, i32, HFONT),
    edit_brush: HBRUSH,
    /// The settings' number boxes (numeric::FIELDS order), their brush, why a text is refused, and which has the focus.
    fields: [HWND; 4],
    field_brush: HBRUSH,
    field_errors: [Option<String>; 4],
    focused_field: Option<usize>,
    tip: String,
    tray_icon: HICON,
    /// What the icon shows: the dot, and whether it is the one for a light taskbar.
    tray_look: (StatusKind, bool),
    hint_shown: bool,
    /// Windows took the icon; at sign-in the taskbar may not be there yet, then every sample tries again.
    tray_added: bool,
    taskbar_created: u32,
    settings: Settings,
    store: Store,
    notes: Vec<String>,
    ui: Ui,
    prev_tab: Tab,
    frame: Frame,
    /// A filter saved by name, applied once that GPU appears.
    pending_filter: Option<String>,
    /// Scroll the selected row into view after the next paint (the table order is known only then).
    reveal: bool,
    pins: PinMonitor,
    last_pin_id: Option<i64>,
    gpu_hot: Vec<bool>,
    layout: Layout,
    layout_applied: bool,
    external_override: Option<bool>,
    /// The FLUX PRO output: started the first time the setting is on (real data only).
    flux: Option<crate::flux::Output>,
    /// IRON's FluxAvailable: the case output exists only with real data and PawnIO (--cpu-pawnio).
    flux_available: bool,
    external_flag: Option<std::sync::Arc<std::sync::atomic::AtomicBool>>,
    software_flag: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

/// What lies under the pointer: what a click does and the tooltip.
type Hot = (Option<Target>, Option<TipArea>);

thread_local! {
    static APP: RefCell<Option<App>> = const { RefCell::new(None) };
}

fn with_app<R>(f: impl FnOnce(&mut App) -> R) -> Option<R> {
    APP.with(|a| a.try_borrow_mut().ok()?.as_mut().map(f))
}

impl App {
    fn show_external(&self) -> bool {
        self.external_override.unwrap_or(self.settings.show_external_devices)
    }

    fn effective_settings(&self) -> Settings {
        let mut s = self.settings.clone();
        s.show_external_devices = self.show_external();
        s
    }

    fn phase(&self) -> Phase {
        if !self.sampled {
            Phase::Initializing
        } else if self.snap.gpus.is_empty() {
            Phase::NoDevice
        } else {
            Phase::Ready
        }
    }

    /// Takes the samples the thread sent and updates the warnings; true when there was one.
    fn take(&mut self) -> bool {
        let Some(c) = &self.collector else { return false };
        let new = c.take();
        if new.is_empty() {
            return false;
        }
        for s in new {
            self.hist.add(&s);
            self.update_alerts(&s);
            self.snap = s;
        }
        self.sampled = true;
        self.update_flux();
        if let Some(name) = &self.pending_filter
            && let Some(slot) = procview::slots(&self.snap.procs).into_iter().find(|s| &s.name == name)
        {
            self.ui.set_filter(Some(slot.luid));
            self.pending_filter = None;
        }
        true
    }

    /// Sends the newest temperatures to the FLUX PRO output (started the first time the setting is on; never with mock data).
    fn update_flux(&mut self) {
        if self.demo || !self.flux_available {
            return;
        }
        let on = self.settings.flux_enabled;
        if self.flux.is_none() && !on {
            return;
        }
        let out = self.flux.get_or_insert_with(|| crate::flux::Output::start(Box::new(crate::flux::hid::FluxPro)));
        out.update(on, crate::flux::Sample::from(&self.snap, std::time::Instant::now()));
    }

    /// The window and the readers agree on whether the external devices show (the USB list is scanned only then) and the
    /// software adapters' processes (their icons are read only then).
    fn sync_readers(&self) {
        self.software_flag.store(self.settings.show_software_adapter, std::sync::atomic::Ordering::Relaxed);
        if let Some(f) = &self.external_flag {
            f.store(self.show_external(), std::sync::atomic::Ordering::Relaxed);
        }
    }

    fn update_alerts(&mut self, s: &Snapshot) {
        let limit = self.settings.gpu_temperature_limit_c;
        self.gpu_hot = s.gpus.iter().map(|g| alerts::is_hot(g.temp_c.map(f64::from), limit)).collect();
        let pin_limit = self.settings.pin_current_limit_a;
        match &s.wireview {
            Some(w) if w.pin_run.is_some() => self.pins.evaluate_run(w.pin_run.as_deref(), pin_limit, Some(&w.pins_a)),
            Some(w) => {
                let step = PinStep::between(self.last_pin_id, w.sample_id);
                self.pins.add(Some(&w.pins_a), pin_limit, step);
                self.last_pin_id = w.sample_id;
            }
            None => {
                self.pins.reset();
                self.last_pin_id = None;
            }
        }
    }

    /// The sample with the FLUX output's own state laid over the USB presence the readers found.
    fn flux_snapshot(&self) -> Option<Snapshot> {
        let out = self.flux.as_ref()?;
        let st = out.status();
        let mut s = self.snap.clone();
        let f = s.flux.get_or_insert_with(Default::default);
        f.state = if self.settings.flux_enabled { st.state } else { "꺼짐".into() };
        f.iunity_running = st.busy;
        f.last_sent = st.last_sent;
        Some(s)
    }

    fn view<'a>(&'a self, settings: &'a Settings, snap: &'a Snapshot) -> View<'a> {
        View {
            snap,
            hist: &self.hist,
            ui: &self.ui,
            settings,
            status: alerts::status(self.phase(), self.gpu_hot.contains(&true), self.pins.alert),
            gpu_hot: self.gpu_hot.clone(),
            pin_alert: self.pins.alert,
            pin_over: self.pins.over_readings(),
            settings_path: self.store.path().display().to_string(),
            notes: &self.notes,
            field_errors: self.field_errors.clone(),
            focused_field: self.focused_field,
            draw_field_text: false,
            flux_available: self.flux_available,
            pointer: None,
            words: self.accessible,
        }
    }

    fn pointer_in(&self, hwnd: HWND) -> Option<(i32, i32)> {
        self.pointer.filter(|p| p.0 == hwnd).map(|(_, x, y)| (x, y))
    }

    fn under_pointer(&self) -> Hot {
        let Some((w, x, y)) = self.pointer else { return (None, None) };
        let (targets, tips) = if w == self.main { (&self.frame.targets, &self.frame.tips) } else { (&self.popup_targets, &self.popup_tips) };
        (ui::target_at(targets, x, y), ui::tip_at(tips, targets, x, y))
    }

    /// The text of the tooltip under the pointer, from the newest sample.
    fn hot_text(&self) -> Option<String> {
        let (_, tip) = self.hot.1?;
        let s = self.effective_settings();
        let flux = self.flux_snapshot();
        crate::tips::text(tip, &self.view(&s, flux.as_ref().unwrap_or(&self.snap)))
    }

    fn mark_dirty(&self) {
        // SAFETY: the app's own window; a timer restarts when set again, so edits within a second write once.
        unsafe { SetTimer(self.main, SAVE_TIMER, 1000, None) };
    }

    fn save(&mut self) {
        if let Err(e) = self.store.save(&self.settings) {
            let note = format!("설정을 저장하지 못했습니다 ({e}).");
            if !self.notes.contains(&note) {
                self.notes.push(note);
            }
        }
    }

    fn set_tab(&mut self, t: Tab) {
        if self.ui.tab != t {
            self.prev_tab = self.ui.tab;
            self.ui.tab = t;
            self.ui.page_scroll = 0.0; // each page has its own ScrollViewer
            if t != Tab::Trends {
                self.settings.last_tab = t.key().into();
                self.mark_dirty();
            }
        }
    }

    fn collector_shown(&self) {
        if let Some(c) = &self.collector {
            c.set_shown(self.shown || !self.popup.is_null());
        }
    }
}

/// The best PNG or BMP entry of an .ico file for a square size, as an icon handle (null when none fits).
pub fn icon_from_ico(ico: &[u8], size: i32) -> HICON {
    let count = ico.get(4..6).map_or(0, |b| u16::from_le_bytes([b[0], b[1]]) as usize);
    let mut best: Option<(i32, usize, usize)> = None; // (width, offset, length)
    for i in 0..count {
        let Some(e) = ico.get(6 + 16 * i..22 + 16 * i) else { break };
        let w = if e[0] == 0 { 256 } else { e[0] as i32 };
        let len = u32::from_le_bytes([e[8], e[9], e[10], e[11]]) as usize;
        let off = u32::from_le_bytes([e[12], e[13], e[14], e[15]]) as usize;
        if off.checked_add(len).is_none_or(|end| end > ico.len()) {
            continue;
        }
        let better = match best {
            None => true,
            Some((bw, _, _)) => (w >= size && (bw < size || w < bw)) || (bw < size && w > bw),
        };
        if better {
            best = Some((w, off, len));
        }
    }
    let Some((_, off, len)) = best else { return null_mut() };
    // SAFETY: the slice lies inside the embedded file; 0x00030000 is the icon format version the API requires.
    unsafe { CreateIconFromResourceEx(ico[off..].as_ptr(), len as u32, 1, 0x0003_0000, size, size, LR_DEFAULTCOLOR) }
}

fn tray_data(hwnd: HWND, icon: HICON, tip: &str) -> NOTIFYICONDATAW {
    // SAFETY: NOTIFYICONDATAW is a plain C struct; all-zero is its documented empty state.
    let mut nid: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
    nid.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
    nid.hWnd = hwnd;
    nid.uID = 1;
    nid.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
    nid.uCallbackMessage = TRAY_MESSAGE;
    nid.hIcon = icon;
    for (dst, src) in nid.szTip.iter_mut().zip(tip.encode_utf16().take(127)) {
        *dst = src;
    }
    nid
}

fn work_area(hwnd: HWND) -> RECT {
    // SAFETY: a plain struct with its size set.
    unsafe {
        let mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        let mut mi: MONITORINFO = std::mem::zeroed();
        mi.cbSize = size_of::<MONITORINFO>() as u32;
        GetMonitorInfoW(mon, &mut mi);
        mi.rcWork
    }
}

/// SAFETY (for the unsafe fns below): called on the UI thread with the app's own windows.
unsafe fn apply_layout(hwnd: HWND, layout: Layout) {
    unsafe {
        let w = work_area(hwnd);
        let dpi = GetDpiForWindow(hwnd).max(96) as i32;
        match layout {
            Layout::Full => {
                ShowWindow(hwnd, SW_MAXIMIZE);
            }
            Layout::Half => {
                ShowWindow(hwnd, SW_RESTORE);
                SetWindowPos(hwnd, null_mut(), w.left, w.top, (w.right - w.left) / 2, w.bottom - w.top, SWP_NOZORDER | SWP_NOACTIVATE);
            }
            Layout::Viewer => {
                ShowWindow(hwnd, SW_RESTORE);
                let (ww, wh) = ((1100 * dpi / 96).min(w.right - w.left), (820 * dpi / 96).min(w.bottom - w.top));
                let (x, y) = (w.left + (w.right - w.left - ww) / 2, w.top + (w.bottom - w.top - wh) / 2);
                SetWindowPos(hwnd, null_mut(), x, y, ww, wh, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }
    }
}

unsafe fn show(hwnd: HWND, visible: bool) {
    unsafe {
        let first = with_app(|a| {
            a.shown = visible;
            a.collector_shown();
            let first = visible && !a.layout_applied;
            if first {
                a.layout_applied = true;
            }
            (first, a.layout)
        });
        if visible {
            match first {
                Some((true, layout)) => apply_layout(hwnd, layout),
                _ => {
                    ShowWindow(hwnd, SW_SHOW);
                    if IsIconic(hwnd) != 0 {
                        ShowWindow(hwnd, SW_RESTORE);
                    }
                }
            }
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
            InvalidateRect(hwnd, null(), 0);
        } else {
            hide_bubble();
            ShowWindow(hwnd, SW_HIDE);
        }
    }
}

/// MainWindow.HideToTray, with the hint the first time.
unsafe fn hide_to_tray(hwnd: HWND) {
    unsafe {
        show(hwnd, false);
        let icon = with_app(|a| (!std::mem::replace(&mut a.hint_shown, true)).then(|| (a.tray_icon, a.tip.clone()))).flatten();
        if let Some((icon, tip)) = icon {
            let mut nid = tray_data(hwnd, icon, &tip);
            nid.uFlags |= NIF_INFO;
            for (dst, src) in nid.szInfoTitle.iter_mut().zip("IRON".encode_utf16()) {
                *dst = src;
            }
            for (dst, src) in nid.szInfo.iter_mut().zip(HINT.encode_utf16().take(255)) {
                *dst = src;
            }
            Shell_NotifyIconW(NIM_MODIFY, &nid);
        }
    }
}

/// Changes the icon, or adds it when the taskbar does not have it.
unsafe fn put_tray(hwnd: HWND, icon: HICON, tip: &str) {
    unsafe {
        let data = tray_data(hwnd, icon, tip);
        let added = Shell_NotifyIconW(NIM_MODIFY, &data) != 0 || Shell_NotifyIconW(NIM_ADD, &data) != 0;
        with_app(|a| a.tray_added = added);
    }
}

/// The notification area icon and its text follow the state and Windows' colour mode; nothing is sent while both stay.
unsafe fn update_tray(hwnd: HWND, light: Option<bool>) {
    unsafe {
        let changed = with_app(|a| {
            let status = alerts::status(a.phase(), a.gpu_hot.contains(&true), a.pins.alert);
            let signal = crate::shell::signals(&a.snap).2;
            let look = (alerts::tray_status(status.kind, signal), light.unwrap_or(a.tray_look.1));
            let tip = if a.sampled {
                crate::model::tooltip(&a.snap, if status.kind == StatusKind::Alert { status.text } else { signal.name() })
            } else {
                a.tip.clone()
            };
            if look == a.tray_look && tip == a.tip && a.tray_added {
                return None;
            }
            let mut old = null_mut();
            if look != a.tray_look {
                let icon = trayicon::load(look.0, look.1, trayicon::small_size());
                if !icon.is_null() {
                    old = std::mem::replace(&mut a.tray_icon, icon);
                    a.tray_look = look;
                }
            }
            a.tip = tip;
            Some((a.tray_icon, a.tip.clone(), old))
        })
        .flatten();
        if let Some((icon, tip, old)) = changed {
            put_tray(hwnd, icon, &tip);
            if !old.is_null() {
                DestroyIcon(old);
            }
        }
    }
}

unsafe fn cycle_layout(hwnd: HWND, to: Option<Layout>) {
    unsafe {
        let next = with_app(|a| {
            let next = to.unwrap_or(match a.layout {
                Layout::Viewer => Layout::Half,
                Layout::Half => Layout::Full,
                Layout::Full => Layout::Viewer,
            });
            a.layout = next;
            a.settings.half_width = next == Layout::Half;
            a.settings.start_maximized = next == Layout::Full;
            a.mark_dirty();
            next
        });
        if let Some(l) = next {
            apply_layout(hwnd, l);
        }
    }
}

unsafe fn tray_menu(hwnd: HWND) {
    unsafe {
        let menu = CreatePopupMenu();
        for (id, label) in [(MENU_OPEN, "IRON 열기"), (MENU_POPUP, "트레이 팝업")] {
            let w = wide(label);
            AppendMenuW(menu, MF_STRING, id, w.as_ptr());
        }
        AppendMenuW(menu, MF_SEPARATOR, 0, null());
        let exit = wide("완전 종료");
        AppendMenuW(menu, MF_STRING, MENU_EXIT, exit.as_ptr());
        let mut pt = POINT { x: 0, y: 0 };
        GetCursorPos(&mut pt);
        SetForegroundWindow(hwnd); // so the menu closes when the user clicks elsewhere
        let cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, null());
        DestroyMenu(menu);
        match cmd as usize {
            MENU_OPEN => show(hwnd, true),
            MENU_POPUP => open_popup(hwnd),
            MENU_EXIT => {
                DestroyWindow(hwnd);
            }
            _ => {}
        }
    }
}

// ---- tray popup ----

unsafe fn popup_rect(main: HWND) -> RECT {
    unsafe {
        let (dpi, (wdip, hdip)) = with_app(|a| (a.fonts.dpi as i32, screens::popup_size_dip(&a.snap, &a.effective_settings()))).unwrap_or((96, (408.0, 414.0)));
        let (w, h) = ((wdip * dpi as f32 / 96.0).round() as i32, (hdip * dpi as f32 / 96.0).round() as i32);
        let id = NOTIFYICONIDENTIFIER { cbSize: size_of::<NOTIFYICONIDENTIFIER>() as u32, hWnd: main, uID: 1, guidItem: std::mem::zeroed() };
        let mut icon = RECT::default();
        let anchor = if Shell_NotifyIconGetRect(&id, &mut icon) == 0 {
            POINT { x: (icon.left + icon.right) / 2, y: icon.top }
        } else {
            let mut p = POINT { x: 0, y: 0 };
            GetCursorPos(&mut p);
            p
        };
        let mon = MonitorFromPoint(anchor, MONITOR_DEFAULTTONEAREST);
        let mut mi: MONITORINFO = std::mem::zeroed();
        mi.cbSize = size_of::<MONITORINFO>() as u32;
        GetMonitorInfoW(mon, &mut mi);
        let wa = mi.rcWork;
        let gap = 8 * dpi / 96;
        let x = (anchor.x - w / 2).clamp(wa.left + gap, wa.right - w - gap);
        let y = if anchor.y > (wa.top + wa.bottom) / 2 { wa.bottom - h - gap } else { wa.top + gap };
        RECT { left: x, top: y, right: x + w, bottom: y + h }
    }
}

unsafe fn open_popup(main: HWND) {
    unsafe {
        if let Some(p) = with_app(|a| a.popup).filter(|p| !p.is_null()) {
            SetForegroundWindow(p);
            return;
        }
        let r = popup_rect(main);
        let class = wide(POPUP_CLASS);
        let p = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, class.as_ptr(), null(), WS_POPUP, r.left, r.top, r.right - r.left, r.bottom - r.top,
            null_mut(), null_mut(), GetModuleHandleW(null()), null());
        if p.is_null() {
            return;
        }
        with_app(|a| {
            a.popup = p;
            a.collector_shown(); // the popup shows the top processes: read them while it is open
        });
        ShowWindow(p, SW_SHOW);
        SetForegroundWindow(p);
    }
}

unsafe fn close_popup() {
    unsafe {
        if let Some(p) = with_app(|a| a.popup).filter(|p| !p.is_null()) {
            DestroyWindow(p);
        }
    }
}

/// A click in the popup: it closes, and every action but the close key opens the window on it.
unsafe fn popup_hit(popup: HWND, hit: Hit) {
    unsafe {
        let main = with_app(|a| a.main).unwrap_or(null_mut());
        DestroyWindow(popup);
        if hit != Hit::ClosePopup {
            on_hit(main, hit);
            if hit != Hit::OpenWindow {
                on_hit(main, Hit::OpenWindow);
            }
        }
    }
}

// ---- screen readers and automation (acc.rs) ----

/// The first client: a COM apartment for its calls, and a paint that lists the items.
unsafe fn listen(hwnd: HWND, lparam: LPARAM) {
    unsafe {
        if lparam as i32 != OBJID_CLIENT || with_app(|a| std::mem::replace(&mut a.accessible, true)) != Some(false) {
            return;
        }
        CoInitializeEx(null(), COINIT_APARTMENTTHREADED as u32);
        let popup = with_app(|a| a.popup).unwrap_or(null_mut());
        for w in [hwnd, popup] {
            if !w.is_null() {
                InvalidateRect(w, null(), 0);
                UpdateWindow(w);
            }
        }
    }
}

/// What a window shows, for acc.rs; None while the app is busy.
pub fn accessible_items<R>(hwnd: HWND, f: impl FnOnce(&[Item]) -> R) -> Option<R> {
    with_app(|a| f(if hwnd == a.main { &a.items } else { &a.popup_items }))
}

/// A client pressed something: done after its call has returned.
pub fn accessible_action(hwnd: HWND, hit: Hit) {
    if with_app(|a| a.action = Some(hit)).is_some() {
        // SAFETY: one of the app's windows.
        unsafe { PostMessageW(hwnd, ACTION_MESSAGE, 0, 0) };
    }
}

unsafe extern "system" fn popup_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    // SAFETY: Windows calls this on the UI thread with the popup window.
    unsafe {
        match msg {
            WM_PAINT => {
                buffered_paint(hwnd, |hdc, w, h| {
                    with_app(|a| {
                        let s = a.effective_settings();
                        let view = View { pointer: a.pointer_in(hwnd), ..a.view(&s, &a.snap) };
                        let (targets, tips, words) = screens::draw_popup(hdc, w, h, &a.fonts, &view);
                        let items = if a.accessible { acc::items(&targets, &tips, &words, &view, true) } else { Vec::new() };
                        (a.popup_targets, a.popup_tips, a.popup_items) = (targets, tips, items);
                    });
                });
                pointer_changed(hwnd, false);
                0
            }
            WM_ERASEBKGND => 1,
            WM_MOUSEMOVE => {
                pointer_moved(hwnd, hwnd, point(lparam));
                0
            }
            WM_MOUSELEAVE => {
                pointer_left(hwnd);
                0
            }
            WM_SETCURSOR if set_hand(hwnd, wparam, lparam) => 1,
            WM_LBUTTONDOWN => {
                let (x, y) = point(lparam);
                if let Some(hit) = with_app(|a| ui::hit_at(&a.popup_targets, x, y)).flatten() {
                    popup_hit(hwnd, hit);
                }
                0
            }
            ACTION_MESSAGE => {
                if let Some(hit) = with_app(|a| a.action.take()).flatten() {
                    popup_hit(hwnd, hit);
                }
                0
            }
            WM_GETOBJECT => {
                listen(hwnd, lparam);
                acc::get_object(hwnd, wparam, lparam).unwrap_or_else(|| DefWindowProcW(hwnd, msg, wparam, lparam))
            }
            WM_KEYDOWN => {
                match wparam as u16 {
                    VK_ESCAPE | 0x54 => {
                        DestroyWindow(hwnd);
                    }
                    0x47 => {
                        let main = with_app(|a| a.main).unwrap_or(null_mut());
                        DestroyWindow(hwnd);
                        on_hit(main, Hit::OpenTrends);
                    }
                    _ => {}
                }
                0
            }
            WM_ACTIVATE => {
                if (wparam & 0xffff) as u32 == WA_INACTIVE {
                    DestroyWindow(hwnd);
                }
                0
            }
            WM_DESTROY => {
                hide_bubble();
                with_app(|a| {
                    a.popup = null_mut();
                    a.popup_targets.clear();
                    a.popup_tips.clear();
                    if a.pointer.is_some_and(|p| p.0 == hwnd) {
                        a.pointer = None;
                        a.hot = (None, None);
                    }
                    a.collector_shown();
                });
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }
}

// ---- pointer: highlights, hand cursor, tooltips ----

/// The client point of a mouse message.
fn point(lparam: LPARAM) -> (i32, i32) {
    ((lparam & 0xffff) as i16 as i32, ((lparam >> 16) & 0xffff) as i16 as i32)
}

/// The pointer moved in `from` (the window itself, or its search box) to a point in `hwnd`.
unsafe fn pointer_moved(hwnd: HWND, from: HWND, at: (i32, i32)) {
    unsafe {
        // Windows also sends this without a move (a window shown under the pointer)
        if with_app(|a| a.pointer == Some((hwnd, at.0, at.1))) != Some(false) {
            return;
        }
        let mut t = TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: from, dwHoverTime: 0 };
        TrackMouseEvent(&mut t);
        with_app(|a| a.pointer = Some((hwnd, at.0, at.1)));
        pointer_changed(hwnd, true);
    }
}

/// The pointer left the window (`hwnd`) or its search box, unless it only went from one to the other.
unsafe fn pointer_left(hwnd: HWND) {
    unsafe {
        let mut p = POINT { x: 0, y: 0 };
        GetCursorPos(&mut p);
        let now = WindowFromPoint(p);
        let still = with_app(|a| a.pointer.is_none_or(|q| q.0 != hwnd) || now == hwnd || (hwnd == a.main && now == a.search)).unwrap_or(true);
        if !still {
            with_app(|a| a.pointer = None);
            pointer_changed(hwnd, true);
        }
    }
}

/// Looks up what is under the pointer now. Something else: redraw for the highlight (not from a paint, which drew it
/// already), close the tooltip and wait for the next one.
unsafe fn pointer_changed(hwnd: HWND, redraw: bool) {
    unsafe {
        let Some((main, moved, new_tip, has_tip)) = with_app(|a| {
            let hot = a.under_pointer();
            let new_tip = hot.1.map(|t| t.1) != a.hot.1.map(|t| t.1);
            let moved = hot != a.hot;
            a.hot = hot;
            (a.main, moved, new_tip, hot.1.is_some())
        }) else {
            return;
        };
        if moved && redraw {
            InvalidateRect(hwnd, null(), 0);
        }
        if new_tip {
            hide_bubble();
            if has_tip {
                let soon = with_app(|a| a.bubble_closed.is_some_and(|t| t.elapsed() < BUBBLE_BETWEEN)).unwrap_or(false);
                SetTimer(main, BUBBLE_TIMER, if soon { USER_TIMER_MINIMUM } else { BUBBLE_DELAY }, None);
            }
        }
    }
}

/// Closes the tooltip or forgets the one that was due (a click, a key, the wheel, leaving).
unsafe fn hide_bubble() {
    unsafe {
        let Some((main, window)) = with_app(|a| {
            let shown = a.bubble_text.take().is_some();
            if shown {
                a.bubble_closed = Some(Instant::now());
            }
            (a.main, shown.then_some(a.bubble))
        }) else {
            return;
        };
        KillTimer(main, BUBBLE_TIMER);
        if let Some(w) = window {
            ShowWindow(w, SW_HIDE);
        }
    }
}

/// How far below its hot spot the pointer's picture reaches (WPF's GetMouseCursorSize).
unsafe fn cursor_below() -> i32 {
    unsafe {
        let mut info: ICONINFO = std::mem::zeroed();
        if GetIconInfo(GetCursor(), &mut info) == 0 {
            return 16;
        }
        let mut below = 16;
        let mut bm: BITMAP = std::mem::zeroed();
        if GetObjectW(info.hbmMask as HGDIOBJ, size_of::<BITMAP>() as i32, &mut bm as *mut _ as *mut _) != 0 && bm.bmWidthBytes > 0 {
            let row = bm.bmWidthBytes as usize;
            let mut bits = vec![0u8; row * bm.bmHeight as usize];
            let read = GetBitmapBits(info.hbmMask, bits.len() as i32, bits.as_mut_ptr() as *mut _);
            // without a color bitmap the XOR mask follows the AND mask
            let xor = info.hbmColor.is_null();
            let rows = bm.bmHeight as usize / if xor { 2 } else { 1 };
            if read as usize == bits.len() {
                let drawn = |y: usize| bits[y * row..][..row].iter().any(|b| *b != 0xff) || xor && bits[(y + rows) * row..][..row].iter().any(|b| *b != 0);
                below = (0..rows).rev().find(|y| drawn(*y)).map_or(rows, |y| y + 1) as i32 - info.yHotspot as i32;
            }
        }
        for b in [info.hbmMask, info.hbmColor] {
            if !b.is_null() {
                DeleteObject(b as HGDIOBJ);
            }
        }
        below.max(0)
    }
}

/// Shows the tooltip of what is under the pointer, below the pointer (above it when there is no room), or gives the
/// one that shows its new text, where it is.
unsafe fn show_bubble(refresh: bool) {
    unsafe {
        let Some((window, old, text)) = with_app(|a| (a.bubble, a.bubble_text.clone(), a.hot_text())) else { return };
        if refresh && (old.is_none() || old == text) {
            return;
        }
        let Some(text) = text.filter(|t| !t.is_empty()) else {
            hide_bubble();
            return;
        };
        let window = if window.is_null() {
            let class = wide(BUBBLE_CLASS);
            let w = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT, class.as_ptr(), null(), WS_POPUP, 0, 0, 1, 1,
                null_mut(), null_mut(), GetModuleHandleW(null()), null());
            if w.is_null() {
                return;
            }
            with_app(|a| a.bubble = w);
            w
        } else {
            window
        };
        let hdc = GetDC(window);
        let (w, h) = with_app(|a| screens::tip_size(hdc, &a.fonts, &text)).unwrap_or((1, 1));
        ReleaseDC(window, hdc);
        with_app(|a| a.bubble_text = Some(text));
        let mut mi: MONITORINFO = std::mem::zeroed();
        mi.cbSize = size_of::<MONITORINFO>() as u32;
        let (at, above) = if refresh {
            let mut r = RECT::default();
            GetWindowRect(window, &mut r);
            (POINT { x: r.left, y: r.top }, r.bottom)
        } else {
            let mut p = POINT { x: 0, y: 0 };
            GetCursorPos(&mut p);
            (POINT { x: p.x, y: p.y + 1 + cursor_below() }, p.y - 1)
        };
        GetMonitorInfoW(MonitorFromPoint(at, MONITOR_DEFAULTTONEAREST), &mut mi);
        let m = mi.rcMonitor;
        let x = at.x.min(m.right - w).max(m.left);
        let y = if at.y + h > m.bottom { above - h } else { at.y }.max(m.top);
        SetWindowPos(window, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        InvalidateRect(window, null(), 0);
    }
}

unsafe extern "system" fn bubble_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    // SAFETY: Windows calls this on the UI thread with the tooltip window.
    unsafe {
        match msg {
            WM_PAINT => {
                buffered_paint(hwnd, |hdc, w, h| {
                    with_app(|a| {
                        if let Some(t) = &a.bubble_text {
                            screens::draw_tip(hdc, 0, 0, (w, h), &a.fonts, t);
                        }
                    });
                });
                0
            }
            WM_ERASEBKGND => 1,
            // the pointer goes through it
            WM_NCHITTEST => HTTRANSPARENT as LRESULT,
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }
}

/// WM_SETCURSOR: the hand where IRON shows one. False leaves it to Windows (the arrow, the frame, the text boxes).
unsafe fn set_hand(hwnd: HWND, wparam: WPARAM, lparam: LPARAM) -> bool {
    unsafe {
        if wparam as HWND != hwnd || (lparam & 0xffff) as u32 != HTCLIENT {
            return false;
        }
        let mut p = POINT { x: 0, y: 0 };
        GetCursorPos(&mut p);
        ScreenToClient(hwnd, &mut p);
        let hand = with_app(|a| {
            let (targets, tips, popup) = if hwnd == a.main { (&a.frame.targets, &a.frame.tips, false) } else { (&a.popup_targets, &a.popup_tips, true) };
            ui::hit_at(targets, p.x, p.y).is_some_and(|h| crate::tips::hand(h, ui::tip_at(tips, targets, p.x, p.y).map(|t| t.1), popup))
        })
        .unwrap_or(false);
        if hand {
            SetCursor(LoadCursorW(null_mut(), IDC_HAND));
        }
        hand
    }
}

/// IRON's TracePlot: while the button is down on the traces the time follows the pointer.
unsafe fn drag_trend(hwnd: HWND, x: i32) {
    unsafe {
        let changed = with_app(|a| {
            let near = |(l, _, r, _): (i32, i32, i32, i32)| if x < l { l - x } else { (x - r + 1).max(0) };
            let slots = a.frame.targets.iter().filter_map(|(r, h)| if let Hit::TrendAt(i) = h { Some((near(*r), *i)) } else { None });
            let Some((_, i)) = slots.min() else { return false };
            std::mem::replace(&mut a.ui.trend_index, i) != i
        });
        if changed == Some(true) {
            InvalidateRect(hwnd, null(), 0);
        }
    }
}

// ---- input ----

unsafe fn on_hit(hwnd: HWND, hit: Hit) {
    unsafe {
        let mut need_show = false;
        let mut layout = None;
        let mut hide = false;
        let mut clear_search = false;
        let mut resync = None;
        with_app(|a| match hit {
            Hit::Tab(t) => a.set_tab(t),
            Hit::Header(f, gpu) => a.ui.click_header(f, gpu),
            Hit::Row(pid) => {
                // IRON: a click selects; the inspector opens and closes with its own key
                a.ui.selected = Some(pid);
            }
            Hit::Filter(f) => {
                a.ui.set_filter(f);
                a.pending_filter = None;
                a.settings.process_filter = f
                    .and_then(|l| procview::slots(&a.snap.procs).into_iter().find(|s| s.luid == l))
                    .map_or(settings::ALL.to_string(), |s| s.name);
                a.mark_dirty();
            }
            Hit::ClearSearch => clear_search = true,
            Hit::ToggleDetail => a.ui.detail_open = !a.ui.detail_open,
            Hit::Setting(ui::SettingAction::Diagnostics) => a.ui.diagnostics_open = !a.ui.diagnostics_open,
            Hit::Setting(act) => {
                if let Some(f) = match act {
                    ui::SettingAction::GpuLimitDefault => Some(crate::numeric::Field::GpuLimit),
                    ui::SettingAction::PinLimitDefault => Some(crate::numeric::Field::PinLimit),
                    ui::SettingAction::TariffClear => Some(crate::numeric::Field::Tariff),
                    _ => None,
                } {
                    resync = Some(f);
                }
                if ui::apply(&mut a.settings, act) {
                    if matches!(act, ui::SettingAction::ShowExternal) {
                        a.external_override = None;
                    }
                    a.sync_readers();
                    if matches!(act, ui::SettingAction::Flux) {
                        a.update_flux();
                    }
                    if let (ui::SettingAction::Refresh(_), Some(c)) = (act, &a.collector) {
                        c.set_interval(Duration::from_millis(a.settings.refresh_interval_ms as u64));
                    }
                    if matches!(act, ui::SettingAction::GpuLimit(_) | ui::SettingAction::GpuLimitDefault | ui::SettingAction::PinLimit(_) | ui::SettingAction::PinLimitDefault) {
                        let s = a.snap.clone();
                        let limit = a.settings.gpu_temperature_limit_c;
                        a.gpu_hot = s.gpus.iter().map(|g| alerts::is_hot(g.temp_c.map(f64::from), limit)).collect();
                    }
                    a.mark_dirty();
                }
                if !ui::tabs(a.show_external()).contains(&a.ui.tab) {
                    a.ui.tab = Tab::Settings;
                }
            }
            Hit::OpenProcesses => a.set_tab(Tab::Processes),
            Hit::Status => {
                // IRON's OpenDiagnostics
                a.set_tab(Tab::Settings);
                a.ui.diagnostics_open = true;
            }
            Hit::LayoutCycle => layout = Some(None),
            Hit::HideToTray => hide = true,
            Hit::OpenProcess(pid, luid) => {
                a.set_tab(Tab::Processes);
                let slots = procview::slots(&a.snap.procs);
                a.ui.set_filter(slots.iter().find(|s| s.luid == luid).map(|s| s.luid));
                a.ui.search.clear();
                clear_search = true;
                a.ui.selected = Some(pid);
                a.ui.detail_open = true;
                a.reveal = true;
                need_show = true;
            }
            Hit::OpenWindow => need_show = true,
            Hit::ClosePopup => {}
            Hit::OpenGpu(index) => {
                a.set_tab(Tab::Processes);
                let name = a.snap.gpus.iter().find(|g| g.index == index).map(|g| crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone()));
                let slots = procview::slots(&a.snap.procs);
                if let Some(slot) = name.and_then(|n| slots.into_iter().find(|s| s.name.eq_ignore_ascii_case(&n))) {
                    a.ui.set_filter(Some(slot.luid));
                }
            }
            Hit::OpenTrends => {
                a.set_tab(Tab::Trends);
                need_show = true;
            }
            Hit::TrendMetric(m) => {
                a.ui.trend_metric = m;
                a.ui.trend_thermal = false;
            }
            Hit::TrendThermal => {
                // IRON's ShowTemperatures: the CPU and DIMM rows, at now
                a.ui.trend_thermal = true;
                a.ui.trend_metric = ui::Metric::Temperature;
                a.ui.trend_index = 60;
                if a.ui.tab != Tab::Trends {
                    a.set_tab(Tab::Trends);
                }
            }
            Hit::TrendStep(d) => a.ui.trend_step(d),
            Hit::TrendAt(i) => a.ui.trend_index = i,
        });
        if let Some(f) = resync {
            sync_field(f);
        }
        if clear_search && let Some(s) = with_app(|a| a.search) {
            SetWindowTextW(s, wide("").as_ptr());
        }
        if let Some(to) = layout {
            cycle_layout(hwnd, to);
        }
        if hide {
            hide_to_tray(hwnd);
        }
        if need_show {
            show(hwnd, true);
        }
        InvalidateRect(hwnd, null(), 0);
    }
}

/// Keys of the main window (and those the search box passes up). Returns true when handled.
unsafe fn on_key(hwnd: HWND, vk: u16, from_search: bool) -> bool {
    unsafe {
        let ctrl = GetKeyState(VK_CONTROL as i32) < 0;
        let shift = GetKeyState(VK_SHIFT as i32) < 0;
        let digit = (0x30..=0x39).contains(&vk).then(|| (vk - 0x30) as usize);
        if ctrl {
            match (vk, digit) {
                (_, Some(0)) => cycle_layout(hwnd, Some(Layout::Viewer)),
                (_, Some(n)) => {
                    with_app(|a| {
                        if let Some(t) = ui::shortcut_tabs(a.show_external()).get(n - 1) {
                            a.set_tab(*t);
                        }
                    });
                }
                (0x46, _) => focus_search(hwnd), // Ctrl+F
                _ => return false,
            }
            InvalidateRect(hwnd, null(), 0);
            return true;
        }
        let in_table = with_app(|a| matches!(a.ui.tab, Tab::Processes | Tab::Overview)).unwrap_or(false);
        let in_trend = with_app(|a| a.ui.tab == Tab::Trends).unwrap_or(false);
        match vk {
            // IRON: ← → a second, Home the start, End now; Esc back to the page before
            VK_LEFT | VK_RIGHT | VK_HOME | VK_END if in_trend && !from_search => {
                with_app(|a| {
                    a.ui.trend_step(match vk {
                        VK_LEFT => -1,
                        VK_RIGHT => 1,
                        VK_HOME => i32::MIN,
                        _ => i32::MAX,
                    })
                });
            }
            VK_ESCAPE if in_trend && with_app(|a| a.popup.is_null()).unwrap_or(true) => {
                with_app(|a| {
                    let t = a.prev_tab;
                    a.set_tab(t);
                });
            }
            VK_ESCAPE => {
                let had_popup = with_app(|a| !a.popup.is_null()).unwrap_or(false);
                if had_popup {
                    close_popup();
                } else {
                    let cleared = with_app(|a| {
                        let had_search = !a.ui.search.is_empty();
                        (a.ui.escape(), had_search)
                    });
                    if let (Some((_, true)), Some(s)) = (cleared, with_app(|a| a.search)) {
                        SetWindowTextW(s, wide("").as_ptr());
                    }
                    if from_search {
                        SetFocus(hwnd);
                    }
                }
            }
            VK_UP | VK_DOWN | VK_HOME | VK_END | VK_PRIOR | VK_NEXT if in_table => {
                with_app(|a| {
                    let page = a.frame.visible_rows.max(1) as i32;
                    let delta = match vk {
                        VK_UP => -1,
                        VK_DOWN => 1,
                        VK_HOME => i32::MIN,
                        VK_END => i32::MAX,
                        VK_PRIOR => -page,
                        _ => page,
                    };
                    let pids = a.frame.table_pids.clone();
                    a.ui.move_selection(&pids, delta, a.frame.visible_rows);
                });
            }
            VK_RETURN if in_table => {
                with_app(|a| {
                    if a.ui.selected.is_none() {
                        let pids = a.frame.table_pids.clone();
                        a.ui.move_selection(&pids, 1, a.frame.visible_rows);
                    } else {
                        a.ui.detail_open = !a.ui.detail_open;
                    }
                });
                if from_search {
                    SetFocus(hwnd);
                }
            }
            _ if from_search => return false,
            VK_OEM_2 if !shift => focus_search(hwnd), // '/'
            VK_OEM_4 | VK_OEM_6 => {
                let step = if vk == VK_OEM_4 { -1 } else { 1 };
                with_app(|a| {
                    let slots = procview::slots(&a.snap.procs);
                    a.ui.cycle_filter(&slots, step);
                });
            }
            0x30 => {
                with_app(|a| a.ui.set_filter(None));
            }
            0x47 => {
                // G: the trend analysis, and back
                with_app(|a| {
                    let t = if a.ui.tab == Tab::Trends { a.prev_tab } else { Tab::Trends };
                    a.set_tab(t);
                });
            }
            0x54 => open_popup(hwnd), // T
            _ => return false,
        }
        InvalidateRect(hwnd, null(), 0);
        true
    }
}

unsafe fn focus_search(hwnd: HWND) {
    unsafe {
        with_app(|a| a.set_tab(Tab::Processes));
        place_search(hwnd);
        if let Some(s) = with_app(|a| a.search) {
            SetFocus(s);
            SendMessageW(s, EM_SETSEL, 0, -1);
        }
    }
}

/// Puts the search box where the last paint left room for it (wherever the process pane shows).
unsafe fn place_search(hwnd: HWND) {
    unsafe {
        let Some((s, r, on, px, mut font)) = with_app(|a| {
            let px = (a.frame.search_size * a.fonts.dpi as f64 / 96.0).round() as i32;
            (a.search, a.frame.search, matches!(a.ui.tab, Tab::Processes | Tab::Overview), px, a.search_font)
        }) else {
            return;
        };
        match r.filter(|_| on) {
            Some(r) => {
                if font.0 != px {
                    let old = font.2;
                    let new = crate::paint::search_font(px);
                    let hdc = GetDC(s);
                    let before = SelectObject(hdc, new as HGDIOBJ);
                    let mut tm: TEXTMETRICW = std::mem::zeroed();
                    GetTextMetricsW(hdc, &mut tm);
                    SelectObject(hdc, before);
                    ReleaseDC(s, hdc);
                    font = (px, tm.tmHeight, new);
                    with_app(|a| a.search_font = font);
                    SendMessageW(s, WM_SETFONT, new as WPARAM, 1);
                    // WPF's text box writes 2 DIP in, where the hint is
                    let margin = with_app(|a| a.fonts.dpi as isize * 2 / 96).unwrap_or(2);
                    SendMessageW(s, EM_SETMARGINS, EC_LEFTMARGIN as WPARAM, margin);
                    if !old.is_null() {
                        DeleteObject(old as HGDIOBJ);
                    }
                }
                // an edit box writes at its top: as tall as its line, in the middle
                let h = font.1.min(r.bottom - r.top);
                let y = r.top + (r.bottom - r.top - h) / 2;
                SetWindowPos(s, null_mut(), r.left, y, r.right - r.left, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            None => {
                if GetFocus() == s {
                    SetFocus(hwnd);
                }
                ShowWindow(s, SW_HIDE);
            }
        }
    }
}

/// Puts the number boxes where the last paint drew them (the settings and power pages; hidden elsewhere).
unsafe fn place_fields() {
    unsafe {
        let Some((fields, rects)) = with_app(|a| (a.fields, a.frame.fields)) else { return };
        for (f, r) in fields.iter().zip(rects) {
            match r {
                Some(r) => {
                    SetWindowPos(*f, null_mut(), r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                }
                None => {
                    if GetFocus() == *f {
                        SetFocus(GetParent(*f));
                    }
                    ShowWindow(*f, SW_HIDE);
                }
            }
        }
    }
}

/// Sets a number box's text to the value in effect and clears its error (after a default or clear button).
unsafe fn sync_field(f: crate::numeric::Field) {
    unsafe {
        let Some((h, text)) = with_app(|a| {
            a.field_errors[f.index()] = None;
            (a.fields[f.index()], f.text(&a.settings))
        }) else {
            return;
        };
        SetWindowTextW(h, wide(&text).as_ptr());
    }
}

/// A number box changed or took or lost the focus: IRON's NumericSetting applies a valid text at once, keeps the last
/// valid value otherwise and says why.
unsafe fn on_field(hwnd: HWND, index: usize, code: u32, edit: HWND) {
    unsafe {
        let field = crate::numeric::FIELDS[index];
        match code {
            EN_SETFOCUS => {
                with_app(|a| a.focused_field = Some(index));
            }
            EN_KILLFOCUS => {
                with_app(|a| a.focused_field = None);
            }
            EN_CHANGE => {
                let mut buf = [0u16; 32];
                let n = GetWindowTextW(edit, buf.as_mut_ptr(), buf.len() as i32).max(0) as usize;
                let text = String::from_utf16_lossy(&buf[..n]);
                let current = with_app(|a| field.current(&a.settings).unwrap_or(field.spec().default)).unwrap_or(field.spec().default);
                let act = match field.spec().validate(&text, current) {
                    Err(why) => {
                        with_app(|a| a.field_errors[index] = Some(why));
                        None
                    }
                    Ok(value) => {
                        with_app(|a| a.field_errors[index] = None);
                        match (field, value) {
                            (crate::numeric::Field::Tariff, None) => Some(ui::SettingAction::TariffClear),
                            (_, None) => None,
                            (crate::numeric::Field::Interval, Some(v)) => Some(ui::SettingAction::Refresh(v)),
                            (crate::numeric::Field::PinLimit, Some(v)) => Some(ui::SettingAction::PinLimit(v)),
                            (crate::numeric::Field::GpuLimit, Some(v)) => Some(ui::SettingAction::GpuLimit(v)),
                            (crate::numeric::Field::Tariff, Some(v)) => Some(ui::SettingAction::Tariff(v)),
                        }
                    }
                };
                if let Some(act) = act
                    && with_app(|a| {
                        let mut s = a.settings.clone();
                        ui::apply(&mut s, act)
                    })
                    .unwrap_or(false)
                {
                    on_hit(hwnd, Hit::Setting(act));
                }
            }
            _ => return,
        }
        InvalidateRect(hwnd, null(), 0);
    }
}

unsafe extern "system" fn search_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM, _id: usize, _data: usize) -> LRESULT {
    // SAFETY: the subclassed search box on the UI thread.
    unsafe {
        let parent = GetParent(hwnd);
        match msg {
            WM_MOUSEMOVE => {
                let (x, y) = point(lparam);
                let mut p = POINT { x, y };
                MapWindowPoints(hwnd, parent, &mut p, 1);
                pointer_moved(parent, hwnd, (p.x, p.y));
            }
            WM_MOUSELEAVE => pointer_left(parent),
            WM_PAINT if GetWindowTextLengthW(hwnd) == 0 => {
                // IRON's hint lies under the empty box: this one covers the hint drawn below it, so it draws it itself
                let r = DefSubclassProc(hwnd, msg, wparam, lparam);
                HideCaret(hwnd);
                let hdc = GetDC(hwnd);
                let mut rc = RECT::default();
                GetClientRect(hwnd, &mut rc);
                with_app(|a| crate::pane::search_hint(&crate::ink::Ink::new(hdc, a.fonts.dpi, &a.fonts.cache), rc.bottom, a.frame.search_size));
                ReleaseDC(hwnd, hdc);
                ShowCaret(hwnd);
                return r;
            }
            WM_LBUTTONDOWN | WM_RBUTTONDOWN => hide_bubble(),
            WM_KEYDOWN => {
                hide_bubble();
                let vk = wparam as u16;
                let pass = matches!(vk, VK_ESCAPE | VK_UP | VK_DOWN | VK_RETURN | VK_PRIOR | VK_NEXT) || GetKeyState(VK_CONTROL as i32) < 0 && vk != 0x41 && vk != 0x43 && vk != 0x56 && vk != 0x58;
                if pass && on_key(parent, vk, true) {
                    return 0;
                }
            }
            // no beep for the keys handled above
            WM_CHAR if matches!(wparam as u32, 0x1b | 0x0d) => return 0,
            _ => {}
        }
        DefSubclassProc(hwnd, msg, wparam, lparam)
    }
}

// ---- painting ----

unsafe fn buffered_paint(hwnd: HWND, draw: impl FnOnce(HDC, i32, i32)) {
    unsafe {
        let mut ps: PAINTSTRUCT = std::mem::zeroed();
        let hdc = BeginPaint(hwnd, &mut ps);
        let mut rc = RECT::default();
        GetClientRect(hwnd, &mut rc);
        let (w, h) = (rc.right - rc.left, rc.bottom - rc.top);
        if w > 0 && h > 0 {
            // draw off screen and copy once, so the window never flickers
            let mem = CreateCompatibleDC(hdc);
            let bmp = CreateCompatibleBitmap(hdc, w, h);
            let old = SelectObject(mem, bmp as HGDIOBJ);
            draw(mem, w, h);
            BitBlt(hdc, 0, 0, w, h, mem, 0, 0, SRCCOPY);
            SelectObject(mem, old);
            DeleteObject(bmp as HGDIOBJ);
            DeleteDC(mem);
        }
        EndPaint(hwnd, &ps);
    }
}

unsafe fn paint_main(hwnd: HWND) {
    unsafe {
        buffered_paint(hwnd, |hdc, w, h| {
            with_app(|a| {
                let s = a.effective_settings();
                let flux = a.flux_snapshot();
                let view = View { pointer: a.pointer_in(hwnd), ..a.view(&s, flux.as_ref().unwrap_or(&a.snap)) };
                let mut frame = screens::draw(hdc, w, h, &a.fonts, &view);
                let items = if a.accessible { acc::of_frame(&frame, &view) } else { Vec::new() };
                frame.words = Vec::new();
                a.items = items;
                if frame.selected.is_some() {
                    a.ui.selected = frame.selected; // IRON selects the first row when the selection is gone
                }
                a.frame = frame;
            });
        });
        pointer_changed(hwnd, false);
        let retitle = with_app(|a| {
            let tab = a.ui.tab;
            (a.captioned.replace(tab) != Some(tab)).then(|| caption(tab, a.demo))
        });
        if let Some(t) = retitle.flatten() {
            SetWindowTextW(hwnd, wide(&t).as_ptr());
        }
        place_search(hwnd);
        place_fields();
        // after the table order is known: bring the selected row into view (from the tray popup)
        let again = with_app(|a| {
            if !a.reveal {
                return false;
            }
            a.reveal = false;
            let Some(i) = a.ui.selected.and_then(|p| a.frame.table_pids.iter().position(|x| *x == p)) else { return false };
            let before = a.ui.scroll;
            a.ui.ensure_visible(i, a.frame.visible_rows);
            a.ui.scroll != before
        });
        if again == Some(true) {
            InvalidateRect(hwnd, null(), 0);
        }
    }
}

unsafe extern "system" fn wndproc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    // SAFETY: Windows calls this on the UI thread with this app's window.
    unsafe {
        if let Some(created) = with_app(|a| a.taskbar_created)
            && created != 0
            && msg == created
        {
            // Explorer restarted: the icon must be added again
            if let Some((icon, tip)) = with_app(|a| (a.tray_icon, a.tip.clone())) {
                put_tray(hwnd, icon, &tip);
            }
            return 0;
        }
        match msg {
            SAMPLE_MESSAGE => {
                let update = with_app(|a| {
                    if !a.take() {
                        return None;
                    }
                    Some((a.shown, a.popup))
                })
                .flatten();
                if let Some((shown, popup)) = update {
                    update_tray(hwnd, None);
                    if shown {
                        InvalidateRect(hwnd, null(), 0);
                    }
                    if !popup.is_null() {
                        let r = popup_rect(hwnd);
                        SetWindowPos(popup, null_mut(), r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE);
                        InvalidateRect(popup, null(), 0);
                    }
                    show_bubble(true);
                }
                0
            }
            TRAY_MESSAGE => {
                match lparam as u32 {
                    WM_LBUTTONUP => {
                        // a shown window comes to the front (or out of the taskbar); a hidden one opens the popup
                        if IsWindowVisible(hwnd) != 0 {
                            show(hwnd, true);
                        } else {
                            open_popup(hwnd);
                        }
                    }
                    WM_LBUTTONDBLCLK => show(hwnd, true),
                    WM_RBUTTONUP => tray_menu(hwnd),
                    _ => {}
                }
                0
            }
            ACTION_MESSAGE => {
                if let Some(hit) = with_app(|a| a.action.take()).flatten() {
                    on_hit(hwnd, hit);
                }
                0
            }
            WM_GETOBJECT => {
                listen(hwnd, lparam);
                acc::get_object(hwnd, wparam, lparam).unwrap_or_else(|| DefWindowProcW(hwnd, msg, wparam, lparam))
            }
            SHOW_MESSAGE => {
                show(hwnd, true);
                0
            }
            WM_TIMER if wparam == EXIT_TIMER => {
                KillTimer(hwnd, EXIT_TIMER);
                DestroyWindow(hwnd);
                0
            }
            WM_TIMER if wparam == BUBBLE_TIMER => {
                KillTimer(hwnd, BUBBLE_TIMER);
                show_bubble(false);
                0
            }
            WM_TIMER if wparam == SAVE_TIMER => {
                KillTimer(hwnd, SAVE_TIMER);
                with_app(App::save);
                0
            }
            WM_PAINT => {
                paint_main(hwnd);
                0
            }
            WM_ERASEBKGND => 1,
            WM_SIZE => {
                InvalidateRect(hwnd, null(), 0);
                0
            }
            WM_MOUSEMOVE => {
                let at = point(lparam);
                if GetCapture() == hwnd {
                    drag_trend(hwnd, at.0);
                } else {
                    pointer_moved(hwnd, hwnd, at);
                }
                0
            }
            WM_MOUSELEAVE => {
                pointer_left(hwnd);
                0
            }
            WM_SETCURSOR if set_hand(hwnd, wparam, lparam) => 1,
            WM_ACTIVATE => {
                if (wparam & 0xffff) as u32 == WA_INACTIVE {
                    hide_bubble();
                }
                DefWindowProcW(hwnd, msg, wparam, lparam)
            }
            WM_LBUTTONUP => {
                if GetCapture() == hwnd {
                    ReleaseCapture();
                }
                0
            }
            WM_LBUTTONDOWN => {
                hide_bubble();
                let (x, y) = point(lparam);
                if let Some(hit) = with_app(|a| ui::hit_at(&a.frame.targets, x, y)).flatten() {
                    if matches!(hit, Hit::TrendAt(_)) {
                        SetCapture(hwnd);
                    }
                    on_hit(hwnd, hit);
                } else if let Some(s) = with_app(|a| a.frame.search.filter(|r| x >= r.left && x < r.right && y >= r.top && y < r.bottom).map(|_| a.search)).flatten() {
                    SetFocus(s); // above or below the search box's line
                } else {
                    SetFocus(hwnd);
                }
                0
            }
            WM_MOUSEWHEEL => {
                hide_bubble();
                let delta = ((wparam >> 16) & 0xffff) as i16 as i32;
                with_app(|a| {
                    match a.ui.tab {
                        Tab::Processes | Tab::Overview => {
                            let total = a.frame.table_pids.len();
                            a.ui.scroll_by(-delta / 40, total, a.frame.visible_rows);
                        }
                        Tab::Settings | Tab::Power | Tab::Devices => {
                            // IRON's ScrollViewer: 48 DIP a notch
                            let (content, view) = a.frame.page;
                            a.ui.page_scroll = (a.ui.page_scroll - delta as f64 / 120.0 * 48.0).clamp(0.0, (content - view).max(0.0));
                        }
                        _ => {}
                    }
                });
                InvalidateRect(hwnd, null(), 0);
                0
            }
            WM_KEYDOWN => {
                hide_bubble();
                if on_key(hwnd, wparam as u16, false) {
                    0
                } else {
                    DefWindowProcW(hwnd, msg, wparam, lparam)
                }
            }
            WM_COMMAND => {
                let id = wparam & 0xffff;
                let code = ((wparam >> 16) & 0xffff) as u32;
                if (FIELD_ID..FIELD_ID + 4).contains(&id) {
                    on_field(hwnd, id - FIELD_ID, code, lparam as HWND);
                    return 0;
                }
                if (wparam & 0xffff) == SEARCH_ID && ((wparam >> 16) & 0xffff) as u32 == EN_CHANGE {
                    let s = lparam as HWND;
                    let mut buf = [0u16; 256];
                    let n = GetWindowTextW(s, buf.as_mut_ptr(), buf.len() as i32).max(0) as usize;
                    let text = String::from_utf16_lossy(&buf[..n]);
                    if n <= 1 {
                        InvalidateRect(s, null(), 1); // the hint comes or goes
                    }
                    with_app(|a| {
                        if a.ui.search != text {
                            a.ui.search = text;
                            a.ui.scroll = 0;
                        }
                    });
                    InvalidateRect(hwnd, null(), 0);
                }
                0
            }
            WM_CTLCOLOREDIT => {
                let hdc = wparam as HDC;
                let field = with_app(|a| a.fields.contains(&(lparam as HWND))).unwrap_or(false);
                if field {
                    // IRON's TextBox: #2A2D2A with white text
                    SetBkColor(hdc, crate::pages::INPUT_BG);
                    SetTextColor(hdc, crate::ink::hex(0xffffff));
                    return with_app(|a| a.field_brush).unwrap_or(null_mut()) as LRESULT;
                }
                SetBkColor(hdc, SEARCH_BG);
                SetTextColor(hdc, crate::paint::FG);
                with_app(|a| a.edit_brush).unwrap_or(null_mut()) as LRESULT
            }
            WM_CLOSE => {
                // the close button keeps it in the notification area unless the setting says otherwise
                if with_app(|a| a.settings.close_to_tray).unwrap_or(true) {
                    hide_to_tray(hwnd);
                } else {
                    DestroyWindow(hwnd);
                }
                0
            }
            WM_SETTINGCHANGE => {
                update_tray(hwnd, Some(trayicon::light_taskbar())); // light or dark mode switched
                DefWindowProcW(hwnd, msg, wparam, lparam)
            }
            WM_DPICHANGED => {
                let dpi = (wparam & 0xffff) as u32;
                with_app(|a| {
                    a.fonts = Fonts::new(dpi);
                    for f in a.fields {
                        SendMessageW(f, WM_SETFONT, a.fonts.mono as WPARAM, 0);
                    }
                });
                let r = &*(lparam as *const RECT);
                SetWindowPos(hwnd, null_mut(), r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE);
                0
            }
            WM_GETMINMAXINFO => {
                let info = &mut *(lparam as *mut MINMAXINFO);
                let dpi = GetDpiForWindow(hwnd).max(96) as i32;
                info.ptMinTrackSize = POINT { x: 720 * dpi / 96, y: 560 * dpi / 96 }; // IRON's MinWidth and MinHeight
                0
            }
            // Windows shuts down, restarts or signs out: it ends the process without WM_DESTROY. Stop every reader now, so no
            // PawnIO transfer (CPU registers, SMBus) is under way when the board resets (ASRock FAQ 544: 0d on AM5).
            WM_ENDSESSION if wparam != 0 => {
                let readers = with_app(|a| {
                    a.flux_available = false;
                    (a.flux.take(), a.collector.take())
                });
                KillTimer(hwnd, SAVE_TIMER);
                with_app(App::save);
                drop(readers); // waits for the reader threads
                0
            }
            WM_DESTROY => {
                close_popup();
                KillTimer(hwnd, SAVE_TIMER);
                with_app(App::save);
                if let Some(icon) = with_app(|a| a.tray_icon) {
                    Shell_NotifyIconW(NIM_DELETE, &tray_data(hwnd, icon, ""));
                }
                PostQuitMessage(0);
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }
}

fn store_for(o: &Options) -> (Store, Option<PathBuf>) {
    match &o.settings_dir {
        Some(d) => (Store { dir: PathBuf::from(d) }, None),
        None => {
            let (dir, import) = settings::default_dirs();
            (Store { dir }, import)
        }
    }
}

/// --exit-after: every fault (access violation, stack overflow, fail-fast) is written to stderr with its place in iron.exe,
/// so a smoke test on CI shows where a crash comes from. Only first-chance faults are seen; nothing is handled here.
unsafe extern "system" fn report_fault(info: *mut windows_sys::Win32::System::Diagnostics::Debug::EXCEPTION_POINTERS) -> i32 {
    // SAFETY: the system passes a valid record for the duration of the call.
    unsafe {
        let r = &*(*info).ExceptionRecord;
        let code = r.ExceptionCode as u32;
        // 0xE06D7363 = C++ exceptions inside system DLLs, 0x406D1388 = thread names, 0x40010006 = debug strings: not faults
        if code >= 0xC000_0000 {
            let at = r.ExceptionAddress as usize;
            let base = GetModuleHandleW(null()) as usize;
            eprintln!("iron: fault {code:#010x} at {at:#x} (iron.exe+{:#x})\n{}", at.wrapping_sub(base), std::backtrace::Backtrace::force_capture());
        }
    }
    0 // EXCEPTION_CONTINUE_SEARCH
}

pub fn run(o: Options) -> i32 {
    if let Some(path) = &o.screenshot {
        return screenshot(&o, path);
    }
    if o.exit_after.is_some() {
        // SAFETY: registers a handler that only reads the exception record.
        unsafe { windows_sys::Win32::System::Diagnostics::Debug::AddVectoredExceptionHandler(1, Some(report_fault)) };
    }
    // SAFETY: standard Win32 setup on the thread that runs the message loop; every handle is checked.
    unsafe {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let class = wide(MAIN_CLASS);

        // one instance per session: a second start brings the first one's window up
        let mutex_name = wide(if o.demo { "Local\\IronRust.Demo" } else { "Local\\IronRust.SingleInstance" });
        let _mutex = CreateMutexW(null(), 0, mutex_name.as_ptr());
        if GetLastError() == ERROR_ALREADY_EXISTS {
            let other = FindWindowW(class.as_ptr(), null());
            if !other.is_null() && !o.tray {
                PostMessageW(other, SHOW_MESSAGE, 0, 0);
            }
            return 0;
        }

        let instance = GetModuleHandleW(null());
        let dpi = GetDpiForSystem().max(96);
        let big = icon_from_ico(APP_ICON, GetSystemMetrics(SM_CXICON));
        let small = icon_from_ico(APP_ICON, GetSystemMetrics(SM_CXSMICON));
        let tray_look = (StatusKind::Loading, trayicon::light_taskbar());
        let tray_icon = trayicon::load(tray_look.0, tray_look.1, trayicon::small_size());
        let cursor = LoadCursorW(null_mut(), IDC_ARROW);
        let wc = WNDCLASSEXW {
            cbSize: size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(wndproc),
            hInstance: instance,
            lpszClassName: class.as_ptr(),
            hCursor: cursor,
            hIcon: big,
            hIconSm: small,
            ..std::mem::zeroed()
        };
        let pclass = wide(POPUP_CLASS);
        let pc = WNDCLASSEXW {
            cbSize: size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(popup_proc),
            hInstance: instance,
            lpszClassName: pclass.as_ptr(),
            hCursor: cursor,
            style: CS_DROPSHADOW,
            ..std::mem::zeroed()
        };
        let bclass = wide(BUBBLE_CLASS);
        let bc = WNDCLASSEXW {
            cbSize: size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(bubble_proc),
            hInstance: instance,
            lpszClassName: bclass.as_ptr(),
            hCursor: cursor,
            ..std::mem::zeroed()
        };
        if RegisterClassExW(&wc) == 0 || RegisterClassExW(&pc) == 0 || RegisterClassExW(&bc) == 0 {
            return 1;
        }

        let (store, import) = store_for(&o);
        let loaded = store.load(import.as_deref());
        let settings = loaded.settings;
        let layout = o.layout.unwrap_or(if settings.start_maximized {
            Layout::Full
        } else if settings.half_width {
            Layout::Half
        } else {
            Layout::Viewer
        });
        let mut ui_settings = settings.clone();
        if let Some(e) = o.external_devices {
            ui_settings.show_external_devices = e;
        }
        let ui = Ui::new(&ui_settings, o.tab);
        let pending_filter = (settings.process_filter != settings::ALL).then(|| settings.process_filter.clone());
        let refresh = Duration::from_millis(settings.refresh_interval_ms as u64);
        APP.with(|a| {
            *a.borrow_mut() = Some(App {
                collector: None,
                demo: o.demo,
                snap: Snapshot::default(),
                sampled: false,
                hist: History::default(),
                fonts: Fonts::new(dpi),
                main: null_mut(),
                shown: false,
                popup: null_mut(),
                popup_targets: Vec::new(),
                popup_tips: Vec::new(),
                captioned: None,
                accessible: false,
                items: Vec::new(),
                popup_items: Vec::new(),
                action: None,
                pointer: None,
                hot: (None, None),
                bubble: null_mut(),
                bubble_text: None,
                bubble_closed: None,
                search: null_mut(),
                search_font: (0, 0, null_mut()),
                edit_brush: CreateSolidBrush(SEARCH_BG),
                fields: [null_mut(); 4],
                field_brush: CreateSolidBrush(crate::pages::INPUT_BG),
                field_errors: Default::default(),
                focused_field: None,
                tip: "IRON".into(),
                tray_icon,
                tray_look,
                hint_shown: false,
                tray_added: false,
                taskbar_created: RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()),
                prev_tab: if ui.tab == Tab::Trends { Tab::Overview } else { ui.tab },
                ui,
                settings,
                store,
                notes: loaded.notes,
                frame: Frame::default(),
                pending_filter,
                reveal: false,
                pins: PinMonitor::default(),
                last_pin_id: None,
                gpu_hot: Vec::new(),
                layout,
                layout_applied: false,
                external_override: o.external_devices,
                flux: None,
                flux_available: false,
                external_flag: None,
                software_flag: Default::default(),
            })
        });

        let title = wide(&with_app(|a| caption(a.ui.tab, o.demo)).unwrap_or_default());
        let hwnd = CreateWindowExW(0, class.as_ptr(), title.as_ptr(), WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN, CW_USEDEFAULT, CW_USEDEFAULT,
            1100 * dpi as i32 / 96, 820 * dpi as i32 / 96, null_mut(), null_mut(), instance, null());
        if hwnd.is_null() {
            return 1;
        }
        let edit_class = wide("EDIT");
        let search = CreateWindowExW(0, edit_class.as_ptr(), null(), WS_CHILD | WS_TABSTOP | ES_AUTOHSCROLL as u32, 0, 0, 10, 10, hwnd,
            SEARCH_ID as HMENU, instance, null());
        SetWindowSubclass(search, Some(search_proc), 1, 0);
        let mut fields = [null_mut(); 4];
        for (i, f) in fields.iter_mut().enumerate() {
            *f = CreateWindowExW(0, edit_class.as_ptr(), null(), WS_CHILD | WS_TABSTOP | ES_AUTOHSCROLL as u32, 0, 0, 10, 10, hwnd,
                (FIELD_ID + i) as HMENU, instance, null());
        }
        with_app(|a| {
            a.main = hwnd;
            a.search = search;
            SendMessageW(search, EM_SETLIMITTEXT, 120, 0);
            a.fields = fields;
            for f in fields {
                SendMessageW(f, WM_SETFONT, a.fonts.mono as WPARAM, 0);
                SendMessageW(f, EM_SETLIMITTEXT, 12, 0);
            }
        });
        for field in crate::numeric::FIELDS {
            sync_field(field);
        }
        put_tray(hwnd, tray_icon, "IRON");
        if let Some(created) = with_app(|a| a.taskbar_created) {
            // the taskbar runs without administrator rights: its message is held back from an elevated IRON unless let in
            ChangeWindowMessageFilterEx(hwnd, created, MSGFLT_ALLOW, null_mut());
        }
        let target = hwnd as usize; // a window handle may be posted to from any thread
        let sensor_options = SensorOptions { pawnio: o.cpu_pawnio.then_some(o.ram_dimms), ..Default::default() };
        with_app(|a| {
            // as IRON: with PawnIO the USB device list is never scanned, whatever the external devices setting
            if !o.cpu_pawnio {
                a.external_flag = Some(sensor_options.external.clone());
            }
            a.flux_available = !o.demo && o.cpu_pawnio;
            a.software_flag = sensor_options.software.clone();
            a.sync_readers();
        });
        let collector = Collector::start(o.demo, !o.tray, sensor_options, move || {
            PostMessageW(target as HWND, SAMPLE_MESSAGE, 0, 0);
        });
        collector.set_interval(refresh);
        with_app(|a| a.collector = Some(collector));
        show(hwnd, !o.tray);
        if let Some(secs) = o.exit_after {
            SetTimer(hwnd, EXIT_TIMER, secs * 1000, None);
        }

        let mut msg: MSG = std::mem::zeroed();
        while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        let brush = with_app(|a| a.edit_brush);
        let font = with_app(|a| a.search_font.2);
        APP.with(|a| a.borrow_mut().take()); // stops the sampling thread: NVML shutdown and counters closed before exit
        if let Some(b) = brush {
            DeleteObject(b as HGDIOBJ);
        }
        if let Some(f) = font.filter(|f| !f.is_null()) {
            DeleteObject(f as HGDIOBJ);
        }
        0
    }
}

/// Draws one screen into a 32-bit DIB and writes it as a bottom-up 24-bit BMP. Real data: three samples one second
/// apart give CPU % and the process table; mock data: a minute of history. The processes screen selects its first row
/// so the detail shows.
fn screenshot(o: &Options, path: &str) -> i32 {
    let mut hist = History::default();
    let mut pins = PinMonitor::default();
    let mut last_id = None;
    let mut settings = Settings::default();
    if let Some(e) = o.external_devices {
        settings.show_external_devices = e;
    }
    if matches!(o.tab, Some(Tab::Power | Tab::Devices)) {
        settings.show_external_devices = true;
    }
    let mut add = |s: &Snapshot, hist: &mut History| {
        hist.add(s);
        if let Some(w) = &s.wireview {
            pins.add(Some(&w.pins_a), settings.pin_current_limit_a, PinStep::between(last_id, w.sample_id));
            last_id = w.sample_id;
        }
    };
    let snap = if o.demo {
        let mut last = Snapshot::default();
        for t in 0..HISTORY as u64 {
            last = demo(t);
            add(&last, &mut hist);
        }
        last
    } else {
        let options = SensorOptions { pawnio: o.cpu_pawnio.then_some(o.ram_dimms), ..Default::default() };
        options.software.store(settings.show_software_adapter, std::sync::atomic::Ordering::Relaxed);
        let mut sensors = Sensors::new(&options);
        let mut last = Snapshot::default();
        for i in 0..3 {
            if i > 0 {
                std::thread::sleep(Duration::from_secs(1));
            }
            last = sensors.sample(true);
            add(&last, &mut hist);
        }
        last
    };
    // the popup is as tall as its content, like the real one
    let size = if o.popup {
        let (w, h) = screens::popup_size_dip(&snap, &settings);
        (w as i32, h.ceil() as i32)
    } else {
        o.size
    };
    let (w, h) = (size.0 * o.dpi as i32 / 96, size.1 * o.dpi as i32 / 96);
    let mut ui = Ui::new(&settings, o.tab);
    ui.diagnostics_open |= o.diagnostics;
    if ui.tab == Tab::Processes {
        let t = procview::table(&snap.procs, None, "", settings.show_software_adapter, ui.sort);
        ui.selected = t.rows.first().map(|r| r.pid);
    }
    let gpu_hot: Vec<bool> = snap.gpus.iter().map(|g| alerts::is_hot(g.temp_c.map(f64::from), settings.gpu_temperature_limit_c)).collect();
    let phase = if snap.gpus.is_empty() { Phase::NoDevice } else { Phase::Ready };
    let view = View {
        snap: &snap,
        hist: &hist,
        ui: &ui,
        settings: &settings,
        status: alerts::status(phase, gpu_hot.contains(&true), pins.alert),
        gpu_hot,
        pin_alert: pins.alert,
        pin_over: pins.over_readings(),
        settings_path: "(스크린샷: 설정 파일 사용 안 함)".into(),
        notes: &[],
        field_errors: Default::default(),
        focused_field: None,
        draw_field_text: true,
        flux_available: !o.demo && o.cpu_pawnio,
        pointer: o.hover.map(|(x, y)| (x * o.dpi as i32 / 96, y * o.dpi as i32 / 96)),
        words: false,
    };
    // SAFETY: a memory DC and a DIB section owned here; the pixel pointer is valid until the bitmap is deleted.
    unsafe {
        let fonts = Fonts::new(o.dpi);
        let dc = CreateCompatibleDC(null_mut());
        let mut bi: BITMAPINFO = std::mem::zeroed();
        bi.bmiHeader.biSize = size_of::<BITMAPINFOHEADER>() as u32;
        bi.bmiHeader.biWidth = w;
        bi.bmiHeader.biHeight = -h; // top-down
        bi.bmiHeader.biPlanes = 1;
        bi.bmiHeader.biBitCount = 32;
        bi.bmiHeader.biCompression = BI_RGB;
        let mut bits: *mut core::ffi::c_void = null_mut();
        let bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
        if bmp.is_null() || bits.is_null() {
            return 1;
        }
        let old = SelectObject(dc, bmp as HGDIOBJ);
        let (targets, tips) = if o.popup {
            let (targets, tips, _) = screens::draw_popup(dc, w, h, &fonts, &view);
            (targets, tips)
        } else {
            let f = screens::draw(dc, w, h, &fonts, &view);
            (f.targets, f.tips)
        };
        // the tooltip as the window would show it: under a 19 DIP tall pointer, inside the picture
        if let Some((x, y)) = view.pointer
            && let Some(text) = ui::tip_at(&tips, &targets, x, y).and_then(|(_, t)| crate::tips::text(t, &view))
        {
            let size = screens::tip_size(dc, &fonts, &text);
            let below = y + 20 * o.dpi as i32 / 96;
            let top = if below + size.1 > h { y - 1 - size.1 } else { below };
            screens::draw_tip(dc, x.min(w - size.0).max(0), top.max(0), size, &fonts, &text);
        }
        GdiFlush();
        let px = std::slice::from_raw_parts(bits as *const u8, (w * h * 4) as usize);
        let ok = write_bmp(path, w, h, px).is_ok();
        SelectObject(dc, old);
        DeleteObject(bmp as HGDIOBJ);
        DeleteDC(dc);
        if ok { 0 } else { 1 }
    }
}

/// `bgra` is top-down 32-bit; the file is the common bottom-up 24-bit layout every viewer reads.
fn write_bmp(path: &str, w: i32, h: i32, bgra: &[u8]) -> std::io::Result<()> {
    let row = (w as usize * 3).div_ceil(4) * 4;
    let size = 54 + row * h as usize;
    let mut out = Vec::with_capacity(size);
    out.extend_from_slice(b"BM");
    out.extend_from_slice(&(size as u32).to_le_bytes());
    out.extend_from_slice(&[0; 4]);
    out.extend_from_slice(&54u32.to_le_bytes());
    out.extend_from_slice(&40u32.to_le_bytes());
    out.extend_from_slice(&w.to_le_bytes());
    out.extend_from_slice(&h.to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&24u16.to_le_bytes());
    out.extend_from_slice(&[0; 24]);
    for y in (0..h as usize).rev() {
        let start = y * w as usize * 4;
        for x in 0..w as usize {
            out.extend_from_slice(&bgra[start + x * 4..start + x * 4 + 3]);
        }
        out.resize(out.len() + row - w as usize * 3, 0);
    }
    std::fs::write(path, out)
}

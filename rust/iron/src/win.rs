//! The window, the notification area icon, the timer and the screenshot mode.

use crate::collector::Collector;
use crate::model::{demo, tooltip, History, Snapshot, HISTORY};
use crate::paint::{draw, Fonts, View};
use crate::sensors::Sensors;
use crate::Options;
use std::cell::RefCell;
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{GetLastError, ERROR_ALREADY_EXISTS, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Threading::CreateMutexW;
use windows_sys::Win32::UI::HiDpi::{GetDpiForSystem, GetDpiForWindow, SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2};
use windows_sys::Win32::UI::Shell::{Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NIM_MODIFY, NOTIFYICONDATAW};
use windows_sys::Win32::UI::WindowsAndMessaging::*;

const CLASS: &str = "IronRust.Main";
const TRAY_MESSAGE: u32 = WM_APP + 1;
const SHOW_MESSAGE: u32 = WM_APP + 2; // from a second start: bring the window up
const SAMPLE_MESSAGE: u32 = WM_APP + 3; // from the sampling thread: new samples are waiting
const MENU_OPEN: usize = 1;
const MENU_EXIT: usize = 2;
pub const TITLE: &str = "IRON · Rust";

static APP_ICON: &[u8] = include_bytes!("../../../src/Iron.App/Assets/iron.ico");
static TRAY_ICON: &[u8] = include_bytes!("../../../src/Iron.App/Assets/tray-on-dark.ico");

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

struct App {
    collector: Option<Collector>, // started once the window exists
    demo: bool,
    snap: Snapshot,
    hist: History,
    fonts: Fonts,
    shown: bool,
    tip: String,
    tray_icon: HICON,
    taskbar_created: u32,
}

thread_local! {
    static APP: RefCell<Option<App>> = const { RefCell::new(None) };
}

fn with_app<R>(f: impl FnOnce(&mut App) -> R) -> Option<R> {
    APP.with(|a| a.borrow_mut().as_mut().map(f))
}

impl App {
    /// Takes the samples the thread sent; true when there was one.
    fn take(&mut self) -> bool {
        let Some(c) = &self.collector else { return false };
        let new = c.take();
        for s in &new {
            self.hist.add(s);
        }
        match new.into_iter().last() {
            Some(s) => {
                self.snap = s;
                true
            }
            None => false,
        }
    }

    fn status(&self) -> String {
        let every = if self.shown { "1초 갱신" } else { "5초 갱신" };
        if self.demo {
            return format!("데모 데이터 (실측 아님) · {every}");
        }
        match self.snap.gpus.len() {
            0 => format!("NVIDIA GPU 없음 · {every}"),
            n => format!("NVML GPU {n}개 · {every}"),
        }
    }
}

/// The best PNG or BMP entry of an .ico file for a square size, as an icon handle (null when none fits).
fn icon_from_ico(ico: &[u8], size: i32) -> HICON {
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
        // the smallest entry at least as large as asked for, else the largest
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

/// SAFETY (for the unsafe fns below): called on the UI thread with the app's own window.
unsafe fn show(hwnd: HWND, visible: bool) {
    unsafe {
        with_app(|a| {
            a.shown = visible;
            // shown: a sample with the process table comes at once instead of at the next tick
            if let Some(c) = &a.collector {
                c.set_shown(visible);
            }
        });
        if visible {
            ShowWindow(hwnd, SW_SHOW);
            if IsIconic(hwnd) != 0 {
                ShowWindow(hwnd, SW_RESTORE);
            }
            SetForegroundWindow(hwnd);
            InvalidateRect(hwnd, null(), 0);
        } else {
            ShowWindow(hwnd, SW_HIDE);
        }
    }
}

unsafe fn tray_menu(hwnd: HWND) {
    unsafe {
        let menu = CreatePopupMenu();
        let open = wide("열기");
        let exit = wide("완전 종료");
        AppendMenuW(menu, MF_STRING, MENU_OPEN, open.as_ptr());
        AppendMenuW(menu, MF_SEPARATOR, 0, null());
        AppendMenuW(menu, MF_STRING, MENU_EXIT, exit.as_ptr());
        let mut pt = POINT { x: 0, y: 0 };
        GetCursorPos(&mut pt);
        SetForegroundWindow(hwnd); // so the menu closes when the user clicks elsewhere
        let cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, null());
        DestroyMenu(menu);
        match cmd as usize {
            MENU_OPEN => show(hwnd, true),
            MENU_EXIT => {
                DestroyWindow(hwnd);
            }
            _ => {}
        }
    }
}

unsafe fn paint_window(hwnd: HWND) {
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
            with_app(|a| {
                let view = View { snap: &a.snap, hist: &a.hist, status: a.status() };
                draw(mem, w, h, &a.fonts, &view);
            });
            BitBlt(hdc, 0, 0, w, h, mem, 0, 0, SRCCOPY);
            SelectObject(mem, old);
            DeleteObject(bmp as HGDIOBJ);
            DeleteDC(mem);
        }
        EndPaint(hwnd, &ps);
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
                Shell_NotifyIconW(NIM_ADD, &tray_data(hwnd, icon, &tip));
            }
            return 0;
        }
        match msg {
            SAMPLE_MESSAGE => {
                let update = with_app(|a| {
                    if !a.take() {
                        return (None, false);
                    }
                    let tip = tooltip(&a.snap);
                    let changed = tip != a.tip;
                    if changed {
                        a.tip = tip;
                    }
                    (changed.then(|| (a.tray_icon, a.tip.clone())), a.shown)
                });
                if let Some((tip, shown)) = update {
                    if let Some((icon, tip)) = tip {
                        Shell_NotifyIconW(NIM_MODIFY, &tray_data(hwnd, icon, &tip));
                    }
                    if shown {
                        InvalidateRect(hwnd, null(), 0);
                    }
                }
                0
            }
            TRAY_MESSAGE => {
                match lparam as u32 {
                    WM_LBUTTONUP => {
                        let shown = with_app(|a| a.shown).unwrap_or(false);
                        show(hwnd, !shown || IsIconic(hwnd) != 0);
                    }
                    WM_RBUTTONUP => tray_menu(hwnd),
                    _ => {}
                }
                0
            }
            SHOW_MESSAGE => {
                show(hwnd, true);
                0
            }
            WM_PAINT => {
                paint_window(hwnd);
                0
            }
            WM_ERASEBKGND => 1,
            WM_SIZE => {
                InvalidateRect(hwnd, null(), 0);
                0
            }
            WM_CLOSE => {
                show(hwnd, false); // the close button keeps it in the notification area; the tray menu exits
                0
            }
            WM_DPICHANGED => {
                let dpi = (wparam & 0xffff) as u32;
                with_app(|a| a.fonts = Fonts::new(dpi));
                let r = &*(lparam as *const RECT);
                SetWindowPos(hwnd, null_mut(), r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE);
                0
            }
            WM_GETMINMAXINFO => {
                let info = &mut *(lparam as *mut MINMAXINFO);
                let dpi = GetDpiForWindow(hwnd).max(96) as i32;
                info.ptMinTrackSize = POINT { x: 480 * dpi / 96, y: 360 * dpi / 96 };
                0
            }
            WM_DESTROY => {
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

pub fn run(o: Options) -> i32 {
    if let Some(path) = &o.screenshot {
        return screenshot(&o, path);
    }
    // SAFETY: standard Win32 setup on the thread that runs the message loop; every handle is checked.
    unsafe {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let class = wide(CLASS);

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
        let tray_icon = icon_from_ico(TRAY_ICON, GetSystemMetrics(SM_CXSMICON));
        let wc = WNDCLASSEXW {
            cbSize: size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(wndproc),
            hInstance: instance,
            lpszClassName: class.as_ptr(),
            hCursor: LoadCursorW(null_mut(), IDC_ARROW),
            hIcon: big,
            hIconSm: small,
            ..std::mem::zeroed()
        };
        if RegisterClassExW(&wc) == 0 {
            return 1;
        }

        APP.with(|a| {
            *a.borrow_mut() = Some(App {
                collector: None,
                demo: o.demo,
                snap: Snapshot::default(),
                hist: History::default(),
                fonts: Fonts::new(dpi),
                shown: false,
                tip: "IRON".into(),
                tray_icon,
                taskbar_created: RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()),
            })
        });

        let title = wide(&if o.demo { format!("{TITLE} · 데모 데이터") } else { TITLE.to_string() });
        let hwnd = CreateWindowExW(0, class.as_ptr(), title.as_ptr(), WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
            o.size.0 * dpi as i32 / 96, o.size.1 * dpi as i32 / 96, null_mut(), null_mut(), instance, null());
        if hwnd.is_null() {
            return 1;
        }
        Shell_NotifyIconW(NIM_ADD, &tray_data(hwnd, tray_icon, "IRON"));
        let target = hwnd as usize; // a window handle may be posted to from any thread
        let collector = Collector::start(o.demo, !o.tray, move || {
            PostMessageW(target as HWND, SAMPLE_MESSAGE, 0, 0);
        });
        with_app(|a| a.collector = Some(collector));
        show(hwnd, !o.tray);

        let mut msg: MSG = std::mem::zeroed();
        while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        APP.with(|a| a.borrow_mut().take()); // stops the sampling thread: NVML shutdown and counters closed before exit
        0
    }
}

/// Draws one frame into a 32-bit DIB and writes it as a bottom-up 24-bit BMP. Real data: a minute is not waited for;
/// three samples one second apart give CPU % and the process table.
fn screenshot(o: &Options, path: &str) -> i32 {
    let (w, h) = (o.size.0 * o.dpi as i32 / 96, o.size.1 * o.dpi as i32 / 96);
    let mut hist = History::default();
    let snap = if o.demo {
        let mut last = Snapshot::default();
        for t in 0..HISTORY as u64 {
            last = demo(t);
            hist.add(&last);
        }
        last
    } else {
        let mut sensors = Sensors::new();
        let mut last = Snapshot::default();
        for i in 0..3 {
            if i > 0 {
                std::thread::sleep(std::time::Duration::from_secs(1));
            }
            last = sensors.sample(true);
            hist.add(&last);
        }
        last
    };
    let gpus = snap.gpus.len();
    let status = match (o.demo, gpus) {
        (true, _) => "데모 데이터 (실측 아님) · 스크린샷".to_string(),
        (false, 0) => "NVIDIA GPU 없음 · 스크린샷".to_string(),
        (false, n) => format!("NVML GPU {n}개 · 스크린샷"),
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
        draw(dc, w, h, &fonts, &View { snap: &snap, hist: &hist, status });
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

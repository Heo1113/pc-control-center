//! Memory baseline only (tools/memory-baseline/README.md): the smallest Rust program shaped like IRON — one native Win32
//! window (shown, or never shown with `--tray`), a notification area icon and a one-second timer that changes one text.
//! Its memory is the floor a Rust version would start from before any UI framework or sensor code.
#![windows_subsystem = "windows"]

#[cfg(windows)]
fn main() {
    app::run(std::env::args().any(|a| a == "--tray"));
}

#[cfg(not(windows))]
fn main() {
    eprintln!("Windows only");
}

#[cfg(windows)]
mod app {
    use std::ptr::null;
    use std::sync::atomic::{AtomicU32, Ordering};
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, RECT, WPARAM};
    use windows_sys::Win32::Graphics::Gdi::{BeginPaint, COLOR_WINDOW, DrawTextW, EndPaint, InvalidateRect, DT_LEFT, DT_TOP, PAINTSTRUCT};
    use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows_sys::Win32::UI::Shell::{Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NIM_MODIFY, NOTIFYICONDATAW};
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    static TICKS: AtomicU32 = AtomicU32::new(0);
    const TIMER_ID: usize = 1;
    const TRAY_MESSAGE: u32 = WM_APP + 1;

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn icon_data(hwnd: HWND, tip: &str) -> NOTIFYICONDATAW {
        // SAFETY: NOTIFYICONDATAW is a plain C struct; all-zero is its documented empty state.
        let mut nid: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
        nid.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
        nid.hWnd = hwnd;
        nid.uID = 1;
        nid.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP;
        nid.uCallbackMessage = TRAY_MESSAGE;
        // SAFETY: IDI_APPLICATION is a stock icon; a null instance loads the system one.
        nid.hIcon = unsafe { LoadIconW(std::ptr::null_mut(), IDI_APPLICATION) };
        for (dst, src) in nid.szTip.iter_mut().zip(tip.encode_utf16().take(127)) {
            *dst = src;
        }
        nid
    }

    unsafe extern "system" fn wndproc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        // SAFETY: called by Windows on this thread with a valid window; every call below only uses that window.
        unsafe {
            match msg {
                WM_TIMER => {
                    let n = TICKS.fetch_add(1, Ordering::Relaxed) + 1;
                    let nid = icon_data(hwnd, &format!("Rust baseline · {n}"));
                    Shell_NotifyIconW(NIM_MODIFY, &nid);
                    InvalidateRect(hwnd, null(), 1);
                    0
                }
                WM_PAINT => {
                    let mut ps: PAINTSTRUCT = std::mem::zeroed();
                    let hdc = BeginPaint(hwnd, &mut ps);
                    let mut text = wide(&format!("tick {}", TICKS.load(Ordering::Relaxed)));
                    let mut rc = RECT { left: 24, top: 24, right: 600, bottom: 80 };
                    DrawTextW(hdc, text.as_mut_ptr(), -1, &mut rc, DT_LEFT | DT_TOP);
                    EndPaint(hwnd, &ps);
                    0
                }
                WM_DESTROY => {
                    let nid = icon_data(hwnd, "");
                    Shell_NotifyIconW(NIM_DELETE, &nid);
                    PostQuitMessage(0);
                    0
                }
                _ => DefWindowProcW(hwnd, msg, wparam, lparam),
            }
        }
    }

    pub fn run(tray: bool) {
        // SAFETY: standard Win32 window setup on the thread that runs the message loop.
        unsafe {
            let instance = GetModuleHandleW(null());
            let class = wide("RustMemoryBaseline");
            let wc = WNDCLASSW {
                lpfnWndProc: Some(wndproc),
                hInstance: instance,
                lpszClassName: class.as_ptr(),
                hCursor: LoadCursorW(std::ptr::null_mut(), IDC_ARROW),
                hbrBackground: (COLOR_WINDOW + 1) as usize as _,
                ..std::mem::zeroed()
            };
            RegisterClassW(&wc);
            let title = wide("Rust baseline");
            let hwnd = CreateWindowExW(0, class.as_ptr(), title.as_ptr(), WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT, 640, 400,
                std::ptr::null_mut(), std::ptr::null_mut(), instance, null());
            let nid = icon_data(hwnd, "Rust baseline");
            Shell_NotifyIconW(NIM_ADD, &nid);
            SetTimer(hwnd, TIMER_ID, 1000, None);
            if !tray {
                ShowWindow(hwnd, SW_SHOW);
            }

            let mut msg: MSG = std::mem::zeroed();
            while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }
}

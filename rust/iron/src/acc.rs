//! What a screen reader or a UI automation tool sees of the windows (WPF gives IRON this by itself). One IAccessible per
//! window with a flat list: every click target with IRON's automation name, then the texts outside the targets. UI
//! Automation reads it through its own MSAA bridge. Nothing of this exists until a client asks (WM_GETOBJECT); from then on
//! each paint also lists its items.

use crate::screens::{Frame, View};
use crate::ui::{self, Hit, SettingAction, Tab, Target, Tip, TipArea};
use std::cell::Cell;
use std::ffi::c_void;
use std::ptr::null_mut;
use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, RECT, SysAllocStringLen, WPARAM};
use windows_sys::Win32::Graphics::Gdi::{ClientToScreen, ScreenToClient};
use windows_sys::Win32::UI::Accessibility::{CreateStdAccessibleObject, LresultFromObject};
use windows_sys::Win32::UI::WindowsAndMessaging::{GetClientRect, OBJID_CLIENT};
use windows_sys::core::{BSTR, GUID, HRESULT};

type Area = (i32, i32, i32, i32);

/// A drawn text and where (client pixels).
pub type Word = (Area, String);

const CLIENT: u32 = 0x0a;
const LIST_ITEM: u32 = 0x22;
const STATIC_TEXT: u32 = 0x29;
const PUSH_BUTTON: u32 = 0x2b;
const CHECK_BUTTON: u32 = 0x2c;
const SELECTED: u32 = 0x2;
const CHECKED: u32 = 0x10;
const READ_ONLY: u32 = 0x40;
const FOCUSABLE: u32 = 0x10_0000;
const SELECTABLE: u32 = 0x20_0000;

#[derive(Clone, Debug)]
pub struct Item {
    pub area: Area,
    role: u32,
    state: u32,
    pub name: String,
    help: String,
    pub action: Option<Hit>,
}

fn inside(a: &Area, x: i32, y: i32) -> bool {
    x >= a.0 && x < a.2 && y >= a.1 && y < a.3
}

/// The items of one paint.
pub fn items(targets: &[Target], tips: &[TipArea], words: &[Word], v: &View, popup: bool) -> Vec<Item> {
    // the traces' 61 time slots are one plot in IRON, moved with the arrow keys
    let shown = |t: &&Target| !matches!(t.1, Hit::TrendAt(_));
    let within = |a: &Area| {
        let texts: Vec<&str> = words.iter().filter(|((l, t, r, b), _)| inside(a, (l + r) / 2, (t + b) / 2)).map(|(_, w)| w.as_str()).collect();
        texts.join(" ")
    };
    let mut out: Vec<Item> = targets
        .iter()
        .filter(shown)
        .map(|(area, hit)| {
            let tip = ui::tip_at(tips, targets, (area.0 + area.2) / 2, (area.1 + area.3) / 2).map(|t| t.1);
            let help = tip.and_then(|t| crate::tips::text(t, v)).unwrap_or_default();
            let (name, help) = match tip {
                // InstrumentFace.Describe: the title, and what a click does
                Some(Tip::Host(_)) => split(&help, help.find('\n')),
                Some(Tip::Gpu(_) | Tip::PopupGpu(_) | Tip::Leader(_)) => split(&help, help.rfind('\n')),
                Some(Tip::Detail(..)) => (help.clone(), String::new()),
                _ => (name(*hit, popup, v).unwrap_or_else(|| within(area)), help),
            };
            let on = |b: bool| if b { CHECKED } else { 0 };
            let (role, state) = match hit {
                Hit::Row(pid) => (LIST_ITEM, SELECTABLE | if v.ui.selected == Some(*pid) { SELECTED } else { 0 }),
                Hit::Setting(SettingAction::CloseToTray) => (CHECK_BUTTON, on(v.settings.close_to_tray)),
                Hit::Setting(SettingAction::ShowSoftware) => (CHECK_BUTTON, on(v.settings.show_software_adapter)),
                Hit::Setting(SettingAction::ShowExternal) => (CHECK_BUTTON, on(v.settings.show_external_devices)),
                Hit::Setting(SettingAction::Flux) => (CHECK_BUTTON, on(v.settings.flux_enabled)),
                _ => (PUSH_BUTTON, 0),
            };
            Item { area: *area, role, state: state | FOCUSABLE, name, help, action: Some(*hit) }
        })
        .collect();
    let free = |w: &&Word| !targets.iter().filter(shown).any(|(a, _)| inside(a, (w.0.0 + w.0.2) / 2, (w.0.1 + w.0.3) / 2));
    out.extend(words.iter().filter(free).map(|(area, text)| Item { area: *area, role: STATIC_TEXT, state: READ_ONLY, name: text.clone(), help: String::new(), action: None }));
    out
}

fn split(text: &str, at: Option<usize>) -> (String, String) {
    at.map_or_else(|| (text.into(), String::new()), |i| (text[..i].into(), text[i + 1..].into()))
}

/// The AutomationProperties.Name of IRON's views; None: the texts on it, as WPF names a button by its content.
fn name(hit: Hit, popup: bool, v: &View) -> Option<String> {
    Some(match hit {
        Hit::Tab(Tab::Settings) => "설정".into(),
        Hit::HideToTray => "트레이로 숨기기".into(),
        Hit::LayoutCycle => "기본 크기, 반폭, 최대화 전환".into(),
        Hit::Status if popup => "수집 진단".into(),
        Hit::Status => "진단 · 데이터 출처".into(),
        Hit::Filter(None) => "GPU 필터 전체".into(),
        Hit::Filter(Some(l)) => format!("GPU 필터 {}", crate::procview::slots(&v.snap.procs).into_iter().find(|s| s.luid == l)?.name),
        Hit::ToggleDetail => "프로세스 상세 열기 또는 접기".into(),
        Hit::ClearSearch => "검색 지우기".into(),
        Hit::ClosePopup => "팝업 닫기".into(),
        Hit::OpenWindow => "IRON 열기".into(),
        Hit::OpenTrends => "추세 분석 열기".into(),
        Hit::Setting(SettingAction::CloseToTray) => "창 닫기(✕) 시 트레이로 숨기기".into(),
        Hit::Setting(SettingAction::ShowSoftware) => "소프트웨어 어댑터(Microsoft Basic Render 등) 프로세스도 표시".into(),
        Hit::Setting(SettingAction::ShowExternal) => "외부 장치 정보 표시".into(),
        Hit::Setting(SettingAction::Flux) => "케이스에 CPU · GPU 00 온도 표시".into(),
        Hit::Row(pid) => {
            let r = v.snap.procs.iter().find(|r| r.pid == pid)?;
            let gb = |b: Option<u64>| b.map_or_else(|| "N/A".into(), |b| format!("{:.2}", crate::model::gb(b, 2)));
            let uses: Vec<String> = r
                .usages()
                .map(|u| format!("{}, 전용 {} GB, 공유 {} GB, {}", u.adapter, gb(u.dedicated), gb(u.shared), crate::matrix::percent(u.util)))
                .collect();
            format!("{} · PID {pid} · {}", r.identity.as_ref().map_or_else(|| r.name.clone(), |i| i.cell_name()), uses.join(" · "))
        }
        _ => return None,
    })
}

/// The items of a main window frame.
pub fn of_frame(f: &Frame, v: &View) -> Vec<Item> {
    items(&f.targets, &f.tips, &f.words, v, false)
}

// ---- the COM object ----

const fn guid(data1: u32, data2: u16, data3: u16, data4: [u8; 8]) -> GUID {
    GUID { data1, data2, data3, data4 }
}

const COM: [u8; 8] = [0xc0, 0, 0, 0, 0, 0, 0, 0x46];
const IID_UNKNOWN: GUID = guid(0, 0, 0, COM);
const IID_DISPATCH: GUID = guid(0x0002_0400, 0, 0, COM);
const IID_ACCESSIBLE: GUID = guid(0x6187_36e0, 0x3c3d, 0x11cf, [0x81, 0x0c, 0, 0xaa, 0, 0x38, 0x9b, 0x71]);

const S_OK: HRESULT = 0;
const S_FALSE: HRESULT = 1;
const E_NOTIMPL: HRESULT = 0x8000_4001_u32 as i32;
const E_NOINTERFACE: HRESULT = 0x8000_4002_u32 as i32;
const E_POINTER: HRESULT = 0x8000_4003_u32 as i32;
const E_INVALIDARG: HRESULT = 0x8007_0057_u32 as i32;
const DISP_E_MEMBERNOTFOUND: HRESULT = 0x8002_0003_u32 as i32;

const VT_EMPTY: u16 = 0;
const VT_I4: u16 = 3;

/// VARIANT (24 bytes on x64); only VT_EMPTY and VT_I4 are made here.
#[repr(C)]
#[derive(Clone, Copy)]
struct Variant {
    vt: u16,
    reserved: [u16; 3],
    value: i64,
    more: i64,
}

impl Variant {
    const EMPTY: Variant = Variant { vt: VT_EMPTY, reserved: [0; 3], value: 0, more: 0 };

    fn int(v: i32) -> Variant {
        Variant { vt: VT_I4, value: v as u32 as i64, ..Variant::EMPTY }
    }

    /// CHILDID_SELF is 0; None when it is no child id.
    fn child(&self) -> Option<usize> {
        (self.vt == VT_I4).then_some(self.value as i32).and_then(|v| usize::try_from(v).ok())
    }
}

type This = *mut Object;

#[repr(C)]
struct Vtbl {
    query_interface: unsafe extern "system" fn(This, *const GUID, *mut *mut c_void) -> HRESULT,
    add_ref: unsafe extern "system" fn(This) -> u32,
    release: unsafe extern "system" fn(This) -> u32,
    get_type_info_count: unsafe extern "system" fn(This, *mut u32) -> HRESULT,
    get_type_info: unsafe extern "system" fn(This, u32, u32, *mut *mut c_void) -> HRESULT,
    get_ids_of_names: unsafe extern "system" fn(This, *const GUID, *const *const u16, u32, u32, *mut i32) -> HRESULT,
    invoke: unsafe extern "system" fn(This, i32, *const GUID, u32, u16, *const c_void, *mut Variant, *mut c_void, *mut u32) -> HRESULT,
    parent: unsafe extern "system" fn(This, *mut *mut c_void) -> HRESULT,
    child_count: unsafe extern "system" fn(This, *mut i32) -> HRESULT,
    child: unsafe extern "system" fn(This, Variant, *mut *mut c_void) -> HRESULT,
    name: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    value: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    description: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    role: unsafe extern "system" fn(This, Variant, *mut Variant) -> HRESULT,
    state: unsafe extern "system" fn(This, Variant, *mut Variant) -> HRESULT,
    help: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    help_topic: unsafe extern "system" fn(This, *mut BSTR, Variant, *mut i32) -> HRESULT,
    shortcut: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    focus: unsafe extern "system" fn(This, *mut Variant) -> HRESULT,
    selection: unsafe extern "system" fn(This, *mut Variant) -> HRESULT,
    default_action: unsafe extern "system" fn(This, Variant, *mut BSTR) -> HRESULT,
    select: unsafe extern "system" fn(This, i32, Variant) -> HRESULT,
    location: unsafe extern "system" fn(This, *mut i32, *mut i32, *mut i32, *mut i32, Variant) -> HRESULT,
    navigate: unsafe extern "system" fn(This, i32, Variant, *mut Variant) -> HRESULT,
    hit_test: unsafe extern "system" fn(This, i32, i32, *mut Variant) -> HRESULT,
    do_default_action: unsafe extern "system" fn(This, Variant) -> HRESULT,
    put_name: unsafe extern "system" fn(This, Variant, BSTR) -> HRESULT,
    put_value: unsafe extern "system" fn(This, Variant, BSTR) -> HRESULT,
}

/// The window's IAccessible. Lives in the UI thread's apartment, so its count needs no atomics.
#[repr(C)]
pub struct Object {
    vtbl: *const Vtbl,
    refs: Cell<u32>,
    hwnd: HWND,
    /// Windows' own object for the client area: it knows the parent and the window's name.
    std: *mut Object,
}

static VTBL: Vtbl = Vtbl {
    query_interface,
    add_ref,
    release,
    get_type_info_count,
    get_type_info,
    get_ids_of_names,
    invoke,
    parent,
    child_count,
    child,
    name: acc_name,
    value: no_string,
    description: no_string,
    role,
    state,
    help,
    help_topic,
    shortcut: no_string,
    focus,
    selection,
    default_action,
    select,
    location,
    navigate,
    hit_test,
    do_default_action,
    put_name: put,
    put_value: put,
};

/// Answers WM_GETOBJECT for OBJID_CLIENT; None for other objects (Windows' default then).
///
/// SAFETY: called on the UI thread, which has a COM apartment, with one of the app's windows.
pub unsafe fn get_object(hwnd: HWND, wparam: WPARAM, lparam: LPARAM) -> Option<LRESULT> {
    if lparam as i32 != OBJID_CLIENT {
        return None;
    }
    unsafe {
        let mut std: *mut c_void = null_mut();
        if CreateStdAccessibleObject(hwnd, OBJID_CLIENT, &IID_ACCESSIBLE, &mut std) < 0 {
            std = null_mut();
        }
        let o = Box::into_raw(Box::new(Object { vtbl: &VTBL, refs: Cell::new(1), hwnd, std: std.cast() }));
        let r = LresultFromObject(&IID_ACCESSIBLE, wparam, o.cast());
        release(o); // the client's reference keeps it
        Some(r)
    }
}

/// Item `id` (1…) of the object's window.
unsafe fn item<R>(this: This, id: usize, f: impl FnOnce(&Item) -> R) -> Option<R> {
    crate::win::accessible_items(unsafe { (*this).hwnd }, |items| items.get(id.checked_sub(1)?).map(f)).flatten()
}

fn bstr(s: &str) -> BSTR {
    let w: Vec<u16> = s.encode_utf16().collect();
    // SAFETY: `w` holds that many characters.
    unsafe { SysAllocStringLen(w.as_ptr(), w.len() as u32) }
}

/// One text of a child: S_FALSE and null when it has none.
unsafe fn string(this: This, child: Variant, out: *mut BSTR, f: impl FnOnce(&Item) -> String) -> HRESULT {
    unsafe {
        if out.is_null() {
            return E_POINTER;
        }
        *out = null_mut();
        let Some(id) = child.child() else { return E_INVALIDARG };
        if id == 0 {
            return S_FALSE;
        }
        match item(this, id, f) {
            None => E_INVALIDARG,
            Some(s) if s.is_empty() => S_FALSE,
            Some(s) => {
                *out = bstr(&s);
                S_OK
            }
        }
    }
}

// SAFETY (for the functions below): COM calls them on the UI thread with the object made above and the out pointers the
// interface asks for, which are checked before use.

unsafe extern "system" fn query_interface(this: This, iid: *const GUID, out: *mut *mut c_void) -> HRESULT {
    unsafe {
        if out.is_null() || iid.is_null() {
            return E_POINTER;
        }
        let same = |a: &GUID| a.data1 == (*iid).data1 && a.data2 == (*iid).data2 && a.data3 == (*iid).data3 && a.data4 == (*iid).data4;
        if [IID_UNKNOWN, IID_DISPATCH, IID_ACCESSIBLE].iter().any(same) {
            add_ref(this);
            *out = this.cast();
            S_OK
        } else {
            *out = null_mut();
            E_NOINTERFACE
        }
    }
}

unsafe extern "system" fn add_ref(this: This) -> u32 {
    let refs = unsafe { &(*this).refs };
    refs.set(refs.get() + 1);
    refs.get()
}

unsafe extern "system" fn release(this: This) -> u32 {
    unsafe {
        let left = (*this).refs.get() - 1;
        (*this).refs.set(left);
        if left == 0 {
            let o = Box::from_raw(this);
            if !o.std.is_null() {
                ((*(*o.std).vtbl).release)(o.std);
            }
        }
        left
    }
}

unsafe extern "system" fn get_type_info_count(_: This, n: *mut u32) -> HRESULT {
    if n.is_null() {
        return E_POINTER;
    }
    unsafe { *n = 0 };
    S_OK
}

unsafe extern "system" fn get_type_info(_: This, _: u32, _: u32, _: *mut *mut c_void) -> HRESULT {
    E_NOTIMPL
}

unsafe extern "system" fn get_ids_of_names(_: This, _: *const GUID, _: *const *const u16, _: u32, _: u32, _: *mut i32) -> HRESULT {
    E_NOTIMPL
}

unsafe extern "system" fn invoke(_: This, _: i32, _: *const GUID, _: u32, _: u16, _: *const c_void, _: *mut Variant, _: *mut c_void, _: *mut u32) -> HRESULT {
    E_NOTIMPL
}

unsafe extern "system" fn parent(this: This, out: *mut *mut c_void) -> HRESULT {
    unsafe {
        let std = (*this).std;
        if std.is_null() { S_FALSE } else { ((*(*std).vtbl).parent)(std, out) }
    }
}

unsafe extern "system" fn child_count(this: This, n: *mut i32) -> HRESULT {
    unsafe {
        if n.is_null() {
            return E_POINTER;
        }
        *n = crate::win::accessible_items((*this).hwnd, |i| i.len() as i32).unwrap_or(0);
        S_OK
    }
}

/// The children are plain elements of this object, not objects.
unsafe extern "system" fn child(_: This, _: Variant, out: *mut *mut c_void) -> HRESULT {
    if !out.is_null() {
        unsafe { *out = null_mut() };
    }
    S_FALSE
}

unsafe extern "system" fn acc_name(this: This, child: Variant, out: *mut BSTR) -> HRESULT {
    unsafe {
        let std = (*this).std;
        if child.child() == Some(0) && !std.is_null() {
            return ((*(*std).vtbl).name)(std, child, out);
        }
        string(this, child, out, |i| i.name.clone())
    }
}

unsafe extern "system" fn help(this: This, child: Variant, out: *mut BSTR) -> HRESULT {
    unsafe { string(this, child, out, |i| i.help.clone()) }
}

unsafe extern "system" fn no_string(_: This, _: Variant, out: *mut BSTR) -> HRESULT {
    if !out.is_null() {
        unsafe { *out = null_mut() };
    }
    S_FALSE
}

unsafe extern "system" fn help_topic(_: This, _: *mut BSTR, _: Variant, _: *mut i32) -> HRESULT {
    DISP_E_MEMBERNOTFOUND
}

/// Role and state: `own` for the window itself.
unsafe fn number(this: This, child: Variant, out: *mut Variant, own: u32, f: impl FnOnce(&Item) -> u32) -> HRESULT {
    unsafe {
        if out.is_null() {
            return E_POINTER;
        }
        *out = Variant::EMPTY;
        let v = match child.child() {
            Some(0) => Some(own),
            Some(id) => item(this, id, f),
            None => None,
        };
        let Some(v) = v else { return E_INVALIDARG };
        *out = Variant::int(v as i32);
        S_OK
    }
}

unsafe extern "system" fn role(this: This, child: Variant, out: *mut Variant) -> HRESULT {
    unsafe { number(this, child, out, CLIENT, |i| i.role) }
}

unsafe extern "system" fn state(this: This, child: Variant, out: *mut Variant) -> HRESULT {
    unsafe { number(this, child, out, FOCUSABLE, |i| i.state) }
}

unsafe extern "system" fn focus(_: This, out: *mut Variant) -> HRESULT {
    if !out.is_null() {
        unsafe { *out = Variant::EMPTY };
    }
    S_FALSE
}

unsafe extern "system" fn selection(this: This, out: *mut Variant) -> HRESULT {
    unsafe {
        if out.is_null() {
            return E_POINTER;
        }
        let at = crate::win::accessible_items((*this).hwnd, |i| i.iter().position(|x| x.state & SELECTED != 0)).flatten();
        *out = at.map_or(Variant::EMPTY, |i| Variant::int(i as i32 + 1));
        if at.is_some() { S_OK } else { S_FALSE }
    }
}

unsafe extern "system" fn default_action(this: This, child: Variant, out: *mut BSTR) -> HRESULT {
    unsafe {
        string(this, child, out, |i| match (i.action.is_some(), i.role) {
            (false, _) => String::new(),
            (true, LIST_ITEM) => "선택".into(),
            (true, _) => "누르기".into(),
        })
    }
}

unsafe extern "system" fn select(_: This, _: i32, _: Variant) -> HRESULT {
    DISP_E_MEMBERNOTFOUND
}

unsafe extern "system" fn location(this: This, x: *mut i32, y: *mut i32, w: *mut i32, h: *mut i32, child: Variant) -> HRESULT {
    unsafe {
        if x.is_null() || y.is_null() || w.is_null() || h.is_null() {
            return E_POINTER;
        }
        let hwnd = (*this).hwnd;
        let area = match child.child() {
            Some(0) => {
                let mut r = RECT::default();
                GetClientRect(hwnd, &mut r);
                Some((r.left, r.top, r.right, r.bottom))
            }
            Some(id) => item(this, id, |i| i.area),
            None => None,
        };
        let Some((l, t, r, b)) = area else { return E_INVALIDARG };
        let mut p = POINT { x: l, y: t };
        ClientToScreen(hwnd, &mut p);
        (*x, *y, *w, *h) = (p.x, p.y, r - l, b - t);
        S_OK
    }
}

unsafe extern "system" fn navigate(_: This, _: i32, _: Variant, out: *mut Variant) -> HRESULT {
    if !out.is_null() {
        unsafe { *out = Variant::EMPTY };
    }
    DISP_E_MEMBERNOTFOUND
}

unsafe extern "system" fn hit_test(this: This, x: i32, y: i32, out: *mut Variant) -> HRESULT {
    unsafe {
        if out.is_null() {
            return E_POINTER;
        }
        let hwnd = (*this).hwnd;
        let mut p = POINT { x, y };
        ScreenToClient(hwnd, &mut p);
        let mut r = RECT::default();
        GetClientRect(hwnd, &mut r);
        if !inside(&(r.left, r.top, r.right, r.bottom), p.x, p.y) {
            *out = Variant::EMPTY;
            return S_FALSE;
        }
        let at = crate::win::accessible_items(hwnd, |i| i.iter().rposition(|x| inside(&x.area, p.x, p.y))).flatten();
        *out = Variant::int(at.map_or(0, |i| i as i32 + 1));
        S_OK
    }
}

unsafe extern "system" fn do_default_action(this: This, child: Variant) -> HRESULT {
    unsafe {
        let Some(hit) = child.child().and_then(|id| item(this, id, |i| i.action)).flatten() else { return DISP_E_MEMBERNOTFOUND };
        crate::win::accessible_action((*this).hwnd, hit);
        S_OK
    }
}

unsafe extern "system" fn put(_: This, _: Variant, _: BSTR) -> HRESULT {
    DISP_E_MEMBERNOTFOUND
}

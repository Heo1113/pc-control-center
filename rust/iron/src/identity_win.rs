//! Process identity on Windows (src/Iron.ProcessIdentity/Native and Resolver.cs): reads what a standard user may read, on
//! one below-normal worker thread, never on the sampling thread.
//!
//! Unlike IRON, which resolves every process of the system, only the processes of the table (those using GPU memory) are
//! looked up: the sampler asks for them and gets the pending identity (executable name, "식별 중") until the worker is done.
//! A reused PID is a new instance (creation time); exited instances are dropped every 10 s.

use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::ptr::{null, null_mut};
use std::sync::mpsc::{self, RecvTimeoutError, SyncSender};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use windows_sys::Wdk::System::SystemInformation::{NtQuerySystemInformation, SystemProcessInformation};
use windows_sys::Wdk::System::Threading::{NtQueryInformationProcess, ProcessCommandLineInformation, ProcessProtectionInformation};
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, HANDLE, INVALID_HANDLE_VALUE, UNICODE_STRING};
use windows_sys::Win32::Globalization::GetUserDefaultUILanguage;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_DIRECTORY, FILE_VER_GET_LOCALISED, FILE_VER_GET_NEUTRAL, GetFileAttributesExW, GetFileExInfoStandard, GetFileVersionInfoExW,
    GetFileVersionInfoSizeExW, VerQueryValueW, WIN32_FILE_ATTRIBUTE_DATA,
};
use windows_sys::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, MODULEENTRY32W, Module32FirstW, Module32NextW, TH32CS_SNAPMODULE, TH32CS_SNAPMODULE32};
use windows_sys::Win32::System::Registry::{HKEY, HKEY_CLASSES_ROOT, HKEY_LOCAL_MACHINE, RRF_RT_ANY, RRF_RT_REG_EXPAND_SZ, RRF_RT_REG_SZ, RegGetValueW};
use windows_sys::Win32::System::Services::{
    CloseServiceHandle, ENUM_SERVICE_STATUS_PROCESSW, EnumServicesStatusExW, OpenSCManagerW, SC_ENUM_PROCESS_INFO, SC_MANAGER_CONNECT, SC_MANAGER_ENUMERATE_SERVICE,
    SERVICE_ACTIVE, SERVICE_WIN32,
};

/// SERVICE_USER_SERVICE | SERVICE_USERSERVICE_INSTANCE (winnt.h): per-user services, which svchost also hosts.
const USER_SERVICES: u32 = 0x40 | 0x80;
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
use windows_sys::Win32::System::Threading::{
    GetCurrentThread, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL,
};
use windows_sys::Win32::UI::Shell::{ExtractIconExW, SHFILEINFOW, SHGFI_ICON, SHGFI_LARGEICON, SHGFI_SMALLICON, SHGetFileInfoW, SHLoadIndirectString};
use windows_sys::Win32::UI::WindowsAndMessaging::HICON;

use crate::identity::{self, ComAppId, ComClsid, Facts, FileInfo, HostContext, Identity, Module, RoleDictionary, Service};

const EVICT_EVERY: Duration = Duration::from_secs(10);
const MODULE_RECHECK: Duration = Duration::from_secs(3);
const QUEUE: usize = 256;
const MAX_MODULES: usize = 2048;

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn from_wide(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

// ---------- the process list ----------

#[derive(Clone)]
struct Proc {
    parent: u32,
    name: String,
    created: u64,
}

/// Every process with parent and creation time, without opening any (SystemProcessInformation). The buffer lives only for
/// this call.
fn snapshot() -> Option<HashMap<u32, Proc>> {
    const STATUS_INFO_LENGTH_MISMATCH: i32 = 0xC000_0004_u32 as i32;
    const STATUS_BUFFER_TOO_SMALL: i32 = 0xC000_0023_u32 as i32;
    let mut size: u32 = 512 * 1024;
    for _ in 0..6 {
        let mut buf = vec![0u64; size as usize / 8];
        let mut need = 0u32;
        // SAFETY: the buffer is `size` bytes and 8-aligned.
        let st = unsafe { NtQuerySystemInformation(SystemProcessInformation, buf.as_mut_ptr().cast(), size, &mut need) };
        if st == STATUS_INFO_LENGTH_MISMATCH || st == STATUS_BUFFER_TOO_SMALL {
            size = (need + 64 * 1024).max(size * 2);
            continue;
        }
        if st < 0 {
            return None;
        }
        // SYSTEM_PROCESS_INFORMATION (x64): NextEntryOffset @0, CreateTime @32, ImageName (UNICODE_STRING) @56,
        // UniqueProcessId @80, InheritedFromUniqueProcessId @88
        let base = buf.as_ptr().cast::<u8>();
        let mut out = HashMap::with_capacity(512);
        let mut offset = 0usize;
        loop {
            if offset + 96 > size as usize {
                break;
            }
            // SAFETY: offsets inside the buffer the system filled; unaligned reads for safety.
            unsafe {
                let p = base.add(offset);
                let next = (p as *const u32).read_unaligned();
                let created = (p.add(32) as *const u64).read_unaligned();
                let us = (p.add(56) as *const UNICODE_STRING).read_unaligned();
                let pid = (p.add(80) as *const usize).read_unaligned() as u32;
                let parent = (p.add(88) as *const usize).read_unaligned() as u32;
                let name = if us.Buffer.is_null() {
                    if pid == 0 { "System Idle Process".to_string() } else { "System".to_string() }
                } else {
                    String::from_utf16_lossy(std::slice::from_raw_parts(us.Buffer, us.Length as usize / 2))
                };
                out.insert(pid, Proc { parent, name, created });
                if next == 0 {
                    break;
                }
                offset += next as usize;
            }
        }
        return Some(out);
    }
    None
}

/// Every process's executable name by PID (as IRON's process list, so protected processes have theirs too); None when the
/// list cannot be read.
pub fn process_names() -> Option<HashMap<u32, String>> {
    snapshot().map(|s| s.into_iter().map(|(pid, p)| (pid, p.name)).collect())
}

// ---------- one process ----------

fn reason(error: u32) -> String {
    match error {
        5 => "권한 부족".into(),
        87 => "종료됨".into(),
        e => format!("오류 {e}"),
    }
}

struct Handle(HANDLE);

impl Drop for Handle {
    fn drop(&mut self) {
        // SAFETY: a handle this module opened.
        unsafe { CloseHandle(self.0) };
    }
}

fn open(pid: u32) -> Result<Handle, String> {
    // SAFETY: plain call; the handle is closed by Handle.
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() { Err(reason(unsafe { GetLastError() })) } else { Ok(Handle(h)) }
}

fn image_path(h: &Handle) -> Result<String, String> {
    for cap in [1024u32, 32768] {
        let mut buf = vec![0u16; cap as usize];
        let mut size = cap;
        // SAFETY: the buffer holds `size` characters.
        if unsafe { QueryFullProcessImageNameW(h.0, 0, buf.as_mut_ptr(), &mut size) } != 0 {
            return Ok(String::from_utf16_lossy(&buf[..size as usize]));
        }
        // SAFETY: plain call.
        let e = unsafe { GetLastError() };
        if e != 122 {
            return Err(reason(e));
        }
    }
    Err("경로가 너무 김".into())
}

/// "보호 프로세스(PPL)" / "보호 프로세스" when Windows protects the process (security software, csrss ...).
fn protection(h: &Handle) -> Option<&'static str> {
    let mut p = 0u8;
    // SAFETY: one byte out.
    let st = unsafe { NtQueryInformationProcess(h.0, ProcessProtectionInformation, (&mut p as *mut u8).cast(), 1, null_mut()) };
    if st < 0 {
        return None;
    }
    match p & 7 {
        1 => Some("보호 프로세스(PPL)"),
        2 => Some("보호 프로세스"),
        _ => None,
    }
}

/// ProcessCommandLineInformation (60): works with PROCESS_QUERY_LIMITED_INFORMATION; the buffer grows to the reported size.
fn command_line(h: &Handle) -> Result<String, String> {
    const TOO_SMALL: [u32; 3] = [0xC000_0004, 0xC000_0023, 0x8000_0005];
    let mut size: u32 = 2048;
    for _ in 0..5 {
        if size > 1 << 20 {
            break;
        }
        let mut buf = vec![0u64; (size as usize).div_ceil(8)];
        let mut ret = 0u32;
        // SAFETY: the buffer is `size` bytes and 8-aligned; the string it returns points into it.
        let st = unsafe { NtQueryInformationProcess(h.0, ProcessCommandLineInformation, buf.as_mut_ptr().cast(), size, &mut ret) };
        if TOO_SMALL.contains(&(st as u32)) {
            size = ret.max(size * 2);
            continue;
        }
        if st < 0 {
            return Err(if st as u32 == 0xC000_0022 {
                match protection(h) {
                    Some(kind) => format!("{kind} — 명령줄·모듈은 읽을 수 없음(정상)"),
                    None => "권한 부족".into(),
                }
            } else {
                format!("NTSTATUS 0x{:08X}", st as u32)
            });
        }
        // SAFETY: the system wrote a UNICODE_STRING at the start whose buffer lies inside `buf`.
        let us = unsafe { (buf.as_ptr() as *const UNICODE_STRING).read() };
        if us.Buffer.is_null() || us.Length == 0 {
            return Ok(String::new());
        }
        // SAFETY: as above.
        return Ok(String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(us.Buffer, us.Length as usize / 2) }));
    }
    Err("버퍼 한도 초과".into())
}

fn module_paths(pid: u32) -> Option<Vec<String>> {
    for _ in 0..2 {
        // SAFETY: plain call; the snapshot is closed below.
        let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid) };
        if snap == INVALID_HANDLE_VALUE {
            // SAFETY: plain call.
            if unsafe { GetLastError() } == 24 {
                continue; // ERROR_BAD_LENGTH: the module list changed while reading
            }
            return None;
        }
        let snap = Handle(snap);
        let mut list = Vec::new();
        // SAFETY: dwSize set; the entry is plain data.
        unsafe {
            let mut e: MODULEENTRY32W = std::mem::zeroed();
            e.dwSize = size_of::<MODULEENTRY32W>() as u32;
            if Module32FirstW(snap.0, &mut e) != 0 {
                loop {
                    list.push(from_wide(&e.szExePath));
                    if list.len() >= MAX_MODULES || Module32NextW(snap.0, &mut e) == 0 {
                        break;
                    }
                }
            }
        }
        return Some(list);
    }
    None
}

// ---------- the registry, files and services ----------

/// A string value (REG_SZ, or REG_EXPAND_SZ expanded); `value` None = the key's default value.
fn reg_string(root: HKEY, key: &str, value: Option<&str>) -> Option<String> {
    let k = wide(key);
    let v = value.map(wide);
    let vp = v.as_ref().map_or(null(), |v| v.as_ptr());
    let mut size = 0u32;
    // SAFETY: size query, then a buffer of that size.
    unsafe {
        if RegGetValueW(root, k.as_ptr(), vp, RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, null_mut(), null_mut(), &mut size) != 0 || size < 2 {
            return None;
        }
        let mut buf = vec![0u16; size as usize / 2 + 1];
        size = (buf.len() * 2) as u32;
        if RegGetValueW(root, k.as_ptr(), vp, RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, null_mut(), buf.as_mut_ptr().cast(), &mut size) != 0 {
            return None;
        }
        Some(from_wide(&buf))
    }
}

fn reg_has_value(root: HKEY, key: &str, value: &str) -> bool {
    let (k, v) = (wide(key), wide(value));
    // SAFETY: existence query without data.
    unsafe { RegGetValueW(root, k.as_ptr(), v.as_ptr(), RRF_RT_ANY, null_mut(), null_mut(), null_mut()) == 0 }
}

fn file_stamp(path: &str) -> Option<u64> {
    let p = wide(path);
    // SAFETY: plain data out.
    unsafe {
        let mut d: WIN32_FILE_ATTRIBUTE_DATA = std::mem::zeroed();
        if GetFileAttributesExW(p.as_ptr(), GetFileExInfoStandard, (&mut d as *mut WIN32_FILE_ATTRIBUTE_DATA).cast()) == 0 || d.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY != 0 {
            return None;
        }
        let write = ((d.ftLastWriteTime.dwHighDateTime as u64) << 32) | d.ftLastWriteTime.dwLowDateTime as u64;
        let len = ((d.nFileSizeHigh as u64) << 32) | d.nFileSizeLow as u64;
        Some(write.wrapping_mul(31).wrapping_add(len))
    }
}

/// Version strings with Korean MUI first (FILE_VER_GET_LOCALISED | FILE_VER_GET_NEUTRAL).
fn read_version(path: &str) -> Option<FileInfo> {
    file_stamp(path)?;
    let p = wide(path);
    let flags = FILE_VER_GET_LOCALISED | FILE_VER_GET_NEUTRAL;
    let mut info = FileInfo::default();
    // SAFETY: the data buffer has the size the system asked for; VerQueryValueW returns pointers into it.
    unsafe {
        let size = GetFileVersionInfoSizeExW(flags, p.as_ptr(), null_mut());
        if size == 0 {
            return Some(info);
        }
        let mut data = vec![0u8; size as usize];
        if GetFileVersionInfoExW(flags, p.as_ptr(), 0, size, data.as_mut_ptr().cast()) == 0 {
            return Some(info);
        }
        let query = |sub: &str| -> Option<(*const c_void, u32)> {
            let s = wide(sub);
            let mut v: *mut c_void = null_mut();
            let mut len = 0u32;
            (VerQueryValueW(data.as_ptr().cast(), s.as_ptr(), &mut v, &mut len) != 0 && !v.is_null()).then_some((v as *const c_void, len))
        };
        let mut pairs: Vec<(u16, u16)> = Vec::new();
        if let Some((v, len)) = query("\\VarFileInfo\\Translation") {
            for i in 0..(len / 4) as usize {
                let w = (v as *const u16).add(i * 2);
                pairs.push((w.read_unaligned(), w.add(1).read_unaligned()));
            }
        }
        let ui = GetUserDefaultUILanguage();
        let (lang, cp) = [0x0412, ui, 0x0409, 0x0000]
            .iter()
            .find_map(|want| pairs.iter().find(|p| p.0 == *want).copied())
            .or(pairs.first().copied())
            .unwrap_or((0x0409, 0x04B0));
        let get = |key: &str| -> Option<String> {
            let (v, len) = query(&format!("\\StringFileInfo\\{lang:04X}{cp:04X}\\{key}"))?;
            if len <= 1 {
                return None;
            }
            let s = from_wide(std::slice::from_raw_parts(v as *const u16, len as usize));
            let s = s.trim();
            (!s.is_empty()).then(|| s.to_string())
        };
        info.description = get("FileDescription");
        info.product = get("ProductName");
        info.company = get("CompanyName");
        info.version = get("FileVersion");
    }
    Some(info)
}

/// "@%SystemRoot%\system32\xyz.dll,-123" → the localized (Korean MUI) string; anything else unchanged.
fn load_indirect(value: &str) -> String {
    if !value.starts_with('@') {
        return value.to_string();
    }
    let src = wide(value);
    let mut buf = vec![0u16; 1024];
    // SAFETY: the buffer holds 1024 characters.
    let hr = unsafe { SHLoadIndirectString(src.as_ptr(), buf.as_mut_ptr(), buf.len() as u32, null_mut()) };
    let s = from_wide(&buf);
    if hr >= 0 && !s.is_empty() { s } else { value.to_string() }
}

/// PID → services from one service-manager enumeration; None when the service manager cannot be queried.
fn query_services() -> Option<HashMap<u32, Vec<Service>>> {
    // SAFETY: the manager handle is closed below.
    let scm = unsafe { OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE) };
    if scm.is_null() {
        return None;
    }
    let out = enumerate(scm, SERVICE_WIN32 | USER_SERVICES).or_else(|| enumerate(scm, SERVICE_WIN32));
    // SAFETY: opened above.
    unsafe { CloseServiceHandle(scm) };
    out
}

fn enumerate(scm: windows_sys::Win32::System::Services::SC_HANDLE, types: u32) -> Option<HashMap<u32, Vec<Service>>> {
    let mut map: HashMap<u32, Vec<Service>> = HashMap::new();
    let mut resume = 0u32;
    let mut size = 64 * 1024u32;
    for _ in 0..64 {
        let mut buf = vec![0u64; size as usize / 8];
        let (mut needed, mut count) = (0u32, 0u32);
        // SAFETY: the buffer is `size` bytes; the entries point into it.
        unsafe {
            let ok = EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, types, SERVICE_ACTIVE, buf.as_mut_ptr().cast(), size, &mut needed, &mut count, &mut resume, null());
            let err = if ok != 0 { 0 } else { GetLastError() };
            if ok == 0 && err != 234 {
                return None;
            }
            let entries = std::slice::from_raw_parts(buf.as_ptr() as *const ENUM_SERVICE_STATUS_PROCESSW, count as usize);
            for e in entries {
                let pid = e.ServiceStatusProcess.dwProcessId;
                if pid == 0 {
                    continue;
                }
                let name = pwstr(e.lpServiceName);
                let display = load_indirect(&{
                    let d = pwstr(e.lpDisplayName);
                    if d.is_empty() { name.clone() } else { d }
                });
                map.entry(pid).or_default().push(Service { name, display });
            }
            if ok != 0 {
                break;
            }
            size = (needed + 4096).max(size);
        }
    }
    Some(map)
}

/// A NUL-terminated wide string the system owns.
unsafe fn pwstr(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut n = 0;
    // SAFETY: NUL-terminated by contract.
    unsafe {
        while *p.add(n) != 0 {
            n += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(p, n))
    }
}

/// Per-user service instance "name_1a2b3c" → its template "name".
fn service_template(name: &str) -> &str {
    if let Some(i) = name.rfind('_') {
        let tail = &name[i + 1..];
        if tail.len() >= 4 && tail.chars().all(|c| c.is_ascii_hexdigit()) {
            return &name[..i];
        }
    }
    name
}

/// The classifier's view of the system, with the caches IRON keeps (files by path re-checked every 60 s, COM registrations,
/// service snapshot of 15 s, service descriptions). Worker thread only.
/// Version info, file stamp, last check.
type FileEntry = (Option<FileInfo>, Option<u64>, Instant);
/// When it was taken; None when the service manager could not be queried.
type ServiceSnapshot = (Instant, Option<HashMap<u32, Vec<Service>>>);

#[derive(Default)]
struct WinContext {
    files: RefCell<HashMap<String, FileEntry>>,
    appids: RefCell<HashMap<String, Option<ComAppId>>>,
    clsids: RefCell<HashMap<String, Option<ComClsid>>>,
    descriptions: RefCell<HashMap<String, Option<String>>>,
    services: RefCell<Option<ServiceSnapshot>>,
    refreshed_for: RefCell<HashSet<u32>>,
    /// Program icons by path: never destroyed while the program runs (rows still draw them), at most MAX_ICONS.
    icons: RefCell<HashMap<String, Option<(usize, usize)>>>,
}

const MAX_ICONS: usize = 256;

/// The icon Windows shows for a file, in one size; null when it gives none. The caller owns it.
fn shell_icon(path: &[u16], size: u32) -> HICON {
    // SAFETY: a NUL-terminated path; the record is plain data.
    unsafe {
        let mut info: SHFILEINFOW = std::mem::zeroed();
        if SHGetFileInfoW(path.as_ptr(), 0, &mut info, size_of::<SHFILEINFOW>() as u32, SHGFI_ICON | size) == 0 { null_mut() } else { info.hIcon }
    }
}

impl WinContext {
    fn file(&self, path: &str) -> Option<FileInfo> {
        let key = path.to_lowercase();
        let mut files = self.files.borrow_mut();
        if let Some((info, stamp, at)) = files.get_mut(&key) {
            if at.elapsed() < Duration::from_secs(60) {
                return info.clone();
            }
            if file_stamp(path) == *stamp {
                *at = Instant::now();
                return info.clone();
            }
        }
        if files.len() >= 512 {
            // the least recently checked tenth goes
            let mut ages: Vec<(String, Instant)> = files.iter().map(|(k, v)| (k.clone(), v.2)).collect();
            ages.sort_by_key(|a| a.1);
            for (k, _) in ages.into_iter().take(52) {
                files.remove(&k);
            }
        }
        let info = read_version(path);
        files.insert(key, (info.clone(), file_stamp(path), Instant::now()));
        info
    }

    fn services(&self, pid: u32, svchost: bool) -> Option<Vec<Service>> {
        let mut cache = self.services.borrow_mut();
        let stale = cache.as_ref().is_none_or(|(at, _)| at.elapsed() >= Duration::from_secs(15));
        let unknown_host = svchost
            && cache.as_ref().is_some_and(|(_, m)| m.as_ref().is_some_and(|m| !m.contains_key(&pid)))
            && self.refreshed_for.borrow_mut().insert(pid);
        if stale || unknown_host {
            *cache = Some((Instant::now(), query_services()));
        }
        let map = cache.as_ref()?.1.as_ref()?;
        Some(map.get(&pid).cloned().unwrap_or_default())
    }

    /// The small and large icon of a program file (its first icon); None when it has none.
    fn icon(&self, path: &str) -> Option<(usize, usize)> {
        let key = path.to_lowercase();
        if let Some(hit) = self.icons.borrow().get(&key) {
            return *hit;
        }
        if self.icons.borrow().len() >= MAX_ICONS {
            return None; // the letter mark from here on: icons already handed out stay valid
        }
        let p = wide(path);
        let (mut large, mut small): (HICON, HICON) = (null_mut(), null_mut());
        // SAFETY: two out handles for one icon.
        let n = unsafe { ExtractIconExW(p.as_ptr(), 0, &mut large, &mut small, 1) };
        if n == 0 || large.is_null() {
            // no icon of its own: the one Windows shows for the file, as IRON does
            large = shell_icon(&p, SHGFI_LARGEICON);
        }
        if small.is_null() && !large.is_null() {
            small = shell_icon(&p, SHGFI_SMALLICON);
        }
        let (small, large) = (if small.is_null() { large } else { small }, if large.is_null() { small } else { large });
        let icon = (!large.is_null()).then_some((small as usize, large as usize));
        self.icons.borrow_mut().insert(key, icon);
        icon
    }

    fn trim(&self) {
        if self.appids.borrow().len() > 256 {
            self.appids.borrow_mut().clear();
        }
        if self.clsids.borrow().len() > 256 {
            self.clsids.borrow_mut().clear();
        }
        if self.descriptions.borrow().len() > 2048 {
            self.descriptions.borrow_mut().clear();
        }
        if self.refreshed_for.borrow().len() > 1024 {
            self.refreshed_for.borrow_mut().clear();
        }
    }
}

impl HostContext for WinContext {
    fn lookup_appid(&self, id: &str) -> Option<ComAppId> {
        self.appids
            .borrow_mut()
            .entry(id.to_string())
            .or_insert_with(|| {
                let key = format!("AppID\\{id}");
                let exists = reg_string(HKEY_CLASSES_ROOT, &key, None).is_some() || reg_has_value(HKEY_CLASSES_ROOT, &key, "DllSurrogate");
                exists.then(|| ComAppId {
                    name: reg_string(HKEY_CLASSES_ROOT, &key, None).map(|n| load_indirect(&n)),
                    dll_surrogate: reg_has_value(HKEY_CLASSES_ROOT, &key, "DllSurrogate"),
                })
            })
            .clone()
    }

    fn lookup_clsid(&self, id: &str) -> Option<ComClsid> {
        self.clsids
            .borrow_mut()
            .entry(id.to_string())
            .or_insert_with(|| {
                let key = format!("CLSID\\{id}");
                let name = reg_string(HKEY_CLASSES_ROOT, &key, Some("LocalizedString")).or_else(|| reg_string(HKEY_CLASSES_ROOT, &key, None));
                let server = reg_string(HKEY_CLASSES_ROOT, &format!("{key}\\InprocServer32"), None);
                let app_id = reg_string(HKEY_CLASSES_ROOT, &key, Some("AppID")).and_then(|a| identity::parse_guid(&a));
                (name.is_some() || server.is_some() || app_id.is_some()).then(|| ComClsid { name: name.map(|n| load_indirect(&n)), inproc_server: server, app_id })
            })
            .clone()
    }

    fn get_file(&self, path: &str) -> Option<FileInfo> {
        self.file(path)
    }

    fn resolve_system_path(&self, file_name: &str) -> Option<String> {
        let mut buf = [0u16; 260];
        // SAFETY: the buffer holds 260 characters.
        let n = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) } as usize;
        if n == 0 || n >= buf.len() {
            return None;
        }
        let p = format!("{}\\{file_name}", String::from_utf16_lossy(&buf[..n]));
        self.file_exists(&p).then_some(p)
    }

    fn read_package_name(&self, directory: &str) -> Option<String> {
        let mut dir = std::path::PathBuf::from(directory);
        for _ in 0..3 {
            let f = dir.join("package.json");
            if let Ok(meta) = std::fs::metadata(&f)
                && meta.is_file()
                && meta.len() < 256 * 1024
            {
                let text = std::fs::read_to_string(&f).ok()?;
                let v: serde_json::Value = serde_json::from_str(&text).ok()?;
                return v.get("name").and_then(|n| n.as_str()).map(String::from);
            }
            if !dir.pop() || dir.as_os_str().is_empty() {
                break;
            }
        }
        None
    }

    fn file_exists(&self, path: &str) -> bool {
        file_stamp(path).is_some()
    }

    /// HKLM\SYSTEM\CurrentControlSet\Services\name\Description ("@dll,-id" expanded to the localized text); per-user service
    /// instances fall back to their template.
    fn service_description(&self, service: &str) -> Option<String> {
        self.descriptions
            .borrow_mut()
            .entry(service.to_lowercase())
            .or_insert_with(|| {
                let template = service_template(service);
                for (i, candidate) in [service, template].into_iter().enumerate() {
                    if i == 1 && candidate.eq_ignore_ascii_case(service) {
                        break;
                    }
                    if let Some(raw) = reg_string(HKEY_LOCAL_MACHINE, &format!("SYSTEM\\CurrentControlSet\\Services\\{candidate}"), Some("Description")) {
                        if raw.is_empty() {
                            continue;
                        }
                        let t = load_indirect(raw.trim());
                        return (!t.starts_with('@')).then_some(t);
                    }
                }
                None
            })
            .clone()
    }
}

// ---------- the resolver ----------

struct Job {
    pid: u32,
    module_check: u8,
    /// Read the program's icon too.
    icon: bool,
}

#[derive(Default)]
struct Shared {
    done: HashMap<u32, Arc<Identity>>,
    pending: HashSet<u32>,
    shown_pending: HashMap<u32, Arc<Identity>>,
}

/// Resolves identities off the sampling thread. [`Resolver::identify`] never blocks: a process not resolved yet shows its
/// executable name and "식별 중" until the worker has read it.
pub struct Resolver {
    shared: Arc<Mutex<Shared>>,
    tx: Option<SyncSender<Job>>,
    worker: Option<JoinHandle<()>>,
}

impl Resolver {
    pub fn start() -> Resolver {
        let shared = Arc::new(Mutex::new(Shared::default()));
        let (tx, rx) = mpsc::sync_channel::<Job>(QUEUE);
        let s = shared.clone();
        let worker = std::thread::Builder::new().name("identity".into()).stack_size(256 * 1024).spawn(move || work(rx, s)).ok();
        Resolver { shared, tx: Some(tx), worker }
    }

    /// How many processes are identified (the diagnostics line).
    pub fn count(&self) -> usize {
        self.shared.lock().unwrap_or_else(|e| e.into_inner()).done.len()
    }

    /// The identity of the process with this PID now, or its pending identity while it is being read. Its icon is read only
    /// with `icon` (a screen can show the process): Windows' icon code stays in memory once it was used.
    pub fn identify(&self, pid: u32, name: &str, icon: bool) -> Arc<Identity> {
        let mut st = self.shared.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(i) = st.done.get(&pid) {
            if i.image_name.eq_ignore_ascii_case(name) {
                let i = i.clone();
                if icon && !i.icon_read && st.pending.insert(pid) && self.tx.as_ref().is_none_or(|tx| tx.try_send(Job { pid, module_check: 0, icon }).is_err()) {
                    st.pending.remove(&pid);
                }
                return i;
            }
            st.done.remove(&pid); // another program has this PID now
        }
        if st.pending.insert(pid) && self.tx.as_ref().is_none_or(|tx| tx.try_send(Job { pid, module_check: 0, icon }).is_err()) {
            st.pending.remove(&pid); // queue full: asked again on the next sample
        }
        let pending = st.shown_pending.entry(pid).or_insert_with(|| Arc::new(identity::compose_pending(pid, name)));
        if !pending.image_name.eq_ignore_ascii_case(name) {
            *pending = Arc::new(identity::compose_pending(pid, name));
        }
        pending.clone()
    }
}

impl Drop for Resolver {
    fn drop(&mut self) {
        self.tx = None; // the worker ends at its next wait
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
    }
}

fn work(rx: mpsc::Receiver<Job>, shared: Arc<Mutex<Shared>>) {
    // SAFETY: plain call on this thread.
    unsafe {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
        CoInitializeEx(null(), COINIT_MULTITHREADED as u32); // SHGetFileInfoW asks for it; it lasts as long as the thread
    }
    let ctx = WinContext::default();
    let dict = RoleDictionary::get();
    let mut snap: Option<(Instant, HashMap<u32, Proc>)> = None;
    let mut module_checks: HashMap<(u32, u64), u8> = HashMap::new();
    let mut rechecks: Vec<(Instant, Job)> = Vec::new();
    let mut last_evict = Instant::now();
    loop {
        let wait = rechecks.iter().map(|(at, _)| at.saturating_duration_since(Instant::now())).min().unwrap_or(EVICT_EVERY).min(EVICT_EVERY);
        let mut jobs: Vec<Job> = Vec::new();
        match rx.recv_timeout(wait) {
            Ok(j) => jobs.push(j),
            Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => return,
        }
        jobs.extend(rx.try_iter());
        let now = Instant::now();
        let (due, later): (Vec<_>, Vec<_>) = rechecks.into_iter().partition(|(at, _)| *at <= now);
        rechecks = later;
        jobs.extend(due.into_iter().map(|(_, j)| j));

        if !jobs.is_empty() && snap.as_ref().is_none_or(|(at, _)| at.elapsed() >= Duration::from_secs(2)) {
            snap = snapshot().map(|s| (Instant::now(), s));
        }
        while let Some(job) = jobs.pop() {
            let procs = snap.as_ref().map(|(_, s)| s);
            let Some(e) = procs.and_then(|s| s.get(&job.pid)).cloned() else {
                lock(&shared).pending.remove(&job.pid); // exited (or no process list): asked again if it is still shown
                continue;
            };
            let key = (job.pid, e.created);
            if job.module_check > 0 {
                let n = module_checks.entry(key).or_insert(0);
                *n += 1;
                if *n > 2 {
                    continue;
                }
            } else {
                let known = lock(&shared).done.get(&job.pid).filter(|i| i.created == e.created && i.image_name.eq_ignore_ascii_case(&e.name)).cloned();
                if let Some(mut i) = known {
                    if job.icon && !i.icon_read {
                        // only the icon is missing: what the module check found stays (it runs at most twice per process)
                        let path = open(job.pid).ok().and_then(|h| image_path(&h).ok());
                        let info = Arc::make_mut(&mut i);
                        (info.icon, info.icon_read) = (path.and_then(|p| ctx.icon(&p)), true);
                        lock(&shared).done.insert(job.pid, i);
                    }
                    lock(&shared).pending.remove(&job.pid);
                    continue;
                }
            }
            let parent = procs.and_then(|s| s.get(&e.parent)).filter(|p| p.created <= e.created).map(|p| p.name.clone());
            let (mut info, wants) = resolve(&job, &e, parent, &ctx, dict);
            {
                let mut st = lock(&shared);
                if let Some(old) = st.done.get(&job.pid).filter(|o| o.created == info.created && o.icon_read && !info.icon_read) {
                    (info.icon, info.icon_read) = (old.icon, true); // a module check asked for before the icon was
                }
                st.done.insert(job.pid, Arc::new(info));
                st.pending.remove(&job.pid);
                st.shown_pending.remove(&job.pid);
            }
            if wants {
                match module_checks.get(&key).copied().unwrap_or(0) {
                    0 => jobs.push(Job { module_check: 1, ..job }),
                    1 => rechecks.push((Instant::now() + MODULE_RECHECK, Job { module_check: 2, ..job })),
                    _ => {}
                }
            }
        }

        if last_evict.elapsed() >= EVICT_EVERY {
            last_evict = Instant::now();
            let any = !lock(&shared).done.is_empty() || !module_checks.is_empty();
            if any && let Some(s) = snapshot() {
                let alive = |pid: &u32, created: u64| s.get(pid).is_some_and(|p| p.created == created);
                lock(&shared).done.retain(|pid, i| alive(pid, i.created));
                module_checks.retain(|(pid, created), _| alive(pid, *created));
                snap = Some((Instant::now(), s));
            }
            ctx.trim();
        }
    }
}

fn lock(m: &Mutex<Shared>) -> std::sync::MutexGuard<'_, Shared> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

/// Reads what a standard user may read and composes the identity; every failure becomes a note.
fn resolve(job: &Job, e: &Proc, parent: Option<String>, ctx: &WinContext, dict: &RoleDictionary) -> (Identity, bool) {
    let Job { pid, module_check, icon } = *job;
    let mut f = Facts { pid, created: e.created, image_name: e.name.clone(), parent, ..Facts::default() };
    if pid > 4 {
        match open(pid) {
            Ok(h) => {
                match image_path(&h) {
                    Ok(p) => f.image_path = Some(p),
                    Err(why) => f.notes.push(format!("실행 파일 경로: {why}")),
                }
                match command_line(&h) {
                    Ok(c) => f.command_line = Some(c),
                    Err(why) => f.notes.push(format!("명령줄: {why}")),
                }
            }
            Err(why) => {
                f.notes.push(format!("실행 파일 경로: {why}"));
                f.notes.push(format!("명령줄: {why}"));
            }
        }
    }
    f.file = f.image_path.as_deref().and_then(|p| ctx.file(p));
    let svchost = e.name.eq_ignore_ascii_case("svchost.exe");
    f.services = ctx.services(pid, svchost);
    if module_check > 0 && e.name.eq_ignore_ascii_case("dllhost.exe") {
        f.modules_attempted = true;
        f.modules = module_paths(pid).map(|paths| {
            paths
                .into_iter()
                .map(|p| {
                    let file = if identity::is_non_windows_module(&p) { ctx.file(&p) } else { None };
                    Module { path: p, file }
                })
                .collect()
        });
    }
    // the raw command line lives only in this call; the identity keeps its redacted form
    let (mut info, wants) = identity::compose(&f, ctx, dict);
    if icon {
        (info.icon, info.icon_read) = (f.image_path.as_deref().and_then(|p| ctx.icon(p)), true);
    }
    (info, wants)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn protected_processes_have_names() {
        let names = process_names().expect("process list");
        assert!(names.values().any(|n| n.eq_ignore_ascii_case("csrss.exe")), "{names:?}");
    }

    #[test]
    fn the_icon_is_read_once_it_is_asked_for() {
        let pid = std::process::id();
        let name = process_names().expect("process list")[&pid].clone();
        let r = Resolver::start();
        let wait = |icon: bool, ready: &dyn Fn(&Identity) -> bool| {
            for _ in 0..100 {
                let i = r.identify(pid, &name, icon);
                if ready(&i) {
                    return i;
                }
                std::thread::sleep(Duration::from_millis(100));
            }
            panic!("not identified in 10 s");
        };
        let i = wait(false, &|i| i.created != 0);
        assert!(i.icon.is_none() && !i.icon_read);
        let mut found = (*i).clone();
        found.notes.push("found by a module check".into());
        lock(&r.shared).done.insert(pid, Arc::new(found));
        let i = wait(true, &|i| i.icon_read);
        assert!(i.notes.iter().any(|n| n == "found by a module check"), "reading the icon keeps what is known: {:?}", i.notes);
        assert!(i.icon.is_some(), "every program file has an icon in Windows");
        assert!(wait(false, &|_| true).icon.is_some(), "an icon once read stays");
    }

    #[test]
    fn a_program_without_an_icon_gets_the_shells() {
        // SAFETY: the test thread's own apartment.
        unsafe { CoInitializeEx(null(), COINIT_MULTITHREADED as u32) };
        let path = std::env::temp_dir().join("iron-no-icon.exe");
        std::fs::write(&path, b"").unwrap();
        let p: Vec<u16> = path.to_string_lossy().encode_utf16().chain([0]).collect();
        assert!(!shell_icon(&p, SHGFI_LARGEICON).is_null());
        std::fs::remove_file(&path).unwrap();
    }
}

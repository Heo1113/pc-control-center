//! Windows readers: CPU (GetSystemTimes), memory (GlobalMemoryStatusEx), NVIDIA GPUs (NVML, loaded from System32 at run
//! time) and per-process GPU memory (the WDDM performance counters "GPU Process Memory"). Every reader reports why it
//! has no value instead of showing zero.

use crate::model::{aggregate, GpuReading, Snapshot};
use std::collections::HashMap;
use std::ffi::c_void;
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::{CloseHandle, FreeLibrary, FILETIME, HMODULE};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32};
use windows_sys::Win32::System::Performance::{
    PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData, PdhGetFormattedCounterArrayW, PdhOpenQueryW, PDH_FMT_COUNTERVALUE_ITEM_W,
    PDH_FMT_LARGE, PDH_HCOUNTER, PDH_HQUERY, PDH_MORE_DATA,
};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{GetSystemTimes, OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn ticks(t: &FILETIME) -> u64 {
    (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime)
}

pub struct Sensors {
    cpu_prev: Option<(u64, u64)>, // (idle, kernel + user); kernel time includes idle time
    nvml: Result<Nvml, String>,
    pdh: Result<GpuProcessCounters, String>,
    names: HashMap<u32, String>,
}

impl Sensors {
    pub fn new() -> Self {
        Sensors { cpu_prev: None, nvml: Nvml::load(), pdh: GpuProcessCounters::open(), names: HashMap::new() }
    }

    /// One sample. `with_processes` reads the per-process counters too (only while the window shows them).
    pub fn sample(&mut self, with_processes: bool) -> Snapshot {
        let mut s = Snapshot { cpu_pct: self.cpu(), ..Snapshot::default() };

        // SAFETY: MEMORYSTATUSEX is a plain C struct; dwLength is set as the API requires.
        unsafe {
            let mut m: MEMORYSTATUSEX = std::mem::zeroed();
            m.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
            if GlobalMemoryStatusEx(&mut m) != 0 {
                s.ram_total = m.ullTotalPhys;
                s.ram_used = m.ullTotalPhys.saturating_sub(m.ullAvailPhys);
                s.commit_limit = m.ullTotalPageFile;
                s.commit_used = m.ullTotalPageFile.saturating_sub(m.ullAvailPageFile);
            }
        }

        match &self.nvml {
            Ok(nvml) => s.gpus = nvml.read(),
            Err(why) => s.nvml_note = Some(why.clone()),
        }

        if with_processes {
            match &self.pdh {
                Ok(pdh) => match pdh.read() {
                    Ok((dedicated, shared)) => {
                        let names = &mut self.names;
                        let rows = aggregate(&dedicated, &shared, |pid| names.entry(pid).or_insert_with(|| image_name(pid)).clone());
                        // forget the names of processes that no longer use the GPU, so a reused PID is looked up again
                        names.retain(|pid, _| rows.iter().any(|r| r.pid == *pid));
                        s.procs = rows;
                    }
                    Err(why) => s.proc_note = Some(why),
                },
                Err(why) => s.proc_note = Some(why.clone()),
            }
        }
        s
    }

    fn cpu(&mut self) -> Option<f32> {
        let (mut idle, mut kernel, mut user) = (FILETIME::default(), FILETIME::default(), FILETIME::default());
        // SAFETY: three valid out pointers.
        if unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) } == 0 {
            return None;
        }
        let now = (ticks(&idle), ticks(&kernel) + ticks(&user));
        let prev = self.cpu_prev.replace(now)?;
        let total = now.1.checked_sub(prev.1)?;
        let idle = now.0.checked_sub(prev.0)?;
        (total > 0).then(|| ((1.0 - idle as f64 / total as f64) * 100.0).clamp(0.0, 100.0) as f32)
    }
}

/// The program file name of a PID, or "PID n" when it cannot be opened (a protected or another user's process).
fn image_name(pid: u32) -> String {
    if pid == 4 {
        return "System".into(); // the kernel's process has no image file to query
    }
    // SAFETY: the handle is checked and closed; the buffer length is passed in and updated by the call.
    unsafe {
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if h.is_null() {
            return format!("PID {pid}");
        }
        let mut buf = [0u16; 1024];
        let mut len = buf.len() as u32;
        let ok = QueryFullProcessImageNameW(h, 0, buf.as_mut_ptr(), &mut len) != 0;
        CloseHandle(h);
        if !ok {
            return format!("PID {pid}");
        }
        let path = String::from_utf16_lossy(&buf[..len as usize]);
        path.rsplit(['\\', '/']).next().unwrap_or(&path).to_string()
    }
}

// ---- NVML ----

const NVML_SUCCESS: i32 = 0;
const NVML_TEMPERATURE_GPU: i32 = 0;

#[repr(C)]
#[derive(Default)]
struct NvmlUtilization {
    gpu: u32,
    memory: u32,
}

#[repr(C)]
#[derive(Default)]
struct NvmlMemory {
    total: u64,
    free: u64,
    used: u64,
}

type Device = *mut c_void;

struct Nvml {
    lib: HMODULE,
    shutdown: unsafe extern "C" fn() -> i32,
    devices: Vec<(u32, Device, String)>,
    utilization: Option<unsafe extern "C" fn(Device, *mut NvmlUtilization) -> i32>,
    memory: Option<unsafe extern "C" fn(Device, *mut NvmlMemory) -> i32>,
    temperature: Option<unsafe extern "C" fn(Device, i32, *mut u32) -> i32>,
    power: Option<unsafe extern "C" fn(Device, *mut u32) -> i32>,
}

/// The first of `names` that nvml.dll exports, cast to the function type the caller names.
///
/// SAFETY: the caller must name a function type that matches the export's C signature in nvml.h.
unsafe fn symbol<T: Copy>(lib: HMODULE, names: &[&str]) -> Option<T> {
    assert_eq!(size_of::<T>(), size_of::<usize>());
    for name in names {
        let c = format!("{name}\0");
        // SAFETY: lib is a loaded module and c is NUL-terminated.
        if let Some(f) = unsafe { GetProcAddress(lib, c.as_ptr()) } {
            // SAFETY: a function pointer of the size checked above; the caller vouches for the signature.
            return Some(unsafe { std::mem::transmute_copy::<_, T>(&f) });
        }
    }
    None
}

impl Nvml {
    fn load() -> Result<Nvml, String> {
        // System32 only: nvml.dll ships with the NVIDIA driver there, and no DLL is taken from the app's folder.
        let name = wide("nvml.dll");
        // SAFETY: a NUL-terminated name and no file handle.
        let lib = unsafe { LoadLibraryExW(name.as_ptr(), null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
        if lib.is_null() {
            return Err("NVIDIA 드라이버의 nvml.dll이 없습니다 (NVIDIA GPU 없음)".into());
        }
        // SAFETY: each type below is the signature from nvml.h; failures unload the library.
        unsafe {
            let fail = |why: String| {
                FreeLibrary(lib);
                Err(why)
            };
            let Some(init) = symbol::<unsafe extern "C" fn() -> i32>(lib, &["nvmlInit_v2", "nvmlInit"]) else {
                return fail("nvml.dll에 nvmlInit이 없습니다".into());
            };
            let (Some(shutdown), Some(count), Some(handle)) = (
                symbol::<unsafe extern "C" fn() -> i32>(lib, &["nvmlShutdown"]),
                symbol::<unsafe extern "C" fn(*mut u32) -> i32>(lib, &["nvmlDeviceGetCount_v2", "nvmlDeviceGetCount"]),
                symbol::<unsafe extern "C" fn(u32, *mut Device) -> i32>(lib, &["nvmlDeviceGetHandleByIndex_v2", "nvmlDeviceGetHandleByIndex"]),
            ) else {
                return fail("nvml.dll의 필수 함수가 없습니다".into());
            };
            let rc = init();
            if rc != NVML_SUCCESS {
                return fail(format!("NVML 초기화 실패 (코드 {rc})"));
            }
            let get_name = symbol::<unsafe extern "C" fn(Device, *mut u8, u32) -> i32>(lib, &["nvmlDeviceGetName"]);
            let mut n = 0u32;
            let mut devices = Vec::new();
            if count(&mut n) == NVML_SUCCESS {
                for i in 0..n {
                    let mut d: Device = null_mut();
                    if handle(i, &mut d) != NVML_SUCCESS {
                        continue;
                    }
                    let mut buf = [0u8; 96];
                    let name = match get_name {
                        Some(f) if f(d, buf.as_mut_ptr(), buf.len() as u32) == NVML_SUCCESS => {
                            let end = buf.iter().position(|&b| b == 0).unwrap_or(buf.len());
                            String::from_utf8_lossy(&buf[..end]).into_owned()
                        }
                        _ => format!("GPU {i}"),
                    };
                    devices.push((i, d, name));
                }
            }
            if devices.is_empty() {
                shutdown();
                return fail("NVML이 GPU를 찾지 못했습니다".into());
            }
            Ok(Nvml {
                lib,
                shutdown,
                devices,
                utilization: symbol(lib, &["nvmlDeviceGetUtilizationRates"]),
                memory: symbol(lib, &["nvmlDeviceGetMemoryInfo"]),
                temperature: symbol(lib, &["nvmlDeviceGetTemperature"]),
                power: symbol(lib, &["nvmlDeviceGetPowerUsage"]),
            })
        }
    }

    fn read(&self) -> Vec<GpuReading> {
        self.devices
            .iter()
            .map(|(index, d, name)| {
                // SAFETY: d is a handle NVML gave for this session; every out value is a local of the declared layout.
                unsafe {
                    let mut g = GpuReading { index: *index, name: name.clone(), ..GpuReading::default() };
                    if let Some(f) = self.utilization {
                        let mut u = NvmlUtilization::default();
                        if f(*d, &mut u) == NVML_SUCCESS {
                            g.util_pct = Some(u.gpu);
                        }
                    }
                    if let Some(f) = self.memory {
                        let mut m = NvmlMemory::default();
                        if f(*d, &mut m) == NVML_SUCCESS {
                            g.mem_used = Some(m.used);
                            g.mem_total = Some(m.total);
                        }
                    }
                    if let Some(f) = self.temperature {
                        let mut t = 0u32;
                        if f(*d, NVML_TEMPERATURE_GPU, &mut t) == NVML_SUCCESS {
                            g.temp_c = Some(t);
                        }
                    }
                    if let Some(f) = self.power {
                        let mut mw = 0u32;
                        if f(*d, &mut mw) == NVML_SUCCESS {
                            g.power_w = Some(mw as f32 / 1000.0);
                        }
                    }
                    g
                }
            })
            .collect()
    }
}

impl Drop for Nvml {
    fn drop(&mut self) {
        // SAFETY: init succeeded in load(), so one shutdown balances it; the library is then unloaded.
        unsafe {
            (self.shutdown)();
            FreeLibrary(self.lib);
        }
    }
}

// ---- WDDM per-process GPU memory ----

/// (counter instance name, value) for every instance of one counter.
type Instances = Vec<(String, i64)>;

struct GpuProcessCounters {
    query: PDH_HQUERY,
    dedicated: PDH_HCOUNTER,
    shared: PDH_HCOUNTER,
}

impl GpuProcessCounters {
    fn open() -> Result<Self, String> {
        // SAFETY: out pointers are locals; the query is closed on failure.
        unsafe {
            let mut query: PDH_HQUERY = null_mut();
            if PdhOpenQueryW(null(), 0, &mut query) != 0 {
                return Err("성능 카운터를 열 수 없습니다".into());
            }
            let (mut dedicated, mut shared): (PDH_HCOUNTER, PDH_HCOUNTER) = (null_mut(), null_mut());
            let d = wide(r"\GPU Process Memory(*)\Dedicated Usage");
            let s = wide(r"\GPU Process Memory(*)\Shared Usage");
            if PdhAddEnglishCounterW(query, d.as_ptr(), 0, &mut dedicated) != 0 || PdhAddEnglishCounterW(query, s.as_ptr(), 0, &mut shared) != 0 {
                PdhCloseQuery(query);
                return Err("이 Windows에는 GPU Process Memory 카운터가 없습니다".into());
            }
            Ok(GpuProcessCounters { query, dedicated, shared })
        }
    }

    fn read(&self) -> Result<(Instances, Instances), String> {
        // SAFETY: the query and counters stay open for self's lifetime.
        if unsafe { PdhCollectQueryData(self.query) } != 0 {
            return Err("GPU 프로세스 카운터를 읽지 못했습니다".into());
        }
        Ok((items(self.dedicated), items(self.shared)))
    }
}

/// All instances of one counter as (instance name, value), or none when it has no data yet.
fn items(counter: PDH_HCOUNTER) -> Instances {
    // SAFETY: the first call asks for the size; the buffer is u64-aligned and at least that many bytes; the item array
    // and the strings it points to live in that buffer until it is dropped at the end of this function.
    unsafe {
        let (mut size, mut count) = (0u32, 0u32);
        if PdhGetFormattedCounterArrayW(counter, PDH_FMT_LARGE, &mut size, &mut count, null_mut()) != PDH_MORE_DATA || size == 0 {
            return Vec::new();
        }
        let mut buf = vec![0u64; (size as usize).div_ceil(8)];
        let items = buf.as_mut_ptr().cast::<PDH_FMT_COUNTERVALUE_ITEM_W>();
        if PdhGetFormattedCounterArrayW(counter, PDH_FMT_LARGE, &mut size, &mut count, items) != 0 {
            return Vec::new();
        }
        (0..count as usize)
            .filter_map(|i| {
                let item = &*items.add(i);
                // PDH_CSTATUS_VALID_DATA (0) or PDH_CSTATUS_NEW_DATA (1); anything else is a failed instance
                if item.FmtValue.CStatus > 1 || item.szName.is_null() {
                    return None;
                }
                let mut len = 0;
                while *item.szName.add(len) != 0 {
                    len += 1;
                }
                let name = String::from_utf16_lossy(std::slice::from_raw_parts(item.szName, len));
                Some((name, item.FmtValue.Anonymous.largeValue))
            })
            .collect()
    }
}

impl Drop for GpuProcessCounters {
    fn drop(&mut self) {
        // SAFETY: closing the query also frees its counters.
        unsafe { PdhCloseQuery(self.query) };
    }
}

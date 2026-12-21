//! Windows readers: CPU (GetSystemTimes), memory (GlobalMemoryStatusEx), NVIDIA GPUs (NVML, loaded from System32 at run
//! time) and per-process GPU memory (the WDDM performance counters "GPU Process Memory"). Every reader reports why it
//! has no value instead of showing zero.

use crate::disks::{cpu_name, disk_inventory, DiskRead, NvmeWorker};
use crate::hwinfo::{HwInfo, State as HwState};
use crate::model::{
    short_cpu_name, source_order, CpuSensors, GpuReading, Snapshot, SourceRow, SourceState, DISK_SOURCE, HWINFO_SOURCE, IDENTITY_SOURCE, NVML_SOURCE,
    STORAGE_SOURCE, SYSTEM_SOURCE, WDDM_SOURCE,
};
use crate::storage::ssd_temperature;
use crate::wddm::{compose, luid, merge_engines, merge_memory, sort_rows, AdapterInfo, Luid};
use std::collections::HashMap;
use std::ffi::c_void;
use std::ptr::{null, null_mut};
use std::time::{Duration, Instant};
use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{CloseHandle, FreeLibrary, FILETIME, HMODULE};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32};
use windows_sys::Win32::System::Performance::{
    PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData, PdhGetFormattedCounterArrayW, PdhOpenQueryW, PdhRemoveCounter, PDH_FMT,
    PDH_FMT_COUNTERVALUE, PDH_FMT_COUNTERVALUE_ITEM_W, PDH_FMT_DOUBLE, PDH_FMT_LARGE, PDH_HCOUNTER, PDH_HQUERY, PDH_MORE_DATA,
};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::{GetSystemTimes, OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn ticks(t: &FILETIME) -> u64 {
    (u64::from(t.dwHighDateTime) << 32) | u64::from(t.dwLowDateTime)
}

/// How long an unknown adapter LUID waits before DXGI is asked again (a GPU added or a driver restarted).
const ADAPTER_RETRY: Duration = Duration::from_secs(30);

pub struct Sensors {
    cpu_prev: Option<(u64, u64)>, // (idle, kernel + user); kernel time includes idle time
    nvml: Result<Nvml, String>,
    gpu: Result<GpuCounters, String>,
    adapters: HashMap<Luid, AdapterInfo>,
    adapters_note: Option<String>,
    adapters_read: Option<Instant>,
    names: HashMap<u32, String>,
    cpu_name: Option<String>,
    disk: Result<DiskRead, String>,
    nvme: NvmeWorker,
    hwinfo: Result<HwInfo, String>,
    external: std::sync::Arc<std::sync::atomic::AtomicBool>,
    usb: Option<(Instant, Option<Vec<bool>>)>,
    /// Process identity, started the first time the process table is read.
    identity: Option<crate::identity_win::Resolver>,
    /// PawnIO CPU (and DIMM) reader: its values replace HWiNFO's CPU values.
    pawnio: Option<crate::pawnio::Reader>,
}

impl SensorOptions {
    pub fn from_url(url: Option<&str>) -> SensorOptions {
        let hwinfo = match url {
            Some(u) if u.eq_ignore_ascii_case("off") => Err("사용 안 함".to_string()),
            Some(u) => crate::hwinfo::parse_base(u),
            None => crate::hwinfo::parse_base("http://127.0.0.1:8764/"),
        };
        SensorOptions { hwinfo, external: Default::default(), pawnio: None }
    }
}

/// What the readers are told at start.
#[derive(Clone, Debug)]
pub struct SensorOptions {
    /// The HWiNFO REST address (loopback only), or why it is not used ("off" or a refused address).
    pub hwinfo: Result<std::net::SocketAddr, String>,
    /// Whether the external devices are shown: only then is the USB device list scanned (read only).
    pub external: std::sync::Arc<std::sync::atomic::AtomicBool>,
    /// `--cpu-pawnio` (Some(0)) or `--ram-pawnio N` (Some(N)): the CPU and DIMM readers of IRON-DIMM.cmd.
    pub pawnio: Option<usize>,
}

impl Sensors {
    pub fn new(o: &SensorOptions) -> Self {
        let mut s = Sensors {
            cpu_prev: None,
            nvml: Nvml::load(),
            gpu: GpuCounters::open(),
            adapters: HashMap::new(),
            adapters_note: None,
            adapters_read: None,
            names: HashMap::new(),
            cpu_name: cpu_name().as_deref().and_then(short_cpu_name),
            disk: DiskRead::open(),
            nvme: NvmeWorker::start(),
            hwinfo: o.hwinfo.clone().map(|addr| HwInfo::start(addr, Duration::from_secs(1), Box::new(disk_inventory))),
            external: o.external.clone(),
            usb: None,
            identity: None,
            pawnio: o.pawnio.map(crate::pawnio::Reader::start),
        };
        s.read_adapters();
        s
    }

    fn read_adapters(&mut self) {
        self.adapters_read = Some(Instant::now());
        let (found, note) = dxgi_adapters();
        self.adapters = found;
        self.adapters_note = note;
    }

    /// One sample. `with_processes` reads the per-process counters too (only while the window shows them).
    pub fn sample(&mut self, with_processes: bool) -> Snapshot {
        let mut s = Snapshot { cpu_pct: self.cpu(), cpu_name: self.cpu_name.clone(), ..Snapshot::default() };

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
        let (state, text) = match &self.nvml {
            Ok(_) if s.gpus.iter().any(|g| g.mem_used.is_some() || g.temp_c.is_some() || g.util_pct.is_some()) => (SourceState::Live, String::new()),
            Ok(_) if s.gpus.is_empty() => (SourceState::Unavailable, "NVIDIA GPU가 없습니다.".into()),
            Ok(_) => (SourceState::Offline, "GPU가 응답하지 않습니다.".into()),
            Err(why) => (SourceState::Unavailable, why.clone()),
        };
        s.sources.push(SourceRow { name: NVML_SOURCE, state, text });
        let system = if s.cpu_pct.is_none() && s.ram_total == 0 { SourceState::Unavailable } else { SourceState::Live };
        s.sources.push(SourceRow { name: SYSTEM_SOURCE, state: system, text: String::new() });

        // HWiNFO (CPU temperature and package power, NVMe fallback, WireView): its own thread, read here
        let hw = match &self.hwinfo {
            Ok(h) => {
                h.set_interval(if with_processes { Duration::from_secs(1) } else { Duration::from_secs(5) });
                let (values, state, detail) = h.read();
                let mut text = detail;
                if let Some(v) = &values {
                    for (label, st, why) in &v.mapping {
                        text += &format!("\n{label}: {st}{}", why.as_ref().filter(|_| st != "OK").map(|w| format!(" — {w}")).unwrap_or_default());
                    }
                }
                s.sources.push(SourceRow { name: HWINFO_SOURCE, state: hwinfo_state(state), text });
                values
            }
            Err(why) => {
                s.sources.push(SourceRow { name: HWINFO_SOURCE, state: SourceState::Off, text: why.clone() });
                None
            }
        };
        if let Some(v) = &hw {
            s.cpu = CpuSensors { tctl_c: v.tctl_c, package_power_w: v.package_w, source: Some(if v.synthetic { "HWiNFO (합성 시험 데이터)".into() } else { "HWiNFO".into() }) };
            s.wireview = v.wireview.clone();
            s.mock = s.mock || v.synthetic;
        }
        if let Some(p) = &self.pawnio {
            p.set_background(!with_processes);
            p.apply(&mut s, Instant::now());
        }

        // USB presence of the FLUX PRO and the WireView (Plug and Play list, read only), every 10 s while external devices show
        if self.external.load(std::sync::atomic::Ordering::Relaxed) {
            if self.usb.as_ref().is_none_or(|(t, _)| t.elapsed() >= Duration::from_secs(10)) {
                self.usb = Some((Instant::now(), crate::flux::hid::usb_present(&["VID_2022&PID_0522", "VID_0483&PID_5740"])));
            }
            let found = self.usb.as_ref().and_then(|(_, f)| f.clone());
            s.flux = Some(crate::model::FluxStatus { device_present: found.as_ref().map(|f| f[0]), state: "꺼짐".into(), ..Default::default() });
            s.wireview_usb = found.as_ref().map(|f| f[1]);
        } else {
            self.usb = None;
        }

        // storage: the read rate every sample, the temperature from its own thread
        s.storage.read_mbps = self.disk.as_mut().ok().and_then(|d| d.read());
        self.nvme.set_shown(with_processes);
        let nvme = self.nvme.latest();
        let (c, source, detail) = ssd_temperature(nvme.as_ref(), hw.as_ref().and_then(|v| v.nvme_max_c), hw.is_some());
        (s.storage.temp_c, s.storage.temp_source, s.storage.temp_detail) = (c, source, Some(detail));
        s.sources.push(match &nvme {
            Some(r) => {
                let (state, text) = r.status();
                SourceRow { name: STORAGE_SOURCE, state, text }
            }
            None => SourceRow { name: STORAGE_SOURCE, state: SourceState::Connecting, text: String::new() },
        });
        s.sources.push(match &self.disk {
            Ok(_) => SourceRow { name: DISK_SOURCE, state: SourceState::Live, text: String::new() },
            Err(e) => SourceRow { name: DISK_SOURCE, state: SourceState::Unavailable, text: e.clone() },
        });

        self.processes(&mut s, with_processes);
        s.sources.push(match &self.identity {
            Some(r) => SourceRow { name: IDENTITY_SOURCE, state: SourceState::Live, text: format!("{}개 식별", r.count()) },
            None => SourceRow { name: IDENTITY_SOURCE, state: SourceState::Off, text: "프로세스 표를 아직 읽지 않음".into() },
        });
        s.sources.sort_by_key(|r| source_order(r.name));
        s
    }

    fn processes(&mut self, s: &mut Snapshot, with_processes: bool) {
        let counters = match &mut self.gpu {
            Ok(c) => c,
            Err(why) => {
                s.proc_note = Some(why.clone());
                s.sources.push(SourceRow { name: WDDM_SOURCE, state: SourceState::Unavailable, text: why.clone() });
                return;
            }
        };
        let basis = match counters.variant {
            Variant::LocalNonLocal => "WDDM Local·Non Local 할당",
            Variant::DedicatedShared => "WDDM Dedicated·Shared 할당 (다른 프로세스와 중복 집계될 수 있음)",
        };
        if !with_processes {
            counters.pause_engines();
            s.sources.push(SourceRow { name: WDDM_SOURCE, state: SourceState::Live, text: "창이 숨겨져 있어 읽지 않음".into() });
            return;
        }
        s.proc_basis = Some(basis);
        let reading = match counters.read() {
            Ok(r) => r,
            Err(why) => {
                s.sources.push(SourceRow { name: WDDM_SOURCE, state: SourceState::Offline, text: why.clone() });
                s.proc_note = Some(why);
                return;
            }
        };
        let (memory, _) = merge_memory(reading.dedicated.as_deref(), reading.shared.as_deref(), reading.committed.as_deref());
        let engines = reading.engines.as_deref().map(|e| merge_engines(e).0);
        if memory.iter().any(|p| !self.adapters.contains_key(&p.luid)) && self.adapters_read.is_none_or(|t| t.elapsed() >= ADAPTER_RETRY) {
            self.read_adapters();
        }
        let names = &mut self.names;
        let mut rows = compose(&memory, &self.adapters, engines.as_ref(), |pid| names.entry(pid).or_insert_with(|| image_name(pid)).clone());
        // what each process is (read on the identity thread; the executable name until it is known)
        let resolver = self.identity.get_or_insert_with(crate::identity_win::Resolver::start);
        for r in &mut rows {
            r.identity = Some(resolver.identify(r.pid, &r.name));
        }
        sort_rows(&mut rows);
        // forget the names of processes that no longer use the GPU, so a reused PID is looked up again
        names.retain(|pid, _| rows.iter().any(|r| r.pid == *pid));
        // Stage2Collector.WddmStatus: any series not read makes the source partial
        let mut missing = Vec::new();
        if reading.dedicated.is_none() {
            missing.push("프로세스 전용 메모리");
        }
        if engines.is_none() {
            missing.push("엔진 부하");
        }
        let mut text = if missing.is_empty() { String::new() } else { format!("읽지 못한 값: {}", missing.join(", ")) };
        if let Some(note) = &self.adapters_note {
            text += &format!("{}{note}", if text.is_empty() { "" } else { " — " });
        }
        s.sources.push(SourceRow { name: WDDM_SOURCE, state: if text.is_empty() { SourceState::Live } else { SourceState::Partial }, text });
        s.procs = rows;
        if let Some(note) = &self.adapters_note {
            s.adapters_note = Some(note.clone());
        }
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

fn hwinfo_state(s: HwState) -> SourceState {
    match s {
        HwState::Off => SourceState::Off,
        HwState::Connecting => SourceState::Connecting,
        HwState::Live => SourceState::Live,
        HwState::Synthetic => SourceState::Synthetic,
        HwState::Stale => SourceState::Stale,
        HwState::Offline => SourceState::Offline,
        HwState::Unavailable => SourceState::Unavailable,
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
const NVML_CLOCK_GRAPHICS: i32 = 0;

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
    power_limit: Option<unsafe extern "C" fn(Device, *mut u32) -> i32>,
    clock: Option<unsafe extern "C" fn(Device, i32, *mut u32) -> i32>,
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
                power_limit: symbol(lib, &["nvmlDeviceGetEnforcedPowerLimit"]),
                clock: symbol(lib, &["nvmlDeviceGetClockInfo"]),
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
                    if let Some(f) = self.power_limit {
                        let mut mw = 0u32;
                        if f(*d, &mut mw) == NVML_SUCCESS && mw > 0 {
                            g.power_limit_w = Some(mw as f32 / 1000.0);
                        }
                    }
                    if let Some(f) = self.clock {
                        let mut mhz = 0u32;
                        if f(*d, NVML_CLOCK_GRAPHICS, &mut mhz) == NVML_SUCCESS {
                            g.clock_mhz = Some(mhz);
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

// ---- WDDM per-process GPU memory and engines ----

/// Which pair of per-process memory counters is read. Local/Non Local is preferred: Dedicated/Shared also count
/// surfaces another process owns, so the same bytes can appear under several processes (PdhGpuCounters).
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Variant {
    LocalNonLocal,
    DedicatedShared,
}

/// The memory counters (raw values: the first collection is valid) and, in a query of their own, the engine counters
/// (a rate: the first collection after a pause is only a baseline).
struct GpuCounters {
    query: PDH_HQUERY,
    dedicated: PDH_HCOUNTER,
    shared: PDH_HCOUNTER,
    committed: PDH_HCOUNTER,
    variant: Variant,
    engine_query: PDH_HQUERY,
    engine: PDH_HCOUNTER,
    engine_primed: bool,
}

/// What one reading of the counters gave. `engines` is None when the engine counters gave no values this time (the
/// baseline after a pause, a failure, or no such counter): every process's engine load is then "—", not 0.
struct GpuCounterReading {
    dedicated: Option<Instances<i64>>,
    shared: Option<Instances<i64>>,
    committed: Option<Instances<i64>>,
    engines: Option<Instances<f64>>,
}

/// (counter instance name, value) for every instance of one counter.
type Instances<T> = Vec<(String, T)>;

fn add_counter(query: PDH_HQUERY, path: &str) -> PDH_HCOUNTER {
    let p = wide(path);
    let mut c: PDH_HCOUNTER = null_mut();
    // SAFETY: an open query, a NUL-terminated English path, a local out handle.
    if unsafe { PdhAddEnglishCounterW(query, p.as_ptr(), 0, &mut c) } != 0 {
        return null_mut();
    }
    c
}

impl GpuCounters {
    fn open() -> Result<Self, String> {
        let mut query: PDH_HQUERY = null_mut();
        // SAFETY: local out pointer.
        if unsafe { PdhOpenQueryW(null(), 0, &mut query) } != 0 {
            return Err("성능 카운터를 열 수 없습니다".into());
        }
        // the preferred pair first; if either half is missing, the other pair (never a mix of the two kinds)
        let (mut dedicated, mut shared) =
            (add_counter(query, r"\GPU Process Memory(*)\Local Usage"), add_counter(query, r"\GPU Process Memory(*)\Non Local Usage"));
        let mut variant = Variant::LocalNonLocal;
        if dedicated.is_null() || shared.is_null() {
            // SAFETY: counters of this query, removed before the fallback pair is added.
            unsafe {
                for c in [dedicated, shared] {
                    if !c.is_null() {
                        PdhRemoveCounter(c);
                    }
                }
            }
            dedicated = add_counter(query, r"\GPU Process Memory(*)\Dedicated Usage");
            shared = add_counter(query, r"\GPU Process Memory(*)\Shared Usage");
            variant = Variant::DedicatedShared;
            if dedicated.is_null() && shared.is_null() {
                // SAFETY: the query opened above.
                unsafe { PdhCloseQuery(query) };
                return Err("프로세스별 GPU 메모리 카운터(GPU Process Memory)가 없습니다. WDDM 2.0 이상 드라이버가 없거나 가상 머신·원격 환경일 수 있습니다".into());
            }
        }
        let committed = add_counter(query, r"\GPU Process Memory(*)\Total Committed");
        let mut engine_query: PDH_HQUERY = null_mut();
        let mut engine: PDH_HCOUNTER = null_mut();
        // SAFETY: local out pointer; the engine query is closed in Drop when opened.
        if unsafe { PdhOpenQueryW(null(), 0, &mut engine_query) } == 0 {
            engine = add_counter(engine_query, r"\GPU Engine(*)\Utilization Percentage");
        } else {
            engine_query = null_mut();
        }
        Ok(GpuCounters { query, dedicated, shared, committed, variant, engine_query, engine, engine_primed: false })
    }

    fn read(&mut self) -> Result<GpuCounterReading, String> {
        // SAFETY: the queries and counters stay open for self's lifetime.
        if unsafe { PdhCollectQueryData(self.query) } != 0 {
            return Err("GPU 프로세스 카운터를 읽지 못했습니다".into());
        }
        let large = |c: PDH_HCOUNTER| (!c.is_null()).then(|| items(c, PDH_FMT_LARGE, |v| unsafe { v.Anonymous.largeValue }));
        let mut r = GpuCounterReading { dedicated: large(self.dedicated), shared: large(self.shared), committed: large(self.committed), engines: None };
        if !self.engine.is_null() {
            // SAFETY: as above.
            let ok = unsafe { PdhCollectQueryData(self.engine_query) } == 0;
            let first = !self.engine_primed;
            self.engine_primed = ok;
            if ok && !first {
                r.engines = Some(items(self.engine, PDH_FMT_DOUBLE, |v| unsafe { v.Anonymous.doubleValue }));
            }
        }
        Ok(r)
    }

    /// The window no longer shows engine load: the next reading starts a new baseline.
    fn pause_engines(&mut self) {
        self.engine_primed = false;
    }
}

/// All valid instances of one counter as (instance name, value), or none when it has no data yet.
fn items<T>(counter: PDH_HCOUNTER, format: PDH_FMT, value: impl Fn(&PDH_FMT_COUNTERVALUE) -> T) -> Instances<T> {
    // SAFETY: the first call asks for the size; the buffer is u64-aligned and at least that many bytes; the item array
    // and the strings it points to live in that buffer until it is dropped at the end of this function. Instances can
    // appear between the two calls, so a second PDH_MORE_DATA asks again with the new size.
    unsafe {
        for _ in 0..3 {
            let (mut size, mut count) = (0u32, 0u32);
            if PdhGetFormattedCounterArrayW(counter, format, &mut size, &mut count, null_mut()) != PDH_MORE_DATA || size == 0 {
                return Vec::new();
            }
            let mut buf = vec![0u64; (size as usize).div_ceil(8)];
            let items = buf.as_mut_ptr().cast::<PDH_FMT_COUNTERVALUE_ITEM_W>();
            match PdhGetFormattedCounterArrayW(counter, format, &mut size, &mut count, items) {
                0 => {}
                PDH_MORE_DATA => continue,
                _ => return Vec::new(),
            }
            return (0..count as usize)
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
                    Some((name, value(&item.FmtValue)))
                })
                .collect();
        }
        Vec::new()
    }
}

impl Drop for GpuCounters {
    fn drop(&mut self) {
        // SAFETY: closing a query also frees its counters.
        unsafe {
            PdhCloseQuery(self.query);
            if !self.engine_query.is_null() {
                PdhCloseQuery(self.engine_query);
            }
        }
    }
}

// ---- DXGI adapter names ----

#[repr(C)]
struct DxgiAdapterDesc1 {
    description: [u16; 128],
    vendor_id: u32,
    device_id: u32,
    sub_sys_id: u32,
    revision: u32,
    dedicated_video_memory: usize,
    dedicated_system_memory: usize,
    shared_system_memory: usize,
    luid_low: u32,
    luid_high: i32,
    flags: u32,
}

const IID_IDXGI_FACTORY1: GUID = GUID::from_u128(0x770aae78_f26f_4dba_a829_253c83d1b387);
const DXGI_ERROR_NOT_FOUND: i32 = 0x887A_0002_u32 as i32;
const DXGI_ADAPTER_FLAG_SOFTWARE: u32 = 2;
// COM vtable slots: IUnknown 0-2, IDXGIObject 3-6, IDXGIFactory 7-11, IDXGIFactory1::EnumAdapters1 = 12;
// IDXGIAdapter 7-9, IDXGIAdapter1::GetDesc1 = 10.
const SLOT_RELEASE: usize = 2;
const SLOT_ENUM_ADAPTERS1: usize = 12;
const SLOT_GET_DESC1: usize = 10;

/// SAFETY: `obj` is a live COM object whose vtable has at least `slot + 1` entries, and T is that entry's signature.
unsafe fn slot<T: Copy>(obj: *mut c_void, slot: usize) -> T {
    unsafe {
        let vtbl = *(obj as *const *const usize);
        std::mem::transmute_copy(&*vtbl.add(slot))
    }
}

/// Adapter names by LUID from DXGI (IDXGIFactory1::EnumAdapters1, IDXGIAdapter1::GetDesc1). No device is created.
/// dxgi.dll is loaded from System32 for this call only and unloaded again, so the resident viewer does not keep it.
fn dxgi_adapters() -> (HashMap<Luid, AdapterInfo>, Option<String>) {
    let name = wide("dxgi.dll");
    // SAFETY: a NUL-terminated name and no file handle; the library is freed before returning.
    let lib = unsafe { LoadLibraryExW(name.as_ptr(), null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
    if lib.is_null() {
        return (HashMap::new(), Some("dxgi.dll을 열 수 없어 GPU 이름 없이 LUID로 표시합니다".into()));
    }
    let mut out = HashMap::new();
    // SAFETY: signatures from dxgi.h; every object obtained is released; slots per the vtable layout above.
    let result = unsafe {
        type Create = unsafe extern "system" fn(*const GUID, *mut *mut c_void) -> i32;
        type Release = unsafe extern "system" fn(*mut c_void) -> u32;
        type EnumAdapters1 = unsafe extern "system" fn(*mut c_void, u32, *mut *mut c_void) -> i32;
        type GetDesc1 = unsafe extern "system" fn(*mut c_void, *mut DxgiAdapterDesc1) -> i32;
        match symbol::<Create>(lib, &["CreateDXGIFactory1"]) {
            None => Err("CreateDXGIFactory1이 없습니다".to_string()),
            Some(create) => {
                let mut factory: *mut c_void = null_mut();
                let hr = create(&IID_IDXGI_FACTORY1, &mut factory);
                if hr < 0 || factory.is_null() {
                    Err(format!("DXGI 어댑터 목록을 만들 수 없습니다 (HRESULT 0x{hr:08X})"))
                } else {
                    let enum_adapters: EnumAdapters1 = slot(factory, SLOT_ENUM_ADAPTERS1);
                    let mut err = None;
                    for index in 0..64 {
                        let mut adapter: *mut c_void = null_mut();
                        let hr = enum_adapters(factory, index, &mut adapter);
                        if hr == DXGI_ERROR_NOT_FOUND {
                            break;
                        }
                        if hr < 0 || adapter.is_null() {
                            err = Some(format!("DXGI 어댑터 {index}번을 읽지 못했습니다 (HRESULT 0x{hr:08X})"));
                            break;
                        }
                        let get_desc: GetDesc1 = slot(adapter, SLOT_GET_DESC1);
                        let mut d: DxgiAdapterDesc1 = std::mem::zeroed();
                        if get_desc(adapter, &mut d) >= 0 {
                            let end = d.description.iter().position(|&c| c == 0).unwrap_or(d.description.len());
                            let l = luid(d.luid_high as u32, d.luid_low);
                            out.insert(l, AdapterInfo {
                                luid: l,
                                name: String::from_utf16_lossy(&d.description[..end]).trim().to_string(),
                                vendor_id: d.vendor_id,
                                dedicated: d.dedicated_video_memory as u64,
                                software: d.flags & DXGI_ADAPTER_FLAG_SOFTWARE != 0,
                            });
                        }
                        slot::<Release>(adapter, SLOT_RELEASE)(adapter);
                    }
                    slot::<Release>(factory, SLOT_RELEASE)(factory);
                    err.map_or(Ok(()), Err)
                }
            }
        }
    };
    // SAFETY: every COM object from this library was released above.
    unsafe { FreeLibrary(lib) };
    (out, result.err())
}

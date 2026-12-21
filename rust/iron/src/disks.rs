//! Windows readers beyond the GPU: the processor name (registry), the disk read rate (PDH) and the NVMe temperature
//! (storage driver, on a thread of its own so a driver call that does not return never holds up the samples).

use crate::hwmodel::{DiskInfo, DiskInventory};
use crate::storage::{parse_device, parse_device_with_serial, parse_temperature, win32_reason, NvmeDisk, NvmeReading, BUS_TYPE_NVME, STORAGE_DEVICE_TEMPERATURE_PROPERTY};
use std::ptr::{null, null_mut};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_FILE_NOT_FOUND, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{CreateFileW, GetLogicalDrives, FILE_SHARE_READ, FILE_SHARE_WRITE, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, OPEN_EXISTING};
use windows_sys::Win32::System::IO::DeviceIoControl;
use windows_sys::Win32::System::Ioctl::IOCTL_STORAGE_QUERY_PROPERTY;
use windows_sys::Win32::System::Performance::{
    PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData, PdhGetFormattedCounterValue, PdhOpenQueryW, PDH_FMT_COUNTERVALUE, PDH_FMT_DOUBLE,
    PDH_HCOUNTER, PDH_HQUERY,
};
use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// The first processor's name as Windows records it ("AMD Ryzen 7 9800X3D 8-Core Processor").
pub fn cpu_name() -> Option<String> {
    let key = wide(r"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
    let value = wide("ProcessorNameString");
    let mut buf = [0u16; 128];
    let mut len = (buf.len() * 2) as u32;
    // SAFETY: NUL-terminated names and a buffer whose size in bytes is passed in.
    let rc = unsafe { RegGetValueW(HKEY_LOCAL_MACHINE, key.as_ptr(), value.as_ptr(), RRF_RT_REG_SZ, null_mut(), buf.as_mut_ptr().cast(), &mut len) };
    if rc != 0 {
        return None;
    }
    let n = (len as usize / 2).min(buf.len());
    let s = String::from_utf16_lossy(&buf[..n]).trim_end_matches('\0').trim().to_string();
    (!s.is_empty()).then_some(s)
}

/// "\PhysicalDisk(_Total)\Disk Read Bytes/sec" by its English name (works on Korean Windows). A rate: the first collection
/// only primes it.
pub struct DiskRead {
    query: PDH_HQUERY,
    counter: PDH_HCOUNTER,
    primed: bool,
}

impl DiskRead {
    pub fn open() -> Result<DiskRead, String> {
        let mut q: PDH_HQUERY = null_mut();
        // SAFETY: out pointers to locals; the query is closed on failure and in Drop.
        unsafe {
            if PdhOpenQueryW(null(), 0, &mut q) != 0 {
                return Err("PDH 쿼리를 열 수 없음".into());
            }
            let path = wide(r"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            let mut c: PDH_HCOUNTER = null_mut();
            let st = PdhAddEnglishCounterW(q, path.as_ptr(), 0, &mut c);
            if st != 0 {
                PdhCloseQuery(q);
                return Err(format!("디스크 읽기 카운터 없음 (PDH 0x{st:08X})"));
            }
            Ok(DiskRead { query: q, counter: c, primed: false })
        }
    }

    /// MB/s (1024² bytes) since the previous call; None on the first call or an error.
    pub fn read(&mut self) -> Option<f64> {
        // SAFETY: the query and counter are open; the value is a local of the API's layout.
        unsafe {
            if PdhCollectQueryData(self.query) != 0 {
                return None;
            }
            if !self.primed {
                self.primed = true;
                return None;
            }
            let mut v: PDH_FMT_COUNTERVALUE = std::mem::zeroed();
            if PdhGetFormattedCounterValue(self.counter, PDH_FMT_DOUBLE, null_mut(), &mut v) != 0 || v.CStatus != 0 {
                return None;
            }
            Some((v.Anonymous.doubleValue / (1024.0 * 1024.0) * 10.0).round() / 10.0)
        }
    }
}

impl Drop for DiskRead {
    fn drop(&mut self) {
        // SAFETY: opened in open(); closing the query frees its counter.
        unsafe { PdhCloseQuery(self.query) };
    }
}

/// One IOCTL_STORAGE_QUERY_PROPERTY with a standard query for `property`; the answer bytes or the Win32 error.
///
/// SAFETY: `h` must be an open disk handle.
unsafe fn query_property(h: windows_sys::Win32::Foundation::HANDLE, property: u32, out: &mut [u8]) -> Result<usize, u32> {
    let query: [u32; 3] = [property, 0, 0]; // STORAGE_PROPERTY_QUERY: PropertyId, PropertyStandardQuery, AdditionalParameters
    let mut got = 0u32;
    // SAFETY: input and output buffers are locals with their sizes passed in; no overlapped I/O.
    let ok = unsafe { DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query.as_ptr().cast(), 12, out.as_mut_ptr().cast(), out.len() as u32, &mut got, null_mut()) };
    if ok == 0 { Err(unsafe { GetLastError() }) } else { Ok((got as usize).min(out.len())) }
}

/// Every NVMe disk's composite temperature. Disks are opened with no access rights (works as a standard user); the serial
/// number is never read.
pub fn read_nvme() -> NvmeReading {
    let mut disks = Vec::new();
    let mut missed = 0;
    let mut opened = 0;
    for n in 0..32u32 {
        let path = wide(&format!(r"\\.\PhysicalDrive{n}"));
        // SAFETY: a NUL-terminated path; the handle is checked and closed below.
        let h = unsafe { CreateFileW(path.as_ptr(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, null(), OPEN_EXISTING, 0, null_mut()) };
        if h == INVALID_HANDLE_VALUE {
            // SAFETY: plain call right after the failed one.
            if unsafe { GetLastError() } != ERROR_FILE_NOT_FOUND {
                missed += 1;
            }
            continue;
        }
        opened += 1;
        let mut buf = [0u8; 1024];
        // SAFETY: h is open until CloseHandle below.
        let (model, bus) = match unsafe { query_property(h, 0, &mut buf) } {
            Ok(got) if got >= 32 => parse_device(&buf[..got]),
            _ => (None, None),
        };
        match bus {
            None => missed += 1,
            Some(BUS_TYPE_NVME) => {
                let mut t = [0u8; 512];
                // SAFETY: as above.
                let (temp_c, reason) = match unsafe { query_property(h, STORAGE_DEVICE_TEMPERATURE_PROPERTY, &mut t) } {
                    Ok(got) => {
                        let (c, why, _) = parse_temperature(&t[..got]);
                        (c, why)
                    }
                    Err(e) => (None, Some(win32_reason(e))),
                };
                disks.push(NvmeDisk { number: n, model, temp_c, reason });
            }
            Some(_) => {}
        }
        // SAFETY: opened above.
        unsafe { CloseHandle(h) };
    }
    let note = (missed > 0).then(|| format!("디스크 장치 {}개 중 {missed}개는 질의하지 못함(NVMe 여부 모름)", opened + missed));
    NvmeReading { disks, error: None, note }
}

/// Reads the NVMe temperature every 10 s while the window shows, every 30 s while hidden, on its own thread.
pub struct NvmeWorker {
    latest: Arc<Mutex<Option<(Instant, Duration, NvmeReading)>>>,
    shown: Arc<AtomicBool>,
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}

pub const NVME_SHOWN: Duration = Duration::from_secs(10);
pub const NVME_HIDDEN: Duration = Duration::from_secs(30);

impl NvmeWorker {
    pub fn start() -> NvmeWorker {
        let latest = Arc::new(Mutex::new(None));
        let shown = Arc::new(AtomicBool::new(true));
        let stop = Arc::new(AtomicBool::new(false));
        let (l, sh, st) = (latest.clone(), shown.clone(), stop.clone());
        let thread = std::thread::Builder::new()
            .name("storage".into())
            .stack_size(128 * 1024)
            .spawn(move || {
                while !st.load(Ordering::Relaxed) {
                    let period = if sh.load(Ordering::Relaxed) { NVME_SHOWN } else { NVME_HIDDEN };
                    let r = read_nvme();
                    if let Ok(mut g) = l.lock() {
                        *g = Some((Instant::now(), period, r));
                    }
                    let start = Instant::now();
                    while !st.load(Ordering::Relaxed) && start.elapsed() < period {
                        // a window that opens shortens the wait at once
                        if sh.load(Ordering::Relaxed) && period == NVME_HIDDEN && start.elapsed() >= NVME_SHOWN {
                            break;
                        }
                        std::thread::sleep(Duration::from_millis(250));
                    }
                }
            })
            .ok();
        NvmeWorker { latest, shown, stop, thread }
    }

    pub fn set_shown(&self, shown: bool) {
        self.shown.store(shown, Ordering::Relaxed);
    }

    /// The last reading, unless it is older than three of its periods (a read that hangs): then why there is none.
    pub fn latest(&self) -> Option<NvmeReading> {
        if self.thread.is_none() {
            return Some(NvmeReading { error: Some("저장장치 스레드를 시작하지 못함".into()), ..Default::default() });
        }
        let g = self.latest.lock().ok()?;
        let (at, period, r) = g.as_ref()?;
        let current = if self.shown.load(Ordering::Relaxed) { NVME_SHOWN } else { NVME_HIDDEN };
        let max_age = (*period.max(&current) * 3).max(Duration::from_secs(3));
        let age = at.elapsed();
        if age > max_age {
            return Some(NvmeReading { error: Some(format!("마지막 값 {}초 전 — 표시하지 않음", age.as_secs())), ..Default::default() });
        }
        Some(r.clone())
    }
}

impl Drop for NvmeWorker {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        if let Some(t) = self.thread.take() {
            // a driver call that never returns cannot be cancelled: wait briefly, then leave it to the process exit
            let start = Instant::now();
            while !t.is_finished() && start.elapsed() < Duration::from_millis(500) {
                std::thread::sleep(Duration::from_millis(20));
            }
            if t.is_finished() {
                let _ = t.join();
            }
        }
    }
}

/// The Windows disk list for matching HWiNFO drive groups: number, model, serial (matching only), bus and drive letters.
pub fn disk_inventory() -> DiskInventory {
    let mut disks = Vec::new();
    for n in 0..32u32 {
        let path = wide(&format!(r"\\.\PhysicalDrive{n}"));
        // SAFETY: a NUL-terminated path; the handle is checked and closed.
        let h = unsafe { CreateFileW(path.as_ptr(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, null(), OPEN_EXISTING, 0, null_mut()) };
        if h == INVALID_HANDLE_VALUE {
            continue;
        }
        let mut buf = [0u8; 1024];
        // SAFETY: h is open until CloseHandle.
        let (model, serial, bus) = match unsafe { query_property(h, 0, &mut buf) } {
            Ok(got) if got >= 32 => parse_device_with_serial(&buf[..got]),
            _ => (None, None, None),
        };
        // SAFETY: opened above.
        unsafe { CloseHandle(h) };
        disks.push(DiskInfo { number: Some(n as i64), model, friendly_name: None, serial, bus_type: bus.map(|b| b as i64), letters: Vec::new() });
    }
    // drive letters by the disks their extents are on (a spanned volume lists every disk)
    // SAFETY: no arguments.
    let mask = unsafe { GetLogicalDrives() };
    for i in 0..26u32 {
        if mask & (1 << i) == 0 {
            continue;
        }
        let letter = char::from(b'A' + i as u8);
        let path = wide(&format!(r"\\.\{letter}:"));
        // SAFETY: as above.
        let h = unsafe { CreateFileW(path.as_ptr(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, null(), OPEN_EXISTING, 0, null_mut()) };
        if h == INVALID_HANDLE_VALUE {
            continue;
        }
        let mut buf = [0u8; 1024];
        let mut got = 0u32;
        // SAFETY: an output buffer with its size; no input.
        let ok = unsafe { DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null(), 0, buf.as_mut_ptr().cast(), buf.len() as u32, &mut got, null_mut()) };
        // SAFETY: opened above.
        unsafe { CloseHandle(h) };
        if ok == 0 || got < 8 {
            continue;
        }
        // VOLUME_DISK_EXTENTS: count at 0, DISK_EXTENT (24 bytes, DiskNumber first) from offset 8
        let count = u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]) as usize;
        for e in 0..count {
            let o = 8 + e * 24;
            if o + 4 > got as usize {
                break;
            }
            let disk = u32::from_le_bytes([buf[o], buf[o + 1], buf[o + 2], buf[o + 3]]) as i64;
            if let Some(d) = disks.iter_mut().find(|d| d.number == Some(disk))
                && !d.letters.contains(&letter.to_string())
            {
                d.letters.push(letter.to_string());
            }
        }
    }
    DiskInventory { disks, error: None }
}

//! Antec FLUX PRO side display: CPU and GPU 00 temperature over USB HID (VID 0x2022 / PID 0x0522), the port of IRON's
//! FluxOutput, FluxHid and FluxPacket. Off unless the setting is on. One owner of the write handle; only the newest
//! reading is sent, once a second as a heartbeat; nothing is sent while iUnity or another display app runs, while a
//! temperature is missing or older than 7 s, or when exactly one matching interface is not found. The first failed write
//! ends writing on that handle; a retry waits 15 s; a write Windows does not finish needs a restart of IRON.

use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

pub const PACKET_LEN: usize = 12;
pub const REPORT_LEN: usize = 65; // report ID 0 + 64 data bytes
const HEADER: [u8; 5] = [0x55, 0xAA, 0x01, 0x01, 0x06];

/// The 12-byte packet: header, CPU and GPU in tenths as three digits each, checksum. A missing value is 00.0; values
/// are clamped to 0..99.9.
pub fn packet(cpu: Option<f64>, gpu: Option<f64>) -> [u8; PACKET_LEN] {
    let mut p = [0u8; PACKET_LEN];
    p[..5].copy_from_slice(&HEADER);
    let digits = |c: Option<f64>, p: &mut [u8; PACKET_LEN], o: usize| {
        let tenths = c.filter(|x| x.is_finite()).map_or(0, |x| (x.clamp(0.0, 99.9) * 10.0).round() as u32);
        p[o] = (tenths / 100) as u8;
        p[o + 1] = (tenths / 10 % 10) as u8;
        p[o + 2] = (tenths % 10) as u8;
    };
    digits(cpu, &mut p, 5);
    digits(gpu, &mut p, 8);
    p[11] = (p[..11].iter().map(|b| *b as u32).sum::<u32>() & 0xFF) as u8;
    p
}

/// The 65-byte output report as the measured trial wrote it; anything else is never written.
pub fn valid_report(r: &[u8]) -> bool {
    if r.len() != REPORT_LEN || r[0] != 0 || r[1..6] != HEADER {
        return false;
    }
    let digits_ok = |o: usize| !(r[o] == 0 && r[o + 1] == 0 && r[o + 2] == 0) && r[o..o + 3].iter().all(|d| *d <= 9);
    if !digits_ok(6) || !digits_ok(9) {
        return false;
    }
    let sum: u32 = r[1..=11].iter().map(|b| *b as u32).sum();
    r[12] == (sum & 0xFF) as u8 && r[13..].iter().all(|b| *b == 0)
}

pub fn report(cpu: f64, gpu: f64) -> [u8; REPORT_LEN] {
    let mut r = [0u8; REPORT_LEN];
    r[1..=PACKET_LEN].copy_from_slice(&packet(Some(cpu), Some(gpu)));
    r
}

/// The temperatures to send, when both are real and current: CPU Tctl and the GPU with NVML index 0, each 0.1..99.9 °C.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Sample {
    pub at: Instant,
    pub cpu: f64,
    pub gpu: f64,
}

impl Sample {
    pub fn from(snap: &crate::model::Snapshot, at: Instant) -> Option<Sample> {
        if snap.mock {
            return None;
        }
        let cpu = snap.cpu.tctl_c.filter(|c| (0.1..=99.9).contains(c))?;
        let mut gpu = None;
        for g in snap.gpus.iter().filter(|g| g.index == 0) {
            let t = g.temp_c.map(f64::from).filter(|t| (0.1..=99.9).contains(t))?;
            if gpu.replace(t).is_some() {
                return None; // two GPUs with index 0: not one device
            }
        }
        Some(Sample { at, cpu, gpu: gpu? })
    }

    pub fn current(&self, now: Instant) -> bool {
        now.saturating_duration_since(self.at) <= Duration::from_secs(7)
    }
}

/// What the device side can do; the Windows HID implementation and test fakes.
pub trait Port: Send {
    /// Err(true) = a write Windows did not finish (the handle can no longer be trusted).
    fn send(&mut self, report: &[u8; REPORT_LEN]) -> Result<(), bool>;
}

pub trait Device: Send {
    fn busy(&self) -> bool;
    fn open(&self) -> Option<Box<dyn Port>>;
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Status {
    pub state: String,
    pub last_sent: Option<String>,
    pub busy: bool,
}

struct Request {
    generation: u64,
    enabled: bool,
    sample: Option<Sample>,
}

struct Shared {
    latest: Request,
    pending: bool,
    closed: bool,
    last_update: Option<Instant>,
    status: Status,
}

/// The single consumer and its heartbeat.
pub struct Output {
    shared: Arc<(Mutex<Shared>, Condvar)>,
    thread: Option<JoinHandle<()>>,
}

impl Output {
    pub fn start(device: Box<dyn Device>) -> Output {
        let shared = Arc::new((
            Mutex::new(Shared {
                latest: Request { generation: 0, enabled: false, sample: None },
                pending: false,
                closed: false,
                last_update: None,
                status: Status { state: "꺼짐".into(), ..Status::default() },
            }),
            Condvar::new(),
        ));
        let s = shared.clone();
        let thread = std::thread::Builder::new().name("flux".into()).stack_size(128 * 1024).spawn(move || consume(s, device)).ok();
        Output { shared, thread }
    }

    /// Each sample replaces the cached reading; turning on or off, losing the reading or resuming after 12 s quiet starts a
    /// new generation (the handle is reopened).
    pub fn update(&self, enabled: bool, sample: Option<Sample>) {
        let (m, cv) = &*self.shared;
        let Ok(mut g) = m.lock() else { return };
        if g.closed {
            return;
        }
        let changed = enabled != g.latest.enabled;
        if !changed && !enabled {
            return;
        }
        let resumed = g.last_update.is_some_and(|t| t.elapsed() > Duration::from_secs(12));
        let lost = g.latest.sample.is_some() && sample.is_none();
        let mut generation = g.latest.generation;
        if changed || resumed || lost {
            generation += 1;
        }
        g.last_update = Some(Instant::now());
        g.latest = Request { generation, enabled, sample: if enabled { sample } else { None } };
        if changed || lost || resumed {
            g.pending = true;
            cv.notify_all();
        }
    }

    pub fn status(&self) -> Status {
        self.shared.0.lock().map(|g| g.status.clone()).unwrap_or_default()
    }
}

impl Drop for Output {
    fn drop(&mut self) {
        let (m, cv) = &*self.shared;
        if let Ok(mut g) = m.lock() {
            g.closed = true;
            cv.notify_all();
        }
        if let Some(t) = self.thread.take() {
            let start = Instant::now();
            while !t.is_finished() && start.elapsed() < Duration::from_millis(1700) {
                std::thread::sleep(Duration::from_millis(20));
            }
            if t.is_finished() {
                let _ = t.join();
            }
        }
    }
}

const PERIOD: Duration = Duration::from_secs(1);
const RETRY: Duration = Duration::from_secs(15);

fn consume(shared: Arc<(Mutex<Shared>, Condvar)>, device: Box<dyn Device>) {
    let (m, cv) = &*shared;
    let mut port: Option<Box<dyn Port>> = None;
    let mut generation = u64::MAX;
    let mut failure: Option<Instant> = None;
    let mut stuck = false;
    let mut next_pulse = Instant::now();
    loop {
        // wait for a change or the next heartbeat
        let (wanted, enabled, sample) = {
            let Ok(mut g) = m.lock() else { return };
            loop {
                if g.closed {
                    return;
                }
                if g.pending || (g.latest.enabled && Instant::now() >= next_pulse) {
                    break;
                }
                let wait = if g.latest.enabled { next_pulse.saturating_duration_since(Instant::now()) } else { Duration::from_secs(3600) };
                g = match cv.wait_timeout(g, wait) {
                    Ok((g, _)) => g,
                    Err(_) => return,
                };
            }
            g.pending = false;
            next_pulse = Instant::now() + PERIOD;
            (g.latest.generation, g.latest.enabled, g.latest.sample)
        };
        let set = |state: String, sent: Option<String>, busy: bool| {
            if let Ok(mut g) = m.lock() {
                g.status.state = state;
                g.status.busy = busy;
                if sent.is_some() {
                    g.status.last_sent = sent;
                }
            }
        };
        if wanted != generation {
            port = None;
            generation = wanted;
            failure = None;
        }
        if !enabled {
            port = None;
            set("꺼짐".into(), None, false);
            continue;
        }
        if stuck {
            set("USB 응답 지연 · IRON 재시작 필요".into(), None, false);
            continue;
        }
        if failure.is_some_and(|t| t.elapsed() < RETRY) {
            continue;
        }
        let Some(sample) = sample.filter(|s| s.current(Instant::now())) else {
            port = None;
            set("송신 보류 · CPU 또는 GPU 00 온도 확인 중".into(), None, false);
            continue;
        };
        if device.busy() {
            port = None;
            set("송신 보류 · iUnity 또는 다른 표시 앱 실행 중".into(), None, true);
            continue;
        }
        if port.is_none() {
            port = device.open();
        }
        let Some(p) = port.as_mut() else {
            failure = Some(Instant::now());
            set("FLUX PRO 단일 장치 확인 실패 · 15초 후 재시도".into(), None, false);
            continue;
        };
        let r = report(sample.cpu, sample.gpu);
        if !valid_report(&r) {
            set("송신 보류 · 보고서 검증 실패".into(), None, false);
            continue;
        }
        // a newer generation arrived while opening: do not send the old reading
        if m.lock().map(|g| g.closed || g.latest.generation != generation).unwrap_or(true) {
            continue;
        }
        match p.send(&r) {
            Ok(()) => {
                failure = None;
                let text = format!("CPU {:.1}°C / GPU 00 {:.1}°C", sample.cpu, sample.gpu);
                set(format!("송신 중 · {text}"), Some(text), false);
            }
            Err(hung) => {
                port = None;
                stuck = hung;
                failure = Some(Instant::now());
                set(if hung { "USB 응답 지연 · IRON 재시작 필요".into() } else { "USB 접근 또는 송신 실패 · 15초 후 재시도".into() }, None, false);
            }
        }
    }
}

#[cfg(windows)]
pub mod hid {
    //! The FLUX PRO HID interface: found by its path prefix and checked by its capabilities (opened with no access for that),
    //! then one exclusive overlapped write handle with a 500 ms limit per report.

    use super::{valid_report, Device, Port, REPORT_LEN};
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::Devices::DeviceAndDriverInstallation::*;
    use windows_sys::Win32::Devices::HumanInterfaceDevice::*;
    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_IO_PENDING, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, WriteFile, FILE_FLAG_OVERLAPPED, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS};
    use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
    use windows_sys::Win32::System::Threading::{CreateEventW, ResetEvent, WaitForSingleObject};

    const PREFIX: &str = r"\\?\hid#vid_2022&pid_0522#";
    const GENERIC_WRITE: u32 = 0x4000_0000;
    const HIDP_STATUS_SUCCESS: i32 = 0x0011_0000;

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// The paths of every present HID interface whose path names the FLUX PRO.
    fn paths() -> Vec<String> {
        let mut out = Vec::new();
        // SAFETY: SetupAPI enumeration with structures sized as the API requires; the set is destroyed at the end.
        unsafe {
            let mut guid = std::mem::zeroed();
            HidD_GetHidGuid(&mut guid);
            let set = SetupDiGetClassDevsW(&guid, null(), null_mut(), DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if set == -1 {
                return out;
            }
            for i in 0.. {
                let mut d: SP_DEVICE_INTERFACE_DATA = std::mem::zeroed();
                d.cbSize = size_of::<SP_DEVICE_INTERFACE_DATA>() as u32;
                if SetupDiEnumDeviceInterfaces(set, null(), &guid, i, &mut d) == 0 {
                    break;
                }
                let mut need = 0u32;
                SetupDiGetDeviceInterfaceDetailW(set, &d, null_mut(), 0, &mut need, null_mut());
                if !(8..=4096).contains(&need) {
                    continue;
                }
                let mut buf = vec![0u64; (need as usize).div_ceil(8)];
                let detail = buf.as_mut_ptr() as *mut SP_DEVICE_INTERFACE_DETAIL_DATA_W;
                (*detail).cbSize = size_of::<SP_DEVICE_INTERFACE_DETAIL_DATA_W>() as u32;
                if SetupDiGetDeviceInterfaceDetailW(set, &d, detail, need, null_mut(), null_mut()) == 0 {
                    continue;
                }
                let p = std::ptr::addr_of!((*detail).DevicePath) as *const u16;
                let max = (need as usize - 4) / 2;
                let len = (0..max).take_while(|k| *p.add(*k) != 0).count();
                let path = String::from_utf16_lossy(std::slice::from_raw_parts(p, len));
                if path.to_lowercase().starts_with(PREFIX) {
                    out.push(path);
                }
            }
            SetupDiDestroyDeviceInfoList(set);
        }
        out
    }

    /// The interface the measured trial wrote to: vendor page 0xFF00 usage 1, 65-byte input and output reports, no feature
    /// report, one output report with ID 0.
    fn matches(path: &str) -> bool {
        let w = wide(path);
        // SAFETY: a handle with no access (capabilities only), closed below; preparsed data freed.
        unsafe {
            let h = CreateFileW(w.as_ptr(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, null(), OPEN_EXISTING, 0, null_mut());
            if h == INVALID_HANDLE_VALUE {
                return false;
            }
            let mut a: HIDD_ATTRIBUTES = std::mem::zeroed();
            a.Size = size_of::<HIDD_ATTRIBUTES>() as u32;
            let attr = HidD_GetAttributes(h, &mut a) != 0;
            let mut p: PHIDP_PREPARSED_DATA = 0;
            let ok = if HidD_GetPreparsedData(h, &mut p) != 0 {
                let mut c: HIDP_CAPS = std::mem::zeroed();
                let caps = HidP_GetCaps(p, &mut c) == HIDP_STATUS_SUCCESS;
                let mut ids = Vec::new();
                let mut values = false;
                if caps && c.NumberOutputValueCaps > 0 {
                    let mut v: Vec<HIDP_VALUE_CAPS> = vec![std::mem::zeroed(); c.NumberOutputValueCaps as usize];
                    let mut n = c.NumberOutputValueCaps;
                    values = HidP_GetValueCaps(HidP_Output, v.as_mut_ptr(), &mut n, p) == HIDP_STATUS_SUCCESS;
                    ids = v.iter().take(n as usize).map(|x| x.ReportID).collect();
                }
                HidD_FreePreparsedData(p);
                caps && values
                    && attr
                    && a.VendorID == 0x2022
                    && a.ProductID == 0x0522
                    && c.UsagePage == 0xFF00
                    && c.Usage == 0x0001
                    && c.InputReportByteLength == 65
                    && c.FeatureReportByteLength == 0
                    && c.OutputReportByteLength as usize == REPORT_LEN
                    && ids == [0]
            } else {
                false
            };
            CloseHandle(h);
            ok
        }
    }

    struct Writer {
        h: HANDLE,
        event: HANDLE,
        ov: Box<OVERLAPPED>,
        buf: Box<[u8; REPORT_LEN]>,
        faulted: bool,
        stuck: bool,
    }

    // SAFETY: the handles are used by the one consumer thread that owns the writer.
    unsafe impl Send for Writer {}

    impl Writer {
        fn open(path: &str) -> Option<Writer> {
            if !path.to_lowercase().starts_with(PREFIX) {
                return None;
            }
            let w = wide(path);
            // SAFETY: an exclusive overlapped write handle, checked to be the FLUX PRO before anything is written.
            unsafe {
                let h = CreateFileW(w.as_ptr(), GENERIC_WRITE, 0, null(), OPEN_EXISTING, FILE_FLAG_OVERLAPPED, null_mut());
                if h == INVALID_HANDLE_VALUE {
                    return None;
                }
                let mut a: HIDD_ATTRIBUTES = std::mem::zeroed();
                a.Size = size_of::<HIDD_ATTRIBUTES>() as u32;
                let event = CreateEventW(null(), 1, 0, null());
                if event.is_null() || HidD_GetAttributes(h, &mut a) == 0 || a.VendorID != 0x2022 || a.ProductID != 0x0522 {
                    if !event.is_null() {
                        CloseHandle(event);
                    }
                    CloseHandle(h);
                    return None;
                }
                Some(Writer { h, event, ov: Box::new(std::mem::zeroed()), buf: Box::new([0; REPORT_LEN]), faulted: false, stuck: false })
            }
        }
    }

    impl Port for Writer {
        fn send(&mut self, report: &[u8; REPORT_LEN]) -> Result<(), bool> {
            if self.faulted || self.stuck || !valid_report(report) {
                return Err(self.stuck);
            }
            self.buf.copy_from_slice(report);
            // SAFETY: the buffer and OVERLAPPED live in boxes owned by the writer for as long as the I/O can run (a write that
            // is never confirmed cancelled leaks them on purpose in Drop).
            unsafe {
                *self.ov = std::mem::zeroed();
                self.ov.hEvent = self.event;
                ResetEvent(self.event);
                let ovp: *mut OVERLAPPED = &mut *self.ov;
                if WriteFile(self.h, self.buf.as_ptr(), REPORT_LEN as u32, null_mut(), ovp) == 0 {
                    if GetLastError() != ERROR_IO_PENDING {
                        self.faulted = true;
                        return Err(false);
                    }
                    if WaitForSingleObject(self.event, 500) != WAIT_OBJECT_0 {
                        CancelIoEx(self.h, ovp);
                        if WaitForSingleObject(self.event, 1000) != WAIT_OBJECT_0 {
                            self.stuck = true;
                            return Err(true);
                        }
                        self.faulted = true;
                        return Err(false);
                    }
                }
                let mut n = 0u32;
                if GetOverlappedResult(self.h, ovp, &mut n, 0) == 0 || n as usize != REPORT_LEN {
                    self.faulted = true;
                    return Err(false);
                }
            }
            Ok(())
        }
    }

    impl Drop for Writer {
        fn drop(&mut self) {
            // SAFETY: handles owned by the writer.
            unsafe {
                CancelIoEx(self.h, null());
                CloseHandle(self.h);
                if self.stuck {
                    // the driver may still use the buffer and the OVERLAPPED: leave them to the process exit
                    std::mem::forget(std::mem::replace(&mut self.ov, Box::new(std::mem::zeroed())));
                    std::mem::forget(std::mem::replace(&mut self.buf, Box::new([0; REPORT_LEN])));
                    return;
                }
                CloseHandle(self.event);
            }
        }
    }

    /// Whether a process with one of these image names (without ".exe", case-insensitive) runs.
    pub fn running(names: &[&str]) -> bool {
        // SAFETY: a process snapshot walked with a sized entry and closed.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return false;
            }
            let mut e: PROCESSENTRY32W = std::mem::zeroed();
            e.dwSize = size_of::<PROCESSENTRY32W>() as u32;
            let mut found = false;
            let mut ok = Process32FirstW(snap, &mut e) != 0;
            while ok && !found {
                let len = e.szExeFile.iter().position(|c| *c == 0).unwrap_or(e.szExeFile.len());
                let name = String::from_utf16_lossy(&e.szExeFile[..len]);
                let stem = name.strip_suffix(".exe").or_else(|| name.strip_suffix(".EXE")).unwrap_or(&name);
                found = names.iter().any(|n| n.eq_ignore_ascii_case(stem));
                ok = Process32NextW(snap, &mut e) != 0;
            }
            CloseHandle(snap);
            found
        }
    }

    pub struct FluxPro;

    impl Device for FluxPro {
        fn busy(&self) -> bool {
            running(&["iUnity", "iUnityService", "AntecHardwareMonitorWindowsService", "FluxProDisplay"])
        }

        fn open(&self) -> Option<Box<dyn Port>> {
            let found = paths();
            let matched: Vec<&String> = found.iter().filter(|p| matches(p)).collect();
            // exactly one matching interface and no other FLUX PRO interface: otherwise nothing is opened
            if found.len() != 1 || matched.len() != 1 {
                return None;
            }
            Writer::open(matched[0]).map(|w| Box::new(w) as Box<dyn Port>)
        }
    }

    /// Present USB device instance IDs containing these VID/PID strings (Plug and Play list; nothing is opened).
    pub fn usb_present(ids: &[&str]) -> Option<Vec<bool>> {
        let usb = wide("USB");
        // SAFETY: SetupAPI enumeration of device instances; the set is destroyed at the end.
        unsafe {
            let set = SetupDiGetClassDevsW(null(), usb.as_ptr(), null_mut(), DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if set == -1 || set == 0 {
                return None;
            }
            let mut found = vec![false; ids.len()];
            let mut info: SP_DEVINFO_DATA = std::mem::zeroed();
            info.cbSize = size_of::<SP_DEVINFO_DATA>() as u32;
            let mut buf = [0u16; 512];
            let mut i = 0;
            while SetupDiEnumDeviceInfo(set, i, &mut info) != 0 {
                let mut need = 0u32;
                if SetupDiGetDeviceInstanceIdW(set, &info, buf.as_mut_ptr(), buf.len() as u32, &mut need) != 0 {
                    let len = buf.iter().position(|c| *c == 0).unwrap_or(buf.len());
                    let id = String::from_utf16_lossy(&buf[..len]).to_uppercase();
                    for (k, want) in ids.iter().enumerate() {
                        if id.contains(want) {
                            found[k] = true;
                        }
                    }
                }
                i += 1;
            }
            SetupDiDestroyDeviceInfoList(set);
            Some(found)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[test]
    fn packets_match_irons() {
        let p = packet(Some(42.94), Some(65.05));
        assert_eq!(&p[..5], &HEADER);
        assert_eq!(&p[5..11], &[4, 2, 9, 6, 5, 1]);
        assert_eq!(p[11], (p[..11].iter().map(|b| *b as u32).sum::<u32>() & 0xFF) as u8);
        assert_eq!(&packet(None, Some(120.0))[5..11], &[0, 0, 0, 9, 9, 9]);
        assert!(valid_report(&report(42.9, 65.1)));
        let mut bad = report(42.9, 65.1);
        bad[12] ^= 1;
        assert!(!valid_report(&bad));
        let mut zero = [0u8; REPORT_LEN];
        zero[1..=PACKET_LEN].copy_from_slice(&packet(None, Some(50.0)));
        assert!(!valid_report(&zero), "a missing value is never sent");
    }

    #[test]
    fn samples_need_real_current_values() {
        let mut s = crate::model::demo(0);
        let now = Instant::now();
        assert_eq!(Sample::from(&s, now), None, "mock data is never sent");
        s.mock = false;
        s.cpu.tctl_c = Some(55.0);
        let sample = Sample::from(&s, now).expect("sample");
        assert_eq!(sample.cpu, 55.0);
        assert!(sample.current(now + Duration::from_secs(7)));
        assert!(!sample.current(now + Duration::from_secs(8)));
        s.cpu.tctl_c = None;
        assert_eq!(Sample::from(&s, now), None);
    }

    struct Fake {
        busy: bool,
        opens: Arc<AtomicUsize>,
        sent: Arc<Mutex<Vec<[u8; REPORT_LEN]>>>,
        fail: bool,
    }
    struct FakePort {
        sent: Arc<Mutex<Vec<[u8; REPORT_LEN]>>>,
        fail: bool,
    }
    impl Port for FakePort {
        fn send(&mut self, r: &[u8; REPORT_LEN]) -> Result<(), bool> {
            if self.fail {
                return Err(false);
            }
            self.sent.lock().expect("lock").push(*r);
            Ok(())
        }
    }
    impl Device for Fake {
        fn busy(&self) -> bool {
            self.busy
        }
        fn open(&self) -> Option<Box<dyn Port>> {
            self.opens.fetch_add(1, Ordering::SeqCst);
            Some(Box::new(FakePort { sent: self.sent.clone(), fail: self.fail }))
        }
    }

    type Sent = Arc<Mutex<Vec<[u8; REPORT_LEN]>>>;

    fn fake(busy: bool, fail: bool) -> (Box<Fake>, Arc<AtomicUsize>, Sent) {
        let opens = Arc::new(AtomicUsize::new(0));
        let sent = Arc::new(Mutex::new(Vec::new()));
        (Box::new(Fake { busy, opens: opens.clone(), sent: sent.clone(), fail }), opens, sent)
    }

    #[test]
    fn sends_heartbeats_and_holds_back_when_busy_or_failing() {
        let sample = Sample { at: Instant::now(), cpu: 50.0, gpu: 60.0 };
        let (dev, opens, sent) = fake(false, false);
        let out = Output::start(dev);
        out.update(true, Some(sample));
        std::thread::sleep(Duration::from_millis(2300));
        let n = sent.lock().expect("lock").len();
        assert!((2..=4).contains(&n), "heartbeat writes: {n}");
        assert_eq!(opens.load(Ordering::SeqCst), 1, "one handle for the generation");
        assert!(out.status().state.starts_with("송신 중"));
        out.update(false, None);
        std::thread::sleep(Duration::from_millis(300));
        assert_eq!(out.status().state, "꺼짐");
        drop(out);

        let (dev, opens, sent) = fake(true, false);
        let out = Output::start(dev);
        out.update(true, Some(sample));
        std::thread::sleep(Duration::from_millis(300));
        assert!(out.status().busy && sent.lock().expect("lock").is_empty() && opens.load(Ordering::SeqCst) == 0);
        drop(out);

        let (dev, opens, _) = fake(false, true);
        let out = Output::start(dev);
        out.update(true, Some(sample));
        std::thread::sleep(Duration::from_millis(2300));
        assert_eq!(opens.load(Ordering::SeqCst), 1, "a failure waits 15 s before the next try");
        assert!(out.status().state.contains("15초 후 재시도"));
    }
}

//! PawnIO: the Ryzen CPU's Tctl/Tdie and package power and the DDR5 DIMM temperatures, IRON's `--cpu-pawnio` and
//! `--ram-pawnio N` (scripts/IRON-DIMM.cmd). IRON reads them through LibreHardwareMonitorLib 0.9.6 (Amd17Cpu, and
//! MemoryGroup with RAMSPDToolkit 1.4.2); this does the same register work directly, with the same signed PawnIO modules
//! (PawnIO.Modules 0.1.6, LGPL-2.1, byte for byte the ones LHM 0.9.6 embeds; see rust/iron/pawnio/README.md).
//!
//! What is the same as IRON: the admin check, the single-Ryzen check, the 1 s / 2 s CPU period and the 5 s / 15 s DIMM
//! period, the value ranges, the stale rules and every text. Register reads as LHM: MSR C001_0299 (energy unit) and
//! C001_029B (package energy) on the first logical processor, SMN 0x59800 (THM_TCON_CUR_TMP) under the shared
//! "Global\Access_PCI" mutex (10 ms), and the SPD5118 hub's MR11 page, MR0/MR1 device type, MR5 capability, MR6 write
//! recovery, MR26 sensor enable and MR49 temperature over the AMD FCH SMBus (PIIX4 module, ports 0 and 1) under
//! "Global\Access_SMBUS.HTP.Method". Left out, because IRON never shows them: the SMU power table, per-CCD and voltage
//! sensors, the SPD EEPROM reads for the module name, timings and capacity (they switch the hub's page), DDR4 and the
//! Intel/Nuvoton SMBus modules (IRON accepts a Ryzen only, and AM5 boards take DDR5 only).

use crate::model::{CpuSensors, DimmTemps, Snapshot, SourceRow};
use std::time::{Duration, Instant};

pub const CPU_SOURCE: &str = "CPU · PawnIO";
pub const RAM_SOURCE: &str = "RAM · PawnIO";

/// IRON's SourceState, as far as these two sources use it.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum State {
    Connecting,
    Live,
    Partial,
    Stale,
    Unavailable,
}

impl State {
    fn usable(self) -> bool {
        matches!(self, State::Live | State::Partial)
    }

    /// IRON's diagnostics words (MonitorSession.StateText).
    fn word(self) -> &'static str {
        match self {
            State::Connecting => "연결 중 · ",
            State::Live => "",
            State::Partial => "일부 N/A · ",
            State::Stale => "수집 지연 · ",
            State::Unavailable => "미지원·사용 불가 · ",
        }
    }
}

/// The CPU reader's period: IRON's hardware interval, 1 s, or 2 s while the window is hidden.
pub fn cpu_interval(background: bool) -> Duration {
    Duration::from_secs(if background { 2 } else { 1 })
}

/// The DIMM reader's period (DimmSample.Period).
pub fn dimm_period(background: bool) -> Duration {
    Duration::from_secs(if background { 15 } else { 5 })
}

/// IRON's CpuPackageSample: one CPU reading with its status.
#[derive(Clone, Debug, PartialEq)]
pub struct CpuSample {
    pub at: Option<Instant>,
    pub tctl: Option<f64>,
    pub watts: Option<f64>,
    pub state: State,
    pub text: String,
}

impl CpuSample {
    pub fn empty(reason: &str, state: State) -> CpuSample {
        CpuSample { at: None, tctl: None, watts: None, state, text: reason.into() }
    }

    /// The zeros LHM reports when the driver denies access are rejected, as IRON does.
    pub fn read(at: Instant, temperature: Option<f64>, power: Option<f64>) -> CpuSample {
        let t = temperature.filter(|t| *t > 0.0 && *t <= 125.0);
        let p = power.filter(|p| *p > 0.0 && *p <= 500.0);
        if t.is_none() && p.is_none() {
            return CpuSample::empty("Tctl/Tdie와 패키지 전력을 읽을 수 없습니다. PawnIO 상태를 확인하세요.", State::Unavailable);
        }
        let state = if t.is_some() && p.is_some() { State::Live } else { State::Partial };
        let text = format!("{} · {}", if t.is_some() { "Tctl/Tdie" } else { "온도 N/A" }, if p.is_some() { "CPU Package" } else { "전력 N/A" });
        CpuSample { at: Some(at), tctl: t, watts: p, state, text }
    }

    /// The sample as shown now: values older than three periods are hidden ("CPU 응답 지연").
    pub fn current(&self, now: Instant, interval: Duration) -> CpuSample {
        let has = self.tctl.is_some() || self.watts.is_some();
        let old = self.at.is_none_or(|at| now.saturating_duration_since(at) > interval * 3);
        if has && old { CpuSample::empty("CPU 응답 지연", State::Stale) } else { self.clone() }
    }

    /// CpuPackageSample.Apply: PawnIO's values replace any other CPU source's.
    pub fn apply(&self, s: &mut Snapshot) {
        s.cpu = CpuSensors { tctl_c: self.tctl, package_power_w: self.watts, source: Some("PawnIO".into()) };
        s.sources.push(SourceRow { name: CPU_SOURCE, ok: self.state.usable(), text: format!("{}{}", self.state.word(), self.text) });
    }
}

/// IRON's DimmSample: one sweep, indexed by LHM's DIMM identifier (the SPD address − 0x50), not a slot label.
#[derive(Clone, Debug, PartialEq)]
pub struct DimmSample {
    pub at: Option<Instant>,
    /// Valid values only (above 0 and below 125 °C).
    pub values: Vec<Option<f64>>,
    pub state: State,
    pub reason: String,
}

impl DimmSample {
    pub fn new(at: Option<Instant>, readings: &[Option<f64>], state: Option<State>, reason: Option<&str>) -> DimmSample {
        let values: Vec<Option<f64>> = readings.iter().map(|r| r.filter(|v| *v > 0.0 && *v < 125.0)).collect();
        let live = values.iter().flatten().count();
        let total = values.len();
        let state = state.unwrap_or(if live == 0 {
            State::Unavailable
        } else if live == total {
            State::Live
        } else {
            State::Partial
        });
        let reason = reason.map_or_else(|| format!("DIMM 온도 {live}/{total}"), str::to_string);
        DimmSample { at, values, state, reason }
    }

    pub fn missing(count: usize, state: State, reason: &str) -> DimmSample {
        DimmSample::new(None, &vec![None; count], Some(state), Some(reason))
    }

    /// DimmSample.Fresh: a sweep older than three periods is hidden ("램 온도 응답 지연").
    pub fn fresh(&self, now: Instant, background: bool) -> DimmSample {
        let old = self.at.is_none_or(|at| now.saturating_duration_since(at) > dimm_period(background) * 3);
        if self.state.usable() && old { DimmSample::missing(self.values.len(), State::Stale, "램 온도 응답 지연") } else { self.clone() }
    }

    pub fn apply(&self, s: &mut Snapshot) {
        let none = self.values.iter().all(Option::is_none);
        s.dimms = Some(DimmTemps { values: self.values.clone(), reason: none.then(|| self.reason.clone()) });
        s.sources.push(SourceRow { name: RAM_SOURCE, ok: self.state.usable(), text: format!("{}{}", self.state.word(), self.reason) });
    }
}

// ---- register arithmetic (LHM Amd17Cpu, RAMSPDToolkit) ----

pub const MSR_PWR_UNIT: u32 = 0xC001_0299;
pub const MSR_PKG_ENERGY_STAT: u32 = 0xC001_029B;
pub const F17H_M01H_THM_TCON_CUR_TMP: u32 = 0x0005_9800;
const F17H_TEMP_OFFSET_FLAG: u32 = 0x80000;

/// LHM names the sensor "Core (Tctl)" and "Core (Tdie)" for these CPUs (a Tctl offset; k10temp's table), so IRON, which
/// looks for "Core (Tctl/Tdie)", finds no temperature on them.
pub fn has_tctl_offset(name: &str) -> bool {
    ["1600X", "1700X", "1800X", "Threadripper 19", "Threadripper 29", "2700X"].iter().any(|n| name.contains(n))
}

/// THM_TCON_CUR_TMP → °C: CUR_TEMP [31:21] in 1/8 °C, minus 49 °C when bit 19 is set.
pub fn tctl_celsius(raw: u32) -> f64 {
    let mut t = f64::from((raw >> 21) * 125) * 0.001;
    if raw & F17H_TEMP_OFFSET_FLAG != 0 {
        t -= 49.0;
    }
    t
}

/// Package power from two readings of the 32-bit energy counter: ESU [12:8] of MSR C001_0299 gives 1/2^ESU J per step.
pub fn package_watts(unit_msr: u32, before: u32, after: u32, seconds: f64) -> Option<f64> {
    if seconds <= 0.0 {
        return None;
    }
    let esu = (unit_msr >> 8) & 0x1F;
    let steps = if before <= after { f64::from(after - before) } else { f64::from(0xFFFF_FFFF - before) + f64::from(after) };
    let w = 0.5f64.powi(esu as i32) * steps / seconds;
    (!w.is_nan()).then_some(w)
}

/// SPD hub temperature word → °C (SPDTemperatureConverter.CheckAndConvertTemperature).
pub fn spd_celsius(raw: u16) -> f64 {
    if raw & 0x1000 != 0 { f64::from(raw & !0x1000) * 0.0625 - 256.0 } else { f64::from(raw) * 0.0625 }
}

/// MR6 write recovery time in milliseconds (DDR5AccessorBase.ReadWriteRecoveryTime).
pub fn write_recovery_ms(mr6: u8) -> f64 {
    let value = match mr6 >> 4 {
        x @ 0..=10 => f64::from(x),
        0b1011 => 50.0,
        0b1100 => 100.0,
        0b1101 => 200.0,
        0b1110 => 500.0,
        _ => 0.0,
    };
    match mr6 & 0b11 {
        0b00 => value / 1_000_000.0,
        0b01 => value / 1000.0,
        _ => value,
    }
}

/// Status codes RAMSPDToolkit retries: EBUSY, ETIMEDOUT and HRESULT_FROM_WIN32(ERROR_SEM_TIMEOUT).
pub fn retryable(status: i32) -> bool {
    matches!(status.unsigned_abs(), 16 | 138 | 2_147_024_775)
}

/// The figure IRON prints with "0.00": half away from zero.
pub fn two(v: f64) -> String {
    format!("{:.2}", (v * 100.0).round() / 100.0)
}

#[cfg(windows)]
pub use win::Reader;

#[cfg(windows)]
mod win {
    use super::*;
    use std::ptr::{null, null_mut};
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Condvar, Mutex};
    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, HANDLE, INVALID_HANDLE_VALUE, WAIT_ABANDONED, WAIT_OBJECT_0};
    use windows_sys::Win32::Security::{AllocateAndInitializeSid, CheckTokenMembership, FreeSid, PSID, SECURITY_NT_AUTHORITY};
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
    use windows_sys::Win32::System::IO::DeviceIoControl;
    use windows_sys::Win32::System::SystemInformation::{GetLogicalProcessorInformationEx, RelationProcessorPackage, GROUP_AFFINITY};
    use windows_sys::Win32::System::Threading::{
        CreateMutexW, GetCurrentThread, OpenMutexW, ReleaseMutex, SetThreadGroupAffinity, WaitForSingleObject, SYNCHRONIZATION_SYNCHRONIZE,
    };

    static AMD_FAMILY_17: &[u8] = include_bytes!("../pawnio/AMDFamily17.bin");
    static SMBUS_PIIX4: &[u8] = include_bytes!("../pawnio/SmbusPIIX4.bin");

    const DEVICE_TYPE: u32 = 41394 << 16;
    const IOCTL_LOAD_BINARY: u32 = DEVICE_TYPE | (0x821 << 2);
    const IOCTL_EXECUTE_FN: u32 = DEVICE_TYPE | (0x841 << 2);
    const FN_NAME_LENGTH: usize = 32;

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn hresult_from_win32(e: u32) -> i32 {
        if e as i32 <= 0 { e as i32 } else { ((e & 0xFFFF) | (7 << 16) | 0x8000_0000) as i32 }
    }

    /// One loaded PawnIO module: its own handle on \Device\PawnIO (PawnIo.LoadModuleFromResource).
    struct Module(HANDLE);

    // SAFETY: the handle is used by the reader thread only.
    unsafe impl Send for Module {}

    impl Module {
        fn load(blob: &[u8]) -> Option<Module> {
            let path = wide(r"\\?\GLOBALROOT\Device\PawnIO");
            // SAFETY: plain Win32 calls with valid buffers; the handle is closed on failure or on drop.
            unsafe {
                let h = CreateFileW(path.as_ptr(), 3, FILE_SHARE_READ | FILE_SHARE_WRITE, null(), OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, null_mut());
                if h == INVALID_HANDLE_VALUE || h.is_null() {
                    return None;
                }
                let ok = DeviceIoControl(h, IOCTL_LOAD_BINARY, blob.as_ptr().cast(), blob.len() as u32, null_mut(), 0, null_mut(), null_mut());
                if ok == 0 {
                    CloseHandle(h);
                    return None;
                }
                Some(Module(h))
            }
        }

        /// Runs a module function: 0, or the HRESULT of the failure (ExecuteHr). `out` is left zero where nothing came back.
        fn execute(&self, name: &str, input: &[i64], out: &mut [i64]) -> i32 {
            let mut buf = vec![0u8; FN_NAME_LENGTH + input.len() * 8];
            let n = name.len().min(FN_NAME_LENGTH - 1);
            buf[..n].copy_from_slice(&name.as_bytes()[..n]);
            for (i, v) in input.iter().enumerate() {
                buf[FN_NAME_LENGTH + i * 8..FN_NAME_LENGTH + i * 8 + 8].copy_from_slice(&v.to_le_bytes());
            }
            let mut ob = vec![0u8; out.len() * 8];
            let mut read = 0u32;
            // SAFETY: both buffers live through the call and their lengths are passed.
            let ok = unsafe {
                DeviceIoControl(self.0, IOCTL_EXECUTE_FN, buf.as_ptr().cast(), buf.len() as u32, ob.as_mut_ptr().cast(), ob.len() as u32, &mut read, null_mut())
            };
            if ok == 0 {
                // SAFETY: reads the calling thread's last error.
                return hresult_from_win32(unsafe { GetLastError() });
            }
            let got = (read as usize).min(ob.len()) / 8;
            for (i, o) in out.iter_mut().enumerate().take(got) {
                *o = i64::from_le_bytes(ob[i * 8..i * 8 + 8].try_into().unwrap_or([0; 8]));
            }
            0
        }
    }

    impl Drop for Module {
        fn drop(&mut self) {
            // SAFETY: the handle was opened by Module::load and is closed once.
            unsafe { CloseHandle(self.0) };
        }
    }

    /// A machine-wide mutex the hardware tools share (HWiNFO, LHM, RAMSPDToolkit, ...).
    struct WorldMutex(HANDLE);

    unsafe impl Send for WorldMutex {}

    impl WorldMutex {
        fn open(name: &str) -> Option<WorldMutex> {
            let w = wide(name);
            // SAFETY: a named mutex, created or opened; the handle is closed on drop.
            unsafe {
                let mut h = CreateMutexW(null(), 0, w.as_ptr());
                if h.is_null() {
                    h = OpenMutexW(SYNCHRONIZATION_SYNCHRONIZE, 0, w.as_ptr());
                }
                (!h.is_null()).then_some(WorldMutex(h))
            }
        }

        /// Waits up to `ms`; true when it is held (released by `release`).
        fn lock(&self, ms: u32) -> bool {
            // SAFETY: waits on a valid mutex handle.
            let r = unsafe { WaitForSingleObject(self.0, ms) };
            r == WAIT_OBJECT_0 || r == WAIT_ABANDONED
        }

        fn release(&self) {
            // SAFETY: called only after a successful lock on this thread.
            unsafe { ReleaseMutex(self.0) };
        }
    }

    impl Drop for WorldMutex {
        fn drop(&mut self) {
            // SAFETY: the handle is closed once.
            unsafe { CloseHandle(self.0) };
        }
    }

    /// WindowsPrincipal.IsInRole(Administrator): true only in an elevated process under UAC.
    fn is_admin() -> bool {
        // SAFETY: the SID is allocated, checked against this process's token and freed.
        unsafe {
            let mut sid: PSID = null_mut();
            if AllocateAndInitializeSid(&SECURITY_NT_AUTHORITY, 2, 32, 544, 0, 0, 0, 0, 0, 0, &mut sid) == 0 {
                return false;
            }
            let mut member = 0;
            let ok = CheckTokenMembership(null_mut(), sid, &mut member) != 0 && member != 0;
            FreeSid(sid);
            ok
        }
    }

    /// The CPU's vendor, family and brand string (CPUID 0, 1, 0x80000002..4).
    fn cpu_identity() -> (bool, u32, String) {
        #[cfg(target_arch = "x86_64")]
        {
            use std::arch::x86_64::__cpuid;
            {
                let v = __cpuid(0);
                let vendor = [v.ebx, v.edx, v.ecx].iter().flat_map(|r| r.to_le_bytes()).collect::<Vec<u8>>();
                let amd = vendor == b"AuthenticAMD";
                let eax = __cpuid(1).eax;
                let base = (eax >> 8) & 0xF;
                let family = if base == 0xF { base + ((eax >> 20) & 0xFF) } else { base };
                let mut brand = Vec::new();
                if __cpuid(0x8000_0000).eax >= 0x8000_0004 {
                    for leaf in 0x8000_0002u32..=0x8000_0004 {
                        let r = __cpuid(leaf);
                        for x in [r.eax, r.ebx, r.ecx, r.edx] {
                            brand.extend_from_slice(&x.to_le_bytes());
                        }
                    }
                }
                (amd, family, String::from_utf8_lossy(&brand).replace('\0', " ").trim().to_string())
            }
        }
        #[cfg(not(target_arch = "x86_64"))]
        {
            (false, 0, String::new())
        }
    }

    /// How many processor packages (sockets) Windows reports.
    fn packages() -> usize {
        // SAFETY: the documented two-call pattern; entries are walked by their own Size field inside the buffer.
        unsafe {
            let mut len = 0u32;
            GetLogicalProcessorInformationEx(RelationProcessorPackage, null_mut(), &mut len);
            if len == 0 {
                return 0;
            }
            let mut buf = vec![0u8; len as usize];
            if GetLogicalProcessorInformationEx(RelationProcessorPackage, buf.as_mut_ptr().cast(), &mut len) == 0 {
                return 0;
            }
            let (mut off, mut n) = (0usize, 0usize);
            while off + 8 <= len as usize {
                let size = u32::from_le_bytes(buf[off + 4..off + 8].try_into().unwrap_or([0; 4])) as usize;
                if size == 0 {
                    break;
                }
                n += 1;
                off += size;
            }
            n
        }
    }

    /// Runs on the first logical processor of group 0 until dropped (LHM sets the first thread's affinity for the reads).
    struct Pinned(GROUP_AFFINITY, bool);

    impl Pinned {
        fn first() -> Pinned {
            let want = GROUP_AFFINITY { Mask: 1, Group: 0, Reserved: [0; 3] };
            // SAFETY: GROUP_AFFINITY structs are plain data; the previous affinity is restored on drop.
            unsafe {
                let mut prev: GROUP_AFFINITY = std::mem::zeroed();
                let ok = SetThreadGroupAffinity(GetCurrentThread(), &want, &mut prev) != 0;
                Pinned(prev, ok)
            }
        }
    }

    impl Drop for Pinned {
        fn drop(&mut self) {
            if self.1 {
                // SAFETY: restores the affinity saved by Pinned::first.
                unsafe { SetThreadGroupAffinity(GetCurrentThread(), &self.0, null_mut()) };
            }
        }
    }

    // ---- CPU (LHM Amd17Cpu.Processor.UpdateSensors, the parts IRON reads) ----

    struct Amd17 {
        module: Option<Module>,
        pci: Option<WorldMutex>,
        offset_named: bool,
        last: Option<(Instant, u32)>,
        tctl: Option<f64>,
        watts: Option<f64>,
    }

    impl Amd17 {
        fn open(name: &str) -> Amd17 {
            Amd17 {
                module: Module::load(AMD_FAMILY_17),
                pci: WorldMutex::open(r"Global\Access_PCI"),
                offset_named: has_tctl_offset(name),
                last: None,
                tctl: None,
                watts: None,
            }
        }

        /// A failed or missing module reads as zero, as LHM's does.
        fn call(&self, name: &str, arg: u32) -> u64 {
            let mut out = [0i64; 1];
            if let Some(m) = &self.module {
                m.execute(name, &[i64::from(arg)], &mut out);
            }
            out[0] as u64
        }

        fn update(&mut self) {
            let pin = Pinned::first();
            let unit = self.call("ioctl_read_msr", MSR_PWR_UNIT) as u32;
            let at = Instant::now();
            let energy = self.call("ioctl_read_msr", MSR_PKG_ENERGY_STAT) as u32;
            // another tool holding the PCI bus for 10 ms keeps the last values, as in LHM (no mutex at all: read anyway)
            let held = match &self.pci {
                Some(m) if !m.lock(10) => return,
                Some(_) => true,
                None => false,
            };
            let raw = self.call("ioctl_read_smn", F17H_M01H_THM_TCON_CUR_TMP) as u32;
            if held && let Some(m) = &self.pci {
                m.release();
            }
            drop(pin);
            let (before_at, before) = *self.last.get_or_insert((at, energy));
            self.last = Some((at, energy));
            if let Some(w) = package_watts(unit, before, energy, at.saturating_duration_since(before_at).as_secs_f64()) {
                self.watts = Some(w);
            }
            if !self.offset_named {
                self.tctl = Some(tctl_celsius(raw));
            }
        }
    }

    // ---- DIMMs (RAMSPDToolkit SMBusPawnIO + DDR5Accessor, LHM MemoryGroup and PawnDimmReader) ----

    const MR_PAGE: u8 = 0x0B;
    const I2C_READ: i64 = 1;
    const I2C_WRITE: i64 = 0;
    const BYTE_DATA: i64 = 2;
    const WORD_DATA: i64 = 3;

    struct Bus {
        module: Module,
    }

    struct Smbus {
        buses: Vec<Bus>,
        lock: Option<WorldMutex>,
    }

    impl Smbus {
        fn xfer(&self, bus: usize, addr: u8, rw: i64, command: u8, size: i64, data: i64) -> (i32, i64) {
            let input = [i64::from(addr), rw, i64::from(command), size, data, 0, 0, 0, 0];
            let mut out = [0i64; 2];
            let n = if size == WORD_DATA { 2 } else { 1 };
            // the SMBus guard waits up to 2 s and transfers either way, as RAMSPDToolkit's WorldMutexGuard does
            let held = self.lock.as_ref().is_some_and(|l| l.lock(2000));
            let status = self.buses[bus].module.execute("ioctl_smbus_xfer", &input, &mut out[..n]);
            if held && let Some(l) = &self.lock {
                l.release();
            }
            (status, out[0])
        }

        fn read_byte(&self, bus: usize, addr: u8, command: u8) -> i32 {
            match self.xfer(bus, addr, I2C_READ, command, BYTE_DATA, 0) {
                (0, v) => (v & 0xFF) as i32,
                (s, _) => s,
            }
        }

        fn read_word(&self, bus: usize, addr: u8, command: u8) -> i32 {
            match self.xfer(bus, addr, I2C_READ, command, WORD_DATA, 0) {
                (0, v) => (v & 0xFFFF) as i32,
                (s, _) => s,
            }
        }

        fn write_byte(&self, bus: usize, addr: u8, command: u8, value: u8) -> i32 {
            self.xfer(bus, addr, I2C_WRITE, command, BYTE_DATA, i64::from(value)).0
        }

        fn retry<F: Fn() -> i32>(read: F, retries: u32) -> i32 {
            let mut status = read();
            if status < 0 && retryable(status) {
                let mut left = retries;
                while status < 0 && left > 0 {
                    left -= 1;
                    std::thread::sleep(Duration::from_millis(1));
                    status = read();
                }
            }
            status
        }

        fn byte(&self, bus: usize, addr: u8, command: u8, retries: u32) -> (i32, u8) {
            let s = Self::retry(|| self.read_byte(bus, addr, command), retries);
            (s, if s >= 0 { s as u8 } else { 0 })
        }

        fn word(&self, bus: usize, addr: u8, command: u8, retries: u32) -> (i32, u16) {
            let s = Self::retry(|| self.read_word(bus, addr, command), retries);
            (s, if s >= 0 { s as u16 } else { 0 })
        }

        /// SMBusPawnIO.SMBusDetect for an AMD chipset: the PIIX4 module on port 0, and a second one on port 1.
        fn detect() -> Smbus {
            let sm = WorldMutex::open(r"Global\Access_SMBUS.HTP.Method");
            let pci = WorldMutex::open(r"Global\Access_PCI");
            let held_sm = sm.as_ref().is_some_and(|m| m.lock(2000));
            let held_pci = pci.as_ref().is_some_and(|m| m.lock(2000));
            let mut buses = Vec::new();
            if let Some(first) = Module::load(SMBUS_PIIX4) {
                let mut out = [0i64; 1];
                if first.execute("ioctl_piix4_port_sel", &[0], &mut out) == 0 {
                    buses.push(Bus { module: first });
                }
                if let Some(second) = Module::load(SMBUS_PIIX4) {
                    let mut out = [0i64; 1];
                    if second.execute("ioctl_piix4_port_sel", &[1], &mut out) == 0 {
                        buses.push(Bus { module: second });
                    }
                }
            }
            if held_pci && let Some(m) = &pci {
                m.release();
            }
            if held_sm && let Some(m) = &sm {
                m.release();
            }
            Smbus { buses, lock: sm }
        }
    }

    struct Dimm {
        bus: usize,
        addr: u8,
        thermal: bool,
        enabled: bool,
        recovery_ms: f64,
        value: Option<f64>,
    }

    impl Dimm {
        fn index(&self) -> usize {
            usize::from(self.addr - 0x50)
        }

        fn page(sm: &Smbus, bus: usize, addr: u8) -> u8 {
            let s = sm.read_byte(bus, addr, MR_PAGE);
            if s < 0 { u8::MAX } else { (s & 0x07) as u8 }
        }

        fn set_page(&self, sm: &Smbus, page: u8) {
            if Self::page(sm, self.bus, self.addr) == page {
                return;
            }
            sm.write_byte(self.bus, self.addr, MR_PAGE, page);
            let ms = if self.recovery_ms > 0.0 { self.recovery_ms } else { 1.0 };
            std::thread::sleep(Duration::from_secs_f64(ms / 1000.0));
        }

        /// DDR5Accessor.IsAvailable and the constructor's reads that decide whether IRON gets a temperature.
        fn detect(sm: &Smbus, bus: usize, addr: u8) -> Option<Dimm> {
            let (_, page) = sm.byte(bus, addr, MR_PAGE, 5);
            if page & 0x07 != 0 && sm.write_byte(bus, addr, MR_PAGE, 0) < 0 {
                return None;
            }
            let (_, most) = sm.byte(bus, addr, 0x00, 5);
            let (_, least) = sm.byte(bus, addr, 0x01, 5);
            if most != 0x51 || least != 0x18 {
                return None;
            }
            let (s, mr6) = sm.byte(bus, addr, 0x06, 50);
            let mut d = Dimm { bus, addr, thermal: false, enabled: false, recovery_ms: if s >= 0 { write_recovery_ms(mr6) } else { 0.0 }, value: None };
            d.set_page(sm, 0);
            let (s, cap) = sm.byte(bus, addr, 0x05, 50);
            let has = s >= 0 && cap & 0b10 != 0;
            if has {
                d.set_page(sm, 0);
                let (s, en) = sm.byte(bus, addr, 0x1A, 5);
                d.enabled = s >= 0 && en == 0;
            }
            // the memory type at SPD byte 2 (page 0, offset 0x82): DDR5 or LPDDR5 get the thermal sensor
            d.set_page(sm, 0);
            let (_, kind) = sm.byte(bus, addr, 0x82, 5);
            std::thread::sleep(Duration::from_millis(1));
            d.thermal = has && matches!(kind, 18 | 19);
            Some(d)
        }

        /// DDR5Accessor.UpdateTemperature: a failed read keeps the last value (LHM's sensor is not cleared).
        fn update(&mut self, sm: &Smbus) {
            if !self.thermal || !self.enabled {
                return;
            }
            self.set_page(sm, 0);
            let (s, raw) = sm.word(self.bus, self.addr, 0x31, 12);
            if s >= 0 {
                self.value = Some(spd_celsius(raw));
            }
        }
    }

    struct Ram {
        count: usize,
        enabled: bool,
        smbus: Option<Smbus>,
        dimms: Vec<Dimm>,
        retries_left: u32,
        next_try: Option<Instant>,
        last: Option<Instant>,
    }

    impl Ram {
        fn new(count: usize) -> Ram {
            Ram { count, enabled: false, smbus: None, dimms: Vec::new(), retries_left: 4, next_try: None, last: None }
        }

        fn stop(&mut self, shared: &Shared, reason: &str) {
            self.enabled = false;
            shared.set_ram(DimmSample::missing(self.count, State::Unavailable, reason));
        }

        /// MemoryGroup: the SMBus scan of addresses 0x50–0x57 at start, retried four times 2.5 s apart while none is found.
        fn scan(&mut self) {
            let sm = Smbus::detect();
            let mut found = Vec::new();
            for bus in 0..sm.buses.len() {
                for addr in 0x50u8..=0x57 {
                    if let Some(d) = Dimm::detect(&sm, bus, addr) {
                        found.push(d);
                    }
                }
            }
            if found.is_empty() {
                self.next_try = (self.retries_left > 0).then(|| Instant::now() + Duration::from_millis(2500));
                self.retries_left = self.retries_left.saturating_sub(1);
            } else {
                self.next_try = None;
            }
            self.dimms = found;
            self.smbus = Some(sm);
        }

        fn start(&mut self) {
            self.enabled = true;
            self.scan();
        }

        fn poll(&mut self, shared: &Shared, background: bool) {
            if !self.enabled {
                return;
            }
            if self.dimms.is_empty() && self.next_try.is_some_and(|t| Instant::now() >= t) {
                self.scan();
            }
            if self.last.is_some_and(|l| l.elapsed() < dimm_period(background)) {
                return;
            }
            let at = Instant::now();
            self.last = Some(at);
            let mut values = vec![None; self.count];
            if let Some(sm) = &self.smbus {
                for (i, v) in values.iter_mut().enumerate() {
                    // two DIMMs with one identifier (one on each SMBus port) are not told apart: N/A, as IRON
                    let mut same = self.dimms.iter_mut().filter(|d| d.index() == i);
                    let (Some(d), None) = (same.next(), same.next()) else { continue };
                    d.update(sm);
                    *v = d.value;
                }
            }
            shared.set_ram(DimmSample::new(Some(at), &values, None, None));
        }
    }

    // ---- the reader thread (IRON's PawnCpuReader) ----

    struct Shared {
        cpu: Mutex<CpuSample>,
        ram: Mutex<Option<DimmSample>>,
        background: AtomicBool,
        stop: Mutex<bool>,
        wake: Condvar,
    }

    impl Shared {
        fn set_cpu(&self, s: CpuSample) {
            if let Ok(mut c) = self.cpu.lock() {
                *c = s;
            }
        }

        fn set_ram(&self, s: DimmSample) {
            if let Ok(mut r) = self.ram.lock() {
                *r = Some(s);
            }
        }

        /// Sleeps one period; false once the reader is asked to stop.
        fn wait(&self, d: Duration) -> bool {
            let Ok(g) = self.stop.lock() else { return false };
            match self.wake.wait_timeout_while(g, d, |s| !*s) {
                Ok((g, _)) => !*g,
                Err(_) => false,
            }
        }
    }

    pub struct Reader {
        shared: Arc<Shared>,
        thread: Option<std::thread::JoinHandle<()>>,
        dimms: usize,
    }

    impl Reader {
        /// `dimms`: 0 for the CPU only (`--cpu-pawnio`), 1–4 with `--ram-pawnio N`.
        pub fn start(dimms: usize) -> Reader {
            let shared = Arc::new(Shared {
                cpu: Mutex::new(CpuSample::empty("첫 측정 대기", State::Connecting)),
                ram: Mutex::new((dimms > 0).then(|| DimmSample::missing(dimms, State::Connecting, "첫 측정 대기"))),
                background: AtomicBool::new(false),
                stop: Mutex::new(false),
                wake: Condvar::new(),
            });
            let mut ram = (dimms > 0).then(|| Ram::new(dimms));
            if !is_admin() {
                shared.set_cpu(CpuSample::empty("CPU 온도·전력에 관리자 권한이 필요합니다.", State::Unavailable));
                if let Some(r) = &mut ram {
                    r.stop(&shared, "램 온도에 관리자 권한이 필요합니다.");
                }
                return Reader { shared, thread: None, dimms };
            }
            let s = shared.clone();
            let thread = std::thread::Builder::new().name("IRON CPU".into()).stack_size(256 * 1024).spawn(move || poll(&s, ram)).ok();
            Reader { shared, thread, dimms }
        }

        pub fn set_background(&self, background: bool) {
            self.shared.background.store(background, Ordering::Relaxed);
        }

        /// Lays the newest readings over the sample, as IRON's `cpu.Apply(frame)` and `ReadDimms` do.
        pub fn apply(&self, s: &mut Snapshot, now: Instant) {
            let background = self.shared.background.load(Ordering::Relaxed);
            if let Ok(c) = self.shared.cpu.lock() {
                c.current(now, cpu_interval(background)).apply(s);
            }
            if self.dimms > 0
                && let Ok(r) = self.shared.ram.lock()
                && let Some(r) = r.as_ref()
            {
                r.fresh(now, background).apply(s);
            }
        }
    }

    impl Drop for Reader {
        fn drop(&mut self) {
            if let Ok(mut g) = self.shared.stop.lock() {
                *g = true;
            }
            self.shared.wake.notify_all();
            if let Some(t) = self.thread.take() {
                // IRON waits up to 1 s for its CPU thread
                let start = Instant::now();
                while !t.is_finished() && start.elapsed() < Duration::from_millis(1000) {
                    std::thread::sleep(Duration::from_millis(20));
                }
                if t.is_finished() {
                    let _ = t.join();
                }
            }
        }
    }

    fn poll(shared: &Shared, mut ram: Option<Ram>) {
        let (amd, family, name) = cpu_identity();
        if packages() != 1 || !amd || !matches!(family, 0x17 | 0x19 | 0x1A) || !name.to_lowercase().contains("ryzen") {
            shared.set_cpu(CpuSample::empty("단일 Ryzen CPU만 지원합니다.", State::Unavailable));
            if let Some(r) = &mut ram {
                r.stop(shared, "단일 Ryzen CPU만 지원합니다.");
            }
            return;
        }
        let mut cpu = Amd17::open(&name);
        let background = || shared.background.load(Ordering::Relaxed);
        if let Some(r) = &mut ram {
            r.start();
            r.poll(shared, background());
        }
        // package power is a difference: wait a full period first and start over after a long gap (sleep, a stall)
        let mut previous = Instant::now();
        while shared.wait(cpu_interval(background())) {
            let now = Instant::now();
            cpu.update();
            if now.saturating_duration_since(previous) > cpu_interval(background()) * 3 {
                shared.set_cpu(CpuSample::empty("측정 재개 중", State::Stale));
            } else {
                shared.set_cpu(CpuSample::read(now, cpu.tctl, cpu.watts));
            }
            previous = now;
            if let Some(r) = &mut ram {
                r.poll(shared, background());
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cpu_readings_follow_iron() {
        let now = Instant::now();
        let s = CpuSample::read(now, Some(0.0), Some(0.0));
        assert_eq!((s.state, s.text.as_str()), (State::Unavailable, "Tctl/Tdie와 패키지 전력을 읽을 수 없습니다. PawnIO 상태를 확인하세요."));
        let s = CpuSample::read(now, Some(52.5), None);
        assert_eq!((s.state, s.text.as_str(), s.tctl), (State::Partial, "Tctl/Tdie · 전력 N/A", Some(52.5)));
        let s = CpuSample::read(now, Some(125.0), Some(88.0));
        assert_eq!((s.state, s.text.as_str()), (State::Live, "Tctl/Tdie · CPU Package"));
        assert_eq!(CpuSample::read(now, Some(125.5), Some(501.0)).state, State::Unavailable);
        // older than three periods: hidden; an empty sample never turns stale
        let later = now + Duration::from_millis(3100);
        assert_eq!(s.current(later, cpu_interval(false)).text, "CPU 응답 지연");
        assert_eq!(s.current(later, cpu_interval(true)).state, State::Live);
        assert_eq!(CpuSample::empty("첫 측정 대기", State::Connecting).current(later, cpu_interval(false)).state, State::Connecting);
    }

    #[test]
    fn dimm_sweeps_follow_iron() {
        let now = Instant::now();
        let d = DimmSample::new(Some(now), &[Some(41.25), None, Some(125.0), Some(43.5)], None, None);
        assert_eq!(d.values, vec![Some(41.25), None, None, Some(43.5)]);
        assert_eq!((d.state, d.reason.as_str()), (State::Partial, "DIMM 온도 2/4"));
        let all = DimmSample::new(Some(now), &[Some(40.0); 2], None, None);
        assert_eq!(all.state, State::Live);
        assert_eq!(DimmSample::new(Some(now), &[None, Some(-1.0)], None, None).state, State::Unavailable);
        assert_eq!(d.fresh(now + Duration::from_secs(16), false).reason, "램 온도 응답 지연");
        assert_eq!(d.fresh(now + Duration::from_secs(16), true).state, State::Partial);
        let gone = DimmSample::missing(4, State::Unavailable, "단일 Ryzen CPU만 지원합니다.");
        assert_eq!(gone.fresh(now + Duration::from_secs(600), false).reason, "단일 Ryzen CPU만 지원합니다.");
    }

    #[test]
    fn registers_convert_like_lhm() {
        // CUR_TEMP 0x1A0 = 416 → 52.0 °C; with the offset flag 49 °C less
        assert_eq!(tctl_celsius(0x1A0 << 21), 52.0);
        assert_eq!(tctl_celsius((0x1A0 << 21) | 0x80000), 3.0);
        // ESU 16: 1/65536 J per step; 6,553,600 steps in 1 s = 100 W; the counter wraps
        assert_eq!(package_watts(16 << 8, 0, 6_553_600, 1.0), Some(100.0));
        assert_eq!(package_watts(16 << 8, 0xFFFF_FFFF - 100, 99, 1.0).map(|w| (w * 65536.0).round()), Some(199.0));
        assert_eq!(package_watts(16 << 8, 0, 10, 0.0), None);
        // SPD5118 word: 0x2A4 × 0.0625 = 42.25 °C; the sign bit makes it negative
        assert_eq!(spd_celsius(0x2A4), 42.25);
        assert_eq!(spd_celsius(0x1000 | 0xFF0), 255.0 - 256.0);
        assert_eq!(write_recovery_ms(0b0101_0010), 5.0);
        assert_eq!(write_recovery_ms(0b1011_0001), 0.05);
        assert!(has_tctl_offset("AMD Ryzen 7 1700X Eight-Core Processor") && !has_tctl_offset("AMD Ryzen 9 9950X3D 16-Core Processor"));
        assert!(retryable(-2_147_024_775) && retryable(-16) && !retryable(-2_147_024_809));
        assert_eq!((two(41.125), two(41.0625)), ("41.13".to_string(), "41.06".to_string()));
    }
}

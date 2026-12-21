//! The per-process GPU memory and engine rules of IRON's WDDM reader (PcControlCenter.GpuMemory CounterInstances and
//! Iron.Stage2 Composer), with no Windows calls so all of it is tested on any platform.
//!
//! - Counter instances are parsed strictly ("pid_<N>_luid_0x<H>_0x<L>_phys_<n>"); anything else is counted, not guessed.
//! - A process's memory is kept per adapter (LUID). The row shows the adapter where it holds the most dedicated memory;
//!   its other adapters are listed beside it, never added to the row.
//! - A value that was not read stays None (shown as "—"), never 0 (IRON-04).

use std::collections::HashMap;

/// An adapter LUID as one number: high part in the upper 32 bits (GpuLuid.From).
pub type Luid = i64;

pub fn luid(high: u32, low: u32) -> Luid {
    ((u64::from(high) << 32) | u64::from(low)) as i64
}

/// "0x00000000_0x0000C2A1", the form the counters use (GpuLuid.Format).
pub fn format_luid(l: Luid) -> String {
    format!("0x{:08X}_0x{:08X}", (l as u64 >> 32) as u32, l as u64 as u32)
}

struct Cursor<'a>(&'a str);

impl<'a> Cursor<'a> {
    fn literal(&mut self, lit: &str) -> Option<()> {
        self.0 = self.0.strip_prefix(lit)?;
        Some(())
    }

    /// min..=max characters of the class, and not followed by another one of it.
    fn run(&mut self, min: usize, max: usize, class: fn(&u8) -> bool) -> Option<&'a str> {
        let n = self.0.bytes().take(max).take_while(class).count();
        if n < min || self.0.as_bytes().get(n).is_some_and(class) {
            return None;
        }
        let (head, rest) = self.0.split_at(n);
        self.0 = rest;
        Some(head)
    }

    fn digits(&mut self, min: usize, max: usize) -> Option<&'a str> {
        self.run(min, max, u8::is_ascii_digit)
    }

    fn luid(&mut self) -> Option<Luid> {
        let high = u32::from_str_radix(self.run(1, 8, u8::is_ascii_hexdigit)?, 16).ok()?;
        self.literal("_0x")?;
        let low = u32::from_str_radix(self.run(1, 8, u8::is_ascii_hexdigit)?, 16).ok()?;
        Some(luid(high, low))
    }

    fn pid(&mut self) -> Option<u32> {
        self.literal("pid_")?;
        let pid: u32 = self.digits(1, 10)?.parse().ok()?;
        (pid <= i32::MAX as u32).then_some(pid)
    }
}

/// "pid_1234_luid_0x00000000_0x0000C2A1_phys_0" → (1234, LUID).
pub fn parse_process(instance: &str) -> Option<(u32, Luid)> {
    let mut c = Cursor(instance);
    let pid = c.pid()?;
    c.literal("_luid_0x")?;
    let l = c.luid()?;
    c.literal("_phys_")?;
    c.digits(1, 3)?;
    c.0.is_empty().then_some((pid, l))
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum EngineGroup {
    ThreeD,
    Compute,
    Copy,
    Video,
    Other,
}

pub fn group_of(engine_type: &str) -> EngineGroup {
    let t = engine_type.trim().to_ascii_lowercase();
    if t.starts_with("3d") || t.starts_with("graphics") {
        EngineGroup::ThreeD
    } else if t.starts_with("compute") || t.starts_with("cuda") {
        EngineGroup::Compute
    } else if t.starts_with("copy") {
        EngineGroup::Copy
    } else if t.starts_with("video") {
        EngineGroup::Video
    } else {
        EngineGroup::Other
    }
}

/// "pid_1234_luid_0x0_0x1_phys_0_eng_3_engtype_Compute_0" → (pid, LUID, phys, engine, group).
pub fn parse_engine(instance: &str) -> Option<(u32, Luid, u32, u32, EngineGroup)> {
    let mut c = Cursor(instance);
    let pid = c.pid()?;
    c.literal("_luid_0x")?;
    let l = c.luid()?;
    c.literal("_phys_")?;
    let phys = c.digits(1, 3)?.parse().ok()?;
    c.literal("_eng_")?;
    let eng = c.digits(1, 4)?.parse().ok()?;
    c.literal("_engtype_")?;
    (!c.0.contains('\n')).then(|| (pid, l, phys, eng, group_of(c.0)))
}

/// The busiest engine of each group, in percent (capped at 100, one decimal).
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct EngineUsage {
    pub three_d: f64,
    pub compute: f64,
    pub copy: f64,
    pub video: f64,
    pub other: f64,
}

impl EngineUsage {
    fn max_in(&mut self, g: EngineGroup, v: f64) {
        let slot = match g {
            EngineGroup::ThreeD => &mut self.three_d,
            EngineGroup::Compute => &mut self.compute,
            EngineGroup::Copy => &mut self.copy,
            EngineGroup::Video => &mut self.video,
            EngineGroup::Other => &mut self.other,
        };
        if v > *slot {
            *slot = v;
        }
    }

    fn capped(self) -> Self {
        let cap = |v: f64| ((v * 10.0).round() / 10.0).min(100.0);
        EngineUsage { three_d: cap(self.three_d), compute: cap(self.compute), copy: cap(self.copy), video: cap(self.video), other: cap(self.other) }
    }
}

/// One process on one adapter. A None byte count: that counter was not read.
#[derive(Clone, Debug, PartialEq)]
pub struct ProcessMemory {
    pub pid: u32,
    pub luid: Luid,
    pub dedicated: Option<u64>,
    pub shared: Option<u64>,
    pub committed: Option<u64>,
}

/// (instance name, value) of every instance of one counter; None when the counter was not read at all.
pub type Items<'a> = Option<&'a [(String, i64)]>;

fn sum_by_process(items: Items, unrecognized: &mut usize) -> Option<HashMap<(u32, Luid), u64>> {
    let items = items?;
    let mut map = HashMap::with_capacity(items.len());
    for (instance, value) in items {
        match parse_process(instance) {
            Some(key) => *map.entry(key).or_default() += (*value).max(0) as u64,
            None => *unrecognized += 1,
        }
    }
    Some(map)
}

/// Merges the three process counters into one entry per (PID, adapter), ordered by LUID then PID. Returns the entries and
/// how many instance names were not recognized.
pub fn merge_memory(dedicated: Items, shared: Items, committed: Items) -> (Vec<ProcessMemory>, usize) {
    let mut unrecognized = 0;
    let d = sum_by_process(dedicated, &mut unrecognized);
    let s = sum_by_process(shared, &mut unrecognized);
    let c = sum_by_process(committed, &mut unrecognized);
    let mut keys: Vec<(u32, Luid)> = [&d, &s, &c].iter().filter_map(|m| m.as_ref()).flat_map(|m| m.keys().copied()).collect();
    keys.sort_by_key(|&(pid, l)| (l, pid));
    keys.dedup();
    let get = |m: &Option<HashMap<(u32, Luid), u64>>, k| m.as_ref().map(|m| m.get(&k).copied().unwrap_or(0));
    let rows = keys
        .into_iter()
        .map(|k| ProcessMemory { pid: k.0, luid: k.1, dedicated: get(&d, k), shared: get(&s, k), committed: get(&c, k) })
        .collect();
    (rows, unrecognized)
}

/// Engine use of each process on each adapter.
pub type ProcessEngines = HashMap<(u32, Luid), EngineUsage>;

/// Engine use per (PID, adapter): the busiest engine of each group. Per adapter: each engine summed over its processes,
/// then the busiest engine of each group. Returns both and the count of unrecognized instance names.
pub fn merge_engines(items: &[(String, f64)]) -> (ProcessEngines, HashMap<Luid, EngineUsage>, usize) {
    let mut unrecognized = 0;
    let mut per_process: ProcessEngines = HashMap::new();
    let mut per_engine: HashMap<(Luid, u32, u32, EngineGroup), f64> = HashMap::new();
    for (instance, value) in items {
        let Some((pid, l, phys, eng, group)) = parse_engine(instance) else {
            unrecognized += 1;
            continue;
        };
        let v = if value.is_finite() { value.max(0.0) } else { 0.0 };
        per_process.entry((pid, l)).or_default().max_in(group, v);
        *per_engine.entry((l, phys, eng, group)).or_default() += v;
    }
    let mut per_adapter: HashMap<Luid, EngineUsage> = HashMap::new();
    for ((l, _, _, group), v) in per_engine {
        per_adapter.entry(l).or_default().max_in(group, v);
    }
    for v in per_process.values_mut().chain(per_adapter.values_mut()) {
        *v = v.capped();
    }
    (per_process, per_adapter, unrecognized)
}

const MIB: u64 = 1 << 20;

/// A process is listed when it holds at least 1 MiB dedicated, or 16 MiB shared or committed (GpuMemoryRules.IsListed).
pub fn is_listed(p: &ProcessMemory) -> bool {
    p.dedicated.unwrap_or(0) >= MIB || p.shared.unwrap_or(0) >= 16 * MIB || p.committed.unwrap_or(0) >= 16 * MIB
}

/// The busiest engine group: (None, "") when the engine counters were not read for this sample; (0, "") when read and
/// the process was idle on that adapter.
pub fn top_engine(e: Option<&EngineUsage>, read: bool) -> (Option<f64>, &'static str) {
    if !read {
        return (None, "");
    }
    let Some(e) = e else { return (Some(0.0), "") };
    let mut best = (e.three_d, "3D");
    for (v, name) in [(e.compute, "Compute"), (e.copy, "Copy"), (e.video, "Video"), (e.other, "기타")] {
        if v > best.0 {
            best = (v, name);
        }
    }
    (Some((best.0 * 10.0).round() / 10.0), if best.0 > 0.0 { best.1 } else { "" })
}

/// "NVIDIA GeForce RTX 4090" → "RTX 4090" (Composer.ShortGpuName); None for an empty name.
pub fn short_gpu_name(name: &str) -> Option<String> {
    let n = name.trim();
    if n.is_empty() {
        return None;
    }
    for prefix in ["NVIDIA GeForce ", "NVIDIA ", "AMD Radeon ", "AMD ", "Intel(R) "] {
        if n.len() >= prefix.len() && n[..prefix.len()].eq_ignore_ascii_case(prefix) {
            return Some(n[prefix.len()..].to_string());
        }
    }
    Some(n.to_string())
}

/// An adapter as DXGI describes it.
#[derive(Clone, Debug, PartialEq)]
pub struct AdapterInfo {
    pub luid: Luid,
    pub name: String,
    pub vendor_id: u32,
    pub dedicated: u64,
    pub software: bool,
}

/// One process's use of one adapter, as shown.
#[derive(Clone, Debug, PartialEq)]
pub struct AdapterShare {
    /// Short adapter name, or its LUID when DXGI did not name it.
    pub adapter: String,
    pub luid: Luid,
    pub dedicated: Option<u64>,
    pub shared: Option<u64>,
    pub util: Option<f64>,
    pub engine: &'static str,
    pub software: bool,
}

/// One row of the process table: the representative adapter's values, the others beside them.
#[derive(Clone, Debug, PartialEq)]
pub struct ProcessRow {
    pub pid: u32,
    pub name: String,
    pub shown: AdapterShare,
    pub others: Vec<AdapterShare>,
    /// What the process is (process identity); None until it is looked up.
    pub identity: Option<std::sync::Arc<crate::identity::Identity>>,
}

impl ProcessRow {
    /// Every adapter the process uses, the shown one first.
    pub fn usages(&self) -> impl Iterator<Item = &AdapterShare> {
        std::iter::once(&self.shown).chain(self.others.iter())
    }

    /// The same process with the values of its use of `luid` (the others move beside it); None when it does not use it.
    pub fn on(&self, luid: Luid) -> Option<ProcessRow> {
        if self.shown.luid == luid {
            return Some(self.clone());
        }
        let u = self.others.iter().find(|o| o.luid == luid)?;
        Some(ProcessRow {
            pid: self.pid,
            name: self.name.clone(),
            shown: u.clone(),
            others: self.usages().filter(|o| o.luid != luid).cloned().collect(),
            identity: self.identity.clone(),
        })
    }
}

fn share(p: &ProcessMemory, adapters: &HashMap<Luid, AdapterInfo>, engines: Option<&ProcessEngines>) -> AdapterShare {
    let info = adapters.get(&p.luid);
    let (util, engine) = top_engine(engines.and_then(|e| e.get(&(p.pid, p.luid))), engines.is_some());
    AdapterShare {
        adapter: info.and_then(|i| short_gpu_name(&i.name)).unwrap_or_else(|| format_luid(p.luid)),
        luid: p.luid,
        dedicated: p.dedicated,
        shared: p.shared,
        util,
        engine,
        software: info.is_some_and(|i| i.software),
    }
}

/// One row per listed process (Composer.Processes): the adapter with the most dedicated memory (then shared; the first
/// on a tie) is shown, the other adapters with any memory follow it, largest dedicated first. `engines` is None when the
/// engine counters gave no reading for this sample. Rows come in first-seen order; the table sorts them.
pub fn compose(
    memory: &[ProcessMemory],
    adapters: &HashMap<Luid, AdapterInfo>,
    engines: Option<&ProcessEngines>,
    mut name_of: impl FnMut(u32) -> String,
) -> Vec<ProcessRow> {
    let mut order: Vec<u32> = Vec::new();
    let mut groups: HashMap<u32, Vec<&ProcessMemory>> = HashMap::new();
    for p in memory.iter().filter(|p| is_listed(p)) {
        groups.entry(p.pid).or_insert_with(|| {
            order.push(p.pid);
            Vec::new()
        });
        groups.get_mut(&p.pid).expect("inserted above").push(p);
    }
    order
        .into_iter()
        .map(|pid| {
            let group = &groups[&pid];
            let mut primary = group[0];
            for c in &group[1..] {
                let (cd, pd) = (c.dedicated.unwrap_or(0), primary.dedicated.unwrap_or(0));
                if cd > pd || (cd == pd && c.shared.unwrap_or(0) > primary.shared.unwrap_or(0)) {
                    primary = c;
                }
            }
            let mut others: Vec<&ProcessMemory> = group
                .iter()
                .copied()
                .filter(|x| !std::ptr::eq(*x, primary) && (x.dedicated.unwrap_or(0) > 0 || x.shared.unwrap_or(0) > 0))
                .collect();
            others.sort_by_key(|x| std::cmp::Reverse(x.dedicated.unwrap_or(0)));
            ProcessRow {
                pid,
                name: name_of(pid),
                shown: share(primary, adapters, engines),
                others: others.into_iter().map(|x| share(x, adapters, engines)).collect(),
                identity: None,
            }
        })
        .collect()
}

/// The table's default order: most dedicated memory first (not read = last), then shared, then PID.
pub fn sort_rows(rows: &mut [ProcessRow]) {
    rows.sort_by(|a, b| {
        let key = |r: &ProcessRow| (r.shown.dedicated.is_none(), std::cmp::Reverse(r.shown.dedicated.unwrap_or(0)), std::cmp::Reverse(r.shown.shared.unwrap_or(0)));
        key(a).cmp(&key(b)).then(a.pid.cmp(&b.pid))
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn s(v: &str) -> String {
        v.to_string()
    }

    #[test]
    fn instance_names_are_parsed_strictly() {
        assert_eq!(parse_process("pid_1234_luid_0x00000000_0x0000C2A1_phys_0"), Some((1234, 0xC2A1)));
        assert_eq!(parse_process("pid_7_luid_0x00000001_0x00000002_phys_10"), Some((7, (1 << 32) | 2)));
        for bad in [
            "_Total",
            "pid_x_luid_0x0_0x1_phys_0",
            "pid_1_luid_0x0_0x1_phys_0_extra",
            "pid_1_luid_0x123456789_0x1_phys_0", // nine hex digits
            "pid_99999999999_luid_0x0_0x1_phys_0",
            "pid_1_luid_0x0_0x1_phys_",
        ] {
            assert_eq!(parse_process(bad), None, "{bad}");
        }
        assert_eq!(
            parse_engine("pid_42_luid_0x00000000_0x0000C2A1_phys_0_eng_3_engtype_Compute_0"),
            Some((42, 0xC2A1, 0, 3, EngineGroup::Compute))
        );
        assert_eq!(parse_engine("pid_42_luid_0x0_0x1_phys_0_eng_0_engtype_3D").map(|e| e.4), Some(EngineGroup::ThreeD));
        assert_eq!(parse_engine("pid_42_luid_0x0_0x1_phys_0_eng_0_engtype_VideoDecode").map(|e| e.4), Some(EngineGroup::Video));
        assert_eq!(parse_engine("pid_42_luid_0x0_0x1_phys_0_engtype_3D"), None);
        assert_eq!(format_luid(luid(1, 0xC2A1)), "0x00000001_0x0000C2A1");
    }

    #[test]
    fn memory_is_kept_per_adapter_and_unread_counters_stay_none() {
        let ded = vec![
            (s("pid_10_luid_0x0_0xA_phys_0"), 100),
            (s("pid_10_luid_0x0_0xA_phys_1"), 50), // two physical parts of one adapter: summed
            (s("pid_10_luid_0x0_0xB_phys_0"), 7),
            (s("pid_20_luid_0x0_0xA_phys_0"), -5), // a counter error reads as 0
            (s("garbage"), 1),
        ];
        let (rows, bad) = merge_memory(Some(&ded), None, None);
        assert_eq!(bad, 1);
        let got: Vec<_> = rows.iter().map(|r| (r.pid, r.luid, r.dedicated, r.shared)).collect();
        assert_eq!(got, vec![(10, 0xA, Some(150), None), (20, 0xA, Some(0), None), (10, 0xB, Some(7), None)]);
    }

    #[test]
    fn engines_take_the_busiest_engine_per_group() {
        let items = vec![
            (s("pid_1_luid_0x0_0xA_phys_0_eng_0_engtype_3D"), 20.0),
            (s("pid_1_luid_0x0_0xA_phys_0_eng_1_engtype_3D"), 35.04),
            (s("pid_1_luid_0x0_0xA_phys_0_eng_2_engtype_Compute_0"), 80.0),
            (s("pid_2_luid_0x0_0xA_phys_0_eng_2_engtype_Compute_0"), 40.0),
            (s("pid_2_luid_0x0_0xA_phys_0_eng_9_engtype_Copy"), f64::NAN),
            (s("nope"), 1.0),
        ];
        let (procs, adapters, bad) = merge_engines(&items);
        assert_eq!(bad, 1);
        assert_eq!(procs[&(1, 0xA)].three_d, 35.0);
        assert_eq!(procs[&(1, 0xA)].compute, 80.0);
        // the adapter's compute engine 2 is shared by both processes: 80 + 40, capped at 100
        assert_eq!(adapters[&0xA].compute, 100.0);
        assert_eq!(top_engine(procs.get(&(1, 0xA)), true), (Some(80.0), "Compute"));
        assert_eq!(top_engine(None, true), (Some(0.0), ""));
        assert_eq!(top_engine(procs.get(&(1, 0xA)), false), (None, ""));
    }

    #[test]
    fn small_processes_are_not_listed() {
        let p = |d, sh, c| ProcessMemory { pid: 1, luid: 1, dedicated: d, shared: sh, committed: c };
        assert!(is_listed(&p(Some(MIB), None, None)));
        assert!(!is_listed(&p(Some(MIB - 1), Some(16 * MIB - 1), Some(16 * MIB - 1))));
        assert!(is_listed(&p(None, None, Some(16 * MIB))));
    }

    #[test]
    fn a_process_on_two_gpus_shows_the_one_with_most_dedicated() {
        let gib = 1u64 << 30;
        let mem = vec![
            ProcessMemory { pid: 5, luid: 0xA, dedicated: Some(gib), shared: Some(0), committed: None },
            ProcessMemory { pid: 6, luid: 0xA, dedicated: Some(2 * MIB), shared: Some(0), committed: None },
            ProcessMemory { pid: 5, luid: 0xB, dedicated: Some(3 * gib), shared: Some(0), committed: None },
            ProcessMemory { pid: 5, luid: 0xC, dedicated: Some(0), shared: Some(0), committed: Some(32 * MIB) },
        ];
        let adapters = HashMap::from([
            (0xA, AdapterInfo { luid: 0xA, name: "NVIDIA GeForce RTX 4090".into(), vendor_id: 0x10DE, dedicated: 24 * gib, software: false }),
            (0xC, AdapterInfo { luid: 0xC, name: "Microsoft Basic Render Driver".into(), vendor_id: 0x1414, dedicated: 0, software: true }),
        ]);
        let mut rows = compose(&mem, &adapters, None, |pid| format!("p{pid}.exe"));
        sort_rows(&mut rows);
        assert_eq!(rows.len(), 2);
        let r = &rows[0];
        assert_eq!((r.pid, r.name.as_str()), (5, "p5.exe"));
        // LUID 0xB has no DXGI name: shown by its LUID
        assert_eq!((r.shown.adapter.as_str(), r.shown.dedicated), ("0x00000000_0x0000000B", Some(3 * gib)));
        assert_eq!((r.shown.util, r.shown.engine), (None, ""));
        // the software adapter with only committed memory is listed by the process but carries no memory: not an "other"
        assert_eq!(r.others.iter().map(|o| o.adapter.as_str()).collect::<Vec<_>>(), vec!["RTX 4090"]);
        assert_eq!(rows[1].pid, 6);
    }

    #[test]
    fn gpu_names_lose_the_vendor_prefix() {
        assert_eq!(short_gpu_name("NVIDIA GeForce RTX 5080").as_deref(), Some("RTX 5080"));
        assert_eq!(short_gpu_name("nvidia RTX A6000").as_deref(), Some("RTX A6000"));
        assert_eq!(short_gpu_name("Intel(R) UHD Graphics 770").as_deref(), Some("UHD Graphics 770"));
        assert_eq!(short_gpu_name("  "), None);
    }
}

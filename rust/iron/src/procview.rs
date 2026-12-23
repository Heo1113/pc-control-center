//! The processes table as IRON shows it (ProcessListViewModel): GPU filter slots, the software adapter rule, search,
//! and sorting. No Windows calls, so it is tested on any platform.

use crate::wddm::{Luid, ProcessRow};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Field {
    Name,
    Pid,
    Gpu,
    Dedicated,
    Shared,
    Engine,
    /// The highest engine load over the row's devices ("최대 %").
    Load,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Sort {
    pub field: Field,
    /// The column sorted on (an NVML index, a W or SW column); -1 is the row's shown device.
    pub gpu: i32,
    pub ascending: bool,
}

/// Largest dedicated memory first (IRON's default order).
pub const DEFAULT_SORT: Sort = Sort { field: Field::Dedicated, gpu: -1, ascending: false };

impl Sort {
    /// A click on a column header: the same column flips the direction, another column starts in its natural order
    /// (names and PIDs ascending, amounts descending).
    pub fn clicked(self, field: Field, gpu: i32) -> Sort {
        if self.field == field && self.gpu == gpu {
            Sort { field, gpu, ascending: !self.ascending }
        } else {
            Sort { field, gpu, ascending: matches!(field, Field::Name | Field::Pid | Field::Gpu | Field::Engine) }
        }
    }
}

/// A GPU the filter can pick: one per hardware adapter in use (software adapters are not filter targets).
#[derive(Clone, Debug, PartialEq)]
pub struct Slot {
    pub luid: Luid,
    pub name: String,
}

/// The filter slots, in a stable order (by name, then LUID). Shown only when two or more GPUs are in use.
pub fn slots(rows: &[ProcessRow]) -> Vec<Slot> {
    let mut out: Vec<Slot> = Vec::new();
    for u in rows.iter().flat_map(|r| r.usages()) {
        if !u.software && !out.iter().any(|s| s.luid == u.luid) {
            out.push(Slot { luid: u.luid, name: u.adapter.clone() });
        }
    }
    out.sort_by(|a, b| a.name.cmp(&b.name).then(a.luid.cmp(&b.luid)));
    if out.len() < 2 {
        out.clear();
    }
    out
}

/// The next filter after `current` for `[` (step -1) and `]` (step +1); None is "전체" and sits before the first slot.
pub fn cycle(slots: &[Slot], current: Option<Luid>, step: i32) -> Option<Luid> {
    if slots.is_empty() {
        return None;
    }
    let n = slots.len() as i32 + 1; // "전체" + slots
    let pos = current.and_then(|l| slots.iter().position(|s| s.luid == l)).map_or(0, |p| p as i32 + 1);
    let next = (pos + step).rem_euclid(n);
    (next > 0).then(|| slots[next as usize - 1].luid)
}

pub struct TableView {
    pub rows: Vec<ProcessRow>,
    /// Rows on a software adapter left out because the setting hides them.
    pub hidden_software: usize,
}

impl TableView {
    pub fn count_text(&self) -> String {
        let mut s = format!("{}개 프로세스", self.rows.len());
        if self.hidden_software > 0 {
            s += &format!(" · 소프트웨어 어댑터 {}개 숨김", self.hidden_software);
        }
        s
    }
}

/// The name shown in the name cell: the identified program, or the executable name until it is known.
pub fn display_name(row: &ProcessRow) -> String {
    row.identity.as_ref().map_or_else(|| row.name.clone(), |i| i.cell_name())
}

/// Whether a row matches the search text, as in IRON: executable name (case ignored), PID digits, or the identified name and
/// the small text after it. The command line is not searched.
pub fn matches(row: &ProcessRow, search: &str) -> bool {
    let s = search.trim();
    if s.is_empty() {
        return true;
    }
    let lower = s.to_lowercase();
    row.name.to_lowercase().contains(&lower) || row.pid.to_string().contains(s) || row.identity.as_ref().is_some_and(|i| i.matches(s))
}

/// The table: rows on the filtered GPU (shown with that GPU's values), software-adapter rows hidden unless asked for,
/// searched, then sorted.
pub fn table(rows: &[ProcessRow], filter: Option<Luid>, search: &str, show_software: bool, sort: Sort) -> TableView {
    let mut hidden_software = 0;
    let mut out: Vec<ProcessRow> = Vec::with_capacity(rows.len());
    for r in rows {
        let r = match filter {
            Some(l) => match r.on(l) {
                Some(r) => r,
                None => continue,
            },
            None => r.clone(),
        };
        if r.shown.software && !show_software {
            hidden_software += 1;
            continue;
        }
        if matches(&r, search) {
            out.push(r);
        }
    }
    sort_rows(&mut out, sort);
    TableView { rows: out, hidden_software }
}

pub fn sort_rows(rows: &mut [ProcessRow], sort: Sort) {
    use std::cmp::Ordering;
    // a value that was not read sorts last in either direction
    fn opt<T: PartialOrd>(a: Option<T>, b: Option<T>, asc: bool) -> Ordering {
        match (a, b) {
            (Some(x), Some(y)) => {
                let o = x.partial_cmp(&y).unwrap_or(Ordering::Equal);
                if asc { o } else { o.reverse() }
            }
            (Some(_), None) => Ordering::Less,
            (None, Some(_)) => Ordering::Greater,
            (None, None) => Ordering::Equal,
        }
    }
    let dir = |o: Ordering| if sort.ascending { o } else { o.reverse() };
    rows.sort_by(|a, b| {
        let primary = match sort.field {
            Field::Name => dir(display_name(a).to_lowercase().cmp(&display_name(b).to_lowercase())),
            Field::Pid => dir(a.pid.cmp(&b.pid)),
            Field::Gpu => dir(a.shown.adapter.cmp(&b.shown.adapter)),
            Field::Dedicated => opt(a.shown.dedicated, b.shown.dedicated, sort.ascending),
            Field::Shared => opt(a.shown.shared, b.shown.shared, sort.ascending),
            Field::Engine => dir(a.shown.engine.cmp(b.shown.engine)),
            Field::Load => opt(a.shown.util, b.shown.util, sort.ascending),
        };
        primary
            .then_with(|| opt(a.shown.dedicated, b.shown.dedicated, false))
            .then_with(|| a.pid.cmp(&b.pid))
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wddm::AdapterShare;

    fn share(adapter: &str, luid: Luid, dedicated: Option<u64>, software: bool) -> AdapterShare {
        AdapterShare { adapter: adapter.into(), luid, dedicated, shared: Some(0), util: None, engine: "", software }
    }

    fn row(pid: u32, name: &str, shown: AdapterShare, others: Vec<AdapterShare>) -> ProcessRow {
        ProcessRow { pid, name: name.into(), shown, others, identity: None }
    }

    fn sample() -> Vec<ProcessRow> {
        vec![
            row(10, "ollama.exe", share("RTX 4090", 1, Some(900), false), vec![share("RTX 3060", 2, Some(100), false)]),
            row(20, "python.exe", share("RTX 3060", 2, Some(500), false), vec![]),
            row(30, "dwm.exe", share("Microsoft Basic Render Driver", 3, Some(0), true), vec![]),
            row(40, "Code.exe", share("RTX 4090", 1, None, false), vec![]),
        ]
    }

    #[test]
    fn slots_list_hardware_gpus_only_when_two_or_more() {
        let s = slots(&sample());
        assert_eq!(s.iter().map(|s| s.name.as_str()).collect::<Vec<_>>(), vec!["RTX 3060", "RTX 4090"]);
        assert!(slots(&sample()[1..2]).is_empty());
        assert_eq!(cycle(&s, None, 1), Some(2));
        assert_eq!(cycle(&s, Some(2), 1), Some(1));
        assert_eq!(cycle(&s, Some(1), 1), None);
        assert_eq!(cycle(&s, None, -1), Some(1));
    }

    #[test]
    fn a_gpu_filter_shows_each_process_with_that_gpus_values() {
        let v = table(&sample(), Some(2), "", false, DEFAULT_SORT);
        let got: Vec<_> = v.rows.iter().map(|r| (r.pid, r.shown.dedicated)).collect();
        assert_eq!(got, vec![(20, Some(500)), (10, Some(100))]);
        assert_eq!(v.rows[1].others[0].adapter, "RTX 4090");
    }

    #[test]
    fn software_rows_are_hidden_and_counted_unless_asked_for() {
        let v = table(&sample(), None, "", false, DEFAULT_SORT);
        assert_eq!(v.hidden_software, 1);
        assert_eq!(v.count_text(), "3개 프로세스 · 소프트웨어 어댑터 1개 숨김");
        assert_eq!(table(&sample(), None, "", true, DEFAULT_SORT).rows.len(), 4);
    }

    #[test]
    fn search_matches_name_pid_and_identified_name() {
        let mut rows = sample();
        rows[1].identity = Some(std::sync::Arc::new(crate::identity::compose_mock(20, "python.exe", Some("python -m vllm.entrypoints --token abc"))));
        assert_eq!(table(&rows, None, "OLLAMA", false, DEFAULT_SORT).rows.len(), 1);
        assert_eq!(table(&rows, None, "4", false, DEFAULT_SORT).rows[0].pid, 40);
        assert_eq!(table(&rows, None, " 모듈 vllm ", false, DEFAULT_SORT).rows[0].pid, 20); // the identified name
        assert!(table(&rows, None, "abc", false, DEFAULT_SORT).rows.is_empty()); // the command line is not searched
        assert!(table(&rows, None, "nothing", false, DEFAULT_SORT).rows.is_empty());
    }

    #[test]
    fn unread_values_sort_last_both_ways_and_headers_toggle() {
        let by = |s: Sort| table(&sample(), None, "", false, s).rows.iter().map(|r| r.pid).collect::<Vec<_>>();
        assert_eq!(by(DEFAULT_SORT), vec![10, 20, 40]);
        assert_eq!(by(Sort { field: Field::Dedicated, gpu: -1, ascending: true }), vec![20, 10, 40]);
        let s = DEFAULT_SORT.clicked(Field::Name, -1);
        assert_eq!(s, Sort { field: Field::Name, gpu: -1, ascending: true });
        assert_eq!(by(s), vec![40, 10, 20]);
        assert_eq!(s.clicked(Field::Name, -1), Sort { field: Field::Name, gpu: -1, ascending: false });
        assert_eq!(DEFAULT_SORT.clicked(Field::Shared, -1), Sort { field: Field::Shared, gpu: -1, ascending: false });
        assert_eq!(DEFAULT_SORT.clicked(Field::Dedicated, 1), Sort { field: Field::Dedicated, gpu: 1, ascending: false }, "another GPU's column starts descending");
    }
}

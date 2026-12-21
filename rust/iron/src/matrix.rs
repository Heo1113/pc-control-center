//! IRON's process matrix (Presentation/ProcessMatrix.cs): which WDDM adapter is which NVML GPU (by name, only when
//! the name is unique on both sides), the columns of the table (one pair per GPU when two to four devices are compared,
//! else one), each row's cells, GPU ids, peak load, and IRON's sort over a column. No Windows calls.

use crate::procview::{display_name, Field, Sort};
use crate::wddm::{AdapterShare, Luid, ProcessRow};
use std::collections::HashMap;

/// WDDM-only devices go in columns 4–7, a software adapter in column 8 (outside the NVML index range).
pub const WDDM_COLUMN: i32 = 4;
pub const SOFTWARE_COLUMN: i32 = 8;

/// The adapter-to-GPU map of one frame.
#[derive(Debug, Default)]
pub struct Map {
    /// NVML GPUs' names (short, as WDDM names adapters), in NVML index order.
    pub gpu_names: Vec<String>,
    indices: HashMap<String, i32>,
    /// The one LUID seen for an adapter name, or None when two LUIDs share it.
    ids: HashMap<String, Option<Luid>>,
    /// Hardware adapters that are not an NVML GPU, in LUID order: W0, W1, ….
    pub unmapped: Vec<Luid>,
    /// GPU memory per NVML index (GB) for the bar fractions.
    vram: Vec<Option<f64>>,
}

impl Map {
    pub fn new(gpu_names: Vec<String>, vram: Vec<Option<f64>>, rows: &[ProcessRow]) -> Map {
        let mut indices: HashMap<String, i32> = HashMap::new();
        for (i, n) in gpu_names.iter().enumerate() {
            let key = n.to_lowercase();
            if n.trim().is_empty() || indices.contains_key(&key) {
                indices.insert(key, -1);
            } else {
                indices.insert(key, i as i32);
            }
        }
        let mut ids: HashMap<String, Option<Luid>> = HashMap::new();
        for u in rows.iter().flat_map(|r| r.usages()).filter(|u| !u.software) {
            let key = u.adapter.to_lowercase();
            match ids.get(&key) {
                Some(Some(l)) if *l != u.luid => {
                    ids.insert(key, None);
                }
                Some(_) => {}
                None => {
                    ids.insert(key, Some(u.luid));
                }
            }
        }
        let mut map = Map { gpu_names, indices, ids, unmapped: Vec::new(), vram };
        let mut unmapped: Vec<Luid> = rows.iter().flat_map(|r| r.usages()).filter(|u| !u.software && map.index_of(u) < 0).map(|u| u.luid).collect();
        unmapped.sort();
        unmapped.dedup();
        map.unmapped = unmapped;
        map
    }

    /// A GPU name bridges WDDM and NVML only when it is unique in both.
    pub fn can_map(&self, name: &str) -> bool {
        let key = name.to_lowercase();
        self.indices.get(&key).copied().unwrap_or(-1) >= 0 && !matches!(self.ids.get(&key), Some(None))
    }

    /// The NVML index of a usage, or -1.
    pub fn index_of(&self, u: &AdapterShare) -> i32 {
        let key = u.adapter.to_lowercase();
        if u.software || !self.can_map(&u.adapter) || self.ids.get(&key).copied().flatten() != Some(u.luid) {
            return -1;
        }
        self.indices[&key]
    }

    /// "00", "W0", "SW".
    pub fn label(&self, u: &AdapterShare) -> String {
        if u.software {
            return "SW".into();
        }
        match self.index_of(u) {
            i if i >= 0 => format!("{i:02}"),
            _ => format!("W{}", self.unmapped.iter().position(|l| *l == u.luid).unwrap_or(0)),
        }
    }

    fn short_id(&self, u: &AdapterShare) -> String {
        match self.index_of(u) {
            i if i >= 0 => i.to_string(),
            _ => self.label(u),
        }
    }

    fn in_column(&self, u: &AdapterShare, column: i32) -> bool {
        if column == SOFTWARE_COLUMN {
            u.software
        } else if column >= WDDM_COLUMN {
            !u.software && self.unmapped.iter().position(|l| *l == u.luid) == Some((column - WDDM_COLUMN) as usize)
        } else {
            self.index_of(u) == column
        }
    }

    fn ratio(&self, index: i32, dedicated: Option<u64>) -> Option<f64> {
        let cap = *self.vram.get(usize::try_from(index).ok()?)?;
        let cap = cap.filter(|c| *c > 0.0 && c.is_finite())?;
        let gb = dedicated? as f64 / (1024.0 * 1024.0 * 1024.0);
        (gb <= cap).then_some(gb / cap)
    }
}

pub fn column_label(index: i32) -> String {
    if index == SOFTWARE_COLUMN {
        "SW".into()
    } else if index >= WDDM_COLUMN {
        format!("W{}", index - WDDM_COLUMN)
    } else {
        format!("GPU {index}")
    }
}

/// The table's columns (PrepareColumns): one per GPU when everything (two to four devices, at most one software
/// adapter, every GPU mappable) is compared without a filter; else the single "shown" column (-1).
pub fn columns(map: &Map, rows: &[ProcessRow], filtered: bool, show_software: bool, show_filters: bool) -> Vec<i32> {
    let mut software: Vec<Luid> = Vec::new();
    if show_software {
        for u in rows.iter().flat_map(|r| r.usages()).filter(|u| u.software) {
            if !software.contains(&u.luid) {
                software.push(u.luid);
            }
            if software.len() == 2 {
                break;
            }
        }
    }
    let n = map.gpu_names.len();
    let total = n + map.unmapped.len() + software.len();
    let compare = !filtered
        && (2..=4).contains(&total)
        && software.len() <= 1
        && (n == 1 || show_filters)
        && map.gpu_names.iter().all(|g| map.can_map(g));
    if !compare {
        return vec![-1];
    }
    let mut out: Vec<i32> = (0..n as i32).collect();
    out.extend((0..map.unmapped.len() as i32).map(|i| WDDM_COLUMN + i));
    if software.len() == 1 {
        out.push(SOFTWARE_COLUMN);
    }
    out
}

/// One cell: the usage in that column (if any) and its share of the GPU's memory.
#[derive(Clone, Debug, PartialEq)]
pub struct Cell {
    pub usage: Option<AdapterShare>,
    pub label: String,
    pub fraction: Option<f64>,
    pub primary: bool,
}

/// A row as the table and the inspector show it.
#[derive(Clone, Debug, PartialEq)]
pub struct Projected {
    pub cells: Vec<Cell>,
    pub details: Vec<Cell>,
    pub device_ids: String,
    pub peak: String,
    pub engine_device: String,
}

pub fn percent(v: Option<f64>) -> String {
    v.filter(|v| (0.0..=100.0).contains(v)).map_or_else(|| "N/A".into(), |v| format!("{}%", v.round() as i64))
}

/// The highest load over the row's devices (one device's load under a filter).
pub fn load_of(row: &ProcessRow, filtered: bool, show_software: bool) -> Option<f64> {
    let ok = |v: Option<f64>| v.filter(|v| (0.0..=100.0).contains(v));
    if filtered {
        return ok(row.shown.util);
    }
    row.usages().filter(|u| show_software || !u.software).filter_map(|u| ok(u.util)).fold(None, |m: Option<f64>, v| Some(m.map_or(v, |m| m.max(v))))
}

pub fn project(map: &Map, row: &ProcessRow, columns: &[i32], filtered: bool, show_software: bool) -> Projected {
    let mut uses: Vec<&AdapterShare> = row.usages().filter(|u| show_software || !u.software).collect();
    if uses.len() > 1 {
        uses.sort_by(|a, b| {
            let ca = match map.index_of(a) {
                i if i >= 0 => i,
                _ => i32::MAX,
            };
            let cb = match map.index_of(b) {
                i if i >= 0 => i,
                _ => i32::MAX,
            };
            ca.cmp(&cb).then(a.luid.cmp(&b.luid))
        });
    }
    let cell = |u: Option<&AdapterShare>, primary: bool| {
        let index = u.map_or(-1, |u| map.index_of(u));
        Cell { usage: u.cloned(), label: u.map_or(String::new(), |u| map.label(u)), fraction: map.ratio(index, u.and_then(|u| u.dedicated)), primary }
    };
    let details: Vec<Cell> = uses.iter().map(|u| cell(Some(u), u.luid == row.shown.luid && u.software == row.shown.software)).collect();
    let cells: Vec<Cell> = columns
        .iter()
        .map(|&c| {
            let u = if c < 0 { Some(&row.shown) } else { uses.iter().copied().find(|u| map.in_column(u, c)) };
            cell(u, false)
        })
        .collect();
    let device_ids = uses.iter().map(|u| map.short_id(u)).collect::<Vec<_>>().join("·");
    Projected { cells, details, device_ids, peak: percent(load_of(row, filtered, show_software)), engine_device: format!("GPU {}", map.label(&row.shown)) }
}

/// IRON's order: by the field (on a column's usage for amounts), unread values last both ways, then by PID.
pub fn sort(rows: &mut [ProcessRow], s: Sort, map: &Map, filtered: bool, show_software: bool) {
    use std::cmp::Ordering;
    let value = |r: &ProcessRow| -> Option<f64> {
        if s.field == Field::Load {
            return load_of(r, filtered, show_software);
        }
        let u = if s.gpu < 0 { Some(&r.shown) } else { r.usages().find(|u| map.in_column(u, s.gpu)) };
        let v = match s.field {
            Field::Shared => u.and_then(|u| u.shared),
            _ => u.and_then(|u| u.dedicated),
        };
        v.map(|b| b as f64)
    };
    let dir = |o: Ordering| if s.ascending { o } else { o.reverse() };
    rows.sort_by(|a, b| {
        let primary = match s.field {
            Field::Name => dir(display_name(a).to_lowercase().cmp(&display_name(b).to_lowercase())),
            Field::Pid => dir(a.pid.cmp(&b.pid)),
            Field::Engine => dir(a.shown.engine.to_lowercase().cmp(&b.shown.engine.to_lowercase())),
            Field::Gpu => dir(map.index_of(&a.shown).cmp(&map.index_of(&b.shown))),
            _ => match (value(a), value(b)) {
                (Some(x), Some(y)) => dir(x.partial_cmp(&y).unwrap_or(Ordering::Equal)),
                (Some(_), None) => Ordering::Less,
                (None, Some(_)) => Ordering::Greater,
                (None, None) => Ordering::Equal,
            },
        };
        primary.then_with(|| a.pid.cmp(&b.pid))
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn share(adapter: &str, luid: Luid, dedicated: Option<u64>, util: Option<f64>) -> AdapterShare {
        AdapterShare { adapter: adapter.into(), luid, dedicated, shared: Some(1), util, engine: "Compute_0", software: adapter.contains("Basic Render") }
    }

    fn row(pid: u32, shown: AdapterShare, others: Vec<AdapterShare>) -> ProcessRow {
        ProcessRow { pid, name: format!("p{pid}.exe"), shown, others, identity: None }
    }

    const G: u64 = 1024 * 1024 * 1024;

    fn sample() -> (Map, Vec<ProcessRow>) {
        let rows = vec![
            row(10, share("RTX 5080", 1, Some(9 * G), Some(63.0)), vec![share("RTX 5060 Ti", 2, Some(G), Some(80.0))]),
            row(20, share("RTX 5060 Ti", 2, Some(4 * G), Some(27.0)), vec![]),
            row(30, share("Intel UHD", 9, Some(0), None), vec![]),
        ];
        (Map::new(vec!["RTX 5080".into(), "RTX 5060 Ti".into()], vec![Some(16.0), Some(16.0)], &rows), rows)
    }

    #[test]
    fn names_map_gpus_and_others_become_wddm_columns() {
        let (m, rows) = sample();
        assert_eq!(m.index_of(&rows[0].shown), 0);
        assert_eq!(m.index_of(&rows[1].shown), 1);
        assert_eq!(m.index_of(&rows[2].shown), -1);
        assert_eq!(m.label(&rows[2].shown), "W0");
        assert_eq!(columns(&m, &rows, false, false, true), vec![0, 1, WDDM_COLUMN]);
        assert_eq!(columns(&m, &rows, true, false, true), vec![-1], "a filter shows one column");
        assert_eq!(column_label(WDDM_COLUMN), "W0");
    }

    #[test]
    fn equal_names_never_map() {
        let rows = vec![row(1, share("RTX 3060", 1, Some(G), None), vec![]), row(2, share("RTX 3060", 2, Some(G), None), vec![])];
        let m = Map::new(vec!["RTX 3060".into(), "RTX 3060".into()], vec![Some(12.0); 2], &rows);
        assert!(!m.can_map("RTX 3060"));
        assert_eq!(m.index_of(&rows[0].shown), -1);
        assert_eq!(columns(&m, &rows, false, false, true), vec![-1]);
    }

    #[test]
    fn rows_project_cells_ids_and_peak() {
        let (m, rows) = sample();
        let cols = columns(&m, &rows, false, false, true);
        let p = project(&m, &rows[0], &cols, false, false);
        assert_eq!(p.device_ids, "0·1");
        assert_eq!(p.peak, "80%");
        assert_eq!(p.cells.len(), 3);
        assert_eq!(p.cells[1].usage.as_ref().map(|u| u.luid), Some(2));
        assert!(p.cells[2].usage.is_none());
        assert_eq!(p.cells[0].fraction, Some(9.0 / 16.0));
        assert_eq!(p.details[0].label, "00");
        assert!(p.details[0].primary);
        assert_eq!(p.engine_device, "GPU 00");
    }

    #[test]
    fn sorting_by_a_gpu_column_uses_that_gpus_amount() {
        let (m, mut rows) = sample();
        sort(&mut rows, Sort { field: Field::Dedicated, gpu: 1, ascending: false }, &m, false, false);
        assert_eq!(rows.iter().map(|r| r.pid).collect::<Vec<_>>(), vec![20, 10, 30]);
        sort(&mut rows, Sort { field: Field::Load, gpu: -1, ascending: false }, &m, false, false);
        assert_eq!(rows.iter().map(|r| r.pid).collect::<Vec<_>>(), vec![10, 20, 30]);
    }
}

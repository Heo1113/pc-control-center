//! The window's state and what a click or key does (IRON's ShellViewModel commands), without Windows calls so the
//! rules are tested on any platform. Drawing records click targets (`Hit`) as it goes; the window looks them up.

use crate::procview::{self, Field, Slot, Sort, DEFAULT_SORT};
use crate::settings::{Settings, GPU_LIMIT_RANGE, PIN_LIMIT_RANGE, REFRESH_RANGE, TARIFF_MAX};
use crate::wddm::Luid;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Tab {
    Overview,
    Processes,
    Trends,
    Power,
    Devices,
    Settings,
}

impl Tab {
    pub fn key(self) -> &'static str {
        match self {
            Tab::Overview => "overview",
            Tab::Processes => "processes",
            Tab::Trends => "trends",
            Tab::Power => "power",
            Tab::Devices => "devices",
            Tab::Settings => "settings",
        }
    }

    pub fn from_key(s: &str) -> Option<Tab> {
        [Tab::Overview, Tab::Processes, Tab::Trends, Tab::Power, Tab::Devices, Tab::Settings].into_iter().find(|t| t.key().eq_ignore_ascii_case(s))
    }

    pub fn label(self) -> &'static str {
        match self {
            Tab::Overview => "01  계측",
            Tab::Processes => "02  프로세스",
            Tab::Trends => "03  추세 분석",
            Tab::Power => "전력 · WireView",
            Tab::Devices => "외부 장치",
            Tab::Settings => "설정",
        }
    }

    /// The label for a window too narrow for every full label.
    pub fn short(self) -> &'static str {
        match self {
            Tab::Overview => "계측",
            Tab::Processes => "프로세스",
            Tab::Trends => "추세",
            Tab::Power => "전력",
            Tab::Devices => "장치",
            Tab::Settings => "설정",
        }
    }
}

/// The trend analysis' metric (IRON's TrendMetric).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Metric {
    Vram,
    Load,
    Temperature,
    Power,
}

impl Metric {
    /// TrendPanelViewModel.TitleOf (VRAM's chip says "VRAM 사용").
    pub fn title(self) -> &'static str {
        match self {
            Metric::Load => "사용률",
            Metric::Temperature => "온도",
            Metric::Vram => "VRAM",
            Metric::Power => "전력",
        }
    }

    pub fn unit(self) -> &'static str {
        match self {
            Metric::Load => "%",
            Metric::Temperature => "°C",
            Metric::Vram => "GB",
            Metric::Power => "W",
        }
    }
}

/// The tabs in order; power and devices only while external devices are shown.
pub fn tabs(show_external: bool) -> Vec<Tab> {
    let mut v = vec![Tab::Overview, Tab::Processes, Tab::Trends];
    if show_external {
        v.extend([Tab::Power, Tab::Devices]);
    }
    v.push(Tab::Settings);
    v
}

/// The tabs Ctrl+1… select, in order: IRON's VisibleTabs, where the trend analysis is a view (G) and not a tab.
pub fn shortcut_tabs(show_external: bool) -> Vec<Tab> {
    tabs(show_external).into_iter().filter(|t| *t != Tab::Trends).collect()
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum SettingAction {
    CloseToTray,
    ShowSoftware,
    ShowExternal,
    Flux,
    /// Typed values (already checked by `numeric`): set, clamped to the range.
    GpuLimit(f64),
    GpuLimitDefault,
    PinLimit(f64),
    PinLimitDefault,
    Tariff(f64),
    TariffClear,
    Refresh(f64),
    /// The diagnostics section (IRON's expander).
    Diagnostics,
}

/// Something on screen that answers a click.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Hit {
    Tab(Tab),
    /// A column header: the field and the column (-1, or a GPU column).
    Header(Field, i32),
    Row(u32),
    Filter(Option<Luid>),
    ClearSearch,
    ToggleDetail,
    Setting(SettingAction),
    /// The overview's "전체 보기 →": the processes tab.
    OpenProcesses,
    /// The header status: diagnostics (in settings).
    Status,
    LayoutCycle,
    HideToTray,
    /// A process in the tray popup: open the window on it, filtered to its GPU.
    OpenProcess(u32, Luid),
    OpenWindow,
    /// The tray popup's close key.
    ClosePopup,
    OpenTrends,
    /// A GPU slab: the processes tab filtered to that GPU (its NVML index).
    OpenGpu(u32),
    /// The trend analysis: a metric, the CPU · RAM temperatures, a time step (i32::MIN / MAX: the start / now),
    /// a picked time slot (0–60).
    TrendMetric(Metric),
    TrendThermal,
    TrendStep(i32),
    TrendAt(u8),
}

/// Something on screen with a tooltip (tips.rs has the texts).
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Tip {
    /// What a click there does.
    Hit(Hit),
    Text(&'static str),
    /// The collection state; the sources in words; the settings' power line.
    Status,
    Sources,
    Power,
    /// CPU, RAM, SSD; a GPU slab, the popup's, the popup's process line under it.
    Host(usize),
    Gpu(usize),
    PopupGpu(usize),
    Leader(usize),
    /// The number of processes; a process's name cell, its other cells, one GPU's cell, one inspector row.
    Count,
    Identity(u32),
    Adapter(u32),
    Cell(u32, usize),
    Detail(u32, usize),
}

/// A rectangle (left, top, right, bottom) in client pixels and its tooltip.
pub type TipArea = ((i32, i32, i32, i32), Tip);

/// The tooltip at a point: a tip area (the last drawn), else what a click there does.
pub fn tip_at(tips: &[TipArea], targets: &[Target], x: i32, y: i32) -> Option<TipArea> {
    let inside = |(l, t, r, b): (i32, i32, i32, i32)| x >= l && x < r && y >= t && y < b;
    tips.iter().rev().find(|(r, _)| inside(*r)).copied().or_else(|| target_at(targets, x, y).map(|(r, h)| (r, Tip::Hit(h))))
}

/// A rectangle (left, top, right, bottom) in client pixels and what it does.
pub type Target = ((i32, i32, i32, i32), Hit);

pub fn target_at(targets: &[Target], x: i32, y: i32) -> Option<Target> {
    // later targets are drawn on top
    targets.iter().rev().find(|((l, t, r, b), _)| x >= *l && x < *r && y >= *t && y < *b).copied()
}

pub fn hit_at(targets: &[Target], x: i32, y: i32) -> Option<Hit> {
    target_at(targets, x, y).map(|(_, h)| h)
}

/// The window's own state (not saved, except what goes into the settings).
#[derive(Debug)]
pub struct Ui {
    pub tab: Tab,
    pub sort: Sort,
    pub filter: Option<Luid>,
    pub search: String,
    pub selected: Option<u32>,
    pub detail_open: bool,
    /// First table row shown (mouse wheel and keyboard move it).
    pub scroll: usize,
    pub trend_metric: Metric,
    /// The CPU and DIMM temperatures in place of the GPUs.
    pub trend_thermal: bool,
    /// The time cursor: 0 (−60 s) to 60 (now).
    pub trend_index: u8,
    /// The settings' diagnostics section is open (IRON's expander).
    pub diagnostics_open: bool,
    /// How far the settings page is scrolled, in DIP.
    pub page_scroll: f64,
}

impl Ui {
    pub fn new(s: &Settings, tab: Option<Tab>) -> Ui {
        // IRON saves the tab, never the trend view: a start goes back to the trend analysis only when asked (--tab trends)
        let mut tab = tab.or_else(|| Tab::from_key(&s.last_tab).filter(|t| *t != Tab::Trends)).unwrap_or(Tab::Overview);
        if !tabs(s.show_external_devices).contains(&tab) {
            tab = Tab::Overview;
        }
        Ui { tab, sort: DEFAULT_SORT, filter: None, search: String::new(), selected: None, detail_open: true, scroll: 0, trend_metric: Metric::Vram, trend_thermal: false, trend_index: 60, diagnostics_open: false, page_scroll: 0.0 }
    }

    pub fn set_filter(&mut self, filter: Option<Luid>) {
        if self.filter != filter {
            self.filter = filter;
            self.sort = DEFAULT_SORT; // IRON resets the order when the GPU changes
            self.scroll = 0;
        }
    }

    pub fn click_header(&mut self, f: Field, gpu: i32) {
        self.sort = self.sort.clicked(f, gpu);
    }

    /// Moves the selection by `delta` rows in `pids` (the table in order); i32::MIN / MAX go to the first / last row.
    pub fn move_selection(&mut self, pids: &[u32], delta: i32, visible_rows: usize) {
        if pids.is_empty() {
            self.selected = None;
            return;
        }
        let cur = self.selected.and_then(|p| pids.iter().position(|x| *x == p));
        let next = match (cur, delta) {
            (_, i32::MIN) => 0,
            (_, i32::MAX) => pids.len() - 1,
            (None, d) if d < 0 => pids.len() - 1,
            (None, _) => 0,
            (Some(c), d) => (c as i64 + d as i64).clamp(0, pids.len() as i64 - 1) as usize,
        };
        self.selected = Some(pids[next]);
        self.ensure_visible(next, visible_rows);
    }

    pub fn ensure_visible(&mut self, index: usize, visible_rows: usize) {
        let visible = visible_rows.max(1);
        if index < self.scroll {
            self.scroll = index;
        } else if index >= self.scroll + visible {
            self.scroll = index + 1 - visible;
        }
    }

    pub fn scroll_by(&mut self, rows: i32, total: usize, visible_rows: usize) {
        let max = total.saturating_sub(visible_rows.max(1));
        self.scroll = (self.scroll as i64 + rows as i64).clamp(0, max as i64) as usize;
    }

    /// Esc: closes what is open, one thing at a time (search first, then the filter), and reports whether it did.
    pub fn escape(&mut self) -> bool {
        if !self.search.is_empty() {
            self.search.clear();
            return true;
        }
        if self.filter.is_some() {
            self.set_filter(None);
            return true;
        }
        false
    }

    /// TimelineView.MoveKey: one second back or forward, the start, now.
    pub fn trend_step(&mut self, step: i32) {
        self.trend_index = match step {
            i32::MIN => 0,
            i32::MAX => 60,
            d => (self.trend_index as i32 + d).clamp(0, 60) as u8,
        };
    }

    pub fn cycle_filter(&mut self, slots: &[Slot], step: i32) {
        self.set_filter(procview::cycle(slots, self.filter, step));
    }
}

/// A setting change from the settings screen; returns whether the settings changed.
pub fn apply(s: &mut Settings, a: SettingAction) -> bool {
    let before = s.clone();
    let step = |v: f64, d: f64| ((v + d) * 10.0).round() / 10.0;
    match a {
        SettingAction::CloseToTray => s.close_to_tray = !s.close_to_tray,
        SettingAction::ShowSoftware => s.show_software_adapter = !s.show_software_adapter,
        SettingAction::ShowExternal => s.show_external_devices = !s.show_external_devices,
        SettingAction::Flux => s.flux_enabled = !s.flux_enabled,
        SettingAction::GpuLimit(v) => s.gpu_temperature_limit_c = v.round().clamp(GPU_LIMIT_RANGE.0, GPU_LIMIT_RANGE.1),
        SettingAction::GpuLimitDefault => s.gpu_temperature_limit_c = 72.0,
        SettingAction::PinLimit(v) => s.pin_current_limit_a = step(v, 0.0).clamp(PIN_LIMIT_RANGE.0, PIN_LIMIT_RANGE.1),
        SettingAction::PinLimitDefault => s.pin_current_limit_a = 7.0,
        SettingAction::Tariff(v) => s.tariff_krw_per_kwh = Some(v.round().clamp(0.0, TARIFF_MAX)),
        SettingAction::TariffClear => s.tariff_krw_per_kwh = None,
        SettingAction::Diagnostics => {}
        SettingAction::Refresh(v) => s.refresh_interval_ms = v.round().clamp(REFRESH_RANGE.0, REFRESH_RANGE.1),
    }
    *s != before
}

/// "₩1,234/h" from the GPU board power and the tariff; None without a tariff (nothing is assumed).
pub fn hourly_cost(power_w: Option<f64>, tariff: Option<f64>) -> Option<String> {
    let krw = power_w? / 1000.0 * tariff?;
    let whole = krw.round() as i64;
    let digits = whole.abs().to_string();
    let mut grouped = String::new();
    for (i, c) in digits.chars().enumerate() {
        if i > 0 && (digits.len() - i).is_multiple_of(3) {
            grouped.push(',');
        }
        grouped.push(c);
    }
    Some(format!("₩{grouped}/h"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tabs_follow_the_external_devices_setting() {
        assert_eq!(tabs(false), vec![Tab::Overview, Tab::Processes, Tab::Trends, Tab::Settings]);
        assert_eq!(tabs(true).len(), 6);
        let mut s = Settings { last_tab: "power".into(), ..Settings::default() };
        assert_eq!(Ui::new(&s, None).tab, Tab::Overview, "power is hidden without external devices");
        s.show_external_devices = true;
        assert_eq!(Ui::new(&s, None).tab, Tab::Power);
        assert_eq!(Ui::new(&s, Some(Tab::Trends)).tab, Tab::Trends);
        assert_eq!(shortcut_tabs(false), vec![Tab::Overview, Tab::Processes, Tab::Settings], "Ctrl+3 is the settings, as in IRON");
        assert_eq!(shortcut_tabs(true), vec![Tab::Overview, Tab::Processes, Tab::Power, Tab::Devices, Tab::Settings]);
        s.last_tab = "trends".into();
        assert_eq!(Ui::new(&s, None).tab, Tab::Overview, "the trend view is not restored");
    }

    #[test]
    fn hits_take_the_topmost_target() {
        let t = vec![((0, 0, 100, 100), Hit::OpenWindow), ((10, 10, 20, 20), Hit::ClearSearch)];
        assert_eq!(hit_at(&t, 15, 15), Some(Hit::ClearSearch));
        assert_eq!(hit_at(&t, 50, 50), Some(Hit::OpenWindow));
        assert_eq!(hit_at(&t, 100, 50), None);
    }

    #[test]
    fn selection_moves_and_keeps_in_view() {
        let s = Settings::default();
        let mut ui = Ui::new(&s, None);
        let pids = [1, 2, 3, 4, 5];
        ui.move_selection(&pids, 1, 2);
        assert_eq!(ui.selected, Some(1));
        ui.move_selection(&pids, i32::MAX, 2);
        assert_eq!((ui.selected, ui.scroll), (Some(5), 3));
        ui.move_selection(&pids, -1, 2);
        ui.move_selection(&pids, -1, 2);
        assert_eq!((ui.selected, ui.scroll), (Some(3), 2));
        ui.move_selection(&pids, i32::MIN, 2);
        assert_eq!((ui.selected, ui.scroll), (Some(1), 0));
        ui.scroll_by(10, 5, 2);
        assert_eq!(ui.scroll, 3);
    }

    #[test]
    fn escape_clears_search_then_filter() {
        let mut ui = Ui::new(&Settings::default(), None);
        ui.search = "py".into();
        ui.filter = Some(7);
        assert!(ui.escape());
        assert_eq!((ui.search.as_str(), ui.filter), ("", Some(7)));
        assert!(ui.escape());
        assert_eq!(ui.filter, None);
        assert!(!ui.escape());
    }

    #[test]
    fn settings_stay_in_range() {
        let mut s = Settings::default();
        assert!(apply(&mut s, SettingAction::GpuLimit(130.0)));
        assert_eq!(s.gpu_temperature_limit_c, 95.0);
        assert!(!apply(&mut s, SettingAction::GpuLimit(95.0)), "already at the maximum");
        apply(&mut s, SettingAction::PinLimit(6.9));
        assert_eq!(s.pin_current_limit_a, 6.9);
        apply(&mut s, SettingAction::Tariff(150.0));
        assert_eq!(s.tariff_krw_per_kwh, Some(150.0));
        apply(&mut s, SettingAction::TariffClear);
        assert_eq!(s.tariff_krw_per_kwh, None);
        apply(&mut s, SettingAction::Refresh(100.0));
        assert_eq!(s.refresh_interval_ms, 500.0);
    }

    #[test]
    fn cost_needs_a_tariff() {
        assert_eq!(hourly_cost(Some(450.0), None), None);
        assert_eq!(hourly_cost(Some(450.0), Some(150.0)).as_deref(), Some("₩68/h"));
        assert_eq!(hourly_cost(Some(9_000_000.0), Some(150.0)).as_deref(), Some("₩1,350,000/h"));
    }
}

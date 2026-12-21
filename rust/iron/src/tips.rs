//! The texts IRON shows in its tooltips (ToolTip="…" in the WPF views, InstrumentFace.Describe, ProcessAllocation.Tip …),
//! made only when one is about to show.

use crate::instruments::Reading;
use crate::model::Snapshot;
use crate::pane::{self, Table};
use crate::procview::{self, Field};
use crate::screens::View;
use crate::shell;
use crate::ui::{self, Hit, Metric, Tab, Tip};
use crate::wddm::{AdapterShare, ProcessRow};
use crate::{alerts::StatusKind, matrix};

/// Texts of parts that always say the same.
pub const MAXIMUM: &str = "PID별 가장 큰 단일 장치 전용 메모리 순서";
pub const SEARCH: &str = "프로그램, 실행 파일 이름 또는 PID 검색 · / 또는 Ctrl+F";
pub const SHARED: &str = "공유량은 물리 RAM 점유와 다릅니다.";
pub const SLOT_DELTA: &str =
    "NVML 보드 전력 − WireView 12V-2x6 실측. WireView는 커넥터로 들어오는 전력만 재므로 PCIe 슬롯 전력(약 15~75 W)과 오차가 차이로 남습니다.";

const GB: f64 = 1024.0 * 1024.0 * 1024.0;

/// Fmt.Gb: "—" when the counter was not read.
fn gb(b: Option<u64>) -> String {
    b.map_or_else(|| "—".into(), |b| format!("{:.2} GB", b as f64 / GB))
}

/// Fmt.Two, or N/A.
fn two(b: Option<u64>) -> String {
    b.map_or_else(|| "N/A".into(), |b| format!("{:.2}", b as f64 / GB))
}

/// The tooltip of what lies under the pointer; None when IRON has none there.
pub fn text(tip: Tip, v: &View) -> Option<String> {
    let s = v.snap;
    let table = || pane::table(s, v.ui, v.settings.show_software_adapter);
    let row = |t: &Table, pid: u32| t.rows.iter().find(|r| r.pid == pid).cloned();
    match tip {
        Tip::Text(t) => Some(t.into()),
        Tip::Hit(h) => of_hit(h, v),
        Tip::Status => Some(status(v)),
        Tip::Sources => Some(describe(s)),
        Tip::Power => Some(power_note(v)),
        Tip::Host(i) => host(s, i),
        Tip::Gpu(i) | Tip::PopupGpu(i) => {
            let popup = matches!(tip, Tip::PopupGpu(_));
            let hot = v.gpu_hot.get(i).copied().unwrap_or(false);
            (i < s.gpus.len()).then(|| device(&Reading::of(s, i, hot, if popup { None } else { table().selected }, None), popup))
        }
        Tip::Leader(i) => {
            if i >= s.gpus.len() {
                return None;
            }
            let d = Reading::of(s, i, false, None, None);
            let l = crate::tray::leader_of(s, &d);
            let process = l.row.as_ref().map_or(String::new(), |(r, u)| format!(" · PID {} · 전용 {}", r.pid, gb(u.dedicated)));
            let hint = if l.confirmed { "본창에서 이 GPU와 프로세스 선택" } else { "현재 이동할 수 없습니다." };
            Some(format!("GPU {} · {}{process}\n{hint}", d.index, l.message))
        }
        Tip::Count => {
            let t = procview::table(&s.procs, v.ui.filter, &v.ui.search, v.settings.show_software_adapter, v.ui.sort);
            Some(t.count_text())
        }
        Tip::Identity(pid) => row(&table(), pid).map(|r| r.identity.as_ref().map_or_else(|| r.name.clone(), |i| i.lines().join("\n"))),
        Tip::Adapter(pid) => row(&table(), pid).map(|r| adapter(&r)),
        Tip::Cell(pid, i) | Tip::Detail(pid, i) => {
            let t = table();
            let p = matrix::project(&t.map, &row(&t, pid)?, &t.columns, t.filtered, v.settings.show_software_adapter);
            let cell = if matches!(tip, Tip::Cell(..)) { p.cells.get(i)? } else { p.details.get(i)? };
            Some(allocation(cell.usage.as_ref(), cell.usage.as_ref().map_or(-1, |u| t.map.index_of(u))))
        }
    }
}

fn of_hit(h: Hit, v: &View) -> Option<String> {
    let shortcut = |t: Tab| {
        let n = ui::shortcut_tabs(v.settings.show_external_devices).iter().position(|x| *x == t).map_or(0, |i| i + 1);
        format!("(Ctrl+{n})")
    };
    Some(match h {
        Hit::Tab(Tab::Overview) => format!("개요 {}", shortcut(Tab::Overview)),
        Hit::Tab(Tab::Processes) => format!("프로세스 {}", shortcut(Tab::Processes)),
        Hit::Tab(Tab::Settings) => format!("설정 {}", shortcut(Tab::Settings)),
        Hit::Tab(Tab::Trends) => "공통 시간축 · G".into(),
        Hit::HideToTray => "트레이로 숨기기 · T 팝업".into(),
        Hit::LayoutCycle => "기본 크기 → 반폭 → 최대화  ·  Ctrl+0 기본 크기로 복귀".into(),
        Hit::Status => status(v),
        Hit::Filter(None) => "모든 GPU · 0".into(),
        Hit::Filter(Some(l)) => procview::slots(&v.snap.procs).into_iter().find(|s| s.luid == l)?.name,
        Hit::ToggleDetail => "상세 열기 / 접기 · Enter".into(),
        Hit::ClearSearch => "검색 지우기 · Esc".into(),
        Hit::Header(f, gpu) => header(f, gpu, pane::table(v.snap, v.ui, v.settings.show_software_adapter).columns.len()),
        Hit::OpenWindow => "IRON 열기".into(),
        Hit::OpenTrends => "추세 분석 · G".into(),
        Hit::ClosePopup => "닫기 · Esc".into(),
        Hit::TrendMetric(Metric::Vram) => "VRAM 사용".into(),
        Hit::TrendMetric(m) => m.title().into(),
        Hit::TrendThermal => "CPU와 DIMM별 온도".into(),
        Hit::TrendStep(-1) => "이전 1초".into(),
        Hit::TrendStep(1) => "다음 1초".into(),
        Hit::TrendStep(_) => "현재".into(),
        _ => return None,
    })
}

/// ProcessesView.AddHeader.
fn header(f: Field, gpu: i32, columns: usize) -> String {
    let label = match f {
        Field::Name => "프로세스".to_string(),
        Field::Pid => "PID".into(),
        Field::Gpu => "GPU".into(),
        Field::Dedicated if gpu < 0 => "전용 GB".into(),
        Field::Dedicated => format!("{} 전용", matrix::column_label(gpu)),
        Field::Shared if gpu < 0 => "공유 GB".into(),
        Field::Shared => "공유".into(),
        Field::Load => if columns > 1 { "최대 %" } else { "GPU %" }.into(),
        Field::Engine => "엔진".into(),
    };
    let column = if gpu >= 0 { format!("{} · ", matrix::column_label(gpu)) } else { String::new() };
    let note = if gpu >= matrix::WDDM_COLUMN { "\nW는 WDDM에서만 확인된 어댑터, SW는 소프트웨어 어댑터입니다." } else { "" };
    format!("{column}{label} 정렬{note}")
}

/// ShellViewModel.StatusToolTip: the state, then every source that is not live.
fn status(v: &View) -> String {
    let (_, _, signal) = shell::signals(v.snap);
    let mut out = if v.status.kind == StatusKind::Alert { v.status.text } else { signal.name() }.to_string();
    for r in &v.snap.sources {
        if r.state != shell::Signal::Live && !(v.snap.mock && r.state == shell::Signal::Synthetic) {
            out += &format!("\n{}: {}", r.name, r.state.text());
            if !r.text.is_empty() {
                out += &format!(" — {}", r.text);
            }
        }
    }
    out + "\n클릭: 설정 › 진단"
}

/// RealTelemetrySource.Describe.
pub fn describe(s: &Snapshot) -> String {
    if s.mock {
        return "모의 데이터 (실측 아님)".into();
    }
    s.sources.iter().fold("실측 데이터 (Stage 2)".to_string(), |d, r| {
        d + &format!("\n{}: {}{}{}", r.name, r.state.text(), if r.text.is_empty() { "" } else { " — " }, r.text)
    })
}

/// ShellViewModel.PowerNote.
fn power_note(v: &View) -> String {
    let all = v.snap.gpus.len();
    let missing = v.snap.gpus.iter().filter(|g| g.power_w.is_none()).count();
    if all == 0 {
        "GPU 센서가 연결되지 않아 전력을 표시하지 않습니다.".into()
    } else if missing > 0 {
        format!("GPU {all}개 중 {missing}개의 전력 값이 없어 합계 전력과 요금을 계산하지 않습니다.")
    } else if v.settings.tariff_krw_per_kwh.is_none() {
        "전기요금 단가가 설정되지 않아 시간당 요금을 계산하지 않습니다.".into()
    } else {
        "시간당 요금은 GPU 보드 전력 × 단가로 낸 추정치입니다 (PC 전체 전력 아님).".into()
    }
}

/// InstrumentHost.Update: the reading, what is behind it, and what a click does.
fn host(s: &Snapshot, i: usize) -> Option<String> {
    let hosts = crate::instruments::hosts(s);
    let h = hosts.get(i)?;
    let unit = if h.value == "N/A" { "" } else { ["%", "GB", "°C"][i] };
    let help = match i {
        0 => format!("{} · {}", s.cpu_name.as_ref().map_or_else(|| "CPU".into(), |n| format!("CPU ({n})")), h.note),
        1 => match &s.dimms {
            Some(d) => d.detail(),
            None => h.ratio.map_or(String::new(), |r| format!("{}%", (r * 100.0).round())),
        },
        _ if s.mock => String::new(),
        _ => {
            let from = s.storage.temp_source.as_ref().map_or_else(
                || "온도: Windows 저장장치 드라이버(NVMe)와 HWiNFO 모두 값을 주지 않았습니다 (N/A)".into(),
                |f| format!("온도: {f}에서 읽은 NVMe 중 가장 높은 값"),
            );
            let detail = s.storage.temp_detail.as_ref().filter(|d| !d.is_empty()).map_or(String::new(), |d| format!(" ({d})"));
            format!("{from}{detail}\n읽기: Windows 모든 물리 디스크 합계(PhysicalDisk _Total, 1 MB = 1,048,576 바이트). 드라이브별 값이 아닙니다.")
        }
    };
    let hint = if i == 1 && s.dimms.is_some() { "클릭 · CPU와 램 온도 추세" } else { "수집 상태 열기" };
    let sep = if help.is_empty() { "" } else { "\n" };
    Some(format!("{}  {}{unit}  {}\n{help}{sep}{hint}", ["CPU", "RAM", "SSD"][i], h.value, h.note))
}

/// InstrumentDevice.Update.
fn device(d: &Reading, popup: bool) -> String {
    let with = |t: &str, suffix: &str| if t == "N/A" { t.to_string() } else { format!("{t}{suffix}") };
    let mut out = format!(
        "GPU {:02} · {} · NVML 사용 {} · VRAM 여유 {} · 사용률 {} · 온도 {} · 전력 {}{}",
        d.index,
        d.name,
        d.pair(),
        d.free_label(),
        with(&d.load, "%"),
        with(&d.temperature, "°C"),
        with(&d.power, " W"),
        if d.hot { " · 온도 주의" } else { "" }
    );
    if !popup {
        out += &format!("\nWDDM {} · 전용 {}", d.selection, d.dedicated);
    }
    out + if d.can_navigate { "\n이 GPU의 프로세스 보기" } else { "\n어댑터 연결을 확인할 수 없어 GPU 필터를 적용할 수 없습니다." }
}

/// ProcessRowViewModel.AdapterTip: the GPU, and the others the process uses.
fn adapter(r: &ProcessRow) -> String {
    let a = &r.shown.adapter;
    if r.others.is_empty() {
        return a.clone();
    }
    let load = |u: Option<f64>| u.map_or_else(|| "—".into(), |u| format!("{}%", u.round()));
    let lines: Vec<String> = r
        .others
        .iter()
        .map(|o| {
            let engine = if o.engine.is_empty() { String::new() } else { format!(" · {} {}", o.engine, load(o.util)) };
            format!("· {}: 전용 {} · 공유 {}{engine}", o.adapter, gb(o.dedicated), gb(o.shared))
        })
        .collect();
    format!("{a}\n표시 값은 {a} 한 GPU의 사용량입니다 (모든 GPU의 합계가 아님).\n다른 GPU 사용:\n{}", lines.join("\n"))
}

/// ProcessAllocation.Tip; `index` < 0: no NVML GPU is matched to the adapter.
fn allocation(u: Option<&AdapterShare>, index: i32) -> String {
    let Some(u) = u else { return "이 장치의 할당 기록이 없습니다.".into() };
    let unmapped = if index < 0 { format!("\n{} · NVML 장치 대응 미확인", luid_id(u)) } else { String::new() };
    format!(
        "{} · {} · {}\n전용 {} GB · 공유 {} GB{unmapped}\nWDDM 공유량은 물리 RAM 점유와 다릅니다.",
        u.adapter,
        u.engine,
        matrix::percent(u.util),
        two(u.dedicated),
        two(u.shared)
    )
}

/// AdapterUsage.Id.
fn luid_id(u: &AdapterShare) -> String {
    if u.luid != 0 { format!("luid:{:X}", u.luid) } else { format!("name:{}", u.adapter) }
}

/// Whether IRON shows a hand there: on everything that takes a click but the header's keys and the trend's.
pub fn hand(h: Hit, tip: Option<Tip>, popup: bool) -> bool {
    popup
        || matches!(tip, Some(Tip::Host(_) | Tip::Gpu(_)))
        || !matches!(
            h,
            Hit::Tab(_) | Hit::HideToTray | Hit::LayoutCycle | Hit::Status | Hit::TrendMetric(_) | Hit::TrendThermal | Hit::TrendStep(_) | Hit::TrendAt(_)
        )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hosts_say_what_is_behind_them() {
        let mut s = crate::model::demo(0);
        let ram = host(&s, 1).unwrap();
        assert!(ram.starts_with("RAM  ") && ram.contains("DIMM 온도  ·  4/4\nDIMM 00     ") && ram.ends_with("\n클릭 · CPU와 램 온도 추세"), "{ram}");
        s.dimms = None;
        assert!(host(&s, 1).unwrap().ends_with("%\n수집 상태 열기"));
        assert!(host(&s, 0).unwrap().contains("\nCPU ("));
    }

    #[test]
    fn a_process_on_two_gpus_lists_the_other() {
        let s = crate::model::demo(0);
        let r = s.procs.iter().find(|r| !r.others.is_empty()).expect("the demo has one");
        let t = adapter(r);
        assert!(t.contains("한 GPU의 사용량입니다 (모든 GPU의 합계가 아님).\n다른 GPU 사용:\n· "), "{t}");
        assert_eq!(allocation(None, 0), "이 장치의 할당 기록이 없습니다.");
        assert!(allocation(Some(&r.shown), -1).contains("NVML 장치 대응 미확인"));
        assert!(!allocation(Some(&r.shown), 0).contains("미확인"));
    }

    #[test]
    fn headers_name_their_column() {
        assert_eq!(header(Field::Dedicated, -1, 1), "전용 GB 정렬");
        assert_eq!(header(Field::Shared, 1, 2), "GPU 1 · 공유 정렬");
        assert_eq!(header(Field::Load, -1, 2), "최대 % 정렬");
        assert!(header(Field::Dedicated, matrix::WDDM_COLUMN, 3).contains("\nW는 WDDM"));
    }
}

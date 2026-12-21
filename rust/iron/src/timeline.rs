//! IRON's trend analysis (Views/TimelineView.cs): the strip of metric chips and the time keys, then the aligned traces,
//! one row per GPU (or CPU and DIMMs), on one time cursor, scale and clock.

use crate::ink::*;
use crate::model::{History, Snapshot, HISTORY};
use crate::shell::{FG, INK, PAPER, RULE, SELECTED, SHADE};
use crate::ui::{Hit, Metric, Ui};
use windows_sys::Win32::Foundation::COLORREF;

const ROW_INKS: [COLORREF; 4] = [hex(0xa4430b), hex(0x316957), hex(0x75539a), hex(0x884230)];
const GB: f64 = 1024.0 * 1024.0 * 1024.0;

struct Row {
    name: String,
    note: String,
    info: String,
    values: Vec<Option<f64>>,
    ink: COLORREF,
}

/// The 61 slots (−60 s … now) of a series, the newest last.
pub fn slots(series: Option<&crate::model::Series>) -> Vec<Option<f64>> {
    let mut out = vec![None; HISTORY];
    if let Some(s) = series {
        let start = HISTORY.saturating_sub(s.len());
        for (i, v) in s.iter().rev().take(HISTORY).rev().enumerate() {
            out[start + i] = v.map(|v| v as f64).filter(|v| v.is_finite());
        }
    }
    out
}

/// LayoutRules.NiceCeiling.
fn nice_ceiling(observed: f64, step: f64, minimum: f64) -> f64 {
    if observed.is_finite() && observed > 0.0 { minimum.max((observed / step).ceil() * step) } else { minimum }
}

/// TrendPanelViewModel.MaximumOf: 100 for load and temperature; VRAM and power from the largest size and what was seen.
pub fn maximum_of(metric: Metric, snap: &Snapshot, hist: &History) -> f64 {
    let vram = match metric {
        Metric::Load | Metric::Temperature => return 100.0,
        Metric::Vram => true,
        Metric::Power => false,
    };
    let (step, minimum) = if vram { (4.0, 4.0) } else { (50.0, 100.0) };
    let mut known: Option<f64> = None;
    let mut observed: f64 = 0.0;
    for (i, g) in snap.gpus.iter().enumerate() {
        let size = if vram { g.mem_total.map(|b| b as f64 / GB) } else { g.power_limit_w.map(|w| w as f64) };
        if let Some(s) = size.filter(|s| *s > 0.0 && s.is_finite()) {
            known = Some(known.map_or(s, |k| k.max(s)));
        }
        let current = if vram { g.mem_used.map(|b| b as f64 / GB) } else { g.power_w.map(|w| w as f64) };
        if let Some(c) = current.filter(|c| c.is_finite()) {
            observed = observed.max(c);
        }
        if let Some(h) = hist.gpu.get(i) {
            for v in (if vram { &h.vram_gb } else { &h.power }).iter().flatten() {
                observed = observed.max(*v as f64);
            }
        }
    }
    let nice = nice_ceiling(observed, step, minimum);
    match known {
        None => nice,
        Some(k) => k.ceil().max(if observed > k { nice } else { 0.0 }),
    }
}

fn rows(snap: &Snapshot, hist: &History, ui: &Ui) -> Vec<Row> {
    if ui.trend_thermal && let Some(d) = &snap.dimms {
        let mut rows = vec![Row { name: "CPU".into(), note: "Tctl/Tdie".into(), info: "CPU 온도".into(), values: slots(Some(&hist.cpu_temp)), ink: FG }];
        for i in 0..d.values.len() {
            let values = slots(hist.dimms.get(i));
            let peak = values.iter().flatten().copied().reduce(f64::max);
            rows.push(Row {
                name: format!("DIMM {i:02}"),
                note: "60초 최고".into(),
                info: peak.map_or_else(|| "N/A".into(), |p| format!("{p:.2} °C")),
                values,
                ink: ROW_INKS[i % 4],
            });
        }
        return rows;
    }
    snap.gpus
        .iter()
        .enumerate()
        .map(|(i, g)| {
            let scale = crate::instruments::MemoryScale::new(g.mem_used.map(|b| b as f64 / GB), g.mem_total.map(|b| b as f64 / GB));
            let h = hist.gpu.get(i);
            let series = h.map(|h| match ui.trend_metric {
                Metric::Load => &h.util,
                Metric::Temperature => &h.temp,
                Metric::Vram => &h.vram_gb,
                Metric::Power => &h.power,
            });
            Row {
                name: format!("{:02}  {}", g.index, crate::wddm::short_gpu_name(&g.name).unwrap_or_default()),
                note: format!("여유   {}", scale.free().map_or_else(|| "N/A".into(), |f| format!("{f:.1} GB"))),
                info: format!(
                    "{}     {}",
                    g.util_pct.map_or_else(|| "N/A".into(), |u| format!("{u}%")),
                    g.temp_c.map_or_else(|| "N/A".into(), |t| format!("{t}°C"))
                ),
                values: slots(series),
                ink: ROW_INKS[g.index as usize % 4],
            }
        })
        .collect()
}

/// A chip of the strip (a WPF button: a rule border, the selected one dark). Returns its width.
#[allow(clippy::too_many_arguments)]
fn chip(ink: &mut Ink, x: f64, y: f64, h: f64, text: &str, pad: f64, on: bool, hit: Hit) -> f64 {
    let w = (ink.measure(text, UI, 13.0) + 2.0 * pad + 2.0).max(40.0);
    // WPF's own button template under the pointer: light blue
    let over = ink.over(x, y, w, h);
    if over || on {
        ink.fill(if over { hex(0xbee6fd) } else { SELECTED }, x, y, w, h);
    }
    ink.frame(if over { hex(0x3c7fb1) } else { RULE }, x, y, w, h, 1.0);
    ink.text(text, UI, 13.0, if on { INK } else { FG }, x + w / 2.0, y + h / 2.0, w, Align::Center);
    ink.hit(x, y, w, h, hit);
    w
}

pub fn draw(ink: &mut Ink, x0: f64, y0: f64, w: f64, h: f64, snap: &Snapshot, hist: &History, ui: &Ui) {
    if w <= 0.0 || h <= 0.0 {
        return;
    }
    // the strip
    let sy = y0 + 4.0;
    let sh = 32.0;
    let pad = if w < 680.0 { 4.0 } else { 11.0 };
    let mut x = x0;
    if w >= 820.0 {
        x += ink.text("분석 / 60 s", UI_BOLD, 16.0, FG, x, sy + sh / 2.0, f64::INFINITY, Align::Left) + 20.0;
    }
    let thermal = ui.trend_thermal && snap.dimms.is_some();
    for m in [Metric::Vram, Metric::Load, Metric::Temperature, Metric::Power] {
        let label = if m == Metric::Vram { "VRAM 사용" } else { m.title() };
        x += chip(ink, x, sy, sh, label, pad, !thermal && ui.trend_metric == m, Hit::TrendMetric(m));
    }
    if snap.dimms.is_some() {
        chip(ink, x, sy, sh, "CPU · RAM", pad, thermal, Hit::TrendThermal);
    }
    let time = if ui.trend_index == 60 { "현재".to_string() } else { format!("{}초", ui.trend_index as i32 - 60) };
    let mut r = x0 + w;
    let now_w = (ink.measure("현재", UI, 13.0) + 24.0).max(40.0);
    r -= now_w;
    chip(ink, r, sy, sh, "현재", 11.0, false, Hit::TrendStep(i32::MAX));
    r -= 40.0;
    chip(ink, r, sy, sh, "→", 11.0, false, Hit::TrendStep(1));
    r -= 58.0;
    ink.text(&time, UI, 13.0, FG, r + 29.0, sy + sh / 2.0, 58.0, Align::Center);
    r -= 40.0;
    chip(ink, r, sy, sh, "←", 11.0, false, Hit::TrendStep(-1));

    // the plot
    let py = sy + sh + if h < 500.0 { 6.0 } else { 14.0 };
    let ph = y0 + h - py;
    let rows = rows(snap, hist, ui);
    if w < 200.0 || ph < 70.0 || rows.is_empty() {
        return;
    }
    let metric = if thermal { Metric::Temperature } else { ui.trend_metric };
    let unit = metric.unit();
    let observed = rows.iter().flat_map(|r| r.values.iter().flatten()).copied().fold(0.0, f64::max);
    let top = (if thermal { 60.0 } else { maximum_of(metric, snap, hist) }).max(observed);
    let compact = w < 850.0;
    let header = if compact { 31.0 } else { 42.0 };
    let foot = if compact { 28.0 } else { 39.0 };
    let height = (ph - header - foot) / rows.len() as f64;
    let left = (w * 0.204).clamp(144.0, 315.0);
    let right = (w * 0.18).clamp(108.0, 255.0);
    let span = (w - left - right).max(5.0);
    let end = left + span;
    let index = ui.trend_index as usize;
    let cursor = left + index as f64 * span / 60.0;
    let value = |v: Option<f64>| match v {
        Some(d) => format!("{} {unit}", if thermal { format!("{d:.2}") } else if metric == Metric::Vram { format!("{d:.1}") } else { format!("{d:.0}") }),
        None => if thermal { "N/A".into() } else { "—".into() },
    };
    let (ox, oy) = (x0, py);
    ink.fill(PAPER, ox, oy, w, ph);
    ink.frame(RULE, ox, oy, w, ph, 1.0);
    ink.text("현재 상태", UI, 13.0, FG, ox + left / 2.0, oy + header / 2.0, left, Align::Center);
    ink.text(&format!("조회     {time}"), UI, 13.0, FG, ox + end + right / 2.0, oy + header / 2.0, right, Align::Center);
    for i in (0..=60).step_by(2) {
        let gx = ox + left + i as f64 * span / 60.0;
        let major = i % 10 == 0;
        if major {
            ink.text(&(i - 60).to_string(), UI, 12.0, FG, gx, oy + header / 2.0, 40.0, Align::Center);
        }
        ink.line(gx, oy + header, gx, oy + ph - foot, if major { RULE } else { SHADE }, if major { 1.0 } else { 0.65 });
    }
    let mut y = oy + header;
    for row in &rows {
        let mid = y + height / 2.0;
        ink.line(ox + 5.0, y, ox + w - 5.0, y, RULE, 1.0);
        ink.fill(row.ink, ox + 5.0, y + 1.0, 4.0, height - 1.0);
        ink.text(&row.name, DISPLAY, if compact { 14.0 } else { 18.0 }, row.ink, ox + 16.0, mid - 21.0, left - 21.0, Align::Left);
        ink.text(&row.note, UI, 13.0, FG, ox + 16.0, mid + 6.0, left - 21.0, Align::Left);
        ink.text(&row.info, UI, 13.0, FG, ox + 16.0, mid + 27.0, left - 21.0, Align::Left);
        ink.text(&value(row.values[index]), DISPLAY, if compact { 19.0 } else { 30.0 }, row.ink, ox + w - 17.0, mid - 10.0, right, Align::Right);
        ink.text(&format!("현재  {}", value(row.values[60])), UI, if compact { 11.0 } else { 13.0 }, FG, ox + w - 17.0, mid + 18.0, right, Align::Right);
        let bottom = y + height - 11.0;
        let fy = |v: f64| bottom - (v / top).clamp(0.0, 1.0) * (height - 22.0);
        let fx = |i: usize| ox + left + i as f64 * span / 60.0;
        ink.line(ox + left, mid, ox + end, mid, SHADE, 0.65);
        let mut empty = true;
        let mut i = 0;
        while i < row.values.len() {
            let Some(first) = row.values[i] else {
                i += 1;
                continue;
            };
            empty = false;
            let start = i;
            let mut run = vec![(fx(i), fy(first))];
            while i + 1 < row.values.len()
                && let Some(v) = row.values[i + 1]
            {
                i += 1;
                run.push((fx(i), fy(v)));
            }
            let mut area = run.clone();
            area.push((fx(i), bottom));
            area.push((fx(start), bottom));
            ink.polygon(&area, row.ink, 23); // opacity .09
            if start == i {
                ink.ellipse(fx(i) - 2.0, fy(first) - 2.0, 4.0, 4.0, row.ink);
            } else {
                ink.polyline(&run, row.ink, 2.0, false);
            }
            i += 1;
        }
        if empty {
            ink.text("측정 기록 없음", UI, 13.0, FG, ox + left + span / 2.0, mid, span, Align::Center);
        }
        ink.line(ox + cursor, y, ox + cursor, y + height, FG, 1.0);
        if let Some(v) = row.values[index] {
            let (cx, cy) = (ox + cursor, fy(v));
            ink.ellipse(cx - 5.5, cy - 5.5, 11.0, 11.0, PAPER);
            ink.ellipse(cx - 3.5, cy - 3.5, 7.0, 7.0, row.ink);
        }
        y += height;
    }
    ink.line(ox + 5.0, y, ox + w - 5.0, y, RULE, 1.0);
    let top_text = if top.fract() == 0.0 { format!("{top:.0}") } else { format!("{:.1}", top).trim_end_matches('0').trim_end_matches('.').to_string() };
    ink.text(
        &format!("0 – {top_text} {unit}   동일 눈금   ·   {}", if thermal { "PawnIO" } else { "NVML" }),
        UI,
        12.0,
        FG,
        ox + 17.0,
        oy + ph - foot / 2.0,
        w / 2.0,
        Align::Left,
    );
    ink.text("같은 시점을 클릭하거나 ← → 로 이동", UI, 12.0, FG, ox + w - 16.0, oy + ph - foot / 2.0, w / 2.0 - 20.0, Align::Right);
    // a click picks the nearest second
    for i in 0..=60u8 {
        let cx = ox + left + i as f64 * span / 60.0;
        let half = span / 120.0;
        let (l, r) = if i == 0 { (ox, cx + half) } else if i == 60 { (cx - half, ox + w) } else { (cx - half, cx + half) };
        ink.hit(l, oy + header, r - l, ph - header - foot, Hit::TrendAt(i));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scale_follows_iron() {
        assert_eq!(nice_ceiling(0.0, 4.0, 4.0), 4.0);
        assert_eq!(nice_ceiling(9.3, 4.0, 4.0), 12.0);
        assert_eq!(nice_ceiling(260.0, 50.0, 100.0), 300.0);
    }

    #[test]
    fn slots_put_the_newest_last() {
        let s: crate::model::Series = [Some(1.0), None, Some(3.0)].into_iter().collect();
        let v = slots(Some(&s));
        assert_eq!(v.len(), 61);
        assert_eq!(&v[58..], &[Some(1.0), None, Some(3.0)]);
        assert!(v[..58].iter().all(|v| v.is_none()));
    }
}

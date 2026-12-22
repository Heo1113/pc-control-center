//! IRON's warnings (Alerts.cs): a GPU at or over the temperature limit, and the WireView pin warning that latches only
//! after three consecutive distinct measurements with a pin at or over the current limit. Display only: nothing here
//! changes how the hardware behaves.

use crate::model::SourceState;

pub const PIN_LATCH_READINGS: usize = 3;
pub const APPROACHING_SHARE: f64 = 0.72;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PinLevel {
    Inactive,
    Normal,
    Approaching,
    Over,
}

pub fn is_hot(temperature_c: Option<f64>, limit_c: f64) -> bool {
    temperature_c.is_some_and(|t| t >= limit_c)
}

pub fn pin_level(current_a: f64, limit_a: f64, active: bool) -> PinLevel {
    if !active {
        PinLevel::Inactive
    } else if current_a >= limit_a {
        PinLevel::Over
    } else if current_a >= limit_a * APPROACHING_SHARE {
        PinLevel::Approaching
    } else {
        PinLevel::Normal
    }
}

/// How a new pin reading relates to the last counted one.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PinStep {
    /// The same measurement again (a window tick re-showing it): adds nothing.
    Same,
    /// The next measurement in sequence.
    Next,
    /// A gap or an unknown sequence: the count starts again.
    Restart,
}

impl PinStep {
    /// From the measurement ids (the source's measurement count): only exactly one more continues the run.
    pub fn between(last: Option<i64>, now: Option<i64>) -> PinStep {
        match (last, now) {
            (Some(a), Some(b)) if a == b => PinStep::Same,
            (Some(a), Some(b)) if b == a + 1 => PinStep::Next,
            _ => PinStep::Restart,
        }
    }
}

#[derive(Default, Debug)]
pub struct PinMonitor {
    over_readings: usize,
    pub alert: bool,
}

impl PinMonitor {
    pub fn over_readings(&self) -> usize {
        self.over_readings
    }

    /// The pin warning decided on the run of consecutive measurements the provider saw (oldest first). None = no run
    /// provided (the warning clears).
    pub fn evaluate_run(&mut self, run: Option<&[Vec<f64>]>, limit_a: f64, latest: Option<&[f64]>) {
        let Some(run) = run else {
            self.reset();
            return;
        };
        if run.last().is_none_or(|r| r.is_empty()) {
            self.over_readings = 0;
            self.alert = self.alert && latest.is_some_and(|p| p.len() == 6 && p.iter().any(|a| *a >= limit_a));
            return;
        }
        let trailing = run.iter().rev().take_while(|r| !r.is_empty() && r.iter().any(|a| *a >= limit_a)).count();
        if trailing == 0 {
            self.reset();
            return;
        }
        self.over_readings = trailing.min(PIN_LATCH_READINGS);
        if self.over_readings >= PIN_LATCH_READINGS {
            self.alert = true;
        }
    }

    /// One pin reading at a time (no run from the provider).
    pub fn add(&mut self, pins: Option<&[f64]>, limit_a: f64, step: PinStep) {
        let Some(pins) = pins.filter(|p| !p.is_empty()) else {
            self.reset();
            return;
        };
        if !pins.iter().any(|a| *a >= limit_a) {
            self.over_readings = 0;
            self.alert = false;
            return;
        }
        self.over_readings = match step {
            PinStep::Next => (self.over_readings + 1).min(PIN_LATCH_READINGS),
            PinStep::Restart => 1,
            PinStep::Same => self.over_readings,
        };
        if self.over_readings >= PIN_LATCH_READINGS {
            self.alert = true;
        }
    }

    pub fn reset(&mut self) {
        self.over_readings = 0;
        self.alert = false;
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Phase {
    Ready,
    Initializing,
    NoDevice,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StatusKind {
    Online,
    Alert,
    Disconnected,
    Loading,
}

pub struct Status {
    pub kind: StatusKind,
    pub text: &'static str,
    pub short: &'static str,
}

pub fn status(phase: Phase, any_gpu_hot: bool, pin_alert: bool) -> Status {
    let s = |kind, text, short| Status { kind, text, short };
    match phase {
        Phase::Initializing => s(StatusKind::Loading, "센서 초기화 중...", "초기화 중..."),
        Phase::NoDevice => s(StatusKind::Disconnected, "GPU 미연결", "미연결"),
        Phase::Ready if pin_alert && any_gpu_hot => s(StatusKind::Alert, "핀 불균형 · GPU 온도 주의", "핀 · 온도 주의"),
        Phase::Ready if pin_alert => s(StatusKind::Alert, "핀 불균형 주의", "핀 주의"),
        Phase::Ready if any_gpu_hot => s(StatusKind::Alert, "GPU 온도 주의", "온도 주의"),
        Phase::Ready => s(StatusKind::Online, "정상", "정상"),
    }
}

/// MonitorSession.TrayStatus: the dot on the notification area icon.
pub fn tray_status(status: StatusKind, signal: SourceState) -> StatusKind {
    match signal {
        _ if status == StatusKind::Alert => StatusKind::Alert,
        SourceState::Offline | SourceState::Unavailable | SourceState::Off => StatusKind::Disconnected,
        SourceState::Stale | SourceState::Partial | SourceState::Connecting => StatusKind::Loading,
        SourceState::Live | SourceState::Synthetic => status,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hot_and_pin_levels() {
        assert!(is_hot(Some(72.0), 72.0));
        assert!(!is_hot(None, 72.0));
        assert_eq!(pin_level(7.0, 7.0, true), PinLevel::Over);
        assert_eq!(pin_level(5.04, 7.0, true), PinLevel::Approaching);
        assert_eq!(pin_level(5.0, 7.0, true), PinLevel::Normal);
        assert_eq!(pin_level(9.0, 7.0, false), PinLevel::Inactive);
    }

    #[test]
    fn the_pin_warning_needs_three_consecutive_distinct_measurements() {
        let over = vec![4.0, 7.5, 4.0, 4.0, 4.0, 4.0];
        let mut m = PinMonitor::default();
        m.add(Some(&over), 7.0, PinStep::Restart);
        m.add(Some(&over), 7.0, PinStep::Same); // the same measurement shown again
        m.add(Some(&over), 7.0, PinStep::Next);
        assert!(!m.alert);
        m.add(Some(&over), 7.0, PinStep::Next);
        assert!(m.alert);
        m.add(Some(&[4.0; 6]), 7.0, PinStep::Next);
        assert!(!m.alert, "clears at once when no pin is over");
        m.add(Some(&over), 7.0, PinStep::Next);
        m.add(Some(&over), 7.0, PinStep::Restart); // a gap restarts the count
        m.add(Some(&over), 7.0, PinStep::Next);
        assert!(!m.alert);
        m.add(None, 7.0, PinStep::Next);
        assert_eq!(m.over_readings(), 0);
        assert_eq!(PinStep::between(Some(4), Some(5)), PinStep::Next);
        assert_eq!(PinStep::between(Some(4), Some(7)), PinStep::Restart);
        assert_eq!(PinStep::between(None, Some(1)), PinStep::Restart);
    }

    #[test]
    fn a_provided_run_decides_on_its_own() {
        let over = vec![7.5, 1.0, 1.0, 1.0, 1.0, 1.0];
        let ok = vec![1.0; 6];
        let mut m = PinMonitor::default();
        m.evaluate_run(Some(&[ok.clone(), over.clone(), over.clone()]), 7.0, None);
        assert!(!m.alert);
        assert_eq!(m.over_readings(), 2);
        m.evaluate_run(Some(&[over.clone(), over.clone(), over.clone()]), 7.0, None);
        assert!(m.alert);
        // the run broke (empty), the latest pins still over: the latch holds
        m.evaluate_run(Some(&[vec![]]), 7.0, Some(&over));
        assert!(m.alert);
        m.evaluate_run(Some(&[vec![]]), 7.0, Some(&ok));
        assert!(!m.alert);
        m.evaluate_run(None, 7.0, None);
        assert!(!m.alert);
    }

    #[test]
    fn the_tray_dot_follows_the_signal() {
        assert_eq!(tray_status(StatusKind::Alert, SourceState::Offline), StatusKind::Alert);
        assert_eq!(tray_status(StatusKind::Online, SourceState::Live), StatusKind::Online);
        assert_eq!(tray_status(StatusKind::Online, SourceState::Partial), StatusKind::Loading);
        assert_eq!(tray_status(StatusKind::Online, SourceState::Unavailable), StatusKind::Disconnected);
    }

    #[test]
    fn status_text_follows_the_priority() {
        assert_eq!(status(Phase::Ready, true, true).text, "핀 불균형 · GPU 온도 주의");
        assert_eq!(status(Phase::Ready, false, false).kind, StatusKind::Online);
        assert_eq!(status(Phase::NoDevice, true, true).short, "미연결");
    }
}

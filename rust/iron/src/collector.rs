//! Sampling on a thread of its own, so a slow counter read (the GPU engine counter has thousands of instances) never
//! stalls the window. The thread owns the sensors (NVML and PDH handles never cross threads), sends each sample over a
//! channel and posts a message so the window picks it up. Every second while the window shows, every 5 s while hidden
//! (then without the process table).

use crate::model::{demo, Snapshot};
use crate::sensors::{SensorOptions, Sensors};
use std::sync::mpsc::{channel, Receiver};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

pub const SHOWN_EVERY: Duration = Duration::from_secs(1);
pub const HIDDEN_EVERY: Duration = Duration::from_secs(5);
/// A sample asked for sooner than this after the last one waits: CPU % over a few milliseconds would be noise.
const MIN_GAP: Duration = Duration::from_millis(500);

struct State {
    shown: bool,
    kick: bool,
    stop: bool,
    /// The period while shown (the refresh setting).
    every: Duration,
}

struct Shared {
    state: Mutex<State>,
    wake: Condvar,
}

pub struct Collector {
    shared: Arc<Shared>,
    rx: Receiver<Snapshot>,
    thread: Option<JoinHandle<()>>,
}

impl Collector {
    /// Starts sampling (synthetic data with `demo_mode`). `notify` runs on the sampling thread after each sample.
    pub fn start(demo_mode: bool, shown: bool, options: SensorOptions, notify: impl Fn() + Send + 'static) -> Collector {
        let shared = Arc::new(Shared { state: Mutex::new(State { shown, kick: false, stop: false, every: SHOWN_EVERY }), wake: Condvar::new() });
        let (tx, rx) = channel();
        let s = Arc::clone(&shared);
        let thread = std::thread::Builder::new()
            .name("sampler".into())
            .stack_size(256 * 1024)
            .spawn(move || {
                let mut sensors = (!demo_mode).then(|| Sensors::new(&options));
                let mut tick = 0u64;
                loop {
                    let shown = s.state.lock().map(|st| st.shown).unwrap_or(false);
                    let last = Instant::now();
                    let snap = match &mut sensors {
                        Some(sensors) => sensors.sample(shown),
                        None => demo(tick),
                    };
                    tick += 1;
                    if tx.send(snap).is_err() {
                        return;
                    }
                    notify();
                    let Ok(mut st) = s.state.lock() else { return };
                    loop {
                        if st.stop {
                            return;
                        }
                        let every = if st.shown { st.every } else { HIDDEN_EVERY };
                        let due = if st.kick { last + MIN_GAP } else { last + every };
                        let now = Instant::now();
                        if now >= due {
                            st.kick = false;
                            break;
                        }
                        st = match s.wake.wait_timeout(st, due - now) {
                            Ok((st, _)) => st,
                            Err(_) => return,
                        };
                    }
                }
            })
            .expect("the sampling thread starts");
        Collector { shared, rx, thread: Some(thread) }
    }

    /// The window was shown or hidden. Shown: a sample with the process table right away (at most MIN_GAP late).
    pub fn set_shown(&self, shown: bool) {
        if let Ok(mut st) = self.shared.state.lock() {
            st.kick |= shown && !st.shown;
            st.shown = shown;
        }
        self.shared.wake.notify_all();
    }

    /// The period while shown (IRON's "화면 갱신 주기"; the hidden period stays 5 s).
    pub fn set_interval(&self, every: Duration) {
        if let Ok(mut st) = self.shared.state.lock() {
            st.every = every.max(MIN_GAP);
        }
        self.shared.wake.notify_all();
    }

    /// The samples that arrived since the last call, oldest first.
    pub fn take(&self) -> Vec<Snapshot> {
        self.rx.try_iter().collect()
    }
}

impl Drop for Collector {
    fn drop(&mut self) {
        if let Ok(mut st) = self.shared.state.lock() {
            st.stop = true;
        }
        self.shared.wake.notify_all();
        // the thread drops the sensors on its way out (NVML shutdown, counters closed)
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

//! Memory baseline only (tools/memory-baseline/README.md): a Rust window drawn by egui on the GPU (wgpu, with AccessKit
//! for screen readers as IRON needs), with a heading, a one-second text and a 60-point line. It shows what a Rust UI
//! framework adds on top of the bare Win32 floor of `rust-tray`. No tray icon (egui has none).
#![windows_subsystem = "windows"]

use eframe::egui;
use std::time::{Duration, Instant};

struct Baseline {
    started: Instant,
    history: Vec<f32>,
    last: u64,
}

impl eframe::App for Baseline {
    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ticks = self.started.elapsed().as_secs();
        if ticks != self.last {
            self.last = ticks;
            self.history.push(((ticks as f32) * 0.7).sin() * 0.5 + 0.5);
            if self.history.len() > 60 {
                self.history.remove(0);
            }
        }

        egui::CentralPanel::default().show(ui, |ui| {
            ui.heading("egui baseline");
            ui.label(format!("tick {ticks}"));
            let (rect, _) = ui.allocate_exact_size(egui::vec2(560.0, 160.0), egui::Sense::hover());
            let n = self.history.len().max(2) as f32 - 1.0;
            let points: Vec<egui::Pos2> = self
                .history
                .iter()
                .enumerate()
                .map(|(i, v)| egui::pos2(rect.left() + rect.width() * i as f32 / n, rect.bottom() - rect.height() * v))
                .collect();
            ui.painter().add(egui::Shape::line(points, egui::Stroke::new(2.0, egui::Color32::from_rgb(239, 128, 60))));
        });
        // one repaint per second, like IRON's UI timer (egui otherwise repaints only on input)
        ui.ctx().request_repaint_after(Duration::from_secs(1));
    }
}

fn main() -> eframe::Result {
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default().with_inner_size([640.0, 400.0]).with_title("egui baseline"),
        ..Default::default()
    };
    eframe::run_native(
        "egui baseline",
        options,
        Box::new(|_cc| Ok(Box::new(Baseline { started: Instant::now(), history: Vec::new(), last: u64::MAX }))),
    )
}

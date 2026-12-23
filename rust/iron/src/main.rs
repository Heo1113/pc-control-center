//! IRON in Rust: the port of the WPF IRON (src/Iron.App) to a native Win32 program, in progress (docs/IRON_RUST_PORT.md).
//! CPU, RAM, NVIDIA GPUs (NVML) and the processes holding GPU memory per adapter (WDDM counters, IRON's rules), in one
//! window and a notification area icon. Plain GDI drawing and no GPU rendering, so the viewer itself takes no VRAM from
//! local AI workloads.
//!
//!   iron.exe                      window and tray icon, 1 s updates (5 s while hidden, without the process table)
//!   iron.exe --tray | --minimized start hidden in the notification area
//!   iron.exe --demo               synthetic data (title says so), for screens without an NVIDIA GPU
//!   iron.exe --source mock        the same as --demo (IRON's option)
//!   iron.exe --tab processes      start on a tab (overview, processes, trends, power, devices, settings)
//!   iron.exe --layout half        start layout for this run (viewer, half, full)
//!   iron.exe --settings-dir DIR   keep settings.json in DIR
//!   iron.exe --external-devices on|off   show or hide the power and devices tabs for this run
//!   iron.exe --exit-after N                       smoke test: run as usual, close after N s, report faults on stderr
//!   iron.exe --screenshot F.bmp [--tab T [--diagnostics] | --popup] [--hover X,Y] [--size 1100x820] [--dpi 96]   draw once to a BMP file and exit (no window)
#![windows_subsystem = "windows"]
#![cfg_attr(not(windows), allow(dead_code))]

#[cfg(windows)]
mod collector;
#[cfg(windows)]
mod disks;
mod flux;
mod identity;
#[cfg(windows)]
mod identity_win;
mod linebreak;
mod matrix;
mod model;
mod numeric;
mod pawnio;
mod power;
#[cfg(windows)]
mod acc;
mod alerts;
mod procview;
mod settings;
mod storage;
#[cfg_attr(not(windows), allow(dead_code))]
mod trayicon;
mod ui;
#[cfg(windows)]
mod ink;
#[cfg(windows)]
mod instruments;
#[cfg(windows)]
mod pages;
#[cfg(windows)]
mod paint;
#[cfg(windows)]
mod pane;
#[cfg(windows)]
mod shell;
#[cfg(windows)]
mod timeline;
#[cfg(windows)]
mod tips;
#[cfg(windows)]
mod tray;
#[cfg(windows)]
mod screens;
#[cfg(windows)]
mod sensors;
mod wddm;
#[cfg(windows)]
mod win;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Layout {
    /// 1,100 × 820 DIP, centered on the work area (smaller when the work area is).
    #[default]
    Viewer,
    /// The left half of the work area.
    Half,
    /// Maximized.
    Full,
}

#[derive(Debug, Default, PartialEq)]
pub struct Options {
    pub tray: bool,
    pub demo: bool,
    pub screenshot: Option<String>,
    pub size: (i32, i32),
    pub dpi: u32,
    pub tab: Option<ui::Tab>,
    pub layout: Option<Layout>,
    pub settings_dir: Option<String>,
    pub external_devices: Option<bool>,
    /// Screenshot the tray popup in place of the window.
    pub popup: bool,
    /// Screenshot with the settings' diagnostics open.
    pub diagnostics: bool,
    /// Screenshot with the pointer resting at this DIP: the highlight and the tooltip there.
    pub hover: Option<(i32, i32)>,
    /// `--cpu-pawnio`: the Ryzen's Tctl/Tdie and package power through PawnIO (administrator; IRON-DIMM.cmd).
    pub cpu_pawnio: bool,
    /// `--ram-pawnio N`: also N DIMM temperatures (1–4; implies --cpu-pawnio).
    pub ram_dimms: usize,
    /// Smoke test: close the window after this many seconds and exit 0; faults are written to stderr.
    pub exit_after: Option<u32>,
}

pub fn parse(args: &[String]) -> Result<Options, String> {
    let mut o = Options { size: (1100, 820), dpi: 96, ..Options::default() };
    let mut it = args.iter();
    while let Some(a) = it.next() {
        let mut next = |what: &str| it.next().cloned().ok_or(format!("{a} needs {what}"));
        match a.to_ascii_lowercase().as_str() {
            "--tray" | "--minimized" => o.tray = true,
            "--demo" => o.demo = true,
            "--source" => match next("real|mock")?.to_ascii_lowercase().as_str() {
                "real" => o.demo = false,
                "mock" => o.demo = true,
                v => return Err(format!("--source {v}: real or mock")),
            },
            "--tab" => {
                let v = next("a tab")?;
                o.tab = Some(ui::Tab::from_key(&v).ok_or(format!("--tab {v}: overview|processes|trends|power|devices|settings"))?);
            }
            "--layout" => {
                o.layout = Some(match next("viewer|half|full")?.to_ascii_lowercase().as_str() {
                    "viewer" => Layout::Viewer,
                    "half" => Layout::Half,
                    "full" => Layout::Full,
                    v => return Err(format!("--layout {v}: viewer, half or full")),
                })
            }
            "--settings-dir" => o.settings_dir = Some(next("a folder")?).filter(|d| !d.is_empty()),
            "--external-devices" => {
                o.external_devices = Some(match next("on|off")?.to_ascii_lowercase().as_str() {
                    "on" => true,
                    "off" => false,
                    v => return Err(format!("--external-devices {v}: on or off")),
                })
            }
            "--screenshot" => o.screenshot = Some(next("a file")?),
            "--popup" => o.popup = true,
            "--diagnostics" => o.diagnostics = true,
            "--hover" => {
                let v = next("X,Y")?;
                let (x, y) = v.split_once(',').ok_or("--hover needs X,Y")?;
                o.hover = Some((x.parse().map_err(|_| "bad --hover")?, y.parse().map_err(|_| "bad --hover")?));
            }
            // the WPF IRON-DIMM.cmd passes "off"; there is no HWiNFO reader here to switch on
            "--hwinfo-url" => {
                if !next("off")?.eq_ignore_ascii_case("off") {
                    return Err("--hwinfo-url: only off (this IRON does not read HWiNFO)".into());
                }
            }
            "--cpu-pawnio" => o.cpu_pawnio = true,
            "--ram-pawnio" => {
                let v: usize = next("1..4")?.parse().map_err(|_| "--ram-pawnio needs 1..4")?;
                if !(1..=4).contains(&v) {
                    return Err("--ram-pawnio out of range (1..4)".into());
                }
                (o.cpu_pawnio, o.ram_dimms) = (true, v);
            }
            "--exit-after" => {
                let v: u32 = next("seconds")?.parse().map_err(|_| "bad --exit-after")?;
                if !(1..=3600).contains(&v) {
                    return Err("--exit-after out of range (1..3600)".into());
                }
                o.exit_after = Some(v);
            }
            "--size" => {
                let v = next("WxH")?;
                let (w, h) = v.split_once('x').ok_or("--size needs WxH")?;
                o.size = (w.parse().map_err(|_| "bad --size")?, h.parse().map_err(|_| "bad --size")?);
                if o.size.0 < 200 || o.size.1 < 200 || o.size.0 > 8000 || o.size.1 > 8000 {
                    return Err("--size out of range (200..8000)".into());
                }
            }
            "--dpi" => {
                o.dpi = next("a number")?.parse().map_err(|_| "bad --dpi")?;
                if !(48..=480).contains(&o.dpi) {
                    return Err("--dpi out of range (48..480)".into());
                }
            }
            other => return Err(format!("unknown option {other}")),
        }
    }
    Ok(o)
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let options = match parse(&args) {
        Ok(o) => o,
        Err(e) => {
            eprintln!("iron: {e}");
            std::process::exit(2);
        }
    };
    #[cfg(windows)]
    std::process::exit(win::run(options));
    #[cfg(not(windows))]
    {
        let _ = options;
        eprintln!("iron runs on Windows only");
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(s: &str) -> Vec<String> {
        s.split_whitespace().map(String::from).collect()
    }

    #[test]
    fn options_parse() {
        assert_eq!(parse(&args("")).unwrap(), Options { size: (1100, 820), dpi: 96, ..Options::default() });
        let o = parse(&args("--source mock --tab Processes --layout half --settings-dir s --external-devices on --minimized")).unwrap();
        assert!(o.demo && o.tray);
        assert_eq!((o.tab, o.layout, o.settings_dir.as_deref(), o.external_devices), (Some(ui::Tab::Processes), Some(Layout::Half), Some("s"), Some(true)));
        assert!(parse(&args("--source fake")).is_err());
        assert!(parse(&args("--tab nowhere")).is_err());
        let o = parse(&args("--tray --demo --screenshot a.bmp --size 800x600 --dpi 144")).unwrap();
        assert!(o.tray && o.demo);
        assert_eq!((o.screenshot.as_deref(), o.size, o.dpi), (Some("a.bmp"), (800, 600), 144));
        assert!(parse(&args("--size 10x10")).is_err());
        assert!(parse(&args("--dpi")).is_err());
        assert!(parse(&args("--bogus")).is_err());
        assert_eq!(parse(&args("--exit-after 20")).unwrap().exit_after, Some(20));
        assert!(parse(&args("--exit-after 0")).is_err());
    }
}

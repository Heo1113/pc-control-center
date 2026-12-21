//! IRON in Rust: the port of the WPF IRON (src/Iron.App) to a native Win32 program, in progress (docs/IRON_RUST_PORT.md).
//! CPU, RAM, NVIDIA GPUs (NVML) and the processes holding GPU memory per adapter (WDDM counters, IRON's rules), in one
//! window and a notification area icon. Plain GDI drawing and no GPU rendering, so the viewer itself takes no VRAM from
//! local AI workloads.
//!
//!   iron.exe                      window and tray icon, 1 s updates (5 s while hidden, without the process table)
//!   iron.exe --tray               start hidden in the notification area
//!   iron.exe --demo               synthetic data (title says so), for screens without an NVIDIA GPU
//!   iron.exe --screenshot F.bmp [--size 1100x760] [--dpi 96]   draw once to a BMP file and exit (no window)
#![windows_subsystem = "windows"]
#![cfg_attr(not(windows), allow(dead_code))]

#[cfg(windows)]
mod collector;
mod model;
#[cfg(windows)]
mod paint;
#[cfg(windows)]
mod sensors;
mod wddm;
#[cfg(windows)]
mod win;

#[derive(Debug, Default, PartialEq)]
pub struct Options {
    pub tray: bool,
    pub demo: bool,
    pub screenshot: Option<String>,
    pub size: (i32, i32),
    pub dpi: u32,
}

pub fn parse(args: &[String]) -> Result<Options, String> {
    let mut o = Options { size: (1100, 760), dpi: 96, ..Options::default() };
    let mut it = args.iter();
    while let Some(a) = it.next() {
        match a.as_str() {
            "--tray" => o.tray = true,
            "--demo" => o.demo = true,
            "--screenshot" => o.screenshot = Some(it.next().ok_or("--screenshot needs a file")?.clone()),
            "--size" => {
                let v = it.next().ok_or("--size needs WxH")?;
                let (w, h) = v.split_once('x').ok_or("--size needs WxH")?;
                o.size = (w.parse().map_err(|_| "bad --size")?, h.parse().map_err(|_| "bad --size")?);
                if o.size.0 < 200 || o.size.1 < 200 || o.size.0 > 8000 || o.size.1 > 8000 {
                    return Err("--size out of range (200..8000)".into());
                }
            }
            "--dpi" => {
                o.dpi = it.next().ok_or("--dpi needs a number")?.parse().map_err(|_| "bad --dpi")?;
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
        assert_eq!(parse(&args("")).unwrap(), Options { size: (1100, 760), dpi: 96, ..Options::default() });
        let o = parse(&args("--tray --demo --screenshot a.bmp --size 800x600 --dpi 144")).unwrap();
        assert!(o.tray && o.demo);
        assert_eq!((o.screenshot.as_deref(), o.size, o.dpi), (Some("a.bmp"), (800, 600), 144));
        assert!(parse(&args("--size 10x10")).is_err());
        assert!(parse(&args("--dpi")).is_err());
        assert!(parse(&args("--bogus")).is_err());
    }
}

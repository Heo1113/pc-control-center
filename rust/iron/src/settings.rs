//! What IRON remembers between runs: settings.json with the WPF IRON's schema (IronSettings, camelCase, schema 1), so
//! the same file can be read by either. Unknown keys are kept and written back. Writes are atomic (temp file, then
//! rename). A file that cannot be read is kept aside, never overwritten.
//!
//! During the port the Rust IRON keeps its own folder (%LOCALAPPDATA%\IRON-Rust) so it never writes the file the WPF
//! IRON is using; on its first start it copies the WPF settings from %LOCALAPPDATA%\IRON (read only there).

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::path::{Path, PathBuf};

pub const SCHEMA: i64 = 1;
pub const FILE: &str = "settings.json";
pub const ALL: &str = "전체";

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Settings {
    pub schema_version: i64,
    pub flux_enabled: bool,
    pub close_to_tray: bool,
    pub gpu_temperature_limit_c: f64,
    pub pin_current_limit_a: f64,
    pub tariff_krw_per_kwh: Option<f64>,
    pub refresh_interval_ms: f64,
    pub half_width: bool,
    pub start_maximized: bool,
    pub last_tab: String,
    pub process_filter: String,
    pub show_software_adapter: bool,
    pub show_external_devices: bool,
    /// Keys this version does not know, written back unchanged.
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

impl Default for Settings {
    fn default() -> Self {
        Settings {
            schema_version: SCHEMA,
            flux_enabled: false,
            close_to_tray: true,
            gpu_temperature_limit_c: 72.0,
            pin_current_limit_a: 7.0,
            tariff_krw_per_kwh: None,
            refresh_interval_ms: 1000.0,
            half_width: false,
            start_maximized: false,
            last_tab: "overview".into(),
            process_filter: ALL.into(),
            show_software_adapter: false,
            show_external_devices: false,
            extra: Map::new(),
        }
    }
}

/// Ranges the settings screen allows (NumericSetting); a value outside is clamped on load.
pub const GPU_LIMIT_RANGE: (f64, f64) = (55.0, 95.0);
pub const PIN_LIMIT_RANGE: (f64, f64) = (4.0, 9.0);
pub const REFRESH_RANGE: (f64, f64) = (500.0, 5000.0);
pub const TARIFF_MAX: f64 = 2000.0;

impl Settings {
    fn clamp(&mut self) {
        let c = |v: f64, (lo, hi): (f64, f64), d: f64| if v.is_finite() { v.clamp(lo, hi) } else { d };
        self.gpu_temperature_limit_c = c(self.gpu_temperature_limit_c, GPU_LIMIT_RANGE, 72.0);
        self.pin_current_limit_a = c(self.pin_current_limit_a, PIN_LIMIT_RANGE, 7.0);
        self.refresh_interval_ms = c(self.refresh_interval_ms, REFRESH_RANGE, 1000.0);
        self.tariff_krw_per_kwh = self.tariff_krw_per_kwh.filter(|t| t.is_finite() && *t >= 0.0).map(|t| t.min(TARIFF_MAX));
    }

    pub fn to_json(&self) -> String {
        serde_json::to_string_pretty(self).unwrap_or_default()
    }
}

pub struct Loaded {
    pub settings: Settings,
    /// Things the user should know (a newer schema, a file kept aside).
    pub notes: Vec<String>,
}

pub struct Store {
    pub dir: PathBuf,
}

impl Store {
    pub fn path(&self) -> PathBuf {
        self.dir.join(FILE)
    }

    /// Reads the file; a missing file gives the defaults (or `import` when given and readable); a broken one gives the
    /// defaults and is renamed aside.
    pub fn load(&self, import: Option<&Path>) -> Loaded {
        let path = self.path();
        let mut notes = Vec::new();
        let text = match std::fs::read_to_string(&path) {
            Ok(t) => t,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                if let Some(Ok(t)) = import.map(std::fs::read_to_string)
                    && let Ok(mut s) = parse(&t)
                {
                    s.clamp();
                    notes.push(format!("기존 IRON 설정을 가져왔습니다 ({}). 원래 파일은 바꾸지 않습니다.", import.map(|p| p.display().to_string()).unwrap_or_default()));
                    return Loaded { settings: s, notes };
                }
                return Loaded { settings: Settings::default(), notes };
            }
            Err(e) => {
                notes.push(format!("설정 파일을 읽지 못해 기본값을 사용합니다 ({e})."));
                return Loaded { settings: Settings::default(), notes };
            }
        };
        match parse(&text) {
            Ok(mut s) => {
                if s.schema_version > SCHEMA {
                    notes.push(format!("설정 파일이 더 새 버전(스키마 {})에서 저장되었습니다. 알 수 없는 항목은 저장할 때 보존합니다.", s.schema_version));
                }
                s.clamp();
                Loaded { settings: s, notes }
            }
            Err(e) => {
                let aside = self.dir.join(format!("settings.corrupt-{}.json", stamp()));
                let kept = std::fs::rename(&path, &aside).is_ok();
                notes.push(format!(
                    "설정 파일을 읽지 못해 기본값을 사용합니다 ({e}). 원래 파일은 {}.",
                    if kept { format!("'{}'로 보관했습니다", aside.file_name().unwrap_or_default().to_string_lossy()) } else { "그대로 두었습니다".into() }
                ));
                Loaded { settings: Settings::default(), notes }
            }
        }
    }

    /// Writes atomically: a temp file in the same folder, then a rename over the old file.
    pub fn save(&self, s: &Settings) -> std::io::Result<()> {
        std::fs::create_dir_all(&self.dir)?;
        let temp = self.dir.join(format!("{FILE}.{}.tmp", std::process::id()));
        let result = std::fs::write(&temp, s.to_json()).and_then(|()| std::fs::rename(&temp, self.path()));
        if result.is_err() {
            let _ = std::fs::remove_file(&temp);
        }
        result
    }
}

/// JSON with comments and trailing commas tolerated, as the WPF reader allows.
fn parse(text: &str) -> Result<Settings, String> {
    let cleaned = strip_comments_and_trailing_commas(text);
    serde_json::from_str::<Settings>(&cleaned).map_err(|e| e.to_string())
}

fn strip_comments_and_trailing_commas(text: &str) -> String {
    let b = text.as_bytes();
    let mut out = String::with_capacity(text.len());
    let mut i = 0;
    let mut in_str = false;
    while i < b.len() {
        let c = b[i];
        if in_str {
            if c == b'\\' && i + 1 < b.len() {
                out.push_str(&text[i..i + 2]);
                i += 2;
                continue;
            }
            if c == b'"' {
                in_str = false;
            }
        } else if c == b'"' {
            in_str = true;
        } else if c == b'/' && b.get(i + 1) == Some(&b'/') {
            while i < b.len() && b[i] != b'\n' {
                i += 1;
            }
            continue;
        } else if c == b'/' && b.get(i + 1) == Some(&b'*') {
            i += 2;
            while i + 1 < b.len() && !(b[i] == b'*' && b[i + 1] == b'/') {
                i += 1;
            }
            i += 2;
            continue;
        } else if c == b',' {
            let rest = text[i + 1..].trim_start();
            if rest.starts_with('}') || rest.starts_with(']') {
                i += 1;
                continue;
            }
        }
        let ch = text[i..].chars().next().expect("in bounds");
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn stamp() -> String {
    let secs = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    secs.to_string()
}

/// %LOCALAPPDATA%\IRON-Rust (this port's own folder) and %LOCALAPPDATA%\IRON\settings.json (the WPF IRON's file, only
/// read to import).
pub fn default_dirs() -> (PathBuf, Option<PathBuf>) {
    match std::env::var_os("LOCALAPPDATA") {
        Some(base) => {
            let base = PathBuf::from(base);
            (base.join("IRON-Rust"), Some(base.join("IRON").join(FILE)))
        }
        None => (PathBuf::from("settings"), None),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("iron-settings-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn the_wpf_schema_round_trips_and_keeps_unknown_keys() {
        let text = r#"{
          // written by a newer IRON
          "schemaVersion": 1, "fluxEnabled": true, "gpuTemperatureLimitC": 80,
          "lastTab": "processes", "processFilter": "RTX 4090", "futureThing": {"a": [1, 2,]},
        }"#;
        let s = parse(text).unwrap();
        assert!(s.flux_enabled && s.close_to_tray);
        assert_eq!((s.gpu_temperature_limit_c, s.last_tab.as_str(), s.process_filter.as_str()), (80.0, "processes", "RTX 4090"));
        let back: Value = serde_json::from_str(&s.to_json()).unwrap();
        assert_eq!(back["futureThing"]["a"][1], 2);
        assert_eq!(back["pinCurrentLimitA"], 7.0);
        assert!(back["tariffKrwPerKwh"].is_null());
    }

    #[test]
    fn a_broken_file_is_kept_aside_and_defaults_are_used() {
        let d = temp_dir("broken");
        std::fs::write(d.join(FILE), "{ not json").unwrap();
        let store = Store { dir: d.clone() };
        let l = store.load(None);
        assert_eq!(l.settings, Settings::default());
        assert!(l.notes[0].contains("보관했습니다"), "{:?}", l.notes);
        assert!(!d.join(FILE).exists());
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn missing_file_imports_wpf_settings_and_saves_atomically() {
        let d = temp_dir("import");
        let wpf = d.join("wpf.json");
        std::fs::write(&wpf, r#"{"closeToTray": false, "gpuTemperatureLimitC": 500}"#).unwrap();
        let store = Store { dir: d.join("rust") };
        let l = store.load(Some(&wpf));
        assert!(!l.settings.close_to_tray);
        assert_eq!(l.settings.gpu_temperature_limit_c, 95.0, "clamped into range");
        store.save(&l.settings).unwrap();
        assert!(store.path().exists());
        assert_eq!(store.load(None).settings, l.settings);
        assert_eq!(std::fs::read_dir(d.join("rust")).unwrap().count(), 1, "no temp file left");
        let _ = std::fs::remove_dir_all(&d);
    }
}

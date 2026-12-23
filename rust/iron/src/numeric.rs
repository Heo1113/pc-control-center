//! IRON's typed numbers (Presentation/NumericSetting.cs): a text is checked as it is typed; a valid value applies at
//! once, anything else says why and keeps the last valid value. The tariff is optional: an empty text means "not set".
//! No Windows calls.

use crate::settings::{GPU_LIMIT_RANGE, PIN_LIMIT_RANGE, REFRESH_RANGE, TARIFF_MAX};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Numeric {
    pub label: &'static str,
    pub unit: &'static str,
    pub min: f64,
    pub max: f64,
    pub default: f64,
    pub decimals: usize,
    pub optional: bool,
}

/// The settings' four numbers, in the order the window keeps their input boxes.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Field {
    Interval,
    PinLimit,
    GpuLimit,
    Tariff,
}

pub const FIELDS: [Field; 4] = [Field::Interval, Field::PinLimit, Field::GpuLimit, Field::Tariff];

impl Field {
    pub fn spec(self) -> Numeric {
        match self {
            Field::Interval => Numeric { label: "화면 갱신 주기", unit: "ms", min: REFRESH_RANGE.0, max: REFRESH_RANGE.1, default: 1000.0, decimals: 0, optional: false },
            Field::PinLimit => Numeric { label: "WireView 핀 전류 UI 주의 기준", unit: "A", min: PIN_LIMIT_RANGE.0, max: PIN_LIMIT_RANGE.1, default: 7.0, decimals: 1, optional: false },
            Field::GpuLimit => Numeric { label: "GPU 온도 UI 주의 기준", unit: "°C", min: GPU_LIMIT_RANGE.0, max: GPU_LIMIT_RANGE.1, default: 72.0, decimals: 0, optional: false },
            Field::Tariff => Numeric { label: "전기요금 단가", unit: "₩/kWh", min: 0.0, max: TARIFF_MAX, default: 0.0, decimals: 0, optional: true },
        }
    }

    pub fn index(self) -> usize {
        FIELDS.iter().position(|f| *f == self).unwrap_or(0)
    }

    /// The value in effect in the settings (None: the tariff is not set).
    pub fn current(self, s: &crate::settings::Settings) -> Option<f64> {
        match self {
            Field::Interval => Some(s.refresh_interval_ms),
            Field::PinLimit => Some(s.pin_current_limit_a),
            Field::GpuLimit => Some(s.gpu_temperature_limit_c),
            Field::Tariff => s.tariff_krw_per_kwh,
        }
    }

    /// The input box's text for the value in effect.
    pub fn text(self, s: &crate::settings::Settings) -> String {
        self.current(s).map_or_else(String::new, |v| self.spec().format(v))
    }
}

impl Numeric {
    pub fn format(&self, v: f64) -> String {
        format!("{v:.*}", self.decimals)
    }

    /// "500~5000 ms".
    pub fn range_text(&self) -> String {
        format!("{}~{}{}", self.format(self.min), self.format(self.max), self.suffix())
    }

    fn suffix(&self) -> String {
        if self.unit.is_empty() { String::new() } else { format!(" {}", self.unit) }
    }

    /// Ok(Some(v)) to apply, Ok(None) for an optional value left empty, Err(why) to keep `current`.
    pub fn validate(&self, text: &str, current: f64) -> Result<Option<f64>, String> {
        let t = text.trim();
        if t.is_empty() {
            return if self.optional { Ok(None) } else { Err(format!("값을 입력하세요 ({}).", self.range_text())) };
        }
        let well_formed = {
            let body = t.strip_prefix(['+', '-']).unwrap_or(t);
            !body.is_empty() && body.chars().all(|c| c.is_ascii_digit() || c == '.') && body.matches('.').count() <= 1 && body != "."
        };
        let parsed = if well_formed { t.parse::<f64>().ok().filter(|v| v.is_finite()) } else { None };
        let Some(v) = parsed else {
            return Err(format!("숫자로 입력하세요 ({}).", self.range_text()));
        };
        let decimals = t.find('.').map_or(0, |d| t.len() - d - 1);
        if decimals > self.decimals {
            return Err(if self.decimals == 0 {
                format!("정수로 입력하세요 ({}).", self.range_text())
            } else {
                format!("소수점 {}자리까지 입력하세요 ({}).", self.decimals, self.range_text())
            });
        }
        if v < self.min || v > self.max {
            return Err(format!("허용 범위 {}를 벗어났습니다. 이전 값 {}{}을(를) 유지합니다.", self.range_text(), self.format(current), self.suffix()));
        }
        Ok(Some(v))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn checks_like_iron() {
        let gpu = Field::GpuLimit.spec();
        assert_eq!(gpu.range_text(), "55~95 °C");
        assert_eq!(gpu.validate("80", 72.0), Ok(Some(80.0)));
        assert_eq!(gpu.validate(" ", 72.0), Err("값을 입력하세요 (55~95 °C).".into()));
        assert_eq!(gpu.validate("8a", 72.0), Err("숫자로 입력하세요 (55~95 °C).".into()));
        assert_eq!(gpu.validate("80.5", 72.0), Err("정수로 입력하세요 (55~95 °C).".into()));
        assert_eq!(gpu.validate("99", 72.0), Err("허용 범위 55~95 °C를 벗어났습니다. 이전 값 72 °C을(를) 유지합니다.".into()));
        let pin = Field::PinLimit.spec();
        assert_eq!(pin.validate("7.25", 7.0), Err("소수점 1자리까지 입력하세요 (4.0~9.0 A).".into()));
        assert_eq!(pin.validate("6.5", 7.0), Ok(Some(6.5)));
        let tariff = Field::Tariff.spec();
        assert_eq!(tariff.validate("", 0.0), Ok(None));
        assert_eq!(tariff.range_text(), "0~2000 ₩/kWh");
    }
}

//! docs/BEHAVIOUR.md 5: EQ parameters, defaults, normalization, RBJ cookbook design and the response curve.

use crate::json::{num, FileObj, FileResult};
use crate::model::Category;
use serde_json::{json, Value};

pub const BAND_COUNT: usize = 10;
pub const FREQUENCY_MIN: f64 = 20.0;
pub const FREQUENCY_MAX: f64 = 20000.0;
pub const GAIN_MIN: f64 = -12.0;
pub const GAIN_MAX: f64 = 12.0;
pub const Q_MIN: f64 = 0.1;
pub const Q_MAX: f64 = 10.0;
pub const TONE_MIN: f64 = -12.0;
pub const TONE_MAX: f64 = 12.0;
pub const PRESET_NAME_MAX: usize = 40;
pub const MAX_USER_PRESETS: usize = 500;
pub const BASS_FREQUENCY: f64 = 100.0;
pub const TREBLE_FREQUENCY: f64 = 8000.0;
pub const VOICE_CLARITY_FREQUENCY: f64 = 3000.0;
pub const VOICE_CLARITY_Q: f64 = 1.0;
pub const SHELF_Q: f64 = 0.7071;
pub const DEFAULT_Q: f64 = 1.41;
pub const DEFAULT_FREQUENCIES: [f64; BAND_COUNT] = [31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0];
pub const RESPONSE_POINTS_MAX: usize = 1024;
pub const RESPONSE_POINTS_DEFAULT: usize = 128;
pub const RESPONSE_SAMPLE_RATE: f64 = 48000.0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FilterType {
    Peaking,
    LowShelf,
    HighShelf,
    LowPass,
    HighPass,
    Notch,
}

impl FilterType {
    pub const ALL: [FilterType; 6] = [Self::Peaking, Self::LowShelf, Self::HighShelf, Self::LowPass, Self::HighPass, Self::Notch];

    /// Declared name, as in settings files.
    pub fn name(self) -> &'static str {
        match self {
            Self::Peaking => "Peaking",
            Self::LowShelf => "LowShelf",
            Self::HighShelf => "HighShelf",
            Self::LowPass => "LowPass",
            Self::HighPass => "HighPass",
            Self::Notch => "Notch",
        }
    }

    /// API name ("lowShelf").
    pub fn wire(self) -> &'static str {
        match self {
            Self::Peaking => "peaking",
            Self::LowShelf => "lowShelf",
            Self::HighShelf => "highShelf",
            Self::LowPass => "lowPass",
            Self::HighPass => "highPass",
            Self::Notch => "notch",
        }
    }

    pub fn parse_api(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|t| t.wire() == s)
    }

    pub fn parse_file(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|t| t.name().eq_ignore_ascii_case(s))
    }
}

fn clamp_or(v: f64, min: f64, max: f64, fallback: f64) -> f64 {
    if v.is_finite() {
        v.clamp(min, max)
    } else {
        fallback
    }
}

fn close(a: f64, b: f64) -> bool {
    (a - b).abs() < 1e-6
}

#[derive(Clone, Debug, PartialEq)]
pub struct EqBand {
    pub enabled: bool,
    pub ty: FilterType,
    /// NaN until set: a band read without a frequency gets its slot's default when normalized.
    pub frequency: f64,
    pub gain: f64,
    pub q: f64,
}

impl EqBand {
    pub fn new(frequency: f64) -> Self {
        EqBand { enabled: true, ty: FilterType::Peaking, frequency, gain: 0.0, q: DEFAULT_Q }
    }

    pub fn normalize(&mut self, index: usize) {
        let fallback = DEFAULT_FREQUENCIES.get(index).copied().unwrap_or(1000.0);
        self.frequency = clamp_or(self.frequency, FREQUENCY_MIN, FREQUENCY_MAX, fallback);
        self.gain = clamp_or(self.gain, GAIN_MIN, GAIN_MAX, 0.0);
        self.q = clamp_or(self.q, Q_MIN, Q_MAX, DEFAULT_Q);
    }

    pub fn value_equals(&self, o: &EqBand) -> bool {
        self.enabled == o.enabled && self.ty == o.ty && close(self.frequency, o.frequency) && close(self.gain, o.gain) && close(self.q, o.q)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct EqValues {
    pub enabled: bool,
    pub preamp: f64,
    pub bass_boost: f64,
    pub treble_boost: f64,
    pub voice_clarity: f64,
    pub limiter: bool,
    pub bands: Vec<EqBand>,
}

impl Default for EqValues {
    fn default() -> Self {
        Self::flat(Category::Channel)
    }
}

impl EqValues {
    /// Flat values of a category; mic values never carry the EQ limiter.
    pub fn flat(category: Category) -> Self {
        EqValues {
            enabled: true,
            preamp: 0.0,
            bass_boost: 0.0,
            treble_boost: 0.0,
            voice_clarity: 0.0,
            limiter: category != Category::Mic,
            bands: DEFAULT_FREQUENCIES.iter().map(|&f| EqBand::new(f)).collect(),
        }
    }

    /// Exactly ten bands, every value finite and in range; mic values have no limiter.
    pub fn normalize(&mut self, category: Category) {
        self.preamp = clamp_or(self.preamp, TONE_MIN, TONE_MAX, 0.0);
        self.bass_boost = clamp_or(self.bass_boost, TONE_MIN, TONE_MAX, 0.0);
        self.treble_boost = clamp_or(self.treble_boost, TONE_MIN, TONE_MAX, 0.0);
        self.voice_clarity = clamp_or(self.voice_clarity, TONE_MIN, TONE_MAX, 0.0);
        self.bands.truncate(BAND_COUNT);
        let have = self.bands.len();
        self.bands.extend(DEFAULT_FREQUENCIES[have..].iter().map(|&f| EqBand::new(f)));
        for (i, b) in self.bands.iter_mut().enumerate() {
            b.normalize(i);
        }
        if category == Category::Mic {
            self.limiter = false;
        }
    }

    pub fn value_equals(&self, o: &EqValues) -> bool {
        self.enabled == o.enabled
            && self.limiter == o.limiter
            && close(self.preamp, o.preamp)
            && close(self.bass_boost, o.bass_boost)
            && close(self.treble_boost, o.treble_boost)
            && close(self.voice_clarity, o.voice_clarity)
            && self.bands.len() == o.bands.len()
            && self.bands.iter().zip(&o.bands).all(|(a, b)| a.value_equals(b))
    }

    /// API shape (`EqParameters`).
    pub fn to_api(&self) -> Value {
        json!({
            "enabled": self.enabled, "preamp": num(self.preamp), "bassBoost": num(self.bass_boost),
            "trebleBoost": num(self.treble_boost), "voiceClarity": num(self.voice_clarity), "limiter": self.limiter,
            "bands": self.bands.iter().map(|b| json!({
                "enabled": b.enabled, "type": b.ty.wire(), "frequency": num(b.frequency), "gain": num(b.gain), "q": num(b.q),
            })).collect::<Vec<_>>(),
        })
    }

    /// Settings/presets file shape.
    pub fn to_file(&self) -> Value {
        json!({
            "enabled": self.enabled, "preamp": num(self.preamp), "bassBoost": num(self.bass_boost),
            "trebleBoost": num(self.treble_boost), "voiceClarity": num(self.voice_clarity), "limiter": self.limiter,
            "bands": self.bands.iter().map(|b| json!({
                "enabled": b.enabled, "type": b.ty.name(), "frequency": num(b.frequency), "gain": num(b.gain), "q": num(b.q),
            })).collect::<Vec<_>>(),
        })
    }

    /// Reads the file shape (not normalized). Missing properties keep the flat defaults; `bands: null` means the default
    /// bands; null band entries are dropped.
    /// Starts from the channel flat values (limiter on), as a fresh .NET `EqValues`; `normalize` turns the limiter off for the mic.
    pub fn from_file(o: &FileObj) -> FileResult<EqValues> {
        let mut v = EqValues::flat(Category::Channel);
        if let Some(x) = o.bool("enabled")? {
            v.enabled = x;
        }
        if let Some(x) = o.f64("preamp")? {
            v.preamp = x;
        }
        if let Some(x) = o.f64("bassBoost")? {
            v.bass_boost = x;
        }
        if let Some(x) = o.f64("trebleBoost")? {
            v.treble_boost = x;
        }
        if let Some(x) = o.f64("voiceClarity")? {
            v.voice_clarity = x;
        }
        if let Some(x) = o.bool("limiter")? {
            v.limiter = x;
        }
        if let Some(bands) = o.arr("bands")? {
            v.bands.clear();
            for (i, b) in bands.iter().enumerate() {
                let Some(bo) = FileObj::from(b, &format!("{}.bands[{i}]", o.path()))? else { continue };
                let mut band = EqBand::new(f64::NAN);
                if let Some(x) = bo.bool("enabled")? {
                    band.enabled = x;
                }
                if let Some(x) = bo.enumeration("type", FilterType::parse_file)? {
                    band.ty = x;
                }
                if let Some(x) = bo.f64("frequency")? {
                    band.frequency = x;
                }
                if let Some(x) = bo.f64("gain")? {
                    band.gain = x;
                }
                if let Some(x) = bo.f64("q")? {
                    band.q = x;
                }
                v.bands.push(band);
            }
        }
        Ok(v)
    }
}

/// Normalized biquad coefficients (a0 = 1).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Coefs {
    pub b0: f64,
    pub b1: f64,
    pub b2: f64,
    pub a1: f64,
    pub a2: f64,
}

impl Coefs {
    pub const IDENTITY: Coefs = Coefs { b0: 1.0, b1: 0.0, b2: 0.0, a1: 0.0, a2: 0.0 };

    pub fn is_identity(&self) -> bool {
        *self == Self::IDENTITY
    }
}

/// RBJ cookbook design with the clamps of BEHAVIOUR.md 5.2: f to [1 Hz, 0.49 fs], Q to [0.01, 100], gain to [-48, 48] dB.
/// A peaking or shelf section with 0 dB gain is the identity.
pub fn design(ty: FilterType, sample_rate: f64, frequency: f64, gain_db: f64, q: f64) -> Coefs {
    let fs = if sample_rate > 0.0 { sample_rate } else { 48000.0 };
    let f = if frequency.is_finite() { frequency } else { 1000.0 }.clamp(1.0, fs * 0.49);
    let q = if q.is_finite() { q } else { 0.7071 }.clamp(0.01, 100.0);
    let g = if gain_db.is_finite() { gain_db } else { 0.0 }.clamp(-48.0, 48.0);
    if g == 0.0 && matches!(ty, FilterType::Peaking | FilterType::LowShelf | FilterType::HighShelf) {
        return Coefs::IDENTITY;
    }
    let w0 = 2.0 * std::f64::consts::PI * f / fs;
    let cs = w0.cos();
    let alpha = w0.sin() / (2.0 * q);
    let a = 10f64.powf(g / 40.0);
    let (b0, b1, b2, a0, a1, a2) = match ty {
        FilterType::Peaking => (1.0 + alpha * a, -2.0 * cs, 1.0 - alpha * a, 1.0 + alpha / a, -2.0 * cs, 1.0 - alpha / a),
        FilterType::LowShelf => {
            let s = 2.0 * a.sqrt() * alpha;
            (
                a * ((a + 1.0) - (a - 1.0) * cs + s),
                2.0 * a * ((a - 1.0) - (a + 1.0) * cs),
                a * ((a + 1.0) - (a - 1.0) * cs - s),
                (a + 1.0) + (a - 1.0) * cs + s,
                -2.0 * ((a - 1.0) + (a + 1.0) * cs),
                (a + 1.0) + (a - 1.0) * cs - s,
            )
        }
        FilterType::HighShelf => {
            let s = 2.0 * a.sqrt() * alpha;
            (
                a * ((a + 1.0) + (a - 1.0) * cs + s),
                -2.0 * a * ((a - 1.0) + (a + 1.0) * cs),
                a * ((a + 1.0) + (a - 1.0) * cs - s),
                (a + 1.0) - (a - 1.0) * cs + s,
                2.0 * ((a - 1.0) - (a + 1.0) * cs),
                (a + 1.0) - (a - 1.0) * cs - s,
            )
        }
        FilterType::LowPass => ((1.0 - cs) / 2.0, 1.0 - cs, (1.0 - cs) / 2.0, 1.0 + alpha, -2.0 * cs, 1.0 - alpha),
        FilterType::HighPass => ((1.0 + cs) / 2.0, -(1.0 + cs), (1.0 + cs) / 2.0, 1.0 + alpha, -2.0 * cs, 1.0 - alpha),
        FilterType::Notch => (1.0, -2.0 * cs, 1.0, 1.0 + alpha, -2.0 * cs, 1.0 - alpha),
    };
    Coefs { b0: b0 / a0, b1: b1 / a0, b2: b2 / a0, a1: a1 / a0, a2: a2 / a0 }
}

/// |H(e^jw)| in dB; -200 dB for an exact zero.
pub fn magnitude_db(c: &Coefs, frequency: f64, sample_rate: f64) -> f64 {
    let w = 2.0 * std::f64::consts::PI * frequency / sample_rate;
    let (c1, s1, c2, s2) = (w.cos(), w.sin(), (2.0 * w).cos(), (2.0 * w).sin());
    let nr = c.b0 + c.b1 * c1 + c.b2 * c2;
    let ni = -(c.b1 * s1 + c.b2 * s2);
    let dr = 1.0 + c.a1 * c1 + c.a2 * c2;
    let di = -(c.a1 * s1 + c.a2 * s2);
    let n = nr * nr + ni * ni;
    let d = dr * dr + di * di;
    if n <= 1e-20 || d <= 0.0 {
        return -200.0;
    }
    10.0 * (n / d).log10()
}

/// The active sections in processing order: enabled bands, then bass, treble and voice clarity.
pub fn sections(v: &EqValues, sample_rate: f64) -> Vec<Coefs> {
    let mut out = Vec::with_capacity(BAND_COUNT + 3);
    for b in v.bands.iter().take(BAND_COUNT).filter(|b| b.enabled) {
        out.push(design(b.ty, sample_rate, b.frequency, b.gain, b.q));
    }
    out.push(design(FilterType::LowShelf, sample_rate, BASS_FREQUENCY, v.bass_boost, SHELF_Q));
    out.push(design(FilterType::HighShelf, sample_rate, TREBLE_FREQUENCY, v.treble_boost, SHELF_Q));
    out.push(design(FilterType::Peaking, sample_rate, VOICE_CLARITY_FREQUENCY, v.voice_clarity, VOICE_CLARITY_Q));
    out.retain(|c| !c.is_identity());
    out
}

/// One point of the response, unrounded.
pub struct ResponsePoint {
    pub frequency: f64,
    pub gain_db: f64,
}

/// BEHAVIOUR.md 5.4: log-spaced 20 Hz..20 kHz at 48 kHz, preamp plus every active section, unrounded.
pub fn response(v: &EqValues, points: usize) -> Vec<ResponsePoint> {
    let secs = sections(v, RESPONSE_SAMPLE_RATE);
    let (lo, hi) = (FREQUENCY_MIN.ln(), FREQUENCY_MAX.ln());
    (0..points)
        .map(|i| {
            let f = (lo + (hi - lo) * i as f64 / (points - 1) as f64).exp();
            let db = secs.iter().fold(v.preamp, |acc, c| acc + magnitude_db(c, f, RESPONSE_SAMPLE_RATE));
            ResponsePoint { frequency: f, gain_db: db }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zero_gain_peaking_and_shelves_are_identity() {
        for t in [FilterType::Peaking, FilterType::LowShelf, FilterType::HighShelf] {
            assert!(design(t, 48000.0, 1000.0, 0.0, 1.0).is_identity());
        }
        assert!(!design(FilterType::LowPass, 48000.0, 1000.0, 0.0, 0.7071).is_identity());
    }

    #[test]
    fn peaking_reaches_its_gain_at_the_centre() {
        let c = design(FilterType::Peaking, 48000.0, 1000.0, 6.0, 1.41);
        assert!((magnitude_db(&c, 1000.0, 48000.0) - 6.0).abs() < 1e-9);
        assert!(magnitude_db(&c, 20.0, 48000.0).abs() < 0.05);
    }

    #[test]
    fn shelves_reach_their_gain_far_from_the_corner() {
        let lo = design(FilterType::LowShelf, 48000.0, 100.0, 6.0, SHELF_Q);
        assert!((magnitude_db(&lo, 5.0, 48000.0) - 6.0).abs() < 0.01);
        assert!(magnitude_db(&lo, 10000.0, 48000.0).abs() < 0.01);
        let hi = design(FilterType::HighShelf, 48000.0, 8000.0, -4.0, SHELF_Q);
        assert!((magnitude_db(&hi, 23000.0, 48000.0) + 4.0).abs() < 0.05);
        // Half the gain at the corner frequency (RBJ shelf definition).
        assert!((magnitude_db(&lo, 100.0, 48000.0) - 3.0).abs() < 1e-6);
    }

    #[test]
    fn pass_filters_are_3db_down_at_the_corner_with_butterworth_q() {
        let hp = design(FilterType::HighPass, 48000.0, 1000.0, 0.0, std::f64::consts::FRAC_1_SQRT_2);
        assert!((magnitude_db(&hp, 1000.0, 48000.0) + 3.0103).abs() < 1e-3);
        let lp = design(FilterType::LowPass, 48000.0, 1000.0, 0.0, std::f64::consts::FRAC_1_SQRT_2);
        assert!((magnitude_db(&lp, 1000.0, 48000.0) + 3.0103).abs() < 1e-3);
    }

    #[test]
    fn notch_centre_is_minus_200() {
        let n = design(FilterType::Notch, 48000.0, 1000.0, 0.0, 8.0);
        let w = 2.0 * std::f64::consts::PI * 1000.0 / 48000.0;
        let _ = w;
        assert_eq!(magnitude_db(&n, 1000.0, 48000.0), -200.0);
    }

    #[test]
    fn design_clamps_keep_filters_stable() {
        for t in FilterType::ALL {
            for f in [0.0, 1.0, 20000.0, 30000.0, f64::NAN] {
                for q in [0.0, 0.01, 100.0, 1e9] {
                    let c = design(t, 48000.0, f, 48.0, q);
                    assert!(c.a2.abs() < 1.0 && c.a1.abs() < 1.0 + c.a2, "{t:?} f={f} q={q}");
                }
            }
        }
    }

    #[test]
    fn flat_response_is_zero() {
        let r = response(&EqValues::flat(Category::Channel), 64);
        assert_eq!(r.len(), 64);
        assert!((r[0].frequency - 20.0).abs() < 1e-9);
        assert!((r[63].frequency - 20000.0).abs() < 1e-6);
        assert!(r.iter().all(|p| p.gain_db == 0.0));
    }

    #[test]
    fn normalize_fills_and_clamps() {
        let mut v = EqValues::flat(Category::Mic);
        v.limiter = true;
        v.preamp = 30.0;
        v.bands.truncate(3);
        v.bands[0].frequency = f64::NAN;
        v.bands[1].q = 0.0;
        v.normalize(Category::Mic);
        assert!(!v.limiter);
        assert_eq!(v.preamp, 12.0);
        assert_eq!(v.bands.len(), 10);
        assert_eq!(v.bands[0].frequency, 31.0);
        assert_eq!(v.bands[1].q, 0.1);
        assert_eq!(v.bands[9].frequency, 16000.0);
    }
}

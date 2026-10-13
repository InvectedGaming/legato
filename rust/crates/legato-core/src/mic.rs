//! docs/BEHAVIOUR.md 7.1: mic processing settings, defaults and ranges.

use crate::json::{num, FileObj, FileResult};
use serde_json::{json, Value};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Range {
    pub min: f64,
    pub max: f64,
}

impl Range {
    pub const fn new(min: f64, max: f64) -> Self {
        Range { min, max }
    }

    pub fn clamp(self, v: f64, fallback: f64) -> f64 {
        if v.is_finite() {
            v.clamp(self.min, self.max)
        } else {
            fallback
        }
    }

    pub fn contains(self, v: f64) -> bool {
        v.is_finite() && v >= self.min && v <= self.max
    }
}

pub const INPUT_GAIN_DB: Range = Range::new(-20.0, 20.0);
pub const HIGH_PASS_HZ: Range = Range::new(20.0, 300.0);
pub const STRENGTH: Range = Range::new(0.0, 100.0);
pub const GATE_THRESHOLD_DB: Range = Range::new(-90.0, 0.0);
pub const GATE_HYSTERESIS_DB: Range = Range::new(0.0, 20.0);
pub const GATE_ATTACK_MS: Range = Range::new(0.1, 100.0);
pub const GATE_HOLD_MS: Range = Range::new(0.0, 2000.0);
pub const GATE_RELEASE_MS: Range = Range::new(1.0, 2000.0);
pub const GATE_RANGE_DB: Range = Range::new(-90.0, 0.0);
pub const COMP_AMOUNT: Range = Range::new(0.0, 100.0);
pub const COMP_THRESHOLD_DB: Range = Range::new(-60.0, 0.0);
pub const COMP_RATIO: Range = Range::new(1.0, 20.0);
pub const COMP_ATTACK_MS: Range = Range::new(0.1, 200.0);
pub const COMP_RELEASE_MS: Range = Range::new(10.0, 2000.0);
pub const COMP_KNEE_DB: Range = Range::new(0.0, 24.0);
pub const COMP_MAKEUP_DB: Range = Range::new(0.0, 24.0);
pub const LIMITER_CEILING_DB: Range = Range::new(-20.0, 0.0);
pub const LIMITER_RELEASE_MS: Range = Range::new(1.0, 1000.0);

/// `limits.micProcessing` in API order.
pub const LIMITS: [(&str, Range); 18] = [
    ("inputGainDb", INPUT_GAIN_DB),
    ("highPassHz", HIGH_PASS_HZ),
    ("noiseSuppressionStrength", STRENGTH),
    ("gateThresholdDb", GATE_THRESHOLD_DB),
    ("gateHysteresisDb", GATE_HYSTERESIS_DB),
    ("gateAttackMs", GATE_ATTACK_MS),
    ("gateHoldMs", GATE_HOLD_MS),
    ("gateReleaseMs", GATE_RELEASE_MS),
    ("gateRangeDb", GATE_RANGE_DB),
    ("compressorAmount", COMP_AMOUNT),
    ("compressorThresholdDb", COMP_THRESHOLD_DB),
    ("compressorRatio", COMP_RATIO),
    ("compressorAttackMs", COMP_ATTACK_MS),
    ("compressorReleaseMs", COMP_RELEASE_MS),
    ("compressorKneeDb", COMP_KNEE_DB),
    ("compressorMakeupDb", COMP_MAKEUP_DB),
    ("limiterCeilingDb", LIMITER_CEILING_DB),
    ("limiterReleaseMs", LIMITER_RELEASE_MS),
];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum CompressorMode {
    Simple,
    Manual,
}

impl CompressorMode {
    pub fn name(self) -> &'static str {
        match self {
            Self::Simple => "Simple",
            Self::Manual => "Manual",
        }
    }

    pub fn wire(self) -> &'static str {
        match self {
            Self::Simple => "simple",
            Self::Manual => "manual",
        }
    }

    pub fn parse_file(s: &str) -> Option<Self> {
        [Self::Simple, Self::Manual].into_iter().find(|m| m.name().eq_ignore_ascii_case(s))
    }

    pub fn parse_api(s: &str) -> Option<Self> {
        [Self::Simple, Self::Manual].into_iter().find(|m| m.wire() == s)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct InputGain {
    pub enabled: bool,
    pub gain_db: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct HighPass {
    pub enabled: bool,
    pub frequency_hz: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct NoiseSuppression {
    pub enabled: bool,
    pub strength: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Gate {
    pub enabled: bool,
    pub threshold_db: f64,
    pub hysteresis_db: f64,
    pub attack_ms: f64,
    pub hold_ms: f64,
    pub release_ms: f64,
    pub range_db: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Compressor {
    pub enabled: bool,
    pub mode: CompressorMode,
    pub amount: f64,
    pub threshold_db: f64,
    pub ratio: f64,
    pub attack_ms: f64,
    pub release_ms: f64,
    pub knee_db: f64,
    pub makeup_db: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Limiter {
    pub enabled: bool,
    pub ceiling_db: f64,
    pub release_ms: f64,
}

/// The mic processing chain. Defaults: chain off, every stage on (BEHAVIOUR.md 7.1).
#[derive(Clone, Debug, PartialEq, Default)]
pub struct MicProcessing {
    pub enabled: bool,
    pub input_gain: InputGain,
    pub high_pass: HighPass,
    pub noise_suppression: NoiseSuppression,
    pub gate: Gate,
    pub compressor: Compressor,
    pub limiter: Limiter,
}

impl Default for InputGain {
    fn default() -> Self {
        InputGain { enabled: true, gain_db: 0.0 }
    }
}
impl Default for HighPass {
    fn default() -> Self {
        HighPass { enabled: true, frequency_hz: 80.0 }
    }
}
impl Default for NoiseSuppression {
    fn default() -> Self {
        NoiseSuppression { enabled: true, strength: 100.0 }
    }
}
impl Default for Gate {
    fn default() -> Self {
        Gate { enabled: true, threshold_db: -50.0, hysteresis_db: 6.0, attack_ms: 1.0, hold_ms: 100.0, release_ms: 150.0, range_db: -60.0 }
    }
}
impl Default for Compressor {
    fn default() -> Self {
        Compressor {
            enabled: true,
            mode: CompressorMode::Simple,
            amount: 50.0,
            threshold_db: -18.0,
            ratio: 3.0,
            attack_ms: 5.0,
            release_ms: 120.0,
            knee_db: 6.0,
            makeup_db: 0.0,
        }
    }
}
impl Default for Limiter {
    fn default() -> Self {
        Limiter { enabled: true, ceiling_db: -1.0, release_ms: 50.0 }
    }
}
impl MicProcessing {
    /// Clamps every value to its range; a non-finite value gets the default.
    pub fn normalize(&mut self) {
        self.input_gain.gain_db = INPUT_GAIN_DB.clamp(self.input_gain.gain_db, 0.0);
        self.high_pass.frequency_hz = HIGH_PASS_HZ.clamp(self.high_pass.frequency_hz, 80.0);
        self.noise_suppression.strength = STRENGTH.clamp(self.noise_suppression.strength, 100.0);
        let g = &mut self.gate;
        g.threshold_db = GATE_THRESHOLD_DB.clamp(g.threshold_db, -50.0);
        g.hysteresis_db = GATE_HYSTERESIS_DB.clamp(g.hysteresis_db, 6.0);
        g.attack_ms = GATE_ATTACK_MS.clamp(g.attack_ms, 1.0);
        g.hold_ms = GATE_HOLD_MS.clamp(g.hold_ms, 100.0);
        g.release_ms = GATE_RELEASE_MS.clamp(g.release_ms, 150.0);
        g.range_db = GATE_RANGE_DB.clamp(g.range_db, -60.0);
        let c = &mut self.compressor;
        c.amount = COMP_AMOUNT.clamp(c.amount, 50.0);
        c.threshold_db = COMP_THRESHOLD_DB.clamp(c.threshold_db, -18.0);
        c.ratio = COMP_RATIO.clamp(c.ratio, 3.0);
        c.attack_ms = COMP_ATTACK_MS.clamp(c.attack_ms, 5.0);
        c.release_ms = COMP_RELEASE_MS.clamp(c.release_ms, 120.0);
        c.knee_db = COMP_KNEE_DB.clamp(c.knee_db, 6.0);
        c.makeup_db = COMP_MAKEUP_DB.clamp(c.makeup_db, 0.0);
        self.limiter.ceiling_db = LIMITER_CEILING_DB.clamp(self.limiter.ceiling_db, -1.0);
        self.limiter.release_ms = LIMITER_RELEASE_MS.clamp(self.limiter.release_ms, 50.0);
    }

    /// Effective compressor parameters (BEHAVIOUR.md 7.3).
    pub fn compressor_effective(&self) -> crate::num::CompressorEffective {
        let c = &self.compressor;
        match c.mode {
            CompressorMode::Manual => {
                crate::num::compressor_manual(c.threshold_db, c.ratio, c.attack_ms, c.release_ms, c.knee_db, c.makeup_db)
            }
            CompressorMode::Simple => crate::num::compressor_simple(c.amount),
        }
    }

    pub fn to_file(&self) -> Value {
        let (g, c, l) = (&self.gate, &self.compressor, &self.limiter);
        json!({
            "enabled": self.enabled,
            "inputGain": { "enabled": self.input_gain.enabled, "gainDb": num(self.input_gain.gain_db) },
            "highPass": { "enabled": self.high_pass.enabled, "frequencyHz": num(self.high_pass.frequency_hz) },
            "noiseSuppression": { "enabled": self.noise_suppression.enabled, "strength": num(self.noise_suppression.strength) },
            "gate": { "enabled": g.enabled, "thresholdDb": num(g.threshold_db), "hysteresisDb": num(g.hysteresis_db),
                      "attackMs": num(g.attack_ms), "holdMs": num(g.hold_ms), "releaseMs": num(g.release_ms), "rangeDb": num(g.range_db) },
            "compressor": { "enabled": c.enabled, "mode": c.mode.name(), "amount": num(c.amount), "thresholdDb": num(c.threshold_db),
                            "ratio": num(c.ratio), "attackMs": num(c.attack_ms), "releaseMs": num(c.release_ms), "kneeDb": num(c.knee_db),
                            "makeupDb": num(c.makeup_db) },
            "limiter": { "enabled": l.enabled, "ceilingDb": num(l.ceiling_db), "releaseMs": num(l.release_ms) },
        })
    }

    /// Reads the file shape (not normalized): missing values keep their defaults, a null stage means its defaults.
    pub fn from_file(o: &FileObj) -> FileResult<MicProcessing> {
        let mut p = MicProcessing::default();
        if let Some(x) = o.bool("enabled")? {
            p.enabled = x;
        }
        if let Some(s) = o.obj("inputGain")? {
            set_b(&s, "enabled", &mut p.input_gain.enabled)?;
            set_f(&s, "gainDb", &mut p.input_gain.gain_db)?;
        }
        if let Some(s) = o.obj("highPass")? {
            set_b(&s, "enabled", &mut p.high_pass.enabled)?;
            set_f(&s, "frequencyHz", &mut p.high_pass.frequency_hz)?;
        }
        if let Some(s) = o.obj("noiseSuppression")? {
            set_b(&s, "enabled", &mut p.noise_suppression.enabled)?;
            set_f(&s, "strength", &mut p.noise_suppression.strength)?;
        }
        if let Some(s) = o.obj("gate")? {
            let g = &mut p.gate;
            set_b(&s, "enabled", &mut g.enabled)?;
            set_f(&s, "thresholdDb", &mut g.threshold_db)?;
            set_f(&s, "hysteresisDb", &mut g.hysteresis_db)?;
            set_f(&s, "attackMs", &mut g.attack_ms)?;
            set_f(&s, "holdMs", &mut g.hold_ms)?;
            set_f(&s, "releaseMs", &mut g.release_ms)?;
            set_f(&s, "rangeDb", &mut g.range_db)?;
        }
        if let Some(s) = o.obj("compressor")? {
            let c = &mut p.compressor;
            set_b(&s, "enabled", &mut c.enabled)?;
            if let Some(m) = s.enumeration("mode", CompressorMode::parse_file)? {
                c.mode = m;
            }
            set_f(&s, "amount", &mut c.amount)?;
            set_f(&s, "thresholdDb", &mut c.threshold_db)?;
            set_f(&s, "ratio", &mut c.ratio)?;
            set_f(&s, "attackMs", &mut c.attack_ms)?;
            set_f(&s, "releaseMs", &mut c.release_ms)?;
            set_f(&s, "kneeDb", &mut c.knee_db)?;
            set_f(&s, "makeupDb", &mut c.makeup_db)?;
        }
        if let Some(s) = o.obj("limiter")? {
            set_b(&s, "enabled", &mut p.limiter.enabled)?;
            set_f(&s, "ceilingDb", &mut p.limiter.ceiling_db)?;
            set_f(&s, "releaseMs", &mut p.limiter.release_ms)?;
        }
        Ok(p)
    }
}

fn set_b(o: &FileObj, k: &str, t: &mut bool) -> FileResult<()> {
    if let Some(x) = o.bool(k)? {
        *t = x;
    }
    Ok(())
}

fn set_f(o: &FileObj, k: &str, t: &mut f64) -> FileResult<()> {
    if let Some(x) = o.f64(k)? {
        *t = x;
    }
    Ok(())
}

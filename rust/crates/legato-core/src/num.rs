//! docs/BEHAVIOUR.md 1-3 and 7.2/7.3: rounding, fader taper, ChatMix, dB, meters, drift, compressor amount, denoiser latency.
//! Everything is computed in binary64.

/// `round(x, d) = round_half_away_from_zero(x * 10^d) / 10^d`, in binary64.
pub fn round(x: f64, digits: i32) -> f64 {
    let p = 10f64.powi(digits);
    (x * p).round() / p
}

/// Square-law fader taper: `(min(v, 100) / 100)^2` for `v > 0`, else 0 (also for a non-finite volume).
pub fn fader_gain(volume: f64) -> f64 {
    if !volume.is_finite() || volume <= 0.0 {
        return 0.0;
    }
    let x = volume.min(100.0) / 100.0;
    x * x
}

/// Gain of a fader, muted = 0.
pub fn fader_gain_muted(volume: f64, muted: bool) -> f64 {
    if muted {
        0.0
    } else {
        fader_gain(volume)
    }
}

/// ChatMix amplitudes (left, right) for a balance; a non-finite balance counts as 0.
pub fn chatmix(balance: f64) -> (f64, f64) {
    let b = if balance.is_finite() { balance.clamp(-1.0, 1.0) } else { 0.0 };
    (if b > 0.0 { 1.0 - b } else { 1.0 }, if b < 0.0 { 1.0 + b } else { 1.0 })
}

/// Linear gain to dB rounded to 0.1; `None` is silence.
pub fn gain_to_db(gain: f64) -> Option<f64> {
    if gain <= 0.0 || !gain.is_finite() {
        None
    } else {
        Some(round(20.0 * gain.log10(), 1))
    }
}

/// Meter floor (dBFS at level 0).
pub const METER_FLOOR_DB: f64 = -60.0;

/// Linear peak to meter level 0..1 (3 decimals).
pub fn meter_level(peak: f32) -> f64 {
    if !peak.is_finite() || peak <= 0.0 {
        return 0.0;
    }
    let db = 20.0 * f64::from(peak).log10();
    round(((db - METER_FLOOR_DB) / -METER_FLOOR_DB).clamp(0.0, 1.0), 3)
}

/// Resampler rate correction (1.0 = none) to whole ppm.
pub fn correction_to_ppm(correction: f64) -> i64 {
    if correction.is_finite() {
        round((correction - 1.0) * 1e6, 0) as i64
    } else {
        0
    }
}

/// Effective compressor parameters (spec/compressor-amount.json).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct CompressorEffective {
    pub threshold_db: f64,
    pub ratio: f64,
    pub attack_ms: f64,
    pub release_ms: f64,
    pub knee_db: f64,
    pub makeup_db: f64,
}

pub const COMP_THRESHOLD_AT_0: f64 = -10.0;
pub const COMP_THRESHOLD_AT_100: f64 = -35.0;
pub const COMP_RATIO_AT_0: f64 = 1.5;
pub const COMP_RATIO_AT_100: f64 = 6.0;
pub const COMP_ATTACK_MS: f64 = 5.0;
pub const COMP_RELEASE_MS: f64 = 150.0;
pub const COMP_KNEE_DB: f64 = 6.0;

/// Simple mode: `a = clamp(amount, 0, 100) / 100` (non-finite = 50); threshold and ratio rounded to 2 decimals, makeup from the
/// rounded values.
pub fn compressor_simple(amount: f64) -> CompressorEffective {
    let a = (if amount.is_finite() { amount.clamp(0.0, 100.0) } else { 50.0 }) / 100.0;
    let t = round(COMP_THRESHOLD_AT_0 + (COMP_THRESHOLD_AT_100 - COMP_THRESHOLD_AT_0) * a, 2);
    let r = round(COMP_RATIO_AT_0 + (COMP_RATIO_AT_100 - COMP_RATIO_AT_0) * a, 2);
    let makeup = round(-t * (1.0 - 1.0 / r) * 0.5, 2);
    CompressorEffective {
        threshold_db: t,
        ratio: r,
        attack_ms: COMP_ATTACK_MS,
        release_ms: COMP_RELEASE_MS,
        knee_db: COMP_KNEE_DB,
        makeup_db: makeup,
    }
}

/// Manual mode: the stored values rounded to 2 decimals.
pub fn compressor_manual(threshold: f64, ratio: f64, attack: f64, release: f64, knee: f64, makeup: f64) -> CompressorEffective {
    CompressorEffective {
        threshold_db: round(threshold, 2),
        ratio: round(ratio, 2),
        attack_ms: round(attack, 2),
        release_ms: round(release, 2),
        knee_db: round(knee, 2),
        makeup_db: round(makeup, 2),
    }
}

/// RNNoise rate.
pub const DENOISER_RATE: u32 = 48000;
pub const RESAMPLER_MIN_RATE: u32 = 8000;
pub const RESAMPLER_MAX_RATE: u32 = 192000;

/// True when the denoiser can run at this mic rate (48 kHz directly, or resampled from 8000..192000 Hz).
pub fn denoiser_supports_rate(rate: u32) -> bool {
    rate == DENOISER_RATE || (RESAMPLER_MIN_RATE..=RESAMPLER_MAX_RATE).contains(&rate)
}

fn half_width(in_rate: u32, out_rate: u32) -> u32 {
    let cutoff = 0.92 * (1.0f64).min(f64::from(out_rate) / f64::from(in_rate));
    (32.0 / cutoff).ceil() as u32
}

/// Denoiser latency in ms at a mic rate (unrounded): 20 ms at 48 kHz, plus the resampler delay at other supported rates.
pub fn denoiser_latency_ms(rate: u32) -> f64 {
    let base = 960.0 * 1000.0 / f64::from(DENOISER_RATE);
    if rate == 0 || rate == DENOISER_RATE || !denoiser_supports_rate(rate) {
        return base;
    }
    let down = half_width(rate, DENOISER_RATE) + 1;
    let up = half_width(DENOISER_RATE, rate) + 1;
    let up_at_device = (f64::from(up) * f64::from(rate) / f64::from(DENOISER_RATE)).ceil();
    let prime = f64::from(down) + up_at_device + 2.0;
    base + prime * 1000.0 / f64::from(rate)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rounding_is_half_away_from_zero() {
        assert_eq!(round(0.125, 2), 0.13);
        assert_eq!(round(2.5, 0), 3.0);
        assert_eq!(round(-2.5, 0), -3.0);
        assert_eq!(round(-0.125, 2), -0.13);
        assert_eq!(round(1.005, 2), 1.0); // 1.005 is 1.00499999999999989... in binary64
    }

    #[test]
    fn taper() {
        assert_eq!(fader_gain(100.0), 1.0);
        assert_eq!(fader_gain(50.0), 0.25);
        assert_eq!(fader_gain(0.0), 0.0);
        assert_eq!(fader_gain(150.0), 1.0);
        assert_eq!(gain_to_db(fader_gain(50.0)), Some(-12.0));
        assert_eq!(gain_to_db(0.0), None);
        assert_eq!(fader_gain_muted(80.0, true), 0.0);
    }

    #[test]
    fn chatmix_curve() {
        assert_eq!(chatmix(0.0), (1.0, 1.0));
        assert_eq!(chatmix(1.0), (0.0, 1.0));
        assert_eq!(chatmix(-1.0), (1.0, 0.0));
        assert_eq!(chatmix(0.25), (0.75, 1.0));
        assert_eq!(chatmix(f64::NAN), (1.0, 1.0));
    }

    #[test]
    fn meters() {
        assert_eq!(meter_level(0.5), 0.9);
        assert_eq!(meter_level(1.0), 1.0);
        assert_eq!(meter_level(0.0), 0.0);
        assert_eq!(meter_level(0.0001), 0.0);
        assert_eq!(correction_to_ppm(1.00002), 20);
    }

    #[test]
    fn denoiser_latency() {
        assert_eq!(round(denoiser_latency_ms(48000), 2), 20.0);
        // API.md: about 1.7 ms extra at 44.1 kHz, about 1.5 ms at 96 kHz.
        assert!((denoiser_latency_ms(44100) - 21.7).abs() < 0.05);
        assert!((denoiser_latency_ms(96000) - 21.5).abs() < 0.05);
    }

    #[test]
    fn compressor_table_matches_spec() {
        let spec: serde_json::Value = serde_json::from_str(include_str!("../../../../spec/compressor-amount.json")).unwrap();
        let rows = spec["table"].as_array().unwrap();
        assert!(rows.len() >= 101);
        for row in rows {
            let e = compressor_simple(row["amount"].as_f64().unwrap());
            assert_eq!(e.threshold_db, row["thresholdDb"].as_f64().unwrap(), "{row}");
            assert_eq!(e.ratio, row["ratio"].as_f64().unwrap(), "{row}");
            assert_eq!(e.attack_ms, row["attackMs"].as_f64().unwrap(), "{row}");
            assert_eq!(e.release_ms, row["releaseMs"].as_f64().unwrap(), "{row}");
            assert_eq!(e.knee_db, row["kneeDb"].as_f64().unwrap(), "{row}");
            assert_eq!(e.makeup_db, row["makeupDb"].as_f64().unwrap(), "{row}");
        }
        let c = &spec["constants"];
        assert_eq!(c["thresholdAt0"].as_f64(), Some(COMP_THRESHOLD_AT_0));
        assert_eq!(c["thresholdAt100"].as_f64(), Some(COMP_THRESHOLD_AT_100));
        assert_eq!(c["ratioAt0"].as_f64(), Some(COMP_RATIO_AT_0));
        assert_eq!(c["ratioAt100"].as_f64(), Some(COMP_RATIO_AT_100));
    }
}

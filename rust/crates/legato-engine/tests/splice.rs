//! The drift reader's glitch handling (BEHAVIOUR.md 4.2): no hard splices on an underrun, a restart or a drop, the
//! adaptive target, and the cubic interpolator.

mod common;
use common::*;
use legato_engine::dsp::drift::{DriftReader, ADAPT_CLEAN_S, ADAPT_GROW_MS, ADAPT_MAX_MS};
use legato_engine::dsp::ring::ring;

const PERIOD: usize = 480;
/// Largest step between neighbouring samples of a 1 kHz sine at 0.8: 0.8 * 2 pi * 1000 / 48000 = 0.105.
const SINE_STEP: f32 = 0.105;

fn left(stereo: &[f32]) -> Vec<f32> {
    stereo.iter().step_by(2).copied().collect()
}

fn max_step(x: &[f32]) -> f32 {
    x.windows(2).map(|w| (w[1] - w[0]).abs()).fold(0.0, f32::max)
}

/// Every 10 ms the producer writes one period of a 1 kHz sine at the virtual time and the reader reads one, except
/// that `stall(k)` periods are not written (and come late, in one burst, when `burst` is set).
fn run(periods: usize, target_ms: f64, max_ms: f64, stall: impl Fn(usize) -> bool, burst: bool) -> (Vec<f32>, DriftReader) {
    let (tx, rx) = ring(1 << 16);
    tx.set_rate(RATE);
    let mut reader = DriftReader::with_limits(rx, target_ms, max_ms);
    let mut out = Vec::new();
    let mut buf = vec![0f32; PERIOD * 2];
    let (mut written, mut owed) = (0usize, 0usize);
    // Prime: one target's worth plus a period, as a capture would have queued it.
    let prime = (f64::from(RATE) * target_ms / 1000.0) as usize + PERIOD;
    tx.write_at(&sine(1000.0, 0.8, prime, 0), 0);
    written += prime;
    for k in 0..periods {
        let now = (k as u64 + 1) * 10_000;
        if stall(k) {
            owed += PERIOD;
        } else {
            let n = PERIOD + if burst { owed } else { 0 };
            if burst {
                owed = 0;
            }
            tx.write_at(&sine(1000.0, 0.8, n, written), now);
            written += n;
        }
        reader.read_at(&mut buf, RATE, now + 2_000);
        out.extend_from_slice(&buf);
    }
    (left(&out), reader)
}

#[test]
fn an_underrun_fades_out_and_the_restart_fades_in_without_a_step() {
    // The producer stops for 60 ms: the reader runs dry, conceals, and restarts once the cushion is back.
    let (out, reader) = run(300, 25.0, 80.0, |k| (100..106).contains(&k), false);
    assert_eq!(reader.underruns(), 1);
    let step = max_step(&out);
    assert!(step < SINE_STEP + 0.04, "largest step {step} (a hard cut to silence is up to 0.8)");
    // The gap is real silence between the fade-out and the fade-in, not a held or repeated loop.
    assert!(out.windows(200).any(|w| w.iter().all(|&v| v == 0.0)), "expected silence while starved");
}

#[test]
fn a_drop_crossfades_across_the_discard() {
    // While playing, the producer suddenly delivers 100 ms extra (a capture burst): far over the maximum, so the reader
    // drops back to the target, crossfading from the old position to the new one.
    let (tx, rx) = ring(1 << 16);
    tx.set_rate(RATE);
    let mut reader = DriftReader::with_limits(rx, 10.0, 50.0);
    let mut buf = vec![0f32; PERIOD * 2];
    let mut out = Vec::new();
    tx.write_at(&sine(1000.0, 0.8, 2 * PERIOD, 0), 0);
    let mut written = 2 * PERIOD;
    for k in 0..200usize {
        let now = (k as u64 + 1) * 10_000;
        let n = PERIOD + if k == 100 { 4800 } else { 0 };
        // A 1 kHz sine at 48 kHz repeats every 48 frames: offset the burst by a quarter cycle so the jump is a real phase
        // jump, not a seamless one.
        let start = written + if k == 100 { 12 } else { 0 };
        tx.write_at(&sine(1000.0, 0.8, n, start), now);
        written = start + n;
        reader.read_at(&mut buf, RATE, now + 2_000);
        out.extend_from_slice(&buf);
    }
    assert!(reader.dropped_frames() > 0, "expected a drop");
    assert_eq!(reader.underruns(), 0);
    let out = left(&out);
    let step = max_step(&out[50 * PERIOD..]);
    assert!(step < SINE_STEP + 0.04, "largest step {step} across the drop");
}

#[test]
fn the_target_grows_after_an_underrun_and_shrinks_after_a_clean_stretch() {
    let (_, reader) = run(300, 25.0, 80.0, |k| (100..106).contains(&k), false);
    let grown = reader.stats().target_ms();
    assert_eq!(grown, 25.0 + ADAPT_GROW_MS);
    // A clean stretch of ADAPT_CLEAN_S (plus a little) lowers it by one step.
    let periods = (ADAPT_CLEAN_S * 100.0) as usize + 400;
    let (_, reader) = run(periods, 25.0, 80.0, |k| (100..106).contains(&k), false);
    assert_eq!(reader.stats().target_ms(), grown - 1.0);
    // Never above the cap, however often it runs dry.
    let (_, reader) = run(3000, 25.0, 200.0, |k| k % 100 < 12, false);
    assert!(reader.underruns() >= 10);
    assert_eq!(reader.stats().target_ms(), ADAPT_MAX_MS);
}

#[test]
fn cubic_interpolation_keeps_a_resampled_tone_clean() {
    // 44.1 kHz into 48 kHz, an 8 kHz tone: the residual after a least-squares sine fit is the interpolation error.
    let (tx, rx) = ring(1 << 16);
    tx.set_rate(44_100);
    let mut reader = DriftReader::with_limits(rx, 20.0, 200.0);
    let mut buf = vec![0f32; PERIOD * 2];
    let mut out = Vec::new();
    let (mut acc, mut produced) = (0f64, 0usize);
    for k in 0..300 {
        acc += 441.0;
        let n = acc as usize - produced;
        tx.write_at(&sine_at(8000.0, 0.5, n, produced, 44_100), k * 10_000);
        produced += n;
        reader.read_at(&mut buf, RATE, k * 10_000 + 2_000);
        out.extend_from_slice(&buf);
    }
    let x = left(&out);
    let x = &x[x.len() - 4096..];
    let w = 2.0 * std::f64::consts::PI * 8000.0 / f64::from(RATE);
    // Fit a sin + b cos (+ c) by normal equations.
    let (mut ss, mut sc, mut cc, mut xs, mut xc) = (0f64, 0f64, 0f64, 0f64, 0f64);
    for (i, &v) in x.iter().enumerate() {
        let (s, c) = ((w * i as f64).sin(), (w * i as f64).cos());
        ss += s * s;
        sc += s * c;
        cc += c * c;
        xs += f64::from(v) * s;
        xc += f64::from(v) * c;
    }
    let det = ss * cc - sc * sc;
    let (a, b) = ((xs * cc - xc * sc) / det, (xc * ss - xs * sc) / det);
    let mut err = 0f64;
    for (i, &v) in x.iter().enumerate() {
        let fit = a * (w * i as f64).sin() + b * (w * i as f64).cos();
        err += (f64::from(v) - fit).powi(2);
    }
    let residual_db = 10.0 * (err / x.len() as f64 / (0.5f64 * 0.5 / 2.0)).log10();
    // Against the ideal tone, linear interpolation leaves about -19 dB at 8 kHz and the cubic about -31 dB (the fit also
    // absorbs the cubic's slight level loss, so it measures about -33 dB here).
    assert!(residual_db < -30.0, "residual {residual_db:.1} dB");
}

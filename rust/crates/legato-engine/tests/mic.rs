//! Mic processing DSP: gate, compressor, limiter, high-pass, RNNoise framing, the chain (bypass, glitches, NaN, meters).
//! Port of the .NET MicProcessingDspTests.

mod common;
use common::*;
use legato_core::eq::{EqValues, FilterType};
use legato_core::mic::{CompressorMode, MicProcessing};
use legato_core::model::{Category, ChannelId};
use legato_core::settings::ChannelEq;
use legato_engine::dsp::chain::Chain as MicChain;
use legato_engine::dsp::denoise::{self, NoiseSuppressor, LATENCY_SAMPLES};
use legato_engine::dsp::effects::PassFilter;
use legato_engine::dsp::mic::{Compressor, CompressorParams, Limiter, NoiseGate};

fn gate(threshold: f32, hysteresis: f32, attack: f32, hold: f32, release: f32, range: f32) -> NoiseGate {
    let mut g = NoiseGate::default();
    g.threshold_db = threshold;
    g.hysteresis_db = hysteresis;
    g.attack_ms = attack;
    g.hold_ms = hold;
    g.release_ms = release;
    g.range_db = range;
    g.prepare(RATE);
    g.reset();
    g
}

fn tail_db(buf: &[f32]) -> f64 {
    db(f64::from(peak(&buf[buf.len() / 2..])))
}

#[test]
fn gate_opens_above_threshold_and_closes_below_threshold_minus_hysteresis() {
    let mut g = gate(-40.0, 6.0, 1.0, 50.0, 20.0, -60.0);
    let half = RATE as usize / 2;
    let mut quiet = sine(1000.0, lin(-50.0), half, 0);
    g.process(&mut quiet);
    assert!(!g.is_open());
    let d = tail_db(&quiet);
    assert!((-111.0..=-109.0).contains(&d), "{d}");

    let mut mid = sine(1000.0, lin(-43.0), half, 0);
    g.process(&mut mid);
    assert!(!g.is_open());

    let mut loud = sine(1000.0, lin(-39.0), half, 0);
    g.process(&mut loud);
    assert!(g.is_open());
    let d = tail_db(&loud);
    assert!((-39.1..=-38.9).contains(&d), "{d}");

    let mut mid = sine(1000.0, lin(-43.0), half, 0);
    g.process(&mut mid);
    assert!(g.is_open());
    let d = tail_db(&mid);
    assert!((-43.1..=-42.9).contains(&d), "{d}");

    let mut below = sine(1000.0, lin(-47.0), half, 0);
    g.process(&mut below);
    assert!(!g.is_open());
    assert!(f64::from(g.current_gain()) < lin(-55.0));
}

#[test]
fn gate_holds_open_for_the_hold_time() {
    let mut g = gate(-30.0, 3.0, 1.0, 200.0, 5.0, -90.0);
    g.process(&mut sine(1000.0, lin(-20.0), 4800, 0));
    assert!(g.is_open());
    g.process(&mut vec![0f32; 2 * 4800]); // 100 ms of silence: inside the hold
    assert!(g.is_open());
    g.process(&mut vec![0f32; 2 * 9600]); // another 200 ms: hold expired
    assert!(!g.is_open());
    assert!(g.current_gain() < 1e-5);
}

#[test]
fn compressor_static_curve_matches_threshold_ratio_knee_and_makeup() {
    for (threshold, ratio, knee, makeup) in
        [(-20f32, 4f32, 0f32, 0f32), (-30.0, 2.0, 0.0, 6.0), (-18.0, 3.0, 6.0, 0.0), (-24.0, 10.0, 12.0, 3.0)]
    {
        let p = CompressorParams { threshold_db: threshold, ratio, attack_ms: 1.0, release_ms: 50.0, knee_db: knee, makeup_db: makeup };
        for in_db in [-50f32, -35.0, -25.0, -20.0, -18.0, -15.0, -10.0, -6.0, -3.0] {
            let mut comp = Compressor::default();
            comp.params = p;
            comp.prepare(RATE);
            comp.reset();
            // Constant-magnitude square wave: the detector sees a steady level, so the static curve is exact.
            let a = lin(f64::from(in_db)) as f32;
            let frames = RATE as usize / 2;
            let mut buf = vec![0f32; 2 * frames];
            for i in 0..frames {
                let v = if (i / 24) % 2 == 0 { a } else { -a };
                buf[2 * i] = v;
                buf[2 * i + 1] = v;
            }
            comp.process(&mut buf);
            let out_db = db(f64::from(peak(&buf[buf.len() - 2000..])));
            let d = f64::from(in_db - threshold);
            let (t, r, w) = (f64::from(threshold), f64::from(ratio), f64::from(knee));
            let mut expected = if 2.0 * d < -w {
                f64::from(in_db)
            } else if w > 0.0 && 2.0 * d.abs() <= w {
                f64::from(in_db) + (1.0 / r - 1.0) * (d + w / 2.0).powi(2) / (2.0 * w)
            } else {
                t + d / r
            };
            expected += f64::from(makeup);
            assert!((out_db - expected).abs() <= 0.5, "in {in_db} dB: out {out_db:.2} dB, expected {expected:.2} dB");
        }
    }
}

#[test]
fn compressor_simple_mode_scales_with_amount() {
    let light = CompressorParams::from_amount(0.0);
    let heavy = CompressorParams::from_amount(100.0);
    assert!(heavy.threshold_db < light.threshold_db);
    assert!(heavy.ratio > light.ratio);
    assert!(heavy.static_curve(-6.0) - -6.0 < light.static_curve(-6.0) - -6.0);
    // The effective values of spec/compressor-amount.json (amount 50: -22.5 dB, 3.75:1, makeup 6.75 dB).
    let mid = CompressorParams::from_amount(50.0);
    assert_eq!((mid.threshold_db, mid.ratio, mid.knee_db, mid.attack_ms, mid.release_ms), (-22.5, 3.75, 6.0, 5.0, 150.0));
}

#[test]
fn limiter_output_never_exceeds_the_ceiling() {
    let mut lim = Limiter::default();
    lim.ceiling_db = -3.0;
    lim.release_ms = 50.0;
    lim.prepare(RATE);
    lim.reset();
    let ceiling = lin(-3.0) as f32;
    let mut r = Rng::new(7);
    let mut buf: Vec<f32> = (0..2 * RATE as usize).map(|_| (r.bipolar() * 4.0) as f32).collect();
    let mut hot = sine(100.0, 3.0, RATE as usize, 0);
    lim.process(&mut buf);
    lim.process(&mut hot);
    assert!(peak(&buf) <= ceiling + 1e-6);
    assert!(peak(&hot) <= ceiling + 1e-6);
    assert!(lim.max_reduction_db_last_block() > 10.0);

    let mut soft = sine(1000.0, 0.1, RATE as usize, 0);
    let copy = soft.clone();
    lim.process(&mut soft);
    let ratio = rms(&soft[soft.len() / 2..]) / rms(&copy[copy.len() / 2..]);
    assert!((0.999..=1.001).contains(&ratio), "{ratio}");
}

#[test]
fn high_pass_removes_rumble_and_passes_voice() {
    let gain = |freq: f64| {
        let mut h = PassFilter::new(FilterType::HighPass, 80.0, false);
        h.prepare(RATE);
        h.reset();
        let mut buf = sine(freq, 0.5, RATE as usize, 0);
        h.process(&mut buf);
        db(rms(&buf[buf.len() / 2..]) / (0.5 / 2f64.sqrt()))
    };
    assert!(gain(20.0) < -20.0, "20 Hz: {}", gain(20.0));
    assert!((-3.5..=-2.5).contains(&gain(80.0)));
    assert!((-0.1..=0.1).contains(&gain(1000.0)));
}

// ---------- noise suppression ----------

#[test]
fn noise_suppression_reduces_broadband_noise_energy() {
    let mut ns = NoiseSuppressor::new();
    ns.prepare(RATE);
    let mut r = Rng::new(42);
    let frames = RATE as usize * 4;
    let mut buf = vec![0f32; frames * 2];
    for i in 0..frames {
        let n = r.bipolar() * 0.05;
        let t = i as f64 / f64::from(RATE);
        let mut tone = 0.0;
        if t >= 2.0 {
            for h in 1..15 {
                tone += (2.0 * std::f64::consts::PI * 150.0 * h as f64 * t + h as f64).sin() / h as f64 * 0.08;
            }
        }
        let v = (n + tone) as f32;
        buf[2 * i] = v;
        buf[2 * i + 1] = v;
    }
    let input = buf.clone();
    for chunk in buf.chunks_mut(2 * 512) {
        ns.process(chunk);
    }
    // Noise-only part after the model adapted: output energy at least 10 dB lower. nnnoiseless carries the original RNNoise
    // weights, which adapt more slowly than the newer model in the .NET build's rnnoise.dll (about -9 dB at 1.0-1.5 s, -15 dB
    // at 1.5-2 s here), so the window starts at 1.5 s instead of 1 s.
    let r_in = RATE as usize;
    let (from, len) = (2 * (r_in + r_in / 2), r_in);
    let in_noise = rms(&input[from..from + len]);
    let out_noise = rms(&buf[from + 2 * LATENCY_SAMPLES..from + 2 * LATENCY_SAMPLES + len]);
    let red = db(out_noise / in_noise);
    assert!(red < -10.0, "noise reduced by only {red:.1} dB");
    assert!(buf.iter().all(|s| s.is_finite()));
    // The voiced part survives (well above the residual noise).
    let voiced = rms(&buf[2 * 3 * r_in..2 * 4 * r_in]);
    assert!(db(voiced / out_noise) > 10.0);
}

#[test]
fn noise_suppression_framing_handles_odd_buffer_sizes_with_a_fixed_latency() {
    // Strength 0 = the time-aligned dry path only: the output is the input delayed by exactly LATENCY_SAMPLES.
    let mut ns = NoiseSuppressor::new();
    ns.strength = 0.0;
    ns.prepare(RATE);
    let frames = 20000;
    let mut r = Rng::new(3);
    let mut input = vec![0f32; frames * 2];
    for i in 0..frames {
        let v = (r.next_f64() - 0.5) as f32;
        input[2 * i] = v;
        input[2 * i + 1] = v;
    }
    let mut buf = input.clone();
    let sizes = [1usize, 7, 479, 480, 481, 1000, 3, 960, 129];
    let mut pos = 0;
    let mut k = 0;
    while pos < frames {
        let n = sizes[k % sizes.len()].min(frames - pos);
        ns.process(&mut buf[pos * 2..(pos + n) * 2]);
        pos += n;
        k += 1;
    }
    for i in 0..frames {
        let expected = if i >= LATENCY_SAMPLES { input[2 * (i - LATENCY_SAMPLES)] } else { 0.0 };
        assert!((buf[2 * i] - expected).abs() < 1e-6, "frame {i}: {} != {expected}", buf[2 * i]);
        assert_eq!(buf[2 * i], buf[2 * i + 1]);
    }
    assert_eq!(denoise::latency_ms(), 20.0);
}

#[test]
fn noise_suppression_passes_through_at_unsupported_sample_rates() {
    let mut ns = NoiseSuppressor::new();
    ns.prepare(4000);
    let mut buf = sine(440.0, 0.3, 4410, 0);
    let copy = buf.clone();
    ns.process(&mut buf);
    assert!(!ns.active());
    assert_eq!(copy, buf);
}

// ---------- chain ----------

fn all_on() -> MicProcessing {
    let mut s = MicProcessing { enabled: true, ..Default::default() };
    s.input_gain.gain_db = 6.0;
    s.gate.threshold_db = -45.0;
    s.compressor.mode = CompressorMode::Simple;
    s.compressor.amount = 70.0;
    s
}

/// The default mic chain with these legacy settings (BEHAVIOUR.md 17.4).
fn cfg_eq(s: &MicProcessing, eq: &EqValues) -> legato_core::chain::Chain {
    legato_core::chain::Chain::from_legacy(ChannelId::Mic, &ChannelEq { preset_id: None, values: eq.clone() }, s)
}

fn cfg(s: &MicProcessing) -> legato_core::chain::Chain {
    cfg_eq(s, &EqValues::flat(Category::Mic))
}

fn test_signal(frames: usize, seed: u64) -> Vec<f32> {
    let mut r = Rng::new(seed);
    let mut a = vec![0f32; frames * 2];
    for i in 0..frames {
        let t = i as f64 / f64::from(RATE);
        let env = 0.5 + 0.5 * (2.0 * std::f64::consts::PI * 2.0 * t).sin();
        let v = (env * 0.4 * (2.0 * std::f64::consts::PI * 220.0 * t).sin() + (r.next_f64() - 0.5) * 0.01) as f32;
        a[2 * i] = v;
        a[2 * i + 1] = v * 0.9;
    }
    a
}

#[test]
fn chain_bypass_is_bit_transparent() {
    let mut chain = MicChain::new();
    chain.configure(&cfg(&MicProcessing { enabled: false, ..Default::default() }));
    let mut buf = test_signal(RATE as usize, 1);
    let copy = buf.clone();
    for c in buf.chunks_mut(960) {
        chain.process(c, RATE);
    }
    assert_eq!(copy, buf);

    let mut all_off = MicProcessing { enabled: true, ..Default::default() };
    all_off.input_gain.enabled = false;
    all_off.high_pass.enabled = false;
    all_off.noise_suppression.enabled = false;
    all_off.gate.enabled = false;
    all_off.compressor.enabled = false;
    all_off.limiter.enabled = false;
    let mut chain2 = MicChain::new();
    let mut off_eq = EqValues::flat(Category::Mic);
    off_eq.enabled = false;
    chain2.configure(&cfg_eq(&all_off, &off_eq));
    let mut buf = copy.clone();
    chain2.process(&mut buf, RATE);
    assert_eq!(copy, buf);
}

#[test]
fn chain_output_does_not_depend_on_buffer_sizes() {
    let c = cfg(&all_on());
    let run = |sizes: &[usize]| {
        let mut chain = MicChain::new();
        chain.configure(&c);
        let mut buf = test_signal(30000, 1);
        let frames = buf.len() / 2;
        let (mut pos, mut k) = (0, 0);
        while pos < frames {
            let n = sizes[k % sizes.len()].min(frames - pos);
            chain.process(&mut buf[pos * 2..(pos + n) * 2], RATE);
            pos += n;
            k += 1;
        }
        buf
    };
    let a = run(&[30000]);
    let b = run(&[1, 13, 480, 441, 1023, 7]);
    for i in 0..a.len() {
        assert!((a[i] - b[i]).abs() < 1e-5, "sample {i}: {} vs {}", a[i], b[i]);
    }
}

#[test]
fn chain_output_stays_below_the_limiter_ceiling_and_is_never_nan() {
    let mut s = all_on();
    s.input_gain.gain_db = 20.0;
    s.limiter.ceiling_db = -2.0;
    let mut chain = MicChain::new();
    chain.configure(&cfg(&s));
    let mut buf = test_signal(RATE as usize, 1);
    buf[100] = f32::NAN;
    buf[2001] = f32::INFINITY;
    buf[3000] = 1e30;
    for c in buf.chunks_mut(960) {
        chain.process(c, RATE);
    }
    assert!(buf.iter().all(|x| x.is_finite()));
    assert!(f64::from(peak(&buf)) <= lin(-2.0) + 1e-6);

    let mut tiny = vec![1e-39f32; 2 * 4800];
    chain.process(&mut tiny, RATE);
    assert!(tiny.iter().all(|x| x.is_finite() && x.abs() < 1e-3));
}

#[test]
fn chain_switches_stages_and_bypass_without_clicks() {
    let amp = 0.5;
    let max_step = 2.0 * std::f64::consts::PI * 200.0 / f64::from(RATE) * amp;
    let mut s = MicProcessing { enabled: false, ..Default::default() };
    s.noise_suppression.enabled = false;
    s.high_pass.enabled = false;
    s.gate.enabled = true;
    s.gate.threshold_db = -10.0;
    s.gate.range_db = -90.0;
    let mut chain = MicChain::new();
    chain.configure(&cfg(&s));
    let mut all: Vec<f32> = Vec::new();
    let mut frame = 0;
    let mut run = |chain: &mut MicChain, frames: usize| {
        let mut buf = sine(200.0, amp, frames, frame);
        frame += frames;
        for c in buf.chunks_mut(2 * 480) {
            chain.process(c, RATE);
        }
        all.extend_from_slice(&buf);
    };
    run(&mut chain, 4800);
    s.gate.threshold_db = -60.0;
    s.enabled = true;
    chain.configure(&cfg(&s));
    run(&mut chain, 4800);
    s.input_gain.gain_db = -12.0;
    chain.configure(&cfg(&s));
    run(&mut chain, 4800);
    s.gate.threshold_db = 0.0;
    s.gate.release_ms = 1.0;
    s.limiter.enabled = false;
    chain.configure(&cfg(&s));
    run(&mut chain, 4800);
    s.enabled = false;
    chain.configure(&cfg(&s));
    run(&mut chain, 4800);
    let mut worst = 0f64;
    for i in (2..all.len()).step_by(2) {
        worst = worst.max(f64::from((all[i] - all[i - 2]).abs()));
    }
    assert!(worst < max_step * 3.0, "largest step {worst:.4} vs clean {max_step:.4}");
}

#[test]
fn chain_meters_report_levels_gate_and_gain_reduction() {
    let mut s = all_on();
    s.noise_suppression.enabled = false;
    s.gate.threshold_db = -30.0;
    let mut chain = MicChain::new();
    chain.configure(&cfg(&s));
    let mut loud = sine(1000.0, 0.9, RATE as usize / 2, 0);
    chain.process(&mut loud, RATE);
    let m = chain.take_meters().legacy_mic();
    assert!(m.active);
    assert!(m.gate_open);
    assert!(m.input > 0.9);
    assert!(m.compressor_reduction_db > 3.0);
    assert!(m.voice_probability.is_none());

    chain.process(&mut sine(1000.0, 0.001, RATE as usize, 0), RATE);
    let m = chain.take_meters().legacy_mic();
    assert!(!m.gate_open);
    assert!(m.gate_reduction_db > 40.0);
}

#[test]
fn chain_reports_voice_probability_when_the_denoiser_runs() {
    let mut chain = MicChain::new();
    chain.configure(&cfg(&all_on()));
    let mut buf = test_signal(RATE as usize / 2, 4);
    chain.process(&mut buf, RATE);
    let m = chain.take_meters().legacy_mic();
    assert!(m.voice_probability.is_some_and(|v| (0.0..=1.0).contains(&v)));
}

#[test]
fn denoiser_latency_matches_the_spec_formula() {
    for rate in [8000u32, 16000, 44100, 48000, 96000, 192000] {
        let a = denoise::latency_ms_at(rate);
        let b = legato_core::num::denoiser_latency_ms(rate);
        assert!((a - b).abs() < 1e-9, "{rate}: {a} vs {b}");
    }
    assert_eq!(denoise::resample_prime_samples(44100), 74);
    assert_eq!(denoise::resample_prime_samples(96000), 145);
    assert!(!denoise::supports_rate(4000));
    assert!(denoise::supports_rate(8000) && denoise::supports_rate(192000));
}

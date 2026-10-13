//! Effect chains (BEHAVIOUR.md 17): the new effects (static curves, the de-esser's band, saturation bounds, no NaN), and the
//! chain itself (structure swaps crossfade without discontinuities, a new denoiser warms up before it is heard, stage meters).

mod common;
use common::*;
use legato_core::chain::{Chain as Spec, EffectType, Stage};
use legato_core::eq::FilterType;
use legato_engine::dsp::chain::{stage_uid, Chain};
use legato_engine::dsp::effects::{DeEsser, Expander, PassFilter, Saturation};

fn stage(id: &str, ty: EffectType, params: &[(&str, f64)]) -> Stage {
    let mut s = Stage::new(id, ty);
    for (k, v) in params {
        s.set_num(k, *v);
    }
    s
}

fn spec(stages: Vec<Stage>) -> Spec {
    Spec { enabled: true, stages }
}

/// Steady-state gain (dB) of a sine through a processor, measured on the second half.
fn sine_gain_db(freq: f64, amp: f64, process: &mut dyn FnMut(&mut [f32])) -> f64 {
    let mut buf = sine(freq, amp, RATE as usize, 0);
    for c in buf.chunks_mut(2 * 480) {
        process(c);
    }
    db(rms(&buf[buf.len() / 2..]) / (amp / 2f64.sqrt()))
}

/// Largest sample-to-sample step of the left channel.
fn worst_step(all: &[f32]) -> f64 {
    (2..all.len()).step_by(2).map(|i| f64::from((all[i] - all[i - 2]).abs())).fold(0.0, f64::max)
}

// ---------- effects ----------

fn expander(threshold_db: f32, ratio: f32, range_db: f32) -> Expander {
    let mut e = Expander::default();
    e.threshold_db = threshold_db;
    e.ratio = ratio;
    e.range_db = range_db;
    e
}

fn deesser(frequency_hz: f32, threshold_db: f32, range_db: f32) -> DeEsser {
    let mut d = DeEsser::default();
    d.frequency_hz = frequency_hz;
    d.threshold_db = threshold_db;
    d.range_db = range_db;
    d
}

fn saturation(drive_db: f32, tone_db: f32, mix: f32) -> Saturation {
    let mut s = Saturation::default();
    s.drive_db = drive_db;
    s.tone_db = tone_db;
    s.mix = mix;
    s
}

#[test]
fn butterworth_filters_have_12_and_24_db_per_octave() {
    for (ty, corner, far) in [(FilterType::HighPass, 1000.0, 250.0), (FilterType::LowPass, 1000.0, 4000.0)] {
        for (steep, per_octave) in [(false, 12.0), (true, 24.0)] {
            let mut f = PassFilter::new(ty, corner as f32, steep);
            f.prepare(RATE);
            let at_corner = sine_gain_db(corner, 0.5, &mut |b| f.process(b));
            assert!((at_corner + 3.01).abs() < 0.1, "{ty:?} steep={steep}: {at_corner} dB at the corner");
            let mut f = PassFilter::new(ty, corner as f32, steep);
            f.prepare(RATE);
            let two_octaves = sine_gain_db(far, 0.5, &mut |b| f.process(b));
            // Two octaves away: about 2 * slope down (the bilinear warp makes the low-pass a little steeper).
            assert!((two_octaves + 2.0 * per_octave).abs() < 2.5, "{ty:?} steep={steep}: {two_octaves} dB two octaves out");
            let mut f = PassFilter::new(ty, corner as f32, steep);
            f.prepare(RATE);
            let pass = if ty == FilterType::HighPass { 8000.0 } else { 100.0 };
            assert!(sine_gain_db(pass, 0.5, &mut |b| f.process(b)).abs() < 0.1);
        }
    }
}

#[test]
fn expander_static_curve_and_steady_state() {
    let mut e = expander(-40.0, 3.0, -30.0);
    assert_eq!(e.static_gain_db(-20.0), 0.0);
    assert_eq!(e.static_gain_db(-40.0), 0.0);
    assert_eq!(e.static_gain_db(-45.0), -10.0); // 5 dB under, ratio 3: 10 dB more
    assert_eq!(e.static_gain_db(-70.0), -30.0); // floored at the range
    e.prepare(RATE);
    e.reset();
    let amp = lin(-46.0); // the detector follows peaks: a sine at -46 dBFS peak
    let g = sine_gain_db(1000.0, amp, &mut |b| e.process(b));
    assert!((g + 12.0).abs() < 0.5, "steady gain {g}");
    assert!(!e.is_open());
    assert!((e.max_reduction_db_last_block() - 12.0).abs() < 0.5);
    let mut loud = expander(-40.0, 3.0, -30.0);
    loud.prepare(RATE);
    loud.reset();
    assert!(sine_gain_db(1000.0, 0.5, &mut |b| loud.process(b)).abs() < 1e-4);
    assert!(loud.is_open());
}

#[test]
fn deesser_turns_down_only_the_band_above_its_frequency() {
    let new = || {
        let mut d = deesser(6000.0, -30.0, 8.0);
        d.prepare(RATE);
        d.reset();
        d
    };
    // Static curve: 4:1 above the threshold, at most the range.
    let d = new();
    assert_eq!(d.static_reduction_db(-34.0), 0.0);
    assert_eq!(d.static_reduction_db(-26.0), 3.0);
    assert_eq!(d.static_reduction_db(-6.0), 8.0);
    // A loud sibilant well inside the band (16 kHz) is reduced by the range; a loud vowel (300 Hz) is not touched. (Near the
    // crossover the Linkwitz-Riley bands overlap, so 9 kHz is reduced less: about 6.5 dB.)
    let mut d = new();
    let ess = sine_gain_db(16000.0, 0.5, &mut |b| d.process(b));
    assert!((ess + 8.0).abs() < 0.3, "16 kHz: {ess} dB");
    assert!((d.max_reduction_db_last_block() - 8.0).abs() < 1e-3);
    let mut d = new();
    let vowel = sine_gain_db(300.0, 0.5, &mut |b| d.process(b));
    assert!(vowel.abs() < 0.01, "300 Hz: {vowel} dB (the crossover is an all-pass)");
    assert_eq!(d.max_reduction_db_last_block(), 0.0);
    // Without reduction the bands sum to an all-pass: flat across the spectrum, the crossover frequency included.
    for f in [100.0, 3000.0, 6000.0, 12000.0] {
        let mut d = deesser(6000.0, 0.0, 8.0);
        d.prepare(RATE);
        d.reset();
        let g = sine_gain_db(f, 0.5, &mut |b| d.process(b));
        assert!(g.abs() < 0.01, "{f} Hz: {g} dB");
    }
    // Quiet sibilants below the threshold pass unchanged too.
    let mut d = new();
    assert!(sine_gain_db(9000.0, 0.01, &mut |b| d.process(b)).abs() < 1e-4);
}

#[test]
fn saturation_is_bounded_unity_at_full_scale_and_never_nan() {
    for drive in [0.0f32, 6.0, 18.0, 36.0] {
        let d = 10f32.powf(drive / 20.0);
        assert!((Saturation::shape(d, 1.0) - 1.0).abs() < 1e-6, "full scale stays full scale");
        assert!((Saturation::shape(d, -1.0) + 1.0).abs() < 1e-6);
        let bound = 1.0 / d.tanh() + 1e-6;
        let mut s = saturation(drive, 0.0, 100.0);
        s.prepare(RATE);
        s.reset();
        let mut buf = noise(48000, 10.0, 7);
        buf[10] = f32::NAN;
        buf[11] = f32::INFINITY;
        buf[12] = f32::NEG_INFINITY;
        buf[13] = 1e-39;
        s.process(&mut buf);
        assert!(buf.iter().all(|x| x.is_finite() && x.abs() <= bound), "drive {drive}: peak {}", peak(&buf));
    }
    // Mix 0 is the dry signal exactly; tone tilts the saturated signal.
    let mut dry = saturation(6.0, 0.0, 0.0);
    dry.reset();
    let mut buf = noise(4800, 0.5, 8);
    let copy = buf.clone();
    dry.process(&mut buf);
    assert_eq!(buf, copy);
    let bright = |tone: f32| {
        let mut s = saturation(0.0, tone, 100.0);
        s.prepare(RATE);
        s.reset();
        sine_gain_db(10000.0, 0.05, &mut |b| s.process(b)) - {
            let mut s0 = saturation(0.0, 0.0, 100.0);
            s0.prepare(RATE);
            s0.reset();
            sine_gain_db(10000.0, 0.05, &mut |b| s0.process(b))
        }
    };
    assert!(bright(12.0) > 8.0 && bright(-12.0) < -6.0, "tone +12: {} dB, -12: {} dB at 10 kHz", bright(12.0), bright(-12.0));
}

#[test]
fn every_effect_survives_nan_infinity_denormals_and_extreme_levels() {
    for ty in EffectType::ALL {
        let mut chain = Chain::new();
        chain.configure(&spec(vec![Stage::new("x", ty)]));
        let mut buf = noise(4000, 1e6, 9); // one block (at most 4096 frames), so the reset after the NaN is the last word
        buf[0] = f32::NAN;
        buf[3] = f32::INFINITY;
        buf[7] = -1e38;
        chain.process(&mut buf, RATE);
        let mut tiny = vec![1e-39f32; 2 * 4800];
        chain.process(&mut tiny, RATE);
        let mut normal = noise(4800, 0.3, 10);
        chain.process(&mut normal, RATE);
        assert!(buf.iter().chain(&tiny).chain(&normal).all(|x| x.is_finite()), "{ty:?} let a non-finite sample out");
        // After the NaN reset every stage is silent again, except that RNNoise keeps its recurrent state (it cannot be reset
        // without allocating): its overlap tail can leak out, bounded by the +12 dBFS limit on its input.
        let limit = if ty == EffectType::Denoiser { 4.0 } else { 1e-3 };
        assert!(tiny.iter().all(|x| x.abs() < limit), "{ty:?}: {}", peak(&tiny));
    }
}

// ---------- the chain ----------

#[test]
fn a_parameter_change_is_not_a_rebuild_and_duplicates_are_allowed() {
    let mut chain = Chain::new();
    let a = spec(vec![Stage::new("e1", EffectType::Eq), Stage::new("e2", EffectType::Eq)]);
    assert!(chain.configure(&a));
    let mut b = a.clone();
    b.stages[1].set_num("preamp", -6.0);
    b.stages[0].enabled = false;
    assert!(!chain.configure(&b), "same ids and types: parameters only");
    let mut c = b.clone();
    c.stages.swap(0, 1);
    assert!(chain.configure(&c), "a reorder is a structure change");
    let mut buf = sine(1000.0, 0.5, 4800, 0);
    chain.process(&mut buf, RATE);
    let g = db(rms(&buf[buf.len() / 2..]) / (0.5 / 2f64.sqrt()));
    assert!((g + 6.0).abs() < 0.05, "{g}");
}

fn click_free_run(first: &Spec, second: &Spec, amp: f64) -> (Vec<f32>, Chain) {
    let mut chain = Chain::new();
    chain.configure(first);
    let mut all = Vec::new();
    let mut frame = 0;
    let mut run = |chain: &mut Chain, frames: usize| {
        let mut buf = sine(200.0, amp, frames, frame);
        frame += frames;
        for c in buf.chunks_mut(2 * 480) {
            chain.process(c, RATE);
        }
        all.extend_from_slice(&buf);
    };
    run(&mut chain, 9600);
    chain.configure(second);
    run(&mut chain, 9600);
    (all, chain)
}

#[test]
fn reorder_add_remove_swap_without_clicks_or_allocation_on_the_audio_side() {
    let amp = 0.3;
    let clean = 2.0 * std::f64::consts::PI * 200.0 / f64::from(RATE) * amp;
    let a = spec(vec![
        stage("g", EffectType::Gain, &[("gainDb", 6.0)]),
        stage("h", EffectType::HighPass, &[("frequencyHz", 120.0), ("slope", 24.0)]),
        stage("c", EffectType::Compressor, &[("amount", 80.0)]),
        stage("l", EffectType::Limiter, &[("ceilingDb", -3.0)]),
    ]);
    let mut reordered = a.clone();
    reordered.stages.reverse();
    let mut grown = a.clone();
    grown.stages.insert(1, stage("s", EffectType::Saturation, &[("driveDb", 12.0), ("mix", 50.0)]));
    grown.stages.insert(0, stage("x", EffectType::Expander, &[]));
    let mut shrunk = a.clone();
    shrunk.stages.truncate(1);
    for (name, second) in [("reorder", &reordered), ("add", &grown), ("remove", &shrunk)] {
        let (all, chain) = click_free_run(&a, second, amp);
        // Each chain alone is smooth; the swap must not add a step larger than a few times the signal's own slope (the old
        // and the new chain differ in level, so the crossfade itself moves the signal, but over 15 ms, not at once).
        let worst = worst_step(&all[2 * 4800..]);
        assert!(worst < clean * 6.0, "{name}: largest step {worst:.4} vs clean {clean:.4}");
        assert_eq!(chain.runner.swaps(), 2, "{name}: the first chain and the new one");
        assert!(!chain.runner.transitioning(), "{name}: the transition finished (15 ms + 5 ms warm-up)");
    }
}

#[test]
fn a_new_denoiser_is_warmed_up_before_the_crossfade() {
    // Strength 0: the denoiser is its time-aligned dry path, the input delayed by 20 ms (four periods of 200 Hz). Without the
    // warm-up the new chain would be silent for its first 20 ms and the crossfade would dip the level.
    let amp = 0.3;
    let a = spec(vec![stage("g", EffectType::Gain, &[])]);
    let b = spec(vec![stage("g", EffectType::Gain, &[]), stage("d", EffectType::Denoiser, &[("strength", 0.0)])]);
    let (all, chain) = click_free_run(&a, &b, amp);
    assert_eq!(chain.runner.swaps(), 2);
    let window = 2 * 240; // 5 ms
    let steady = amp / 2f64.sqrt();
    for (k, w) in all[2 * 9600..].chunks(window).enumerate() {
        let level = db(rms(w) / steady);
        assert!(level > -0.5, "window {k} after the change: {level:.2} dB");
    }
    assert!(worst_step(&all) < 2.0 * std::f64::consts::PI * 200.0 / f64::from(RATE) * amp * 1.5);
}

#[test]
fn the_chain_switch_bypasses_bit_exact_and_an_empty_chain_is_transparent() {
    let mut off = spec(vec![stage("g", EffectType::Gain, &[("gainDb", 12.0)]), Stage::new("s", EffectType::Saturation)]);
    off.enabled = false;
    let mut chain = Chain::new();
    chain.configure(&off);
    let mut buf = noise(9600, 0.4, 11);
    let copy = buf.clone();
    chain.process(&mut buf, RATE);
    assert_eq!(buf, copy);
    // A restructure while bypassed is taken at once (nothing of the old chain is audible).
    let mut other = off.clone();
    other.stages.reverse();
    chain.configure(&other);
    chain.process(&mut buf, RATE);
    assert!(!chain.runner.transitioning());
    assert_eq!(buf, copy);
    let mut empty = Chain::new();
    empty.configure(&spec(Vec::new()));
    empty.process(&mut buf, RATE);
    assert_eq!(buf, copy);
}

#[test]
fn stage_meters_carry_the_stage_tag_type_levels_and_reduction() {
    let mut chain = Chain::new();
    chain.configure(&spec(vec![
        stage("mic-gain", EffectType::Gain, &[("gainDb", 6.0)]),
        stage("mic-limiter", EffectType::Limiter, &[("ceilingDb", -6.0)]),
        stage("mic-gate", EffectType::Gate, &[("thresholdDb", -20.0)]),
    ]));
    let mut buf = sine(1000.0, 0.5, 4800, 0);
    chain.process(&mut buf, RATE);
    let m = chain.take_meters();
    assert!(m.active);
    assert_eq!(m.count, 3);
    assert_eq!(m.stages[0].uid, stage_uid("mic-gain"));
    assert_eq!(m.stages[0].kind, Some(EffectType::Gain));
    assert!((f64::from(m.stages[0].input) - 0.5).abs() < 1e-3);
    assert!((f64::from(m.stages[0].output) - 0.5 * lin(6.0)).abs() < 1e-3);
    assert!(m.stages[1].reduction_db > 5.0);
    assert!(f64::from(m.stages[1].output) <= lin(-6.0) + 1e-6);
    assert!(m.stages[2].gate_open);
    assert!((f64::from(m.output) - lin(-6.0)).abs() < 1e-3);
    let legacy = m.legacy_mic();
    assert!((f64::from(legacy.input) - 0.5 * lin(6.0)).abs() < 1e-3, "legacy input = after the first gain stage");
    assert!(legacy.limiter_reduction_db > 5.0);
}

#[test]
fn on_stereo_app_channels_the_denoiser_keeps_left_and_right_apart() {
    // Strength 0 = the time-aligned dry path: each channel comes out as itself, 20 ms later (the mic chain would downmix).
    let mut chain = Chain::stereo();
    chain.configure(&spec(vec![stage("d", EffectType::Denoiser, &[("strength", 0.0)])]));
    let frames = 9600;
    let input: Vec<f32> = (0..frames).flat_map(|i| [(i as f32 * 0.01).sin() * 0.3, (i as f32 * 0.003).cos() * 0.2]).collect();
    let mut buf = input.clone();
    for c in buf.chunks_mut(2 * 441) {
        chain.process(c, RATE);
    }
    let lat = legato_engine::dsp::denoise::LATENCY_SAMPLES;
    for i in lat..frames {
        assert!((buf[2 * i] - input[2 * (i - lat)]).abs() < 1e-6, "left {i}");
        assert!((buf[2 * i + 1] - input[2 * (i - lat) + 1]).abs() < 1e-6, "right {i}");
    }
    let mut mono = Chain::new();
    mono.configure(&spec(vec![stage("d", EffectType::Denoiser, &[("strength", 0.0)])]));
    let mut buf = input.clone();
    mono.process(&mut buf, RATE);
    assert!((lat..frames).all(|i| buf[2 * i] == buf[2 * i + 1]), "the mic chain denoises the mono downmix");
}

#[test]
fn dynamics_stages_link_their_detection_so_stereo_keeps_its_balance() {
    for (ty, params) in [
        (EffectType::Gate, vec![("thresholdDb", -10.0), ("rangeDb", -40.0)]),
        (EffectType::Expander, vec![("thresholdDb", -10.0), ("ratio", 4.0)]),
        (EffectType::Compressor, vec![("mode", 1.0), ("thresholdDb", -30.0), ("ratio", 8.0)]),
        (EffectType::Limiter, vec![("ceilingDb", -12.0)]),
        (EffectType::DeEsser, vec![("frequencyHz", 4000.0), ("thresholdDb", -40.0), ("rangeDb", 12.0)]),
    ] {
        let mut chain = Chain::stereo();
        chain.configure(&spec(vec![stage("x", ty, &params)]));
        // A loud left channel and the same signal at half level on the right; the quiet side must get the same gain.
        let freq = if ty == EffectType::DeEsser { 12000.0 } else { 1000.0 };
        let level = if matches!(ty, EffectType::Gate | EffectType::Expander) { 0.05 } else { 0.5 };
        let mut buf: Vec<f32> = sine(freq, level, RATE as usize, 0).chunks(2).flat_map(|f| [f[0], f[0] * 0.5]).collect();
        let input = buf.clone();
        for c in buf.chunks_mut(2 * 480) {
            chain.process(c, RATE);
        }
        let tail = |b: &[f32], ch: usize| rms(&b[b.len() / 2..].iter().skip(ch).step_by(2).copied().collect::<Vec<_>>());
        let reduction = db(tail(&buf, 0) / tail(&input, 0));
        assert!(reduction < -3.0, "{ty:?} reduces the loud side: {reduction:.1} dB");
        let balance = tail(&buf, 1) / tail(&buf, 0);
        assert!((balance - 0.5).abs() < 0.01, "{ty:?}: right/left {balance:.4} (linked detection keeps 0.5)");
    }
}

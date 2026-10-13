//! Biquad design, the per-channel EQ processor and its safety limiter (port of the .NET EqDspTests).

// 0.7071 is the spec's shelf/Butterworth Q (BEHAVIOUR.md 5), not an approximation of 1/sqrt(2).
#![allow(clippy::approx_constant)]

mod common;
use common::*;
use legato_core::eq::{design, magnitude_db, EqValues, FilterType};
use legato_core::model::Category;
use legato_engine::dsp::eq::{response, EqParams, EqProcessor};

fn flat() -> EqValues {
    EqValues::flat(Category::Channel)
}

fn processor(v: &EqValues) -> EqProcessor {
    let mut p = EqProcessor::new();
    p.prepare(RATE);
    p.set(Some(EqParams::from_values(v)));
    p
}

fn fs() -> f64 {
    f64::from(RATE)
}

#[test]
fn peaking_magnitude_at_centre_equals_gain() {
    for (f, gain, q) in [(1000.0, 12.0, 1.41), (100.0, -12.0, 0.5), (31.0, 6.0, 10.0), (16000.0, -6.0, 0.1), (5000.0, 3.5, 2.0)] {
        let c = design(FilterType::Peaking, fs(), f, gain, q);
        let m = magnitude_db(&c, f, fs());
        assert!((m - gain).abs() <= 0.1, "{f} Hz {gain} dB q {q}: {m}");
    }
}

#[test]
fn shelf_is_half_gain_at_corner_and_full_gain_on_the_shelf() {
    for (ty, f, gain) in [
        (FilterType::LowShelf, 200.0, 12.0),
        (FilterType::LowShelf, 1000.0, -9.0),
        (FilterType::HighShelf, 2000.0, 12.0),
        (FilterType::HighShelf, 1000.0, -6.0),
    ] {
        let c = design(ty, fs(), f, gain, 0.7071);
        assert!((magnitude_db(&c, f, fs()) - gain / 2.0).abs() <= 0.1);
        let plateau = if ty == FilterType::LowShelf { 2.0 } else { 23500.0 };
        assert!((magnitude_db(&c, plateau, fs()) - gain).abs() <= 0.1);
    }
}

#[test]
fn pass_filters_have_magnitude_q_at_cutoff() {
    for (ty, f, q) in [
        (FilterType::LowPass, 1000.0, 0.7071),
        (FilterType::LowPass, 5000.0, 2.0),
        (FilterType::HighPass, 80.0, 0.7071),
        (FilterType::HighPass, 2000.0, 0.5),
    ] {
        let c = design(ty, fs(), f, 0.0, q);
        let expected = 20.0 * f64::log10(q);
        assert!((magnitude_db(&c, f, fs()) - expected).abs() <= 0.1);
        let pass = if ty == FilterType::LowPass { 10.0 } else { 20000.0 };
        assert!(magnitude_db(&c, pass, fs()).abs() <= 0.1);
    }
}

#[test]
fn notch_removes_its_centre_and_passes_elsewhere() {
    let c = design(FilterType::Notch, fs(), 1000.0, 0.0, 5.0);
    assert!(magnitude_db(&c, 1000.0, fs()) < -100.0);
    assert!(magnitude_db(&c, 100.0, fs()).abs() <= 0.1);
    assert!(magnitude_db(&c, 10000.0, fs()).abs() <= 0.1);
}

#[test]
fn every_type_is_stable_at_extreme_parameters() {
    for rate in [16000.0, 44100.0, 48000.0, 96000.0] {
        for ty in FilterType::ALL {
            for f in [20.0, 20000.0, 1e9, -5.0, f64::NAN] {
                for q in [0.1, 10.0, 0.0, f64::INFINITY] {
                    for g in [-12.0, 12.0, 1e6] {
                        let c = design(ty, rate, f, g, q);
                        assert!((c.b0 + c.b1 + c.b2 + c.a1 + c.a2).is_finite());
                        assert!(c.a2.abs() < 1.0 && c.a1.abs() < 1.0 + c.a2, "unstable {ty:?} {rate} {f} {q} {g}: {c:?}");
                    }
                }
            }
        }
    }
}

#[test]
fn flat_eq_is_bit_transparent() {
    let mut p = processor(&flat());
    for block in 0..20 {
        let input = noise(480, 0.99, block);
        let mut buf = input.clone();
        p.process(&mut buf);
        assert_eq!(input, buf);
    }
}

#[test]
fn disabled_bands_and_disabled_eq_are_bit_transparent() {
    let mut v = flat();
    for b in &mut v.bands {
        b.gain = 9.0;
        b.enabled = false;
    }
    let mut p = processor(&v);
    let input = noise(1024, 0.9, 1);
    let mut buf = input.clone();
    p.process(&mut buf);
    assert_eq!(input, buf);

    let mut loud = flat();
    loud.enabled = false;
    loud.bass_boost = 12.0;
    loud.bands[0].ty = FilterType::HighPass;
    let mut p = processor(&loud);
    let mut buf = input.clone();
    p.process(&mut buf);
    assert_eq!(input, buf);
}

#[test]
fn effect_switch_off_leaves_the_buffer_untouched() {
    let mut v = flat();
    v.preamp = 12.0;
    let mut p = processor(&v);
    p.enabled = false;
    let input = noise(256, 0.5, 3);
    let mut buf = input.clone();
    p.process(&mut buf);
    assert_eq!(input, buf);
}

#[test]
fn peaking_band_changes_a_sine_by_its_gain() {
    let mut v = flat();
    v.limiter = false;
    v.bands[5].gain = 6.0;
    let mut p = processor(&v);
    let mut pk = 0f32;
    for block in 0..100 {
        let mut buf = sine(1000.0, 0.25, 480, block * 480);
        p.process(&mut buf);
        if block > 50 {
            pk = pk.max(peak(&buf));
        }
    }
    let d = db(f64::from(pk) / 0.25);
    assert!((5.9..=6.1).contains(&d), "{d}");
}

#[test]
fn limiter_keeps_output_at_or_below_0_dbfs() {
    let mut v = flat();
    v.preamp = 12.0;
    v.bass_boost = 12.0;
    v.treble_boost = 12.0;
    for b in &mut v.bands {
        b.gain = 12.0;
    }
    let mut p = processor(&v);
    for block in 0..200 {
        let mut buf = if block % 2 == 0 { sine(100.0, 1.0, 480, block * 480) } else { noise(480, 1.0, block as u64) };
        p.process(&mut buf);
        assert!(buf.iter().all(|s| s.abs() <= 1.0 && s.is_finite()));
    }
}

#[test]
fn without_limiter_boosts_exceed_full_scale() {
    let mut v = flat();
    v.preamp = 12.0;
    v.limiter = false;
    let mut p = processor(&v);
    let mut buf = sine(1000.0, 0.5, 480, 0);
    p.process(&mut buf);
    assert!(peak(&buf) > 1.5);
}

#[test]
fn decaying_state_is_flushed_to_exact_zero_without_denormals() {
    let mut v = flat();
    v.limiter = false;
    for (i, b) in v.bands.iter_mut().enumerate() {
        b.gain = if i % 2 == 0 { 12.0 } else { -12.0 };
    }
    v.bands[0].ty = FilterType::HighPass;
    v.bands[9].ty = FilterType::LowPass;
    v.bands[4].ty = FilterType::Notch;
    v.bands[4].q = 10.0;
    let mut p = processor(&v);
    let mut impulse = vec![0f32; 960];
    impulse[0] = 1.0;
    impulse[1] = 1.0;
    p.process(&mut impulse);
    let mut buf = vec![0f32; 960];
    for block in 0..4000 {
        buf.fill(0.0);
        p.process(&mut buf);
        assert!(buf.iter().all(|s| !s.is_subnormal() && !s.is_nan()), "bad sample in block {block}");
    }
    assert!(buf.iter().all(|&s| s == 0.0));
}

#[test]
fn nan_input_does_not_poison_the_filter_state() {
    let mut v = flat();
    v.bands[2].gain = 6.0;
    let mut p = processor(&v);
    let mut bad = sine(440.0, 0.5, 480, 0);
    bad[100] = f32::NAN;
    p.process(&mut bad);
    let mut good = sine(440.0, 0.5, 480, 480);
    p.process(&mut good);
    assert!(good.iter().all(|s| s.is_finite()));
}

#[test]
fn coefficient_swap_is_click_free() {
    let mut up = flat();
    up.bands[5].gain = 6.0;
    let mut down = up.clone();
    down.bands[5].gain = -6.0;
    let mut p = processor(&up);
    let max_step = |b: &[f32], prev: f32| {
        let mut m = (b[0] - prev).abs();
        for i in (2..b.len()).step_by(2) {
            m = m.max((b[i] - b[i - 2]).abs());
        }
        m
    };
    let (mut last, mut steady, mut transition) = (0f32, 0f32, 0f32);
    for block in 0..60 {
        if block == 40 {
            p.set(Some(EqParams::from_values(&down)));
        }
        let mut buf = sine(1000.0, 0.25, 480, block * 480);
        p.process(&mut buf);
        let step = max_step(&buf, last);
        last = buf[buf.len() - 2];
        if block > 20 && block < 40 {
            steady = steady.max(step);
        }
        if block >= 40 {
            transition = transition.max(step);
        }
    }
    assert!(transition <= steady * 1.02, "transition step {transition} > steady {steady}");
}

#[test]
fn response_curve_matches_configuration() {
    let mut v = flat();
    let f = [20.0, 100.0, 1000.0, 10000.0, 20000.0];
    let d = response(&EqParams::from_values(&v), &f, 48000.0);
    assert!(d.iter().all(|x| x.abs() < 1e-6));
    v.preamp = -3.0;
    v.bands[5].gain = 6.0;
    let d = response(&EqParams::from_values(&v), &f, 48000.0);
    assert!((2.9..=3.1).contains(&d[2]));
    assert!((-3.1..=-2.9).contains(&d[0]));
    // Same numbers as the server's /eq/response design (legato-core).
    let core: Vec<f64> = legato_core::eq::response(&v, 2).iter().map(|p| p.gain_db).collect();
    let mine = response(&EqParams::from_values(&v), &[20.0, 20000.0], 48000.0);
    assert!((core[0] - mine[0]).abs() < 1e-9 && (core[1] - mine[1]).abs() < 1e-9);
}

#[test]
fn odd_buffer_sizes_give_the_same_output_as_one_buffer() {
    let mut v = flat();
    v.bands[3].gain = 7.0;
    v.bass_boost = -4.0;
    v.limiter = false;
    let input = noise(5000, 0.3, 9);
    let mut a = input.clone();
    processor(&v).process(&mut a);
    let mut b = input.clone();
    let mut p = processor(&v);
    let mut pos = 0;
    for (k, n) in [1usize, 7, 479, 480, 481, 3, 1000].iter().cycle().enumerate() {
        if pos >= 5000 || k > 10_000 {
            break;
        }
        let n = (*n).min(5000 - pos);
        p.process(&mut b[pos * 2..(pos + n) * 2]);
        pos += n;
    }
    for i in 0..a.len() {
        assert!((a[i] - b[i]).abs() < 1e-6, "sample {i}");
    }
}

#[test]
fn bass_boost_preset_leaves_headroom_so_the_limiter_only_catches_full_scale_sub_bass() {
    // bass +6 (low shelf, 100 Hz) with preamp -4: at most +2 dB anywhere, so a tone at -3 dBFS never reaches the limiter
    // (BEHAVIOUR.md 5.5). A full-scale 50 Hz tone still goes over, and the limiter holds it at 0 dBFS.
    let v = legato_core::presets::find_builtin("bass-boost").unwrap().values.clone();
    assert_eq!((v.preamp, v.bass_boost), (-4.0, 6.0));
    for f in [20.0, 31.0, 50.0, 80.0, 100.0, 200.0, 1000.0, 10_000.0] {
        let mut p = processor(&v);
        for k in 0..100 {
            let mut buf = sine(f, lin(-3.0), 480, k * 480);
            p.process(&mut buf);
            assert!(!p.went_over(), "{f} Hz at -3 dBFS reached the limiter");
        }
    }
    let mut p = processor(&v);
    for k in 0..100 {
        let mut buf = sine(50.0, 1.0, 480, k * 480);
        p.process(&mut buf);
        assert!(peak(&buf) <= 1.0);
        if k > 10 {
            assert!(p.went_over(), "full-scale 50 Hz is +1.6 dB after the preset");
        }
    }
}

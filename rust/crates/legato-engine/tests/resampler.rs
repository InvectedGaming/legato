//! The windowed-sinc resampler and the resampled noise-suppression path (port of the .NET ResamplerTests).

mod common;
use common::*;
use legato_engine::dsp::denoise::{self, NoiseSuppressor};
use legato_engine::dsp::resampler::SincResampler;

fn run(r: &mut SincResampler, input: &[f32], sizes: &[usize]) -> Vec<f32> {
    let mut out_buf = vec![0f32; r.max_output(r.max_input())];
    let mut result = Vec::new();
    let (mut pos, mut k) = (0, 0);
    while pos < input.len() {
        let n = sizes[k % sizes.len()].min(r.max_input()).min(input.len() - pos);
        let m = r.process(&input[pos..pos + n], &mut out_buf);
        result.extend_from_slice(&out_buf[..m]);
        pos += n;
        k += 1;
    }
    result
}

#[test]
fn tone_frequency_and_level_survive_resampling_with_odd_buffer_sizes() {
    for (in_rate, out_rate) in [(44100u32, 48000u32), (48000, 44100), (96000, 48000), (48000, 96000), (16000, 48000), (48000, 8000)] {
        let mut r = SincResampler::new(1024);
        r.configure(in_rate, out_rate).unwrap();
        let freq = 997.0;
        let input = tone(freq, 0.5, in_rate, in_rate as usize);
        let output = run(&mut r, &input, &[1, 7, 441, 1023, 3, 480, 129]);
        assert!(output.iter().all(|s| s.is_finite()));
        let expected = (input.len() - r.half_width()) as f64 * f64::from(out_rate) / f64::from(in_rate);
        assert!((output.len() as f64 - expected).abs() <= 3.0, "{in_rate}->{out_rate}: {} vs {expected}", output.len());
        let steady = &output[output.len() / 4..output.len() / 4 + output.len() / 2];
        let f = dominant_frequency(steady, out_rate, 900.0, 1100.0, 1.0);
        assert!((f - freq).abs() <= 0.5, "{in_rate}->{out_rate}: {f}");
        let level = rms(steady);
        let want = 0.5 / 2f64.sqrt();
        assert!(level >= want * 0.995 && level <= want * 1.005, "{in_rate}->{out_rate}: rms {level}");
    }
}

#[test]
fn output_sample_j_is_the_input_signal_at_time_j_over_out_rate() {
    for (in_rate, out_rate) in [(44100u32, 48000u32), (96000, 48000)] {
        let mut r = SincResampler::new(1024);
        r.configure(in_rate, out_rate).unwrap();
        let freq = 1000.0;
        let input = tone(freq, 0.5, in_rate, in_rate as usize / 2);
        let output = run(&mut r, &input, &[333, 1, 1000]);
        for (j, &o) in output.iter().enumerate().take(output.len() - 10).skip(2000) {
            let ideal = 0.5 * (2.0 * std::f64::consts::PI * freq * j as f64 / f64::from(out_rate)).sin();
            assert!((f64::from(o) - ideal).abs() < 2e-4, "sample {j}: {o} vs {ideal}");
        }
    }
}

#[test]
fn downsampling_suppresses_content_above_the_new_nyquist() {
    let mut r = SincResampler::new(1024);
    r.configure(96000, 48000).unwrap();
    let output = run(&mut r, &tone(30000.0, 0.5, 96000, 96000), &[1024]);
    let steady = &output[1000..output.len() - 1000];
    let d = 20.0 * (rms(steady) / (0.5 / 2f64.sqrt()) + 1e-12).log10();
    assert!(d < -60.0, "alias at {d:.1} dB");
}

#[test]
fn silence_and_extreme_input_never_produce_nan() {
    let mut r = SincResampler::new(1024);
    r.configure(44100, 48000).unwrap();
    let mut input = vec![0f32; 5000];
    input[100] = 1e30;
    input[200] = -1e30;
    let output = run(&mut r, &input, &[17]);
    assert!(output.iter().all(|s| !s.is_nan()));
    assert!(r.configure(4000, 48000).is_err());
    assert!(r.configure(48000, 400000).is_err());
}

fn stereo(mono: &[f32]) -> Vec<f32> {
    mono.iter().flat_map(|&v| [v, v]).collect()
}

fn process_in_chunks(ns: &mut NoiseSuppressor, buf: &mut [f32], sizes: &[usize]) {
    let frames = buf.len() / 2;
    let (mut pos, mut k) = (0, 0);
    while pos < frames {
        let n = sizes[k % sizes.len()].min(frames - pos);
        ns.process(&mut buf[pos * 2..(pos + n) * 2]);
        pos += n;
        k += 1;
    }
}

#[test]
fn denoiser_dry_path_at_other_rates_is_the_input_delayed_by_the_reported_latency() {
    for rate in [44100u32, 96000] {
        let mut ns = NoiseSuppressor::new();
        ns.strength = 0.0;
        ns.prepare(rate);
        assert!(ns.can_run() && ns.resampling());
        let freq = 1000.0;
        let mono = tone(freq, 0.5, rate, rate as usize);
        let mut buf = stereo(&mono);
        process_in_chunks(&mut ns, &mut buf, &[1, 7, 441, 1023, 3000, 480, 129, 5000]);
        assert!(ns.active());
        assert_eq!(ns.underruns(), 0);
        let delay = denoise::latency_ms_at(rate) * f64::from(rate) / 1000.0;
        let expect = denoise::LATENCY_SAMPLES as f64 * f64::from(rate) / 48000.0 + denoise::resample_prime_samples(rate) as f64;
        assert!((delay - expect).abs() < 1e-6);
        for i in rate as usize / 10..mono.len() {
            let ideal = 0.5 * (2.0 * std::f64::consts::PI * freq * (i as f64 - delay) / f64::from(rate)).sin();
            assert!((f64::from(buf[2 * i]) - ideal).abs() < 5e-4, "{rate}: frame {i}: {} vs {ideal}", buf[2 * i]);
            assert_eq!(buf[2 * i], buf[2 * i + 1]);
        }
    }
}

#[test]
fn denoiser_at_other_rates_keeps_a_voice_band_tone_and_never_outputs_nan() {
    for rate in [44100u32, 96000] {
        let mut ns = NoiseSuppressor::new();
        ns.prepare(rate);
        let mut r = Rng::new(5);
        let mut mono = tone(440.0, 0.3, rate, rate as usize * 2);
        for v in &mut mono {
            *v += ((r.next_f64() - 0.5) * 0.002) as f32;
        }
        let mut buf = stereo(&mono);
        process_in_chunks(&mut ns, &mut buf, &[333, 1, 4097, 480]);
        assert_eq!(ns.underruns(), 0);
        assert!(buf.iter().all(|s| s.is_finite()));
        let left: Vec<f32> = (0..mono.len() / 2).map(|i| buf[2 * (mono.len() / 2 + i)]).collect();
        let f = dominant_frequency(&left, rate, 400.0, 480.0, 1.0);
        assert!((439.0..=441.0).contains(&f), "{rate}: {f}");
    }
}

#[test]
fn latency_report() {
    assert_eq!(denoise::latency_ms_at(48000), 20.0);
    assert!((21.6..=21.8).contains(&denoise::latency_ms_at(44100)));
    assert!((21.4..=21.6).contains(&denoise::latency_ms_at(96000)));
}

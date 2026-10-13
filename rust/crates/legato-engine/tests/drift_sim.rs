//! Offline clock simulation of the drift-correcting reader (BEHAVIOUR.md 4.1).
//!
//! A capture stream (the producer, e.g. a VAC cable on its own timer) and a render stream (the consumer, the sound card's
//! crystal) run at the same nominal rate but on clocks that differ by a configurable ppm offset. Both wake with realistic
//! scheduling jitter (gaussian plus occasional late wakes). The reader must find the true offset quickly, hold it without
//! audible wow and never run the ring dry.

use legato_engine::dsp::drift::{DriftReader, DriftTuning, MONITOR_TARGET_MS, TARGET_MS, VIRTUAL_TARGET_MS};
use legato_engine::dsp::ring::ring;

const RATE: u32 = 48_000;
const OUT_FRAMES: usize = 480; // a 10 ms WASAPI render period

/// Small deterministic PRNG (xorshift64*) with a Box-Muller gaussian.
struct Rng(u64);

impl Rng {
    fn next_f64(&mut self) -> f64 {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        (self.0.wrapping_mul(0x2545_F491_4F6C_DD1D) >> 11) as f64 / (1u64 << 53) as f64
    }

    fn gauss(&mut self) -> f64 {
        let u = self.next_f64().max(1e-12);
        let v = self.next_f64();
        (-2.0 * u.ln()).sqrt() * (2.0 * std::f64::consts::PI * v).cos()
    }

    /// Wake-up lateness in seconds: gaussian jitter (clamped at 0 early) plus a rare late wake of up to `spike` seconds.
    fn wake_jitter(&mut self, sigma: f64, spike: f64) -> f64 {
        let mut j = (self.gauss() * sigma).abs();
        if self.next_f64() < 0.01 {
            j += self.next_f64() * spike;
        }
        j
    }
}

#[derive(Clone, Copy)]
struct Scenario {
    ppm: f64,
    /// Producer packet length in seconds of its own clock (VAC timer 3 ms, a shared-mode engine period 10 ms).
    packet: f64,
    sigma: f64,
    spike: f64,
    seconds: f64,
    seed: u64,
    trace: bool,
}

struct Outcome {
    /// Seconds after the start until the correction stays within the tolerance of the true offset for good.
    settle: f64,
    /// Largest |correction - truth| (ppm) over the last 10 s.
    tail_err: f64,
    underruns: i64,
    dropped: i64,
    /// Largest change of the correction within one 10 ms period, in ppm per second.
    max_slew: f64,
    min_fill_ms: f64,
}

fn simulate_with(s: Scenario, tolerance_ppm: f64, tuning: DriftTuning) -> Outcome {
    let (tx, rx) = ring(1 << 15);
    tx.set_rate(RATE);
    let mut reader = DriftReader::new(rx).with_tuning(tuning);
    let mut rng = Rng(s.seed | 1);
    let truth = s.ppm;
    // Producer clock runs (1 + ppm) fast: a packet of `packet * RATE` frames every `packet / (1 + ppm)` true seconds.
    let p_frames = (s.packet * f64::from(RATE)).round() as usize;
    let p_period = s.packet / (1.0 + truth * 1e-6);
    let c_period = OUT_FRAMES as f64 / f64::from(RATE);
    let silence = vec![0.25f32; p_frames * 2];
    let mut out = vec![0f32; OUT_FRAMES * 2];
    let (mut pk, mut ck) = (0u64, 0u64);
    let (mut p_last, mut c_last) = (0.0f64, 0.0f64);
    let mut p_next = p_period + rng.wake_jitter(s.sigma, s.spike);
    let mut c_next = c_period + rng.wake_jitter(s.sigma, s.spike);
    let mut trace: Vec<(f64, f64)> = Vec::new();
    let mut prev_c = 1.0f64;
    let mut max_slew = 0.0f64;
    let mut min_fill = f64::MAX;
    loop {
        if p_next <= c_next {
            let now = p_next.max(p_last);
            p_last = now;
            tx.write_at(&silence, (now * 1e6) as u64);
            pk += 1;
            p_next = (pk + 1) as f64 * p_period + rng.wake_jitter(s.sigma, s.spike);
        } else {
            let now = c_next.max(c_last);
            if now > s.seconds {
                break;
            }
            c_last = now;
            reader.read_at(&mut out, RATE, (now * 1e6) as u64);
            let c = reader.correction();
            if now > 0.2 {
                max_slew = max_slew.max((c - prev_c).abs() * 1e6 / c_period);
                min_fill = min_fill.min(reader.ring().available() as f64 / f64::from(RATE) * 1000.0);
            }
            prev_c = c;
            trace.push((now, (c - 1.0) * 1e6));
            if s.trace && ck % 25 == 0 {
                let fill = reader.stats().fill_ms();
                let avail = reader.ring().available();
                println!(
                    "{now:6.2} s {:8.1} ppm, fill {fill:6.2} ms, available {avail:5}, settled {}",
                    (c - 1.0) * 1e6,
                    reader.is_settled()
                );
            }
            ck += 1;
            c_next = (ck + 1) as f64 * c_period + rng.wake_jitter(s.sigma, s.spike);
        }
    }
    let mut settle = 0.0;
    for &(t, ppm) in &trace {
        if (ppm - truth).abs() > tolerance_ppm {
            settle = t;
        }
    }
    let tail_err = trace.iter().filter(|(t, _)| *t > s.seconds - 10.0).map(|(_, p)| (p - truth).abs()).fold(0.0, f64::max);
    Outcome { settle, tail_err, underruns: reader.underruns(), dropped: reader.dropped_frames(), max_slew, min_fill_ms: min_fill }
}

const PPMS: [f64; 6] = [50.0, -50.0, 200.0, -200.0, 1000.0, -1000.0];
/// Producer packets: a VAC cable's 3 ms timer, and a shared-mode engine period of 10 ms.
const PACKETS: [f64; 2] = [0.003, 0.010];
const TOLERANCE_PPM: f64 = 20.0;

/// Wake-up jitter: half-normal with sigma 0.15 ms on both sides, plus 1 % late wake-ups of up to 2 ms.
fn scenario(ppm: f64, packet: f64, seed: u64) -> Scenario {
    Scenario { ppm, packet, sigma: 0.000_15, spike: 0.002, seconds: 30.0, seed, trace: false }
}

#[test]
fn settles_within_5_s_to_20_ppm_without_underruns_or_wow() {
    for packet in PACKETS {
        for (i, &ppm) in PPMS.iter().enumerate() {
            for seed in [3u64, 99, 1234] {
                let o = simulate_with(scenario(ppm, packet, seed * 31 + i as u64), TOLERANCE_PPM, DriftTuning::DEFAULT);
                let case = format!("{ppm} ppm, {} ms packets, seed {seed}", packet * 1000.0);
                assert!(o.settle <= 5.0, "{case}: settled after {:.2} s", o.settle);
                assert!(o.tail_err <= 15.0, "{case}: steady-state error {:.1} ppm", o.tail_err);
                assert_eq!(o.underruns, 0, "{case}");
                assert_eq!(o.dropped, 0, "{case}");
                // 2000 ppm/s is 3.5 cents per second: the pitch never moves audibly.
                assert!(o.max_slew <= 2000.0 + 1e-6, "{case}: slew {:.0} ppm/s", o.max_slew);
                assert!(o.min_fill_ms >= 5.0, "{case}: fill fell to {:.1} ms", o.min_fill_ms);
            }
        }
    }
}

#[test]
fn reports_settled_and_the_fill_once_locked() {
    let (tx, rx) = ring(1 << 15);
    tx.set_rate(RATE);
    let mut reader = DriftReader::new(rx);
    let mut out = vec![0f32; OUT_FRAMES * 2];
    let (mut produced, mut t) = (0usize, 0u64);
    for k in 0..1000u64 {
        // Producer 300 ppm fast and perfectly regular (packets of 480 or 481 frames); the consumer reads every 10 ms.
        t = k * 10_000;
        let due = ((k + 3) as f64 * 480.0 * 1.0003) as usize;
        tx.write_at(&vec![0f32; (due - produced) * 2], t);
        produced = due;
        reader.read_at(&mut out, RATE, t + 5_000);
        if k == 200 {
            assert!(!reader.stats().settled(), "not before 5 s");
        }
    }
    let st = reader.stats();
    assert!(st.settled(), "settled after 10 s (t = {t})");
    assert!((st.fill_ms() - 20.0).abs() < 2.0, "fill {}", st.fill_ms());
    assert!(((st.correction() - 1.0) * 1e6 - 300.0).abs() < 20.0, "{}", st.correction());
}

/// `DRIFT_TUNING=w_fast,t_fast,w_slow,zeta,filter_ratio,narrow_power` overrides the defaults in `report` and `trace`.
fn env_tuning() -> DriftTuning {
    match std::env::var("DRIFT_TUNING") {
        Ok(v) => {
            let x: Vec<f64> = v.split(',').map(|x| x.parse().unwrap()).collect();
            let (w_fast, t_fast, w_slow, zeta, filter_ratio, narrow_power) = (x[0], x[1], x[2], x[3], x[4], x[5]);
            let reacquire = x.get(6).copied().unwrap_or(DriftTuning::DEFAULT.reacquire);
            DriftTuning { w_fast, t_fast, w_slow, zeta, filter_ratio, narrow_power, reacquire, ..DriftTuning::DEFAULT }
        }
        Err(_) => DriftTuning::DEFAULT,
    }
}

/// Prints the table over `DRIFT_SEEDS` seeds (default 10): median and worst settle time, worst steady-state error,
/// underruns, slew and lowest fill (`cargo test --release -p legato-engine --test drift_sim -- --nocapture --ignored report`).
#[test]
#[ignore = "diagnostic output"]
fn report() {
    let seeds: u64 = std::env::var("DRIFT_SEEDS").ok().and_then(|v| v.parse().ok()).unwrap_or(10);
    for packet in PACKETS {
        for (i, &ppm) in PPMS.iter().enumerate() {
            let runs: Vec<Outcome> = (0..seeds)
                .map(|seed| {
                    let mut sc = scenario(ppm, packet, 1000 + seed * 17 + i as u64);
                    sc.seconds = 60.0;
                    simulate_with(sc, TOLERANCE_PPM, env_tuning())
                })
                .collect();
            let mut settle: Vec<f64> = runs.iter().map(|o| o.settle).collect();
            settle.sort_by(f64::total_cmp);
            let max = |f: fn(&Outcome) -> f64| runs.iter().map(f).fold(f64::MIN, f64::max);
            println!(
                "packet {:>2} ms {:>6} ppm: settle median {:>5.2} s, worst {:>5.2} s; tail error {:>5.1} ppm; underruns {}; slew {:>5.0} ppm/s; min fill {:>4.1} ms",
                packet * 1000.0,
                ppm,
                settle[settle.len() / 2],
                settle[settle.len() - 1],
                max(|o| o.tail_err),
                runs.iter().map(|o| o.underruns).sum::<i64>(),
                max(|o| o.max_slew),
                runs.iter().map(|o| o.min_fill_ms).fold(f64::MAX, f64::min),
            );
        }
    }
}

/// Prints one run every 250 ms: `DRIFT_TRACE=ppm,packet_s[,sigma_s,spike_s]`.
#[test]
#[ignore = "diagnostic output"]
fn trace() {
    let v = std::env::var("DRIFT_TRACE").unwrap_or_else(|_| "1000,0.01".into());
    let mut it = v.split(',').map(|x| x.parse::<f64>().unwrap());
    let (ppm, packet) = (it.next().unwrap(), it.next().unwrap());
    let mut sc = scenario(ppm, packet, 11);
    sc.seconds = 60.0;
    sc.trace = true;
    if let (Some(sigma), Some(spike)) = (it.next(), it.next()) {
        sc.sigma = sigma;
        sc.spike = spike;
    }
    simulate_with(sc, TOLERANCE_PPM, env_tuning());
}

/// Grid search over the controller constants: worst settle time over every case and three seeds.
#[test]
#[ignore = "takes minutes in release"]
fn search() {
    let mut best: Vec<(f64, f64, DriftTuning)> = Vec::new();
    for w_fast in [1.2, 1.5, 1.8] {
        for zeta in [0.6, 0.7, 0.85] {
            for filter_ratio in [3.0, 4.0] {
                let tuning = DriftTuning { w_fast, zeta, filter_ratio, ..DriftTuning::DEFAULT };
                let (mut worst_settle, mut worst_tail) = (0f64, 0f64);
                for packet in PACKETS {
                    for (i, &ppm) in PPMS.iter().enumerate() {
                        for seed in [3u64, 99, 1234] {
                            let o = simulate_with(scenario(ppm, packet, seed * 31 + i as u64), TOLERANCE_PPM, tuning);
                            worst_settle = worst_settle.max(o.settle);
                            worst_tail = worst_tail.max(o.tail_err);
                        }
                    }
                }
                best.push((worst_settle, worst_tail, tuning));
            }
        }
    }
    best.sort_by(|a, b| a.0.total_cmp(&b.0));
    for b in best.iter().take(10) {
        println!("settle {:5.2} s tail {:5.1} ppm {:?}", b.0, b.1, b.2);
    }
}

// ---------- replay of live timing traces ----------

/// (absolute µs, frames) events of a trace in `tests/data` (stored as deltas). `name*N` plays the trace N times in a row
/// (the 45 s render traces under the 90 s capture traces).
fn load_trace(name: &str) -> Vec<(u64, usize)> {
    let (name, times) = name.split_once('*').map_or((name, 1), |(n, k)| (n, k.parse().unwrap()));
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/data").join(format!("{name}.csv"));
    let text = std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{}: {e}", path.display()));
    let deltas: Vec<(u64, usize)> = text
        .lines()
        .filter(|l| !l.starts_with('#') && !l.is_empty())
        .map(|l| {
            let (d, n) = l.split_once(',').unwrap();
            (d.parse::<u64>().unwrap(), n.parse().unwrap())
        })
        .collect();
    let mut t = 1_000_000u64; // start 1 s in, so stamps are never 0
    let mut out = Vec::new();
    for k in 0..times {
        for (i, &(d, n)) in deltas.iter().enumerate() {
            // A repeat continues one period after the last event, not after the trace's start offset.
            t += if k > 0 && i == 0 { deltas.get(1).map_or(d, |x| x.0) } else { d };
            out.push((t, n));
        }
    }
    out
}

/// Least-squares rate (frames per second) of a trace's cumulative frame count.
fn trace_rate(v: &[(u64, usize)]) -> f64 {
    let n = v.len() as f64;
    let mut acc = 0f64;
    let pts: Vec<(f64, f64)> = v
        .iter()
        .map(|&(t, f)| {
            acc += f as f64;
            (t as f64 * 1e-6, acc)
        })
        .collect();
    let (mx, my) = (pts.iter().map(|p| p.0).sum::<f64>() / n, pts.iter().map(|p| p.1).sum::<f64>() / n);
    let sxy: f64 = pts.iter().map(|p| (p.0 - mx) * (p.1 - my)).sum();
    let sxx: f64 = pts.iter().map(|p| (p.0 - mx) * (p.0 - mx)).sum();
    sxy / sxx
}

struct Replay {
    /// Long-run offset of the two traces (ppm), from their least-squares rates.
    truth: f64,
    /// (seconds, correction ppm, ring fill after the read in ms) per read.
    trace: Vec<(f64, f64, f64)>,
    underruns: i64,
    dropped: i64,
    max_slew: f64,
    /// Seconds (from the first read) of every underrun.
    underrun_at: Vec<f64>,
}

/// Feeds a live capture trace (producer) and render trace (consumer) through a reader, in time order.
fn replay(producer: &str, consumer: &str, tuning: DriftTuning, target_ms: f64) -> Replay {
    let (prod, cons) = (load_trace(producer), load_trace(consumer));
    let truth = (trace_rate(&prod) / trace_rate(&cons) - 1.0) * 1e6;
    let (tx, rx) = ring(1 << 15);
    tx.set_rate(RATE);
    let mut reader = DriftReader::with_limits(rx, target_ms, 80.0).with_tuning(tuning);
    let max_frames = prod.iter().map(|p| p.1).max().unwrap().max(cons.iter().map(|c| c.1).max().unwrap());
    let packet = vec![0.25f32; max_frames * 2];
    let mut out = vec![0f32; max_frames * 2];
    let (mut i, mut j) = (0, 0);
    let start = cons[0].0 as f64 * 1e-6;
    let (mut trace, mut prev, mut max_slew) = (Vec::new(), 1.0f64, 0f64);
    let mut underrun_at = Vec::new();
    while j < cons.len() {
        if i < prod.len() && prod[i].0 <= cons[j].0 {
            tx.write_at(&packet[..prod[i].1 * 2], prod[i].0);
            i += 1;
        } else {
            let (t, n) = cons[j];
            let before = reader.underruns();
            reader.read_at(&mut out[..n * 2], RATE, t);
            let c = reader.correction();
            let secs = t as f64 * 1e-6 - start;
            if reader.underruns() > before {
                underrun_at.push(secs);
            }
            if j > 0 {
                let dt = (t - cons[j - 1].0) as f64 * 1e-6;
                let _ = dt;
                max_slew = max_slew.max((c - prev).abs() * 1e6 / (n as f64 / f64::from(RATE)));
            }
            prev = c;
            trace.push((secs, (c - 1.0) * 1e6, reader.ring().available() as f64 / f64::from(RATE) * 1000.0));
            j += 1;
        }
    }
    Replay { truth, trace, underruns: reader.underruns(), dropped: reader.dropped_frames(), max_slew, underrun_at }
}

struct ReplayStats {
    truth: f64,
    /// Largest |correction - truth| (ppm) from 5 s on.
    max_err_after_5s: f64,
    /// Median |correction - truth| (ppm) from 10 s on.
    median_err_after_10s: f64,
    underruns: i64,
    min_fill_ms: f64,
}

fn replay_stats(producer: &str, consumer: &str, tuning: DriftTuning, target_ms: f64) -> ReplayStats {
    let r = replay(producer, consumer, tuning, target_ms);
    let max_err_after_5s = r.trace.iter().filter(|x| x.0 >= 5.0).map(|x| (x.1 - r.truth).abs()).fold(0f64, f64::max);
    let mut errs: Vec<f64> = r.trace.iter().filter(|x| x.0 >= 10.0).map(|x| (x.1 - r.truth).abs()).collect();
    errs.sort_by(f64::total_cmp);
    let min_fill_ms = r.trace.iter().filter(|x| x.0 > 1.0).map(|x| x.2).fold(f64::MAX, f64::min);
    assert_eq!(r.dropped, 0, "{producer} -> {consumer}");
    assert!(r.max_slew <= 2000.0 + 1e-6, "{producer} -> {consumer}: slew {}", r.max_slew);
    ReplayStats { truth: r.truth, max_err_after_5s, median_err_after_10s: errs[errs.len() / 2], underruns: r.underruns, min_fill_ms }
}

#[test]
fn live_trace_hardware_clocks_settle_within_5_s_to_20_ppm() {
    // A USB mic into the Realtek output: two crystals, clean timing.
    let s = replay_stats("usb_mic_capture", "realtek_render", DriftTuning::DEFAULT, TARGET_MS);
    assert!(s.max_err_after_5s <= 20.0, "{:.1} ppm off {:.1}", s.max_err_after_5s, s.truth);
    assert_eq!(s.underruns, 0);
}

#[test]
fn live_trace_vac_into_hardware_tracks_without_underruns() {
    // VAC's timer wanders by milliseconds over seconds, so its rate is not one number: hold the buffer, do not chase noise.
    for p in ["vac_game_capture", "vac_chat_capture"] {
        let s = replay_stats(p, "realtek_render", DriftTuning::DEFAULT, TARGET_MS);
        assert_eq!(s.underruns, 0, "{p}");
        assert!(s.min_fill_ms >= 3.0, "{p}: fill fell to {:.1} ms", s.min_fill_ms);
        assert!(s.median_err_after_10s <= 100.0, "{p}: median {:.0} ppm off {:.0}", s.median_err_after_10s, s.truth);
    }
}

#[test]
fn live_trace_into_a_virtual_cable_needs_the_deeper_cushion() {
    for p in ["vac_game_capture", "usb_mic_capture"] {
        let s = replay_stats(p, "vac_line6_render", DriftTuning::VIRTUAL_OUTPUT, VIRTUAL_TARGET_MS);
        assert_eq!(s.underruns, 0, "{p}");
        assert!(s.min_fill_ms >= 5.0, "{p}: fill fell to {:.1} ms", s.min_fill_ms);
        // At the hardware target the same traces underrun.
        let shallow = replay_stats(p, "vac_line6_render", DriftTuning::VIRTUAL_OUTPUT, TARGET_MS);
        assert!(shallow.underruns > 0, "{p}: expected underruns at {TARGET_MS} ms");
    }
}

/// Prints replays of the live traces: `cargo test --release -p legato-engine --test drift_sim -- --nocapture --ignored replay_report`
/// (`DRIFT_TUNING` as for `report`; `DRIFT_TARGET` ms overrides the target).
#[test]
#[ignore = "diagnostic output"]
fn replay_report() {
    let tuning = std::env::var("DRIFT_TUNING").ok().map(|_| env_tuning());
    for (p, c) in [
        ("vac_game_capture", "realtek_render"),
        ("vac_chat_capture", "realtek_render"),
        ("usb_mic_capture", "realtek_render"),
        ("vac_game_capture", "vac_line6_render"),
        ("usb_mic_capture", "vac_line6_render"),
        ("vac_media_playing_capture", "realtek_render*2"),
        ("vac_game_idle_capture", "realtek_render*2"),
    ] {
        let virtual_out = c.starts_with("vac");
        let default_target = if virtual_out { VIRTUAL_TARGET_MS } else { TARGET_MS };
        let target: f64 = std::env::var("DRIFT_TARGET").ok().and_then(|v| v.parse().ok()).unwrap_or(default_target);
        let tuning = tuning.unwrap_or(if virtual_out { DriftTuning::VIRTUAL_OUTPUT } else { DriftTuning::DEFAULT });
        let r = replay(p, c, tuning, target);
        let after = |t0: f64| r.trace.iter().filter(|x| x.0 >= t0).map(|x| (x.1 - r.truth).abs()).fold(0f64, f64::max);
        let mut errs: Vec<f64> = r.trace.iter().filter(|x| x.0 >= 10.0).map(|x| (x.1 - r.truth).abs()).collect();
        errs.sort_by(f64::total_cmp);
        let (median, p95) = (errs[errs.len() / 2], errs[errs.len() * 95 / 100]);
        let min_fill = r.trace.iter().filter(|x| x.0 > 1.0).map(|x| x.2).fold(f64::MAX, f64::min);
        let max_fill = r.trace.iter().filter(|x| x.0 > 1.0).map(|x| x.2).fold(0f64, f64::max);
        println!(
            "{p:>17} -> {c:<17} target {target} ms, truth {:+5.0} | max err after 5 s {:5.0}, 10 s {:5.0}, 30 s {:5.0} | after 10 s median {:4.0} p95 {:5.0} ppm | underruns {} | fill {:4.1}..{:4.1} ms",
            r.truth, after(5.0), after(10.0), after(30.0), median, p95, r.underruns, min_fill, max_fill
        );
    }
}

#[test]
fn live_trace_media_while_playing_needs_the_adaptive_target() {
    // VAC Line 3 while a browser plays into it (90 s): its delivery wanders in a sawtooth (about +-12 ms around the
    // long-run rate, with steps of 15 ms or more within a second, and VAC's own discontinuities). At the 25 ms monitor
    // target that underruns once (at 30 s, a 17 ms step); the reader then deepens its target by ADAPT_GROW_MS and plays
    // the rest clean. A fixed 40 ms cushion would have been needed to ride it out from the start.
    let r = replay("vac_media_playing_capture", "realtek_render*2", DriftTuning::DEFAULT, MONITOR_TARGET_MS);
    assert_eq!(r.underruns, 1, "underruns at {:.2?}", r.underrun_at);
    assert_eq!(r.dropped, 0);
    let fixed = replay("vac_media_playing_capture", "realtek_render*2", DriftTuning::DEFAULT, 40.0);
    assert_eq!(fixed.underruns, 0);
    // The same line idle (recorded alongside) is calmer and never runs dry at the default target.
    assert_eq!(replay("vac_game_idle_capture", "realtek_render*2", DriftTuning::DEFAULT, MONITOR_TARGET_MS).underruns, 0);
}

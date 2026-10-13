//! Offline render: the whole graph (capture -> effect chains -> rings -> drift readers -> gain ramps -> mix -> clip) on
//! synthetic inputs, compared against the gains BEHAVIOUR.md 2-4 expects. No device involved.

mod common;
use common::*;
use legato_core::eq::EqValues;
use legato_core::mic::MicProcessing;
use legato_core::model::{Category, ChannelId};
use legato_engine::graph::{Bus, Graph};
use legato_platform::GainTable;

const BLOCK: usize = 480;

/// Virtual capture/render time of frame `frames` (the graph runs on this clock, not the wall clock).
fn us(frames: usize) -> u64 {
    (frames as u64) * 1_000_000 / u64::from(RATE)
}

/// Amplitude of the `freq` component of a mono signal (Goertzel over whole cycles).
fn amplitude(x: &[f32], freq: f64) -> f64 {
    2.0 * power(x, RATE, freq).sqrt() / x.len() as f64
}

fn left(stereo: &[f32]) -> Vec<f32> {
    stereo.iter().step_by(2).copied().collect()
}

struct Rig {
    graph: Graph,
    freqs: [f64; 5],
    amps: [f64; 5],
    t: usize,
}

impl Rig {
    fn new(gains: &GainTable) -> Rig {
        let graph = Graph::new();
        graph.set_gains(gains);
        // Flat EQ everywhere (limiter on: transparent below full scale), mic chain off.
        for c in ChannelId::APP {
            graph.set_chain(c, &app_chain(c, &EqValues::flat(Category::Channel)));
        }
        graph.set_chain(ChannelId::Mic, &mic_chain(&MicProcessing::default(), &EqValues::flat(Category::Mic)));
        Rig { graph, freqs: [1000.0, 500.0, 2000.0, 3000.0, 300.0], amps: [0.4, 0.2, 0.1, 0.05, 0.1], t: 0 }
    }

    /// One 10 ms period: every source captures BLOCK frames, every output renders BLOCK frames. Returns the three outputs.
    fn period(&mut self) -> [Vec<f32>; 3] {
        for i in 0..5 {
            let s = sine(self.freqs[i], self.amps[i], BLOCK, self.t);
            self.graph.source(i).on_captured_at(&s, RATE, us(self.t));
        }
        let now = us(self.t);
        self.t += BLOCK;
        Bus::ALL.map(|b| {
            let mut out = vec![0f32; BLOCK * 2];
            self.graph.output(b).fill_at(&mut out, RATE, now);
            out
        })
    }

    /// Runs `warm` periods, then collects `n` periods of each output.
    fn render(&mut self, warm: usize, n: usize) -> [Vec<f32>; 3] {
        for _ in 0..warm {
            self.period();
        }
        let mut acc: [Vec<f32>; 3] = Default::default();
        for _ in 0..n {
            let p = self.period();
            for b in 0..3 {
                acc[b].extend_from_slice(&p[b]);
            }
        }
        acc
    }
}

#[test]
fn monitor_stream_and_mic_outputs_carry_the_expected_gains() {
    let g = GainTable {
        monitor: [0.5, 0.25, 1.0, 0.0, 0.3],
        stream: [1.0, 0.0, 0.5, 0.5, 0.8],
        master_monitor: 0.5,
        master_stream: 0.9,
        mic_out: 0.7,
    };
    let mut rig = Rig::new(&g);
    let [mon, stream, mic] = rig.render(30, 100);
    let (mon, stream, mic) = (left(&mon), left(&stream), left(&mic));
    for i in 0..5 {
        let f = rig.freqs[i];
        let a = rig.amps[i];
        let em = a * f64::from(g.monitor[i]) * f64::from(g.master_monitor);
        let es = a * f64::from(g.stream[i]) * f64::from(g.master_stream);
        let (gm, gs) = (amplitude(&mon, f), amplitude(&stream, f));
        assert!((gm - em).abs() < 0.002 + em * 0.01, "monitor source {i}: {gm} vs {em}");
        assert!((gs - es).abs() < 0.002 + es * 0.01, "stream source {i}: {gs} vs {es}");
    }
    // Mic out: only the mic, times the mic main fader.
    let em = rig.amps[4] * f64::from(g.mic_out);
    assert!((amplitude(&mic, rig.freqs[4]) - em).abs() < 0.002, "mic out");
    assert!(amplitude(&mic, rig.freqs[0]) < 1e-4, "game must not leak into the mic cable");
    // Readers settled at the target latency, no underruns or drops.
    for b in Bus::ALL {
        let (u, d, c) = rig.graph.reader_stats(b);
        assert_eq!((u, d), (0, 0), "{b:?}");
        assert!((c - 1.0).abs() < 0.001, "{b:?} correction {c}");
    }
}

#[test]
fn meters_are_pre_fader_for_sources_and_post_fader_for_outputs() {
    let g = GainTable { monitor: [0.5, 0.0, 0.0, 0.0, 0.0], stream: [0.0; 5], master_monitor: 0.5, master_stream: 1.0, mic_out: 0.0 };
    let mut rig = Rig::new(&g);
    rig.render(30, 10);
    let m = rig.graph.take_meters(true);
    assert!((f64::from(m.sources[0]) - 0.4).abs() < 0.01, "game pre-fader {}", m.sources[0]);
    assert!((f64::from(m.sources[1]) - 0.2).abs() < 0.01);
    assert!((f64::from(m.monitor) - 0.1).abs() < 0.005, "monitor post-fader {}", m.monitor);
    assert_eq!(m.stream, 0.0);
    assert_eq!(m.mic_out, 0.0);
    assert!(!m.mic.active, "mic chain off");
    // Taken: the next read starts from zero.
    assert_eq!(rig.graph.take_meters(true).monitor, 0.0);
    // BEHAVIOUR.md 3 scaling of a 0.1 peak: -20 dBFS = 0.667.
    assert_eq!(legato_core::num::meter_level(0.1), 0.667);
}

#[test]
fn send_meters_are_post_eq_and_post_fader_before_the_master_and_clip_is_pre_fader() {
    // Game 0.4 into the monitor at 0.5 and the stream at 0 (master monitor 0.5 does not count): send 0.2, input 0.4.
    let g = GainTable { monitor: [0.5, 0.0, 0.0, 0.0, 0.0], stream: [0.0; 5], master_monitor: 0.5, master_stream: 1.0, mic_out: 0.0 };
    let mut rig = Rig::new(&g);
    rig.render(30, 10);
    let m = rig.graph.take_meters(true);
    let sends = m.sends.expect("the engine measures sends");
    assert!((f64::from(sends[0][0]) - 0.2).abs() < 0.01, "game monitor send {}", sends[0][0]);
    assert_eq!(sends[1][0], 0.0, "game stream send at gain 0");
    assert!((f64::from(m.sources[0]) - 0.4).abs() < 0.01, "game input stays pre-fader");
    assert_eq!(m.clip, Some([false; 5]));

    // Media with Bass Boost: the send is measured after the EQ: a 1 kHz tone at 0.5 comes out 4 dB lower
    // (preamp -4), and a full-scale input lights clip even with the fader down.
    let g = GainTable { monitor: [0.0, 0.0, 1.0, 0.0, 0.0], stream: [0.0; 5], master_monitor: 1.0, master_stream: 1.0, mic_out: 0.0 };
    let graph = Graph::new();
    graph.set_gains(&g);
    for c in ChannelId::APP {
        graph.set_chain(c, &app_chain(c, &EqValues::flat(Category::Channel)));
    }
    graph.set_chain(ChannelId::Media, &app_chain(ChannelId::Media, &legato_core::presets::find_builtin("bass-boost").unwrap().values));
    let mut out = vec![0f32; BLOCK * 2];
    let mut period = |graph: &Graph, k: usize, amp: f64| {
        graph.source(2).on_captured_at(&sine(1000.0, amp, BLOCK, k * BLOCK), RATE, us(k * BLOCK));
        graph.output(Bus::Monitor).fill_at(&mut out, RATE, us(k * BLOCK));
    };
    for k in 0..40 {
        period(&graph, k, 0.5);
    }
    let m = graph.take_meters(true);
    let send = f64::from(m.sends.unwrap()[0][2]);
    assert!((send - 0.5 * lin(-4.0)).abs() < 0.01, "media send {send}, expected {}", 0.5 * lin(-4.0));
    assert!(!m.clip.unwrap()[2]);
    period(&graph, 40, 1.0);
    let m = graph.take_meters(true);
    assert!(m.clip.unwrap()[2], "full-scale input clips before the fader");
    assert!(!graph.take_meters(true).clip.unwrap()[2], "taken: the next period starts clean");
}

#[test]
fn gain_changes_ramp_linearly_across_one_buffer_and_the_output_is_clipped() {
    // DC sources make the ramp exact to read.
    let graph = Graph::new();
    let mut g = GainTable { monitor: [0.0; 5], stream: [0.0; 5], master_monitor: 1.0, master_stream: 1.0, mic_out: 0.0 };
    graph.set_gains(&g);
    let dc = vec![0.5f32; BLOCK * 2];
    let mut out = vec![0f32; BLOCK * 2];
    let mut k = 0;
    let mut period = |graph: &Graph, out: &mut Vec<f32>| {
        graph.source(0).on_captured_at(&dc, RATE, us(k * BLOCK));
        graph.output(Bus::Monitor).fill_at(out, RATE, us(k * BLOCK));
        k += 1;
    };
    for _ in 0..20 {
        period(&graph, &mut out);
    }
    assert!(out.iter().all(|&v| v == 0.0));
    g.monitor[0] = 1.0;
    graph.set_gains(&g);
    period(&graph, &mut out);
    for f in 0..BLOCK {
        let want = 0.5 * (f + 1) as f32 / BLOCK as f32;
        assert!((out[2 * f] - want).abs() < 1e-5, "frame {f}: {} vs {want}", out[2 * f]);
    }
    period(&graph, &mut out);
    assert!(out.iter().all(|&v| (v - 0.5).abs() < 1e-6));
    // Three sources at 0.5 sum to 1.5: hard-clipped to 1.
    g.monitor = [1.0, 1.0, 1.0, 0.0, 0.0];
    graph.set_gains(&g);
    for k in 100..130 {
        for i in 0..3 {
            graph.source(i).on_captured_at(&dc, RATE, us(k * BLOCK));
        }
        graph.output(Bus::Monitor).fill_at(&mut out, RATE, us(k * BLOCK));
    }
    assert!(out.iter().all(|&v| v == 1.0), "clipped");
}

#[test]
fn channel_eq_runs_before_the_split_and_the_mic_chain_feeds_every_mic_path() {
    let g = GainTable {
        monitor: [1.0, 0.0, 0.0, 0.0, 1.0],
        stream: [1.0, 0.0, 0.0, 0.0, 1.0],
        master_monitor: 1.0,
        master_stream: 1.0,
        mic_out: 1.0,
    };
    let mut rig = Rig::new(&g);
    let mut eq = EqValues::flat(Category::Channel);
    eq.preamp = -6.0;
    rig.graph.set_chain(ChannelId::Game, &app_chain(ChannelId::Game, &eq));
    let mut mic = MicProcessing { enabled: true, ..Default::default() };
    mic.noise_suppression.enabled = false;
    mic.gate.enabled = false;
    mic.compressor.enabled = false;
    mic.high_pass.enabled = false;
    mic.input_gain.gain_db = -12.0;
    rig.graph.set_chain(ChannelId::Mic, &mic_chain(&mic, &EqValues::flat(Category::Mic)));
    let [mon, stream, micout] = rig.render(30, 100);
    let six = lin(-6.0);
    let twelve = lin(-12.0);
    for (name, out) in [("monitor", &mon), ("stream", &stream)] {
        let a = amplitude(&left(out), 1000.0);
        assert!((a - 0.4 * six).abs() < 0.003, "{name} game after EQ: {a}");
        let m = amplitude(&left(out), 300.0);
        assert!((m - 0.1 * twelve).abs() < 0.002, "{name} processed mic: {m}");
    }
    let m = amplitude(&left(&micout), 300.0);
    assert!((m - 0.1 * twelve).abs() < 0.002, "mic cable gets the processed mic: {m}");
    // The mic meter stays the raw input; micProcessing.input is after the input gain.
    let meters = rig.graph.take_meters(true);
    assert!((f64::from(meters.sources[4]) - 0.1).abs() < 0.005);
    assert!(meters.mic.active);
    assert!((f64::from(meters.mic.input) - 0.1 * twelve).abs() < 0.005, "{:?} {:?}", meters.mic, &meters.chains[4].stages[..3]);
}

#[test]
fn a_drifting_source_is_tracked_without_underruns_and_drift_stays_bounded() {
    // Game captures 0.04 % fast (VAC's timer vs the headphone crystal): 48019.2 frames per 48000 rendered.
    let g = GainTable { monitor: [1.0, 0.0, 0.0, 0.0, 0.0], stream: [0.0; 5], master_monitor: 1.0, master_stream: 0.0, mic_out: 0.0 };
    let graph = Graph::new();
    graph.set_gains(&g);
    let mut out = vec![0f32; BLOCK * 2];
    let (mut acc, mut produced) = (0f64, 0usize);
    let mut tail = Vec::new();
    for k in 0..6000 {
        acc += BLOCK as f64 * 1.0004;
        let n = acc as usize - produced;
        graph.source(0).on_captured_at(&sine(440.0, 0.3, n, produced), RATE, us(k * BLOCK));
        produced += n;
        graph.output(Bus::Monitor).fill_at(&mut out, RATE, us(k * BLOCK));
        if k >= 5900 {
            tail.extend(left(&out));
        }
    }
    let (u, d, c) = graph.reader_stats(Bus::Monitor);
    assert_eq!(u, 0);
    assert_eq!(d, 0);
    let ppm = legato_core::num::correction_to_ppm(c);
    assert!((250..=550).contains(&ppm), "driftPpm {ppm}");
    // The tone is intact after resampling: the right pitch over the last second (440 Hz played 0.04 % fast) and no
    // discontinuity (a 0.3 sine at 440 Hz moves at most 0.0173 per sample).
    let f = dominant_frequency(&tail, RATE, 430.0, 450.0, 0.05);
    assert!((f - 440.0 * 1.0004).abs() < 0.1, "{f}");
    let jump = tail.windows(2).map(|w| (w[1] - w[0]).abs()).fold(0f32, f32::max);
    assert!(jump < 0.018, "discontinuity {jump}");
}

#[test]
fn outputs_at_other_rates_resample_their_sources() {
    let g = GainTable { monitor: [1.0, 0.0, 0.0, 0.0, 0.0], stream: [0.0; 5], master_monitor: 1.0, master_stream: 0.0, mic_out: 0.0 };
    let graph = Graph::new();
    graph.set_gains(&g);
    let mut out = vec![0f32; 441 * 2];
    let mut collected = Vec::new();
    for k in 0..300 {
        graph.source(0).on_captured_at(&sine(1000.0, 0.3, BLOCK, k * BLOCK), RATE, us(k * BLOCK));
        graph.output(Bus::Monitor).fill_at(&mut out, 44100, us(k * BLOCK));
        if k > 100 {
            collected.extend_from_slice(&left(&out));
        }
    }
    let f = dominant_frequency(&collected, 44100, 900.0, 1100.0, 1.0);
    assert!((f - 1000.0).abs() < 1.0, "{f}");
    assert_eq!(graph.reader_stats(Bus::Monitor).0, 0);
}

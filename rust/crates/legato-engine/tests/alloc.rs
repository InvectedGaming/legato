//! The per-block audio path never allocates: a counting global allocator (per thread, so parallel tests do not interfere)
//! around EQ swaps, the mic chain with live parameter changes, the resamplers, the denoiser's resampled path and the whole
//! graph (capture -> EQ / mic chain -> rings -> drift readers -> mix -> output). Each sequence runs once to warm up (first
//! designs, FFT plans), then once measured.

mod common;
use common::*;
use legato_core::eq::EqValues;
use legato_core::mic::MicProcessing;
use legato_core::model::{Category, ChannelId};
use legato_engine::dsp::denoise::NoiseSuppressor;
use legato_engine::dsp::eq::{EqParams, EqProcessor};
use legato_engine::dsp::mic::{MicChain, MicChainConfig};
use legato_engine::dsp::resampler::SincResampler;
use legato_engine::graph::{Bus, Graph};
use legato_platform::GainTable;
use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

struct Counting;

thread_local! {
    static ALLOCS: Cell<u64> = const { Cell::new(0) };
}

// SAFETY: forwards to the system allocator; the counter is a const-initialised thread-local Cell (no allocation, no reentry).
unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        let _ = ALLOCS.try_with(|c| c.set(c.get() + 1));
        // SAFETY: same contract as the caller's.
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        // SAFETY: same contract as the caller's.
        unsafe { System.dealloc(ptr, layout) }
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        let _ = ALLOCS.try_with(|c| c.set(c.get() + 1));
        // SAFETY: same contract as the caller's.
        unsafe { System.realloc(ptr, layout, new_size) }
    }
}

#[global_allocator]
static GLOBAL: Counting = Counting;

fn allocs() -> u64 {
    ALLOCS.with(|c| c.get())
}

/// Allocations made by `f` on this thread.
fn count(f: impl FnOnce()) -> u64 {
    let before = allocs();
    f();
    allocs() - before
}

#[test]
fn the_counter_sees_allocations() {
    assert!(count(|| drop(std::hint::black_box(vec![1u8; 100]))) >= 1);
}

#[test]
fn eq_process_and_parameter_swaps_do_not_allocate() {
    let mut a = EqValues::flat(Category::Channel);
    a.bands[1].gain = 5.0;
    let mut b = a.clone();
    b.bands[1].gain = -5.0;
    b.bass_boost = 6.0;
    let (pa, pb) = (EqParams::from_values(&a), EqParams::from_values(&b));
    let mut p = EqProcessor::new();
    p.prepare(RATE);
    p.set(Some(pa));
    let mut buf = noise(480, 0.5, 1);
    let mut seq = || {
        for i in 0..100 {
            p.set(Some(if i % 2 == 0 { pa } else { pb }));
            p.process(&mut buf);
        }
        p.prepare(44100);
        p.process(&mut buf);
    };
    seq();
    assert_eq!(count(seq), 0);
}

#[test]
fn mic_chain_does_not_allocate_while_processing_or_reconfiguring() {
    NoiseSuppressor::warm_up_thread();
    let mut s = MicProcessing { enabled: true, ..Default::default() };
    s.input_gain.gain_db = 6.0;
    s.gate.threshold_db = -45.0;
    s.compressor.amount = 70.0;
    let mut eq = EqValues::flat(Category::Mic);
    eq.bands[4].gain = 4.0;
    let cfg1 = MicChainConfig::from_settings(&s, Some(&eq));
    let mut s2 = MicProcessing { enabled: true, ..Default::default() };
    s2.compressor.amount = 10.0;
    s2.gate.enabled = false;
    let cfg2 = MicChainConfig::from_settings(&s2, Some(&EqValues::flat(Category::Mic)));
    let mut chain = MicChain::new();
    let mut buf = noise(480, 0.3, 2);
    let mut odd = noise(4097, 0.3, 3);
    let mut seq = || {
        chain.configure(cfg1);
        for i in 0..300 {
            if i == 150 {
                chain.configure(cfg2);
            }
            chain.process(&mut buf, RATE);
        }
        chain.process(&mut odd, 44100); // rate change + a buffer longer than MAX_BLOCK
        chain.process(&mut buf, RATE);
        let _ = chain.take_meters();
    };
    seq();
    assert_eq!(count(seq), 0);
}

#[test]
fn resampler_does_not_allocate_while_processing_or_reconfiguring() {
    let mut r = SincResampler::new(1024);
    let input = tone(440.0, 0.3, 44100, 1024);
    let mut out = vec![0f32; r.max_output(1024) * 4];
    let mut seq = || {
        r.configure(44100, 48000).unwrap();
        r.process(&input, &mut out);
        for i in 0..200 {
            if i == 100 {
                r.configure(96000, 48000).unwrap();
            }
            r.process(&input[..1 + i % 1000], &mut out);
        }
    };
    seq();
    assert_eq!(count(seq), 0);
}

#[test]
fn denoiser_resampled_path_does_not_allocate() {
    NoiseSuppressor::warm_up_thread();
    let mut ns = NoiseSuppressor::new();
    let mut buf: Vec<f32> = tone(440.0, 0.3, 44100, 441).iter().flat_map(|&v| [v, v]).collect();
    let mut seq = || {
        ns.prepare(44100);
        for i in 0..300 {
            if i == 150 {
                ns.prepare(96000);
            }
            ns.process(&mut buf);
        }
    };
    seq();
    assert_eq!(count(seq), 0);
}

#[test]
fn the_whole_graph_audio_path_does_not_allocate() {
    NoiseSuppressor::warm_up_thread();
    let graph = Graph::new();
    let mut gains =
        GainTable { monitor: [1.0, 0.5, 0.5, 0.25, 0.1], stream: [0.5; 5], master_monitor: 0.8, master_stream: 0.7, mic_out: 1.0 };
    graph.set_gains(&gains);
    let mut mic = MicProcessing { enabled: true, ..Default::default() };
    graph.set_mic_processing(&mic, &EqValues::flat(Category::Mic));
    let mut sources: Vec<_> = (0..5).map(|i| graph.source(i)).collect();
    let mut outputs: Vec<_> = Bus::ALL.iter().map(|&b| graph.output(b)).collect();
    let inputs: Vec<Vec<f32>> = (0..5).map(|i| noise(480, 0.3, 10 + i)).collect();
    let mut out = vec![0f32; 480 * 2];
    let mut odd = vec![0f32; 441 * 2];
    let mut eq = EqValues::flat(Category::Channel);
    let mut audio = 0u64;
    for round in 0..2 {
        audio = 0;
        for k in 0..400 {
            // Control side between blocks (not measured): faders, EQ, mic chain.
            if k % 50 == 0 {
                gains.monitor[0] = if k % 100 == 0 { 0.2 } else { 1.0 };
                graph.set_gains(&gains);
                eq.bands[(k / 50) % 10].gain = 3.0;
                graph.set_channel_eq(ChannelId::Game, &eq);
                mic.compressor.amount = (k % 100) as f64;
                graph.set_mic_processing(&mic, &EqValues::flat(Category::Mic));
            }
            audio += count(|| {
                for (s, input) in sources.iter_mut().zip(&inputs) {
                    s.on_captured(input, RATE);
                }
                for o in outputs.iter_mut() {
                    o.fill(&mut out, RATE);
                    o.fill(&mut odd, 44100);
                }
            });
        }
        let _ = round;
    }
    assert_eq!(audio, 0, "allocations on the audio path in the measured round");
}

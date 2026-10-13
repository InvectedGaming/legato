//! Rings, the drift-correcting reader, sample conversion and peak meters (port of the .NET DspTests).

use legato_engine::dsp::cells::PeakCell;
use legato_engine::dsp::convert::{from_stereo, to_stereo, SampleKind};
use legato_engine::dsp::drift::DriftReader;
use legato_engine::dsp::ring::ring;

/// Stereo frames whose left sample is the frame number and right is its negation.
fn ramp(frames: usize, start: usize) -> Vec<f32> {
    let mut a = vec![0f32; frames * 2];
    for i in 0..frames {
        a[i * 2] = (start + i) as f32;
        a[i * 2 + 1] = -((start + i) as f32);
    }
    a
}

#[test]
fn ring_preserves_order_across_wrap() {
    let (tx, rx) = ring(16);
    tx.write(&ramp(11, 0));
    let mut tmp = vec![0f32; 18];
    assert_eq!(rx.read(&mut tmp), 9);
    tx.write(&ramp(10, 11)); // wraps
    let mut out = vec![0f32; 24];
    assert_eq!(rx.read(&mut out), 12);
    let left: Vec<f32> = (0..12).map(|i| out[i * 2]).collect();
    assert_eq!(left, (9..21).map(|v| v as f32).collect::<Vec<_>>());
    assert!((0..12).all(|i| out[i * 2 + 1] == -out[i * 2]));
}

#[test]
fn ring_overflow_drops_the_newest_and_counts_it() {
    let (tx, rx) = ring(4);
    assert_eq!(tx.write(&ramp(6, 0)), 4);
    assert_eq!(rx.available(), 4);
    assert_eq!(tx.overflow_frames(), 2);
    let mut out = vec![0f32; 8];
    rx.read(&mut out);
    assert_eq!(out[0], 0.0);
    assert_eq!(out[6], 3.0);
}

#[test]
fn ring_is_a_working_spsc_queue_across_threads() {
    let (tx, rx) = ring(1024);
    let producer = std::thread::spawn(move || {
        let mut next = 0;
        while next < 200_000 {
            let n = 37.min(200_000 - next);
            let w = tx.write(&ramp(n, next));
            next += w;
            if w < n {
                std::thread::yield_now();
            }
        }
    });
    let mut expected = 0usize;
    let mut buf = vec![0f32; 2 * 53];
    while expected < 200_000 {
        let n = rx.read(&mut buf);
        for i in 0..n {
            assert_eq!(buf[i * 2], expected as f32);
            assert_eq!(buf[i * 2 + 1], -(expected as f32));
            expected += 1;
        }
        if n == 0 {
            std::thread::yield_now();
        }
    }
    producer.join().unwrap();
}

#[test]
fn drift_reader_is_transparent_at_equal_rates_and_target_fill() {
    let (tx, rx) = ring(48000);
    tx.set_rate(48000);
    let mut reader = DriftReader::with_limits(rx, 10.0, 1000.0);
    tx.write(&ramp(480, 0)); // exactly the target cushion
    let mut out = vec![0f32; 480 * 2];
    let mut produced = 480;
    let mut consumed = Vec::new();
    for _ in 0..20 {
        tx.write(&ramp(480, produced));
        produced += 480;
        reader.read(&mut out, 48000);
        consumed.extend((0..480).map(|i| out[i * 2]));
    }
    assert_eq!(reader.underruns(), 0);
    assert!((0.999..=1.001).contains(&reader.correction()));
    for i in 1..consumed.len() {
        let d = consumed[i] - consumed[i - 1];
        assert!((0.99..=1.01).contains(&d), "jump {d} at {i}");
    }
}

#[test]
fn drift_reader_speeds_up_when_the_producer_is_faster() {
    // Producer 0.1 % fast relative to the consumer (VAC timer vs headphone crystal).
    let (tx, rx) = ring(48000);
    tx.set_rate(48000);
    let mut reader = DriftReader::with_limits(rx, 20.0, 200.0);
    let mut out = vec![0f32; 480 * 2];
    let mut acc = 0f64;
    let mut produced = 0usize;
    for _ in 0..3000 {
        acc += 480.0 * 1.001;
        let n = acc as usize - produced;
        tx.write(&ramp(n, produced));
        produced += n;
        reader.read(&mut out, 48000);
    }
    assert!(reader.correction() > 1.0005, "correction {}", reader.correction());
    let fill = reader.ring().available();
    assert!((700..=1900).contains(&fill), "fill {fill}");
    assert_eq!(reader.dropped_frames(), 0);
    // Reported to /health in whole ppm.
    assert!(legato_core::num::correction_to_ppm(reader.stats().correction()) > 500);
}

#[test]
fn drift_reader_slows_down_when_the_producer_is_slower() {
    let (tx, rx) = ring(48000);
    tx.set_rate(48000);
    let mut reader = DriftReader::new(rx);
    let mut out = vec![0f32; 480 * 2];
    let (mut acc, mut produced) = (0f64, 0usize);
    tx.write(&ramp(2000, 0));
    produced += 2000;
    acc += 2000.0;
    for _ in 0..3000 {
        acc += 480.0 * 0.9995;
        let n = acc as usize - produced;
        tx.write(&ramp(n, produced));
        produced += n;
        reader.read(&mut out, 48000);
    }
    assert!(reader.correction() < 0.99975 && reader.correction() > 0.995, "correction {}", reader.correction());
    assert_eq!(reader.underruns(), 0);
}

#[test]
fn drift_reader_converts_44k1_to_48k() {
    let (tx, rx) = ring(48000);
    tx.set_rate(44100);
    let mut reader = DriftReader::with_limits(rx, 20.0, 500.0);
    let mut out = vec![0f32; 480 * 2];
    let (mut acc, mut produced) = (0f64, 0usize);
    for _ in 0..500 {
        acc += 441.0;
        let n = acc as usize - produced;
        tx.write(&ramp(n, produced));
        produced += n;
        reader.read(&mut out, 48000);
    }
    assert_eq!(reader.underruns(), 0);
    assert!((0.997..=1.003).contains(&reader.correction()));
    let step = out[100 * 2] - out[99 * 2];
    assert!((0.9..=0.94).contains(&step), "step {step}");
}

#[test]
fn drift_reader_outputs_silence_when_starved_and_counts_one_underrun() {
    let (tx, rx) = ring(48000);
    let mut reader = DriftReader::with_limits(rx, 10.0, 80.0);
    let mut out = vec![9f32; 960];
    reader.read(&mut out, 48000);
    assert!(out.iter().all(|&v| v == 0.0));
    assert_eq!(reader.underruns(), 0); // an idle source is not an underrun

    tx.write(&ramp(1000, 0)); // start needs target (480) + one read (480)
    reader.read(&mut out, 48000);
    reader.read(&mut out, 48000);
    reader.read(&mut out, 48000); // ~40 left: underrun, partial + silence
    assert_eq!(reader.underruns(), 1);
    assert_eq!(*out.last().unwrap(), 0.0);
}

#[test]
fn drift_reader_drops_when_way_over_max() {
    let (tx, rx) = ring(48000);
    let mut reader = DriftReader::with_limits(rx, 10.0, 50.0);
    // Same instant for the write and the read, so the reader extrapolates nothing past the producer's last write.
    tx.write_at(&ramp(20000, 0), 1_000); // stale audio queued while idle: trimmed at start, not counted
    reader.read_at(&mut [0f32; 960], 48000, 1_000);
    assert_eq!(reader.dropped_frames(), 0);
    let fill = reader.ring().available();
    assert!((470..=490).contains(&fill), "fill {fill}");

    tx.write_at(&ramp(10000, 20000), 2_000); // consumer stalled while playing: counted
    reader.read_at(&mut [0f32; 960], 48000, 2_000);
    assert!(reader.dropped_frames() > 9000);
}

#[test]
fn drift_reader_reset_drops_stale_audio_and_reprimes() {
    let (tx, rx) = ring(48000);
    let mut reader = DriftReader::new(rx);
    tx.write(&ramp(30000, 0));
    reader.reset();
    assert_eq!(reader.ring().available(), 0);
    assert!(reader.is_starved());
}

#[test]
fn drift_reader_handles_huge_ratios_and_odd_sizes_without_panicking() {
    let (tx, rx) = ring(1 << 16);
    tx.set_rate(192_000);
    let mut reader = DriftReader::new(rx);
    let mut out = vec![0f32; 2 * 4093];
    for k in 0..50 {
        tx.write(&ramp(16000, k * 16000));
        reader.read(&mut out, 8000);
        assert!(out.iter().all(|v| v.is_finite()));
    }
}

#[test]
fn converter_pcm16_mono_to_stereo_and_back() {
    let mut src = [0u8; 4];
    src[0..2].copy_from_slice(&16384i16.to_le_bytes());
    src[2..4].copy_from_slice(&(-32768i16).to_le_bytes());
    let mut stereo = [0f32; 4];
    to_stereo(&src, SampleKind::Pcm16, 1, 2, &mut stereo);
    assert_eq!(stereo, [0.5, 0.5, -1.0, -1.0]);
    let mut back = [0u8; 4];
    from_stereo(&stereo, &mut back, SampleKind::Pcm16, 1, 2);
    let v = i16::from_le_bytes([back[0], back[1]]);
    assert!((16383..=16385).contains(&v));
}

#[test]
fn converter_float_multichannel_keeps_the_front_pair() {
    let frame = [0.1f32, 0.2, 0.3, 0.4, 0.5, 0.6];
    let bytes: Vec<u8> = frame.iter().flat_map(|f| f.to_le_bytes()).collect();
    let mut stereo = [0f32; 2];
    to_stereo(&bytes, SampleKind::Float32, 6, 1, &mut stereo);
    assert_eq!(stereo, [0.1, 0.2]);
    let mut out = [0u8; 24];
    from_stereo(&stereo, &mut out, SampleKind::Float32, 6, 1);
    let f: Vec<f32> = out.chunks(4).map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect();
    assert_eq!(f, vec![0.1, 0.2, 0.0, 0.0, 0.0, 0.0]);
}

#[test]
fn converter_pcm24_and_pcm32_round_trip() {
    for kind in [SampleKind::Pcm24, SampleKind::Pcm32] {
        let stereo = [0.25f32, -0.75];
        let mut bytes = vec![0u8; 2 * kind.bytes()];
        from_stereo(&stereo, &mut bytes, kind, 2, 1);
        let mut back = [0f32; 2];
        to_stereo(&bytes, kind, 2, 1, &mut back);
        assert!((back[0] - 0.25).abs() < 1e-4 && (back[1] + 0.75).abs() < 1e-4, "{kind:?}: {back:?}");
    }
}

#[test]
fn converter_clamps_and_silences_nan_on_output() {
    let stereo = [f32::NAN, 4.0];
    let mut bytes = [0u8; 4];
    from_stereo(&stereo, &mut bytes, SampleKind::Pcm16, 2, 1);
    assert_eq!(i16::from_le_bytes([bytes[0], bytes[1]]), 0);
    assert_eq!(i16::from_le_bytes([bytes[2], bytes[3]]), 32767);
}

#[test]
fn peak_cell_holds_the_max_until_taken() {
    let m = PeakCell::new();
    m.push_peak(&[0.1, -0.6]);
    m.push_peak(&[0.3]);
    m.push(f32::NAN);
    assert_eq!(m.take(), 0.6);
    assert_eq!(m.take(), 0.0);
}

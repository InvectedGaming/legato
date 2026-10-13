//! AI noise suppression: RNNoise (the `nnnoiseless` port) at 48 kHz in 480-sample frames, input scaled by 32768
//! (BEHAVIOUR.md 7.2). Downmixes to mono, denoises, writes the result to both channels; `strength` blends the denoised signal
//! with the time-aligned dry signal. Any buffer size works and the delay is fixed: 20 ms at 48 kHz (480 collected + 480
//! RNNoise analysis), plus the resampling FIFO at other device rates (8..192 kHz, windowed-sinc down to 48 kHz and back).
//! Port of the .NET `NoiseSuppressor`; every buffer is allocated in [`NoiseSuppressor::new`].

use super::resampler::{self, SincResampler};
use super::CHANNELS;
use nnnoiseless::DenoiseState;

pub const FRAME_SIZE: usize = 480;
pub const SAMPLE_RATE: u32 = 48000;
/// RNNoise's own delay (overlap-add analysis/synthesis): its output lags its input by one frame.
pub const RNNOISE_DELAY_SAMPLES: usize = FRAME_SIZE;
/// Added latency at 48 kHz: frame collection (480) + RNNoise delay (480) = 960 samples = 20 ms.
pub const LATENCY_SAMPLES: usize = FRAME_SIZE + RNNOISE_DELAY_SAMPLES;

/// Device-rate samples per resampling step (bounds every internal buffer).
const CHUNK: usize = 1024;
const FIFO_SIZE: usize = 16384; // power of two, > prime + CHUNK + resampler jitter
const DRY_RING_SIZE: usize = 4096; // power of two, > LATENCY_SAMPLES
const SCALE: f32 = 32768.0;
/// Largest sample the network gets (4x full scale, +12 dBFS).
const NETWORK_INPUT_MAX: f32 = 4.0 * SCALE;

/// Latency at 48 kHz (no resampling): 20 ms.
pub fn latency_ms() -> f64 {
    LATENCY_SAMPLES as f64 * 1000.0 / f64::from(SAMPLE_RATE)
}

/// True when a device rate can be denoised: 48 kHz directly, or any rate the resampler supports.
pub fn supports_rate(rate: u32) -> bool {
    rate == SAMPLE_RATE || resampler::supports(rate)
}

/// Silence the output FIFO starts with at a device rate other than 48 kHz: the most the two resamplers can hold back.
pub fn resample_prime_samples(rate: u32) -> usize {
    if rate == SAMPLE_RATE || !resampler::supports(rate) {
        return 0;
    }
    let down = resampler::half_width_for(rate, SAMPLE_RATE) + 1;
    let up = resampler::half_width_for(SAMPLE_RATE, rate) + 1;
    down + (up as f64 * f64::from(rate) / f64::from(SAMPLE_RATE)).ceil() as usize + 2
}

/// Total added latency in ms at a device rate.
pub fn latency_ms_at(rate: u32) -> f64 {
    if rate == 0 || rate == SAMPLE_RATE || !resampler::supports(rate) {
        latency_ms()
    } else {
        latency_ms() + resample_prime_samples(rate) as f64 * 1000.0 / f64::from(rate)
    }
}

pub struct NoiseSuppressor {
    state: Box<DenoiseState<'static>>,
    input: Box<[f32; FRAME_SIZE]>,
    out: Box<[f32; FRAME_SIZE]>,
    native_in: Box<[f32; FRAME_SIZE]>,
    native_out: Box<[f32; FRAME_SIZE]>,
    dry: Box<[f32]>,
    down: SincResampler,
    up: SincResampler,
    mono: Box<[f32]>,
    core: Box<[f32]>,
    up_out: Box<[f32]>,
    fifo: Box<[f32]>,
    fifo_read: u64,
    fifo_write: u64,
    written: u64,
    pos: usize,
    rate: u32,
    mix: f32,
    vad: f32,
    /// 0..100: blend of denoised (100) and dry (0).
    pub strength: f32,
    /// Effect switch.
    pub enabled: bool,
    active: bool,
    underruns: u64,
}

impl Default for NoiseSuppressor {
    fn default() -> Self {
        Self::new()
    }
}

impl NoiseSuppressor {
    pub fn new() -> Self {
        let core_max = (CHUNK as f64 * f64::from(SAMPLE_RATE) / f64::from(resampler::MIN_RATE)).ceil() as usize + 4;
        let up_out = (core_max as f64 * f64::from(resampler::MAX_RATE) / f64::from(SAMPLE_RATE)).ceil() as usize + 4;
        let mut ns = NoiseSuppressor {
            state: DenoiseState::new(),
            input: Box::new([0.0; FRAME_SIZE]),
            out: Box::new([0.0; FRAME_SIZE]),
            native_in: Box::new([0.0; FRAME_SIZE]),
            native_out: Box::new([0.0; FRAME_SIZE]),
            dry: vec![0.0; DRY_RING_SIZE].into_boxed_slice(),
            down: SincResampler::new(CHUNK),
            up: SincResampler::new(core_max),
            mono: vec![0.0; CHUNK].into_boxed_slice(),
            core: vec![0.0; core_max].into_boxed_slice(),
            up_out: vec![0.0; up_out].into_boxed_slice(),
            fifo: vec![0.0; FIFO_SIZE].into_boxed_slice(),
            fifo_read: 0,
            fifo_write: 0,
            written: 0,
            pos: 0,
            rate: SAMPLE_RATE,
            mix: 1.0,
            vad: 0.0,
            strength: 100.0,
            enabled: true,
            active: false,
            underruns: 0,
        };
        ns.reset();
        ns
    }

    /// Runs one throw-away frame so the FFT plans and scratch buffers `nnnoiseless` keeps per thread exist before the audio
    /// loop starts. Call once on every thread that will run [`process`](Self::process) (allocates; never on the audio path).
    pub fn warm_up_thread() {
        let mut st = DenoiseState::new();
        let mut out = [0f32; FRAME_SIZE];
        let mut input = [0f32; FRAME_SIZE];
        for (i, x) in input.iter_mut().enumerate() {
            *x = ((i * 7919) % 2000) as f32 - 1000.0;
        }
        st.process_frame(&mut out, &input);
        st.process_frame(&mut out, &input);
    }

    /// True when the last `process` call actually denoised.
    pub fn active(&self) -> bool {
        self.active
    }

    pub fn can_run(&self) -> bool {
        supports_rate(self.rate)
    }

    pub fn resampling(&self) -> bool {
        self.rate != SAMPLE_RATE && resampler::supports(self.rate)
    }

    /// Times the output FIFO ran short (never expected).
    pub fn underruns(&self) -> u64 {
        self.underruns
    }

    /// RNNoise's voice-activity probability for the last frame, 0..1.
    pub fn voice_probability(&self) -> f32 {
        self.vad
    }

    pub fn prepare(&mut self, rate: u32) {
        self.rate = rate;
        if self.resampling() {
            // Both rates are supported here, so configure cannot fail.
            let _ = self.down.configure(rate, SAMPLE_RATE);
            let _ = self.up.configure(SAMPLE_RATE, rate);
        }
        self.reset();
    }

    /// Clears the frame buffers and the resampling state. RNNoise's recurrent state is kept (the network re-adapts within a
    /// few frames), so nothing is allocated here.
    pub fn reset(&mut self) {
        self.input.fill(0.0);
        self.out.fill(0.0);
        self.dry.fill(0.0);
        self.written = 0;
        self.pos = 0;
        self.mix = self.strength.clamp(0.0, 100.0) / 100.0;
        self.vad = 0.0;
        self.down.reset();
        self.up.reset();
        self.fifo.fill(0.0);
        self.fifo_read = 0;
        self.fifo_write = resample_prime_samples(self.rate) as u64;
    }

    pub fn process(&mut self, buf: &mut [f32]) {
        self.active = false;
        if !self.enabled || !self.can_run() {
            return;
        }
        self.active = true;
        if self.rate == SAMPLE_RATE {
            self.process_direct(buf);
        } else {
            self.process_resampled(buf);
        }
    }

    fn process_direct(&mut self, buf: &mut [f32]) {
        for f in 0..buf.len() / CHANNELS {
            let o = f * CHANNELS;
            let y = self.tick((buf[o] + buf[o + 1]) * 0.5);
            buf[o] = y;
            buf[o + 1] = y;
        }
    }

    fn process_resampled(&mut self, buf: &mut [f32]) {
        let frames = buf.len() / CHANNELS;
        let mut start = 0;
        while start < frames {
            let n = CHUNK.min(frames - start);
            for f in 0..n {
                let o = (start + f) * CHANNELS;
                self.mono[f] = (buf[o] + buf[o + 1]) * 0.5;
            }
            let m = self.down.process(&self.mono[..n], &mut self.core);
            for i in 0..m {
                self.core[i] = self.tick(self.core[i]);
            }
            let k = self.up.process(&self.core[..m], &mut self.up_out);
            for i in 0..k {
                if self.fifo_write - self.fifo_read >= FIFO_SIZE as u64 {
                    self.fifo_read += 1; // cannot happen in steady state; drop the oldest rather than corrupt
                }
                self.fifo[(self.fifo_write & (FIFO_SIZE as u64 - 1)) as usize] = self.up_out[i];
                self.fifo_write += 1;
            }
            for f in 0..n {
                let y = if self.fifo_read < self.fifo_write {
                    let v = self.fifo[(self.fifo_read & (FIFO_SIZE as u64 - 1)) as usize];
                    self.fifo_read += 1;
                    v
                } else {
                    self.underruns += 1;
                    0.0
                };
                let o = (start + f) * CHANNELS;
                buf[o] = y;
                buf[o + 1] = y;
            }
            start += n;
        }
    }

    /// One 48 kHz mono sample in, the output LATENCY_SAMPLES earlier out (denoised/dry blend).
    #[inline]
    fn tick(&mut self, mono: f32) -> f32 {
        let mono = if mono.is_finite() { mono } else { 0.0 };
        let y = self.out[self.pos];
        self.input[self.pos] = mono;
        self.dry[(self.written & (DRY_RING_SIZE as u64 - 1)) as usize] = mono;
        self.written += 1;
        self.pos += 1;
        if self.pos == FRAME_SIZE {
            self.run_frame();
            self.pos = 0;
        }
        y
    }

    fn run_frame(&mut self) {
        for k in 0..FRAME_SIZE {
            // The network sees at most +12 dBFS: far louder input (a gain stage before it, a broken source) overflows
            // RNNoise's band energies and the FFT then misbehaves. The dry path is not limited.
            self.native_in[k] = (self.input[k] * SCALE).clamp(-NETWORK_INPUT_MAX, NETWORK_INPUT_MAX);
        }
        let vad = self.state.process_frame(&mut self.native_out[..], &self.native_in[..]);
        self.vad = if vad.is_finite() { vad.clamp(0.0, 1.0) } else { 0.0 };
        // native_out[k] is the denoised version of the input sample RNNOISE_DELAY_SAMPLES earlier; blend with that dry sample.
        let frame_start = self.written as i64 - FRAME_SIZE as i64;
        let target = self.strength.clamp(0.0, 100.0) / 100.0;
        let mut m = self.mix;
        let step = (target - m) / FRAME_SIZE as f32;
        for k in 0..FRAME_SIZE {
            m += step;
            let idx = frame_start + k as i64 - RNNOISE_DELAY_SAMPLES as i64;
            let dry = if idx >= 0 { self.dry[(idx as u64 & (DRY_RING_SIZE as u64 - 1)) as usize] } else { 0.0 };
            let wet = self.native_out[k] / SCALE;
            let wet = if wet.is_finite() { wet } else { 0.0 };
            self.out[k] = dry + (wet - dry) * m;
        }
        self.mix = target;
    }
}

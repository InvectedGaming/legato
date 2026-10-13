//! Streaming mono sample-rate converter: band-limited (Kaiser-windowed sinc) interpolation at a fixed ratio
//! (BEHAVIOUR.md 7.2: beta 8.6, 32 zero crossings, cutoff 0.92 of the lower Nyquist). Port of the .NET `SincResampler`.
//!
//! Every buffer is allocated in [`SincResampler::new`] for the whole supported range (8 kHz to 192 kHz against any other
//! supported rate), so [`configure`](SincResampler::configure), [`reset`](SincResampler::reset) and
//! [`process`](SincResampler::process) never allocate.
//!
//! Timing is input-driven: each call takes up to `max_input` samples and returns every output sample that can be computed so
//! far. Output sample j is the input signal at time j / out_rate (no time shift); it is ready once the input has reached
//! [`half_width`](SincResampler::half_width) samples past that time.

pub const ZERO_CROSSINGS: usize = 32;
pub const PHASES: usize = 128;
pub const MIN_RATE: u32 = 8000;
pub const MAX_RATE: u32 = 192_000;
pub const ROLLOFF: f64 = 0.92;
const KAISER_BETA: f64 = 8.6;

pub fn supports(rate: u32) -> bool {
    (MIN_RATE..=MAX_RATE).contains(&rate)
}

/// Normalised cutoff (1 = input Nyquist).
fn cutoff(in_rate: u32, out_rate: u32) -> f64 {
    ROLLOFF * (1.0f64).min(f64::from(out_rate) / f64::from(in_rate))
}

/// Kernel half-width in input samples for a pair of rates.
pub fn half_width_for(in_rate: u32, out_rate: u32) -> usize {
    (ZERO_CROSSINGS as f64 / cutoff(in_rate, out_rate)).ceil() as usize
}

/// Largest half-width over every supported pair of rates.
pub fn max_half_width_all() -> usize {
    half_width_for(MAX_RATE, MIN_RATE)
}

pub struct SincResampler {
    table: Box<[f32]>,
    hist: Box<[f32]>,
    w: usize,
    step: f64,
    pos: f64,
    count: usize,
    max_input: usize,
    in_rate: u32,
    out_rate: u32,
}

impl SincResampler {
    /// `max_input`: most input samples per [`process`](Self::process) call.
    pub fn new(max_input: usize) -> Self {
        let max_input = max_input.max(1);
        let mhw = max_half_width_all();
        let mut r = SincResampler {
            table: vec![0.0; mhw * PHASES + 2].into_boxed_slice(),
            hist: vec![0.0; max_input + 2 * mhw + 4].into_boxed_slice(),
            w: 1,
            step: 1.0,
            pos: 0.0,
            count: 0,
            max_input,
            in_rate: 48000,
            out_rate: 48000,
        };
        r.configure(48000, 48000).expect("48 kHz is supported");
        r
    }

    pub fn max_input(&self) -> usize {
        self.max_input
    }

    pub fn in_rate(&self) -> u32 {
        self.in_rate
    }

    pub fn out_rate(&self) -> u32 {
        self.out_rate
    }

    /// Kernel half-width in input samples (also the processing lag).
    pub fn half_width(&self) -> usize {
        self.w
    }

    /// Most output samples one call with `input_count` inputs can return.
    pub fn max_output(&self, input_count: usize) -> usize {
        (input_count as f64 / self.step).ceil() as usize + 2
    }

    /// Sets the rates and redesigns the kernel (no allocation), then resets the stream.
    pub fn configure(&mut self, in_rate: u32, out_rate: u32) -> Result<(), String> {
        if !supports(in_rate) || !supports(out_rate) {
            return Err(format!("Rates must be {MIN_RATE}..{MAX_RATE} Hz."));
        }
        self.in_rate = in_rate;
        self.out_rate = out_rate;
        self.step = f64::from(in_rate) / f64::from(out_rate);
        let fc = cutoff(in_rate, out_rate);
        self.w = half_width_for(in_rate, out_rate);
        let n = self.w * PHASES;
        let i0b = bessel_i0(KAISER_BETA);
        for i in 0..=n {
            let x = i as f64 / PHASES as f64; // distance from the centre, in input samples
            let r = x / self.w as f64;
            let win = bessel_i0(KAISER_BETA * (1.0 - r * r).max(0.0).sqrt()) / i0b;
            let a = std::f64::consts::PI * fc * x;
            let sinc = if i == 0 { 1.0 } else { a.sin() / a };
            self.table[i] = (fc * sinc * win) as f32;
        }
        self.table[n + 1] = 0.0;
        self.reset();
        Ok(())
    }

    /// Clears the history: the stream restarts as if preceded by silence.
    pub fn reset(&mut self) {
        self.hist.fill(0.0);
        self.count = self.w; // leading silence, so the first output has its full left wing
        self.pos = self.w as f64; // output 0 sits on input sample 0
    }

    /// Feeds `input` (at most `max_input` samples; longer input is truncated) and writes the outputs that are ready.
    /// `output` needs room for `max_output(input.len())` samples. Returns the samples written.
    pub fn process(&mut self, input: &[f32], output: &mut [f32]) -> usize {
        let input = &input[..input.len().min(self.max_input)];
        self.hist[self.count..self.count + input.len()].copy_from_slice(input);
        self.count += input.len();
        let w = self.w;
        let mut o = 0;
        let table = &self.table;
        let hist = &self.hist;
        while o < output.len() {
            let c = self.pos as usize;
            if c + w >= self.count {
                break;
            }
            let frac = self.pos - c as f64;
            let mut acc = 0f64;
            // Left wing and centre: samples c, c-1, ... at distance frac, frac+1, ...
            let mut d = frac * PHASES as f64;
            for k in 0..w {
                let ii = d as usize;
                let f = (d - ii as f64) as f32;
                acc += f64::from(hist[c - k] * (table[ii] + (table[ii + 1] - table[ii]) * f));
                d += PHASES as f64;
            }
            // Right wing: samples c+1, c+2, ... at distance 1-frac, 2-frac, ...
            d = (1.0 - frac) * PHASES as f64;
            for k in 1..=w {
                let ii = d as usize;
                if ii > w * PHASES {
                    break;
                }
                let f = (d - ii as f64) as f32;
                acc += f64::from(hist[c + k] * (table[ii] + (table[ii + 1] - table[ii]) * f));
                d += PHASES as f64;
            }
            output[o] = acc as f32;
            o += 1;
            self.pos += self.step;
        }
        // Keep only what the next output still needs (its left wing).
        let drop = self.pos as isize - w as isize + 1;
        if drop > 0 {
            let drop = (drop as usize).min(self.count);
            self.hist.copy_within(drop..self.count, 0);
            self.count -= drop;
            self.pos -= drop as f64;
        }
        o
    }
}

/// Zeroth-order modified Bessel function of the first kind (series).
fn bessel_i0(x: f64) -> f64 {
    let (mut sum, mut term) = (1.0, 1.0);
    let q = x * x / 4.0;
    for k in 1..50 {
        term *= q / (k as f64 * k as f64);
        sum += term;
        if term < 1e-12 * sum {
            break;
        }
    }
    sum
}

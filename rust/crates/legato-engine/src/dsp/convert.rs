//! Device buffers (any channel count, float or integer PCM) to and from the engine's interleaved stereo `f32`, and the
//! gain ramps of BEHAVIOUR.md 4.

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SampleKind {
    Float32,
    Pcm16,
    Pcm24,
    Pcm32,
}

impl SampleKind {
    pub fn bytes(self) -> usize {
        match self {
            SampleKind::Float32 | SampleKind::Pcm32 => 4,
            SampleKind::Pcm16 => 2,
            SampleKind::Pcm24 => 3,
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            SampleKind::Float32 => "float32",
            SampleKind::Pcm16 => "pcm16",
            SampleKind::Pcm24 => "pcm24",
            SampleKind::Pcm32 => "pcm32",
        }
    }
}

#[inline]
fn read_sample(b: &[u8], off: usize, kind: SampleKind) -> f32 {
    match kind {
        SampleKind::Float32 => f32::from_le_bytes([b[off], b[off + 1], b[off + 2], b[off + 3]]),
        SampleKind::Pcm16 => f32::from(i16::from_le_bytes([b[off], b[off + 1]])) / 32768.0,
        SampleKind::Pcm24 => {
            let v = (i32::from(b[off]) << 8 | i32::from(b[off + 1]) << 16 | i32::from(b[off + 2]) << 24) >> 8;
            v as f32 / 8_388_608.0
        }
        SampleKind::Pcm32 => i32::from_le_bytes([b[off], b[off + 1], b[off + 2], b[off + 3]]) as f32 / 2_147_483_648.0,
    }
}

#[inline]
fn write_sample(b: &mut [u8], off: usize, kind: SampleKind, v: f32) {
    let v = if v.is_nan() { 0.0 } else { v.clamp(-1.0, 1.0) };
    match kind {
        SampleKind::Float32 => b[off..off + 4].copy_from_slice(&v.to_le_bytes()),
        SampleKind::Pcm16 => {
            let i = (v * 32767.0).round().clamp(-32768.0, 32767.0) as i16;
            b[off..off + 2].copy_from_slice(&i.to_le_bytes());
        }
        SampleKind::Pcm24 => {
            let i = (v * 8_388_607.0).round().clamp(-8_388_608.0, 8_388_607.0) as i32;
            b[off] = i as u8;
            b[off + 1] = (i >> 8) as u8;
            b[off + 2] = (i >> 16) as u8;
        }
        SampleKind::Pcm32 => {
            let i = (f64::from(v) * 2_147_483_647.0).clamp(f64::from(i32::MIN), f64::from(i32::MAX)) as i32;
            b[off..off + 4].copy_from_slice(&i.to_le_bytes());
        }
    }
}

/// Device bytes to stereo float. Mono is duplicated; more than two channels keep the front pair.
pub fn to_stereo(src: &[u8], kind: SampleKind, channels: usize, frames: usize, dst: &mut [f32]) {
    let bps = kind.bytes();
    let stride = bps * channels;
    for f in 0..frames {
        let off = f * stride;
        let l = read_sample(src, off, kind);
        let r = if channels > 1 { read_sample(src, off + bps, kind) } else { l };
        dst[f * 2] = l;
        dst[f * 2 + 1] = r;
    }
}

/// Stereo float to device bytes. Mono gets (L+R)/2; more than two channels get L/R in front and silence elsewhere.
pub fn from_stereo(src: &[f32], dst: &mut [u8], kind: SampleKind, channels: usize, frames: usize) {
    let bps = kind.bytes();
    let stride = bps * channels;
    dst[..frames * stride].fill(0);
    for f in 0..frames {
        let off = f * stride;
        let (l, r) = (src[f * 2], src[f * 2 + 1]);
        if channels == 1 {
            write_sample(dst, off, kind, (l + r) * 0.5);
        } else {
            write_sample(dst, off, kind, l);
            write_sample(dst, off + bps, kind, r);
        }
    }
}

/// Adds `src` into `acc` with a linear gain ramp from `g0` to `g1` across the buffer, per frame (no zipper noise).
pub fn mix_ramp(src: &[f32], acc: &mut [f32], g0: f32, g1: f32) {
    let frames = src.len() / 2;
    if g0 == g1 {
        if g0 == 0.0 {
            return;
        }
        for (a, s) in acc.iter_mut().zip(src) {
            *a += s * g0;
        }
        return;
    }
    let step = (g1 - g0) / frames.max(1) as f32;
    let mut g = g0;
    for f in 0..frames {
        g += step;
        acc[f * 2] += src[f * 2] * g;
        acc[f * 2 + 1] += src[f * 2 + 1] * g;
    }
}

/// In-place linear gain ramp from `g0` to `g1`, then hard clip to [-1, 1] (NaN becomes 0).
pub fn ramp_and_clip(buf: &mut [f32], g0: f32, g1: f32) {
    let frames = buf.len() / 2;
    let step = (g1 - g0) / frames.max(1) as f32;
    let mut g = g0;
    for f in 0..frames {
        g += step;
        for c in 0..2 {
            let v = buf[f * 2 + c] * g;
            buf[f * 2 + c] = if v.is_nan() { 0.0 } else { v.clamp(-1.0, 1.0) };
        }
    }
}

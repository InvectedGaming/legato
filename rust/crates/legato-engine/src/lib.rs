//! Legato's real-time audio engine (stage 2b-B).
//!
//! Five capture sources (VAC Lines 1-4 = Game, Chat, Media, Aux, plus the real mic) feed three render outputs (the monitor
//! headphones, VAC Line 6 = Stream mix, VAC Line 5 = processed mic):
//!
//! ```text
//!  capture thread (per source, MMCSS "Pro Audio")         render thread (per output, MMCSS "Pro Audio")
//!  WASAPI packet -> stereo f32 -> meter (pre-fader)        DriftReader per source ring (PI-controlled ASRC)
//!    -> channel EQ (Game..Aux) or mic chain (Mic)    ==>      -> per-source gain ramp -> sum -> master ramp -> clip
//!    -> one lock-free SPSC ring per consumer                  -> meter (post-fader) -> device format
//! ```
//!
//! Every device runs on its own clock (VAC on the system timer, headphones on their crystal), so each output pulls each
//! source through a drift-correcting reader (docs/BEHAVIOUR.md 4). The audio threads never allocate, lock, log or block on
//! anything but their WASAPI event: parameters arrive through atomics (gains) and triple-buffer mailboxes (EQ, mic chain),
//! meters leave through atomic peak cells, and each thread owns its DSP state for the life of its stream.
//!
//! The DSP and the graph ([`dsp`], [`graph`]) are plain Rust and run anywhere (the offline render and allocation tests use
//! them directly); the WASAPI streams, the engine supervisor and the device enumeration are Windows only.

#![deny(unsafe_op_in_unsafe_fn)]
// 0.7071 is the spec's shelf Q (BEHAVIOUR.md 5), not an approximation of 1/sqrt(2).
#![allow(clippy::approx_constant)]

pub mod dsp;
pub mod graph;

#[cfg(windows)]
pub mod endpoints;
#[cfg(windows)]
mod engine;
#[cfg(windows)]
mod wasapi;

#[cfg(windows)]
pub use engine::{LogLevel, Logger, WasapiEngine};

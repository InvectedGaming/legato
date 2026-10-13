//! Legato core: the state model and every pure rule of docs/BEHAVIOUR.md (numbers on the wire, faders, ChatMix, EQ design and
//! response, the compressor amount mapping, mic processing defaults and ranges, settings v1..v4 reading and migration,
//! presets.json, the Sonar import mapping, name rules, VAC line mapping and device selection).
//!
//! Nothing here touches audio devices, Windows or the network. The only I/O is reading and writing the settings and preset
//! files (atomic writes).

// 0.7071 is the spec's shelf Q (BEHAVIOUR.md 5), not an approximation of 1/sqrt(2).
#![allow(clippy::approx_constant)]

pub mod chain;
pub mod devices;
pub mod eq;
pub mod json;
pub mod mic;
pub mod model;
pub mod names;
pub mod num;
pub mod presets;
pub mod settings;
pub mod sonar;

/// Random lower-case hex digits from the OS CSPRNG.
pub fn random_hex(digits: usize) -> String {
    let mut bytes = vec![0u8; digits.div_ceil(2)];
    getrandom::getrandom(&mut bytes).expect("OS random number generator");
    let mut s: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    s.truncate(digits);
    s
}

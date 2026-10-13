//! Pure logic of the Windows layer, kept free of Windows calls so it is unit-tested on any machine: the device id format of
//! the per-app routing API, session aggregation (WasapiSessionProvider.GetSessions) and the endpoint format blob.

use legato_platform::{EndpointFormat, RawSession};
use std::collections::HashMap;

// ---------- device ids of IAudioPolicyConfig (DeviceIdFormat in AudioPolicyConfig.cs) ----------

pub const MMDEVAPI_TOKEN: &str = "\\\\?\\SWD#MMDEVAPI#";
/// DEVINTERFACE_AUDIO_RENDER.
pub const RENDER_INTERFACE_SUFFIX: &str = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
/// DEVINTERFACE_AUDIO_CAPTURE.
pub const CAPTURE_INTERFACE_SUFFIX: &str = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";

/// MMDevice endpoint id to the device interface id the policy API takes (`\\?\SWD#MMDEVAPI#<id>#{render guid}`).
pub fn pack_render(endpoint_id: &str) -> String {
    format!("{MMDEVAPI_TOKEN}{endpoint_id}{RENDER_INTERFACE_SUFFIX}")
}

/// Device interface id back to the MMDevice endpoint id; None for an empty or blank value.
pub fn unpack(device_interface_id: Option<&str>) -> Option<String> {
    let s = device_interface_id?;
    if s.trim().is_empty() {
        return None;
    }
    let mut s = strip_prefix_ci(s, MMDEVAPI_TOKEN).unwrap_or(s);
    if let Some(x) = strip_suffix_ci(s, RENDER_INTERFACE_SUFFIX) {
        s = x;
    } else if let Some(x) = strip_suffix_ci(s, CAPTURE_INTERFACE_SUFFIX) {
        s = x;
    }
    Some(s.to_string())
}

fn strip_prefix_ci<'a>(s: &'a str, p: &str) -> Option<&'a str> {
    (s.len() >= p.len() && s.is_char_boundary(p.len()) && s[..p.len()].eq_ignore_ascii_case(p)).then(|| &s[p.len()..])
}

fn strip_suffix_ci<'a>(s: &'a str, p: &str) -> Option<&'a str> {
    let at = s.len().checked_sub(p.len())?;
    (s.is_char_boundary(at) && s[at..].eq_ignore_ascii_case(p)).then(|| &s[..at])
}

// ---------- sessions ----------

/// One audio session as read from a render endpoint's session manager (system sounds sessions already left out).
#[derive(Clone, Debug)]
pub struct SessionRow {
    pub pid: u32,
    pub device_id: String,
    pub active: bool,
    pub expired: bool,
    pub display_name: String,
}

/// "chrome.exe" to "chrome", as .NET's Process.ProcessName (only a ".exe" extension is removed).
pub fn process_short_name(exe_file: &str) -> String {
    let base = exe_file.rsplit(['\\', '/']).next().unwrap_or(exe_file);
    match strip_suffix_ci(base, ".exe") {
        Some(s) => s.to_string(),
        None => base.to_string(),
    }
}

struct Acc {
    name: String,
    display: String,
    active: bool,
    devices: Vec<String>,
    active_devices: Vec<String>,
}

fn push_unique(v: &mut Vec<String>, id: &str) {
    if !v.iter().any(|x| x.eq_ignore_ascii_case(id)) {
        v.push(id.to_string());
    }
}

/// Groups session rows by process: skips pid 0, this process, expired sessions, processes that are gone (no name) and
/// audiodg. The display name is the first session's, or the process name when that is empty or a resource string ("@...").
/// `device_ids` are the endpoints the app is actively playing on, else every endpoint it has sessions on (inactive
/// sessions linger on old devices). Sorted by process name, ignoring case.
pub fn aggregate_sessions(rows: &[SessionRow], self_pid: u32, name_of: impl Fn(u32) -> Option<String>) -> Vec<RawSession> {
    let mut order: Vec<u32> = Vec::new();
    let mut by_pid: HashMap<u32, Acc> = HashMap::new();
    for r in rows {
        if r.pid == 0 || r.pid == self_pid || r.expired {
            continue;
        }
        let a = match by_pid.entry(r.pid) {
            std::collections::hash_map::Entry::Occupied(o) => o.into_mut(),
            std::collections::hash_map::Entry::Vacant(v) => {
                let Some(name) = name_of(r.pid) else { continue };
                if name.eq_ignore_ascii_case("audiodg") {
                    continue;
                }
                let display =
                    if r.display_name.trim().is_empty() || r.display_name.starts_with('@') { name.clone() } else { r.display_name.clone() };
                order.push(r.pid);
                v.insert(Acc { name, display, active: false, devices: Vec::new(), active_devices: Vec::new() })
            }
        };
        push_unique(&mut a.devices, &r.device_id);
        if r.active {
            push_unique(&mut a.active_devices, &r.device_id);
            a.active = true;
        }
    }
    let mut out: Vec<RawSession> = order
        .into_iter()
        .filter_map(|pid| by_pid.remove(&pid).map(|a| (pid, a)))
        .map(|(pid, a)| RawSession {
            pid,
            process_name: a.name,
            display_name: a.display,
            active: a.active,
            device_ids: if a.active_devices.is_empty() { a.devices } else { a.active_devices },
        })
        .collect();
    out.sort_by_key(|s| s.process_name.to_lowercase());
    out
}

// ---------- endpoint format (PKEY_AudioEngine_DeviceFormat, a WAVEFORMATEX blob) ----------

const WAVE_FORMAT_PCM: u16 = 1;
const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;
const WAVE_FORMAT_EXTENSIBLE: u16 = 0xFFFE;
/// KSDATAFORMAT_SUBTYPE_IEEE_FLOAT {00000003-0000-0010-8000-00aa00389b71}, little-endian bytes.
const SUBTYPE_FLOAT: [u8; 16] = [3, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71];
/// KSDATAFORMAT_SUBTYPE_PCM {00000001-0000-0010-8000-00aa00389b71}.
const SUBTYPE_PCM: [u8; 16] = [1, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71];

/// Reads a WAVEFORMATEX / WAVEFORMATEXTENSIBLE. None for anything that is not PCM or float.
pub fn parse_wave_format(b: &[u8]) -> Option<EndpointFormat> {
    if b.len() < 16 {
        return None;
    }
    let u16_at = |i: usize| u16::from_le_bytes([b[i], b[i + 1]]);
    let tag = u16_at(0);
    let channels = u16_at(2);
    let sample_rate = u32::from_le_bytes([b[4], b[5], b[6], b[7]]);
    let bits = u16_at(14);
    let float = match tag {
        WAVE_FORMAT_PCM => false,
        WAVE_FORMAT_IEEE_FLOAT => true,
        WAVE_FORMAT_EXTENSIBLE => {
            if b.len() < 40 || u16_at(16) < 22 {
                return None;
            }
            let sub: [u8; 16] = b[24..40].try_into().ok()?;
            if sub == SUBTYPE_FLOAT {
                true
            } else if sub == SUBTYPE_PCM {
                false
            } else {
                return None;
            }
        }
        _ => return None,
    };
    (channels > 0 && sample_rate > 0).then_some(EndpointFormat { sample_rate, channels, bits_per_sample: bits, float })
}

#[cfg(test)]
mod tests {
    use super::*;

    const LINE1: &str = "{0.0.0.00000000}.{6d1f6e4a-0000-4000-8000-000000000001}";

    #[test]
    fn routing_ids_round_trip() {
        let packed = pack_render(LINE1);
        assert_eq!(packed, format!("\\\\?\\SWD#MMDEVAPI#{LINE1}#{{e6327cad-dcec-4949-ae8a-991e976a79d2}}"));
        assert_eq!(unpack(Some(&packed)).as_deref(), Some(LINE1));
        assert_eq!(unpack(Some(&packed.to_uppercase())).as_deref(), Some(LINE1.to_uppercase().as_str()));
        let capture = format!("\\\\?\\SWD#MMDEVAPI#{{0.0.1.00000000}}.{{x}}{CAPTURE_INTERFACE_SUFFIX}");
        assert_eq!(unpack(Some(&capture)).as_deref(), Some("{0.0.1.00000000}.{x}"));
        assert_eq!(unpack(Some(LINE1)).as_deref(), Some(LINE1));
        assert_eq!(unpack(Some("  ")), None);
        assert_eq!(unpack(None), None);
    }

    fn row(pid: u32, dev: &str, active: bool, display: &str) -> SessionRow {
        SessionRow { pid, device_id: dev.into(), active, expired: false, display_name: display.into() }
    }

    #[test]
    fn sessions_grouped_like_dotnet() {
        let names = |pid: u32| match pid {
            10 => Some("Zoom".to_string()),
            20 => Some("chrome".to_string()),
            30 => Some("audiodg".to_string()),
            40 => Some("game".to_string()),
            _ => None,
        };
        let rows = vec![
            row(10, "A", false, "@%SystemRoot%\\x.dll,-1"),
            row(20, "A", false, "Chrome Tab"),
            row(20, "B", true, "ignored second name"),
            row(20, "b", true, ""),
            row(30, "A", true, ""),
            row(0, "A", true, ""),
            row(99, "A", true, "gone"),
            row(5, "A", true, "self"),
            SessionRow { expired: true, ..row(40, "A", true, "Game") },
            row(40, "C", false, ""),
            row(40, "A", false, ""),
        ];
        let s = aggregate_sessions(&rows, 5, names);
        let got: Vec<(u32, &str, &str, bool, Vec<&str>)> = s
            .iter()
            .map(|x| (x.pid, x.process_name.as_str(), x.display_name.as_str(), x.active, x.device_ids.iter().map(|d| d.as_str()).collect()))
            .collect();
        assert_eq!(
            got,
            vec![
                (20, "chrome", "Chrome Tab", true, vec!["B"]),
                (40, "game", "game", false, vec!["C", "A"]),
                (10, "Zoom", "Zoom", false, vec!["A"]),
            ]
        );
    }

    #[test]
    fn short_names() {
        assert_eq!(process_short_name("chrome.exe"), "chrome");
        assert_eq!(process_short_name("Discord.EXE"), "Discord");
        assert_eq!(process_short_name("C:\\x\\obs64.exe"), "obs64");
        assert_eq!(process_short_name("svc.dll"), "svc.dll");
        assert_eq!(process_short_name("System"), "System");
    }

    fn extensible(rate: u32, ch: u16, bits: u16, sub: [u8; 16]) -> Vec<u8> {
        let mut b = Vec::new();
        b.extend_from_slice(&WAVE_FORMAT_EXTENSIBLE.to_le_bytes());
        b.extend_from_slice(&ch.to_le_bytes());
        b.extend_from_slice(&rate.to_le_bytes());
        b.extend_from_slice(&(rate * u32::from(ch) * u32::from(bits) / 8).to_le_bytes());
        b.extend_from_slice(&(ch * bits / 8).to_le_bytes());
        b.extend_from_slice(&bits.to_le_bytes());
        b.extend_from_slice(&22u16.to_le_bytes());
        b.extend_from_slice(&bits.to_le_bytes()); // valid bits
        b.extend_from_slice(&3u32.to_le_bytes()); // channel mask
        b.extend_from_slice(&sub);
        b
    }

    #[test]
    fn wave_formats() {
        assert_eq!(
            parse_wave_format(&extensible(48000, 2, 32, SUBTYPE_FLOAT)),
            Some(EndpointFormat { sample_rate: 48000, channels: 2, bits_per_sample: 32, float: true })
        );
        assert_eq!(
            parse_wave_format(&extensible(44100, 1, 16, SUBTYPE_PCM)),
            Some(EndpointFormat { sample_rate: 44100, channels: 1, bits_per_sample: 16, float: false })
        );
        assert_eq!(parse_wave_format(&extensible(48000, 2, 32, [9; 16])), None);
        let mut pcm = extensible(48000, 2, 16, SUBTYPE_PCM);
        pcm[0..2].copy_from_slice(&WAVE_FORMAT_PCM.to_le_bytes());
        pcm.truncate(18);
        assert_eq!(parse_wave_format(&pcm).map(|f| f.float), Some(false));
        assert_eq!(parse_wave_format(&[1, 0]), None);
    }
}

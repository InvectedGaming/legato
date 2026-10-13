//! `--fixture-devices` (conformance/README.md "The device fixture"): fixed endpoints, two app sessions and a fake running
//! engine, identical on every machine and never touching a real device.

use crate::{AudioEngine, EndpointSource, GainTable, MeterSnapshot, MicMeters, RawSession, SessionSource, Slot, SlotStatus, StreamState};
use legato_core::devices::{EndpointInfo, Flow};

pub const HEADPHONES: &str = "{0.0.0.00000000}.{fixture-headphones}";
pub const SPEAKERS: &str = "{0.0.0.00000000}.{fixture-speakers}";
pub const SOLOCAST: &str = "{0.0.1.00000000}.{fixture-solocast}";
pub const WEBCAM: &str = "{0.0.1.00000000}.{fixture-webcam}";
const VAC_PATH: &str = r"\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave";

pub fn vac_render(line: u32) -> String {
    format!("{{0.0.0.00000000}}.{{00000000-0000-0000-0000-00000000000{line}}}")
}

pub fn vac_capture(line: u32) -> String {
    format!("{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000010{line}}}")
}

fn ep(id: String, name: &str, desc: &str, iface: &str, path: String, flow: Flow, active: bool) -> EndpointInfo {
    EndpointInfo {
        id,
        friendly_name: name.into(),
        description: Some(desc.into()),
        interface_name: Some(iface.into()),
        device_path: Some(path),
        flow,
        active,
    }
}

/// VAC lines 1-6 (render, capture and an inactive "Mic N" port each), two outputs and two mics.
pub struct FixtureEndpoints;

impl EndpointSource for FixtureEndpoints {
    fn endpoints(&self) -> Vec<EndpointInfo> {
        let mut v = Vec::new();
        for i in 1..=6u32 {
            let name = format!("Line {i} (Virtual Audio Cable)");
            let desc = format!("Line {i}");
            v.push(ep(vac_render(i), &name, &desc, "Virtual Audio Cable", format!("{VAC_PATH}{i}_r_rt"), Flow::Render, true));
            v.push(ep(vac_capture(i), &name, &desc, "Virtual Audio Cable", format!("{VAC_PATH}{i}_c_rt"), Flow::Capture, true));
            v.push(ep(
                format!("{{0.0.1.00000000}}.{{00000000-0000-0000-0000-00000000020{i}}}"),
                &format!("Mic {i} (Virtual Audio Cable)"),
                &format!("Mic {i}"),
                "Virtual Audio Cable",
                format!("{VAC_PATH}{i}_c_rt"),
                Flow::Capture,
                false,
            ));
        }
        v.push(ep(
            HEADPHONES.into(),
            "Headphones (Fixture Arctis Nova 7)",
            "Headphones",
            "Fixture Arctis Nova 7",
            r"\\?\usb#fixture1".into(),
            Flow::Render,
            true,
        ));
        v.push(ep(
            SPEAKERS.into(),
            "Speakers (Fixture Realtek)",
            "Speakers",
            "Fixture Realtek",
            r"\\?\hda#fixture1".into(),
            Flow::Render,
            true,
        ));
        v.push(ep(
            SOLOCAST.into(),
            "Microphone (Fixture SoloCast)",
            "Microphone",
            "Fixture SoloCast",
            r"\\?\usb#fixture2".into(),
            Flow::Capture,
            true,
        ));
        v.push(ep(
            WEBCAM.into(),
            "Microphone (Fixture Webcam)",
            "Microphone",
            "Fixture Webcam",
            r"\\?\usb#fixture3".into(),
            Flow::Capture,
            true,
        ));
        v
    }

    /// The speakers and the webcam mic.
    fn default_endpoint(&self, flow: Flow) -> Option<String> {
        Some(if flow == Flow::Render { SPEAKERS } else { WEBCAM }.into())
    }
}

/// pid 1111 (active, on the speakers) and pid 2222 (inactive, playing on Line 3 = Media). Never changes.
pub struct FixtureSessions;

impl SessionSource for FixtureSessions {
    fn sessions(&self) -> Vec<RawSession> {
        vec![
            RawSession {
                pid: 1111,
                process_name: "fixturegame".into(),
                display_name: "Fixture Game".into(),
                active: true,
                device_ids: vec![SPEAKERS.into()],
            },
            RawSession {
                pid: 2222,
                process_name: "fixturebrowser".into(),
                display_name: "Fixture Browser".into(),
                active: false,
                device_ids: vec![vac_render(3)],
            },
        ]
    }
}

/// Every stream running at 48 kHz; Game pre-fader and the monitoring output at a steady linear peak of 0.5, or every level
/// 0 with `silent` (`--fixture-silent`). The post-fader sends are that 0.5 times the channel gains the server set, so a
/// fader move shows on them; nothing clips.
#[derive(Default)]
pub struct FixtureEngine {
    pub silent: bool,
    pub gains: std::sync::Mutex<GainTable>,
}

impl AudioEngine for FixtureEngine {
    fn status(&self) -> Vec<SlotStatus> {
        Slot::ALL
            .iter()
            .map(|&slot| SlotStatus {
                slot,
                device_id: Some(format!("{{fixture-{}}}", slot.name())),
                device_name: Some(format!("Fixture {}", slot.name())),
                state: StreamState::Running,
                error: None,
                sample_rate: 48000,
                underruns: 0,
                dropped_frames: 0,
                correction: if slot.is_render() { 1.00002 } else { 1.0 },
                fill_ms: slot.is_render().then_some(20.0),
                drift_settled: slot.is_render().then_some(true),
                target_ms: slot.is_render().then_some(20.0),
                device_glitches: Some(0),
            })
            .collect()
    }

    fn take_meters(&self) -> MeterSnapshot {
        let level = if self.silent { 0.0 } else { 0.5 };
        let g = self.gains.lock().unwrap_or_else(|e| e.into_inner()).clone();
        let send = |gain: f32| [level * gain, 0.0, 0.0, 0.0, 0.0];
        MeterSnapshot {
            sources: [level, 0.0, 0.0, 0.0, 0.0],
            sends: Some([send(g.monitor[0]), send(g.stream[0])]),
            clip: Some([false; 5]),
            monitor: level,
            stream: 0.0,
            mic_out: 0.0,
            mic: MicMeters::IDLE,
            chains: Default::default(),
        }
    }

    fn set_gains(&self, gains: &GainTable) {
        *self.gains.lock().unwrap_or_else(|e| e.into_inner()) = gains.clone();
    }
}

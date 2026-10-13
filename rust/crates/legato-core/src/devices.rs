//! Endpoints, the Virtual Audio Cable line mapping and device selection (BEHAVIOUR.md 11). Pure logic over endpoint
//! snapshots; the platform layer supplies them.

use crate::model::ChannelId;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Flow {
    Render,
    Capture,
}

/// Snapshot of a Windows audio endpoint.
#[derive(Clone, Debug, PartialEq)]
pub struct EndpointInfo {
    pub id: String,
    /// Full UI name, e.g. "Line 1 (Virtual Audio Cable)".
    pub friendly_name: String,
    /// PKEY_Device_DeviceDesc, e.g. "Line 1".
    pub description: Option<String>,
    /// Interface name, e.g. "Virtual Audio Cable".
    pub interface_name: Option<String>,
    /// KS filter device path.
    pub device_path: Option<String>,
    pub flow: Flow,
    pub active: bool,
}

pub const VAC_PRODUCT_GUID: &str = "83ed7f0e-2028-4956-b0b4-39c76fdaef1d";
pub const VAC_BACKEND_NAME: &str = "Virtual Audio Cable";

/// Channel to VAC line: Game 1 .. Stream 6.
pub fn default_line(c: ChannelId) -> i64 {
    c.index() as i64 + 1
}

fn contains_ci(hay: &str, needle: &str) -> bool {
    hay.to_ascii_lowercase().contains(&needle.to_ascii_lowercase())
}

fn is_ws(c: char) -> bool {
    matches!(c, ' ' | '\t' | '\r' | '\n')
}

/// `^\s*Line[ \t]+(\d+)\s*$` (ASCII digits, any case).
pub fn parse_line_description(s: &str) -> Option<i64> {
    let t = s.trim_matches(is_ws);
    let rest = strip_prefix_ci(t, "line")?;
    let digits = rest.trim_start_matches([' ', '\t']);
    if digits.len() == rest.len() {
        return None;
    }
    ascii_number(digits)
}

/// `^\s*Line[ \t]+(\d+)[ \t]*\(Virtual Audio Cable\)\s*$`.
pub fn parse_line_friendly_name(s: &str) -> Option<i64> {
    let t = s.trim_matches(is_ws);
    let rest = strip_prefix_ci(t, "line")?;
    let after = rest.trim_start_matches([' ', '\t']);
    if after.len() == rest.len() {
        return None;
    }
    let end = after.find(|c: char| !c.is_ascii_digit()).unwrap_or(after.len());
    let n = ascii_number(&after[..end])?;
    let tail = after[end..].trim_start_matches([' ', '\t']);
    tail.eq_ignore_ascii_case("(virtual audio cable)").then_some(n)
}

/// `^\s*(Mic|S/PDIF)[ \t]*\d+\s*$`.
pub fn is_other_port(s: &str) -> bool {
    let t = s.trim_matches(is_ws);
    let rest = strip_prefix_ci(t, "mic").or_else(|| strip_prefix_ci(t, "s/pdif"));
    rest.and_then(|r| ascii_number(r.trim_start_matches([' ', '\t']))).is_some()
}

/// Device path ending in `\waveN_r_rt` (render) or `\waveN_c_rt` (capture).
pub fn parse_wave_filter(path: &str) -> Option<(i64, bool)> {
    let lower = path.to_ascii_lowercase();
    let i = lower.rfind("\\wave")?;
    let tail = &lower[i + 5..];
    let end = tail.find(|c: char| !c.is_ascii_digit())?;
    let n = ascii_number(&tail[..end])?;
    match &tail[end..] {
        "_r_rt" => Some((n, true)),
        "_c_rt" => Some((n, false)),
        _ => None,
    }
}

fn strip_prefix_ci<'a>(s: &'a str, p: &str) -> Option<&'a str> {
    (s.len() >= p.len() && s.is_char_boundary(p.len()) && s[..p.len()].eq_ignore_ascii_case(p)).then(|| &s[p.len()..])
}

fn ascii_number(s: &str) -> Option<i64> {
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    s.parse::<i32>().ok().map(i64::from)
}

/// True when the endpoint belongs to VAC (device path GUID, or the interface name).
pub fn vac_owns(e: &EndpointInfo) -> bool {
    if e.device_path.as_deref().is_some_and(|p| contains_ci(p, VAC_PRODUCT_GUID)) {
        return true;
    }
    e.interface_name.as_deref().is_some_and(|n| n.trim().eq_ignore_ascii_case(VAC_BACKEND_NAME))
}

/// Line number of a VAC "Line" endpoint (description, friendly name, or the wave filter of a renamed line).
pub fn line_number(e: &EndpointInfo) -> Option<i64> {
    if let Some(n) = e.description.as_deref().and_then(parse_line_description) {
        return Some(n);
    }
    if e.description.as_deref().unwrap_or("").is_empty() {
        if let Some(n) = parse_line_friendly_name(&e.friendly_name) {
            return Some(n);
        }
    }
    if !e.description.as_deref().is_some_and(is_other_port) {
        if let Some(p) = e.device_path.as_deref().filter(|p| contains_ci(p, VAC_PRODUCT_GUID)) {
            if let Some((n, render)) = parse_wave_filter(p) {
                if render == (e.flow == Flow::Render) {
                    return Some(n);
                }
            }
        }
    }
    None
}

/// The two endpoints of one channel's cable.
#[derive(Clone, Debug)]
pub struct ChannelEndpoints {
    pub channel: ChannelId,
    pub line: i64,
    pub render: Option<EndpointInfo>,
    pub capture: Option<EndpointInfo>,
}

impl ChannelEndpoints {
    pub fn is_complete(&self) -> bool {
        self.render.as_ref().is_some_and(|e| e.active) && self.capture.as_ref().is_some_and(|e| e.active)
    }
}

/// Channels mapped to VAC lines.
#[derive(Clone, Debug, Default)]
pub struct ChannelMap {
    pub backend: String,
    /// In channel order (Game..Stream); only channels that were mapped.
    pub channels: Vec<ChannelEndpoints>,
    pub problems: Vec<String>,
    /// Every VAC endpoint id (lower-case), never offered as a real device.
    pub vac_ids: Vec<String>,
}

impl ChannelMap {
    pub fn get(&self, c: ChannelId) -> Option<&ChannelEndpoints> {
        self.channels.iter().find(|x| x.channel == c)
    }

    pub fn render_id(&self, c: ChannelId) -> Option<&str> {
        self.get(c)?.render.as_ref().map(|e| e.id.as_str())
    }

    pub fn is_vac(&self, id: &str) -> bool {
        let l = id.to_lowercase();
        self.vac_ids.contains(&l)
    }

    pub fn channel_for_render_id(&self, id: Option<&str>) -> Option<ChannelId> {
        let id = id?;
        self.channels.iter().find(|c| c.render.as_ref().is_some_and(|r| r.id.eq_ignore_ascii_case(id))).map(|c| c.channel)
    }
}

/// Maps the six channels to VAC lines 1..6.
pub fn map_vac(endpoints: &[EndpointInfo]) -> ChannelMap {
    let vac: Vec<&EndpointInfo> = endpoints.iter().filter(|e| vac_owns(e)).collect();
    let vac_ids = vac.iter().map(|e| e.id.to_lowercase()).collect();
    if vac.is_empty() {
        return ChannelMap {
            backend: VAC_BACKEND_NAME.into(),
            channels: Vec::new(),
            problems: vec!["No Virtual Audio Cable endpoints found. Is VAC installed?".into()],
            vac_ids,
        };
    }
    let mut problems = Vec::new();
    let mut channels = Vec::new();
    for c in ChannelId::ALL {
        let line = default_line(c);
        let render = pick(&vac, Flow::Render, line, c, &mut problems);
        let capture = pick(&vac, Flow::Capture, line, c, &mut problems);
        channels.push(ChannelEndpoints { channel: c, line, render, capture });
    }
    ChannelMap { backend: VAC_BACKEND_NAME.into(), channels, problems, vac_ids }
}

fn pick(vac: &[&EndpointInfo], flow: Flow, line: i64, c: ChannelId, problems: &mut Vec<String>) -> Option<EndpointInfo> {
    let mut cands: Vec<&EndpointInfo> = vac.iter().copied().filter(|e| e.flow == flow && line_number(e) == Some(line)).collect();
    cands.sort_by_key(|e| !e.active); // stable: active first
    let dir = if flow == Flow::Render { "render" } else { "capture" };
    let Some(first) = cands.first() else {
        problems.push(format!("{}: no VAC Line {line} {dir} endpoint.", c.name()));
        return None;
    };
    if !first.active {
        problems.push(format!("{}: VAC Line {line} {dir} endpoint is not active.", c.name()));
    }
    if cands.iter().filter(|e| e.active).count() > 1 {
        problems.push(format!("{}: more than one active VAC Line {line} {dir} endpoint; using the first.", c.name()));
    }
    Some((*first).clone())
}

/// Real devices of a flow: active, not VAC, sorted by name (case-insensitive).
pub fn real_devices(all: &[EndpointInfo], flow: Flow, map: &ChannelMap) -> Vec<EndpointInfo> {
    let mut v: Vec<EndpointInfo> = all.iter().filter(|e| e.flow == flow && e.active && !map.is_vac(&e.id)).cloned().collect();
    v.sort_by_key(|e| e.friendly_name.to_lowercase());
    v
}

/// "Headphones (2- Arctis Nova 7)" becomes "headphones (arctis nova 7)".
pub fn normalize_device_name(name: &str) -> String {
    let mut out = String::with_capacity(name.len());
    let chars: Vec<char> = name.chars().collect();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '(' {
            // \(\s*\d+\s*-\s*
            let mut j = i + 1;
            while j < chars.len() && chars[j].is_whitespace() {
                j += 1;
            }
            let ds = j;
            while j < chars.len() && chars[j].is_ascii_digit() {
                j += 1;
            }
            if j > ds {
                while j < chars.len() && chars[j].is_whitespace() {
                    j += 1;
                }
                if j < chars.len() && chars[j] == '-' {
                    j += 1;
                    while j < chars.len() && chars[j].is_whitespace() {
                        j += 1;
                    }
                    out.push('(');
                    i = j;
                    continue;
                }
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    out.trim().to_lowercase()
}

/// Resolution order: saved id, saved name, saved name without the instance prefix, the Windows default, the first device.
pub fn resolve<'a>(
    cands: &'a [EndpointInfo],
    saved_id: Option<&str>,
    saved_name: Option<&str>,
    default_id: Option<&str>,
) -> Option<&'a EndpointInfo> {
    if cands.is_empty() {
        return None;
    }
    if let Some(id) = saved_id {
        if let Some(d) = cands.iter().find(|c| c.id.eq_ignore_ascii_case(id)) {
            return Some(d);
        }
    }
    if let Some(name) = saved_name.filter(|n| !n.trim().is_empty()) {
        if let Some(d) = cands.iter().find(|c| c.friendly_name.to_lowercase() == name.to_lowercase()) {
            return Some(d);
        }
        let norm = normalize_device_name(name);
        if let Some(d) = cands.iter().find(|c| normalize_device_name(&c.friendly_name) == norm) {
            return Some(d);
        }
    }
    if let Some(id) = default_id {
        if let Some(d) = cands.iter().find(|c| c.id.eq_ignore_ascii_case(id)) {
            return Some(d);
        }
    }
    cands.first()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn grammar() {
        assert_eq!(parse_line_description("Line 3"), Some(3));
        assert_eq!(parse_line_description(" line\t12 "), Some(12));
        assert_eq!(parse_line_description("Line3"), None);
        assert_eq!(parse_line_friendly_name("Line 1 (Virtual Audio Cable)"), Some(1));
        assert!(is_other_port("Mic 2"));
        assert!(is_other_port("S/PDIF1"));
        assert!(!is_other_port("Line 2"));
        assert_eq!(parse_wave_filter(r"\\?\root#{x}#0000#{y}\wave3_r_rt"), Some((3, true)));
        assert_eq!(parse_wave_filter(r"\\?\root#{x}#0000#{y}\wave3_c_rt"), Some((3, false)));
    }

    #[test]
    fn instance_prefix() {
        assert_eq!(normalize_device_name("Headphones (2- Arctis Nova 7 Gen 2)"), "headphones (arctis nova 7 gen 2)");
        assert_eq!(normalize_device_name("Mic ( 12 -  X)"), "mic (x)");
    }

    fn ep(id: &str, name: &str) -> EndpointInfo {
        EndpointInfo {
            id: id.into(),
            friendly_name: name.into(),
            description: None,
            interface_name: None,
            device_path: None,
            flow: Flow::Render,
            active: true,
        }
    }

    #[test]
    fn resolution_order() {
        let c = vec![ep("a", "Headphones (Arctis)"), ep("b", "Speakers")];
        assert_eq!(resolve(&c, Some("B"), None, None).unwrap().id, "b");
        assert_eq!(resolve(&c, Some("zz"), Some("speakers"), None).unwrap().id, "b");
        assert_eq!(resolve(&c, None, Some("Headphones (2- Arctis)"), Some("b")).unwrap().id, "a");
        assert_eq!(resolve(&c, None, None, Some("b")).unwrap().id, "b");
        assert_eq!(resolve(&c, None, None, Some("zz")).unwrap().id, "a");
    }
}

//! The rename helper's pipe protocol and the server-identity decision, ported from AudioMixer.Helper.Protocol
//! (HelperProtocol.cs, HelperServerIdentity.cs). Pure logic: the Windows calls that gather the facts live in `pipe.rs`.
//!
//! One request and one response per connection. Frame = 4-byte little-endian length + UTF-8 JSON (camelCase).

use serde::{Deserialize, Serialize};

/// `\\.\pipe\audiomixer.helper.v1`.
pub const PIPE_NAME: &str = "audiomixer.helper.v1";
/// Protocol version carried in every request (`v`).
pub const VERSION: i32 = 1;
/// Largest accepted response frame (JSON bytes), checked by the client.
pub const MAX_RESPONSE_BYTES: usize = 64 * 1024;
/// The helper's Windows service name.
pub const SERVICE_NAME: &str = "AudioMixerHelper";

const SYSTEM_SID: &str = "S-1-5-18";
const ADMINISTRATORS_SID: &str = "S-1-5-32-544";

/// Ops: `ping`, `rename`, `restore`, `restoreAll` (the mixer never sends the last one).
#[derive(Clone, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Request {
    pub v: i32,
    pub op: &'static str,
    /// Serialized as `null` when absent, like the .NET client (DefaultIgnoreCondition.Never).
    pub endpoint_id: Option<String>,
    pub name: Option<String>,
}

impl Request {
    pub fn ping() -> Request {
        Request { v: VERSION, op: "ping", endpoint_id: None, name: None }
    }

    pub fn rename(endpoint_id: &str, name: &str) -> Request {
        Request { v: VERSION, op: "rename", endpoint_id: Some(endpoint_id.into()), name: Some(name.into()) }
    }

    pub fn restore(endpoint_id: &str) -> Request {
        Request { v: VERSION, op: "restore", endpoint_id: Some(endpoint_id.into()), name: None }
    }

    /// The whole frame: length prefix plus JSON.
    pub fn encode(&self) -> Vec<u8> {
        let json = serde_json::to_vec(self).unwrap_or_default();
        let mut frame = Vec::with_capacity(4 + json.len());
        frame.extend_from_slice(&(json.len() as i32).to_le_bytes());
        frame.extend_from_slice(&json);
        frame
    }
}

/// One endpoint the helper changed.
#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Change {
    pub endpoint_id: String,
    pub previous_name: String,
    pub name: String,
    #[serde(default)]
    pub original_name: Option<String>,
}

/// The helper's reply. Unknown members are refused, as in the .NET client (UnmappedMemberHandling.Disallow).
#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Response {
    pub ok: bool,
    #[serde(default)]
    pub code: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
    #[serde(default)]
    pub helper_version: Option<String>,
    #[serde(default)]
    pub method: Option<String>,
    #[serde(default)]
    pub changes: Vec<Change>,
}

/// Length of a response frame from its 4-byte header, or the protocol error text.
pub fn frame_length(header: [u8; 4]) -> Result<usize, String> {
    let n = i32::from_le_bytes(header);
    if n <= 0 {
        return Err("Empty request.".into());
    }
    let n = n as usize;
    if n > MAX_RESPONSE_BYTES {
        return Err(format!("Message is {n} bytes; the limit is {MAX_RESPONSE_BYTES}."));
    }
    Ok(n)
}

pub fn parse_response(body: &[u8]) -> Result<Response, String> {
    serde_json::from_slice::<Response>(body).map_err(|e| e.to_string())
}

// ---------- messages (HelperUnavailableException texts of RenameHelperClient.cs) ----------

pub const NOT_RUNNING: &str = "The rename helper service is not running. Install it in two steps: run scripts\\publish-helper.ps1 in a normal PowerShell, then scripts\\install-helper.ps1 -ManifestSha256 <hash> as administrator.";
pub const REFUSED: &str = "The rename helper refused the connection (it only serves the user who installed it).";

pub fn untrusted(reason: &str) -> String {
    format!("The process serving the helper pipe is not the installed helper service: {reason}.")
}

pub fn could_not_check(why: &str) -> String {
    format!("Could not check the rename helper service: {why}")
}

pub fn bad_answer(why: &str) -> String {
    format!("The rename helper did not answer correctly: {why}")
}

// ---------- server identity ----------

/// What a client can learn about the process at the other end of the pipe.
#[derive(Clone, Debug, PartialEq, Default)]
pub struct PipeServerFacts {
    /// GetNamedPipeServerProcessId (0 when unknown).
    pub server_process_id: u32,
    /// Owner of the pipe object.
    pub pipe_owner_sid: Option<String>,
    /// Token user of the server process; None when the caller may not open it (a standard user cannot open a SYSTEM process).
    pub process_user_sid: Option<String>,
    /// Image path of the server process, None when it cannot be read.
    pub process_image_path: Option<String>,
}

/// What the service control manager says about the helper service.
#[derive(Clone, Debug, PartialEq, Default)]
pub struct ServiceFacts {
    pub running: bool,
    pub process_id: u32,
    pub account: Option<String>,
    pub binary_path: Option<String>,
}

/// None when the pipe server is the installed helper service, else the reason (HelperServerCheck.Evaluate). The pipe server
/// must be the process the SCM reports for the running service, configured as LocalSystem with the installed image path, and
/// the pipe must be owned by SYSTEM or Administrators; when the server process can be opened, its token user must be SYSTEM
/// and its image the installed exe as well.
pub fn evaluate(pipe: &PipeServerFacts, service: Option<&ServiceFacts>, expected_exe: &str) -> Option<String> {
    let Some(service) = service else { return Some(format!("the {SERVICE_NAME} service is not installed")) };
    if !service.running || service.process_id == 0 {
        return Some(format!("the {SERVICE_NAME} service is not running"));
    }
    if !is_local_system(service.account.as_deref()) {
        return Some(format!("the service runs as '{}', not LocalSystem", service.account.as_deref().unwrap_or("")));
    }
    if !same_image(service.binary_path.as_deref(), expected_exe) {
        return Some(format!("the service image is '{}', not \"{expected_exe}\"", service.binary_path.as_deref().unwrap_or("")));
    }
    if pipe.server_process_id == 0 || pipe.server_process_id != service.process_id {
        return Some(format!(
            "the pipe is served by process {}, but the service runs as process {}",
            pipe.server_process_id, service.process_id
        ));
    }
    match pipe.pipe_owner_sid.as_deref() {
        Some(SYSTEM_SID) | Some(ADMINISTRATORS_SID) => {}
        other => return Some(format!("the pipe is owned by {}, not SYSTEM", other.unwrap_or("an unknown account"))),
    }
    if let Some(user) = pipe.process_user_sid.as_deref() {
        if user != SYSTEM_SID {
            return Some(format!("the pipe server runs as {user}, not SYSTEM"));
        }
    }
    if let Some(image) = pipe.process_image_path.as_deref() {
        if !same_image(Some(image), expected_exe) {
            return Some(format!("the pipe server is '{image}', not \"{expected_exe}\""));
        }
    }
    None
}

pub fn is_local_system(account: Option<&str>) -> bool {
    account.is_some_and(|a| {
        a.eq_ignore_ascii_case("LocalSystem") || a.eq_ignore_ascii_case(".\\LocalSystem") || a.eq_ignore_ascii_case("NT AUTHORITY\\SYSTEM")
    })
}

/// True when `image_or_command_line` (a service binary path, quoted or not, or a process image path) names exactly
/// `expected_exe` with no arguments. Both are compared as full paths, ignoring case.
pub fn same_image(image_or_command_line: Option<&str>, expected_exe: &str) -> bool {
    let Some(raw) = image_or_command_line else { return false };
    let mut s = raw.trim();
    if s.is_empty() {
        return false;
    }
    if let Some(rest) = s.strip_prefix('"') {
        let Some(end) = rest.find('"') else { return false };
        if !rest[end + 1..].trim().is_empty() {
            return false;
        }
        s = &rest[..end];
    }
    if let Some(rest) = s.strip_prefix("\\\\?\\") {
        s = rest;
    }
    match (full_path(s), full_path(expected_exe)) {
        (Some(a), Some(b)) => a.to_uppercase() == b.to_uppercase(),
        _ => false,
    }
}

fn full_path(p: &str) -> Option<String> {
    if p.is_empty() || p.contains('\0') {
        return None;
    }
    std::path::absolute(p).ok().map(|x| x.to_string_lossy().into_owned())
}

#[cfg(test)]
mod tests {
    use super::*;

    const EXE: &str = r"C:\Program Files\audiomixer\helper\AudioMixer.Helper.exe";

    fn good() -> (PipeServerFacts, ServiceFacts) {
        (
            PipeServerFacts {
                server_process_id: 42,
                pipe_owner_sid: Some("S-1-5-18".into()),
                process_user_sid: None,
                process_image_path: None,
            },
            ServiceFacts { running: true, process_id: 42, account: Some("LocalSystem".into()), binary_path: Some(format!("\"{EXE}\"")) },
        )
    }

    #[test]
    fn trusted_server() {
        let (p, s) = good();
        assert_eq!(evaluate(&p, Some(&s), EXE), None);
        let p2 = PipeServerFacts { process_user_sid: Some("S-1-5-18".into()), process_image_path: Some(EXE.to_lowercase()), ..p };
        assert_eq!(evaluate(&p2, Some(&s), EXE), None);
    }

    #[test]
    fn untrusted_servers() {
        let (p, s) = good();
        assert!(evaluate(&p, None, EXE).unwrap().contains("not installed"));
        let stopped = ServiceFacts { running: false, ..s.clone() };
        assert!(evaluate(&p, Some(&stopped), EXE).unwrap().contains("not running"));
        let user = ServiceFacts { account: Some(".\\brad".into()), ..s.clone() };
        assert!(evaluate(&p, Some(&user), EXE).unwrap().contains("not LocalSystem"));
        let other = ServiceFacts { binary_path: Some(r"C:\evil\AudioMixer.Helper.exe".into()), ..s.clone() };
        assert!(evaluate(&p, Some(&other), EXE).unwrap().contains("service image"));
        let squatter = PipeServerFacts { server_process_id: 7, ..p.clone() };
        assert_eq!(evaluate(&squatter, Some(&s), EXE).unwrap(), "the pipe is served by process 7, but the service runs as process 42");
        let owner = PipeServerFacts { pipe_owner_sid: Some("S-1-5-21-1-2-3-1001".into()), ..p.clone() };
        assert!(evaluate(&owner, Some(&s), EXE).unwrap().contains("owned by S-1-5-21"));
        let unknown = PipeServerFacts { pipe_owner_sid: None, ..p.clone() };
        assert!(evaluate(&unknown, Some(&s), EXE).unwrap().contains("an unknown account"));
        let admin_owner = PipeServerFacts { pipe_owner_sid: Some("S-1-5-32-544".into()), ..p.clone() };
        assert_eq!(evaluate(&admin_owner, Some(&s), EXE), None);
        let as_user = PipeServerFacts { process_user_sid: Some("S-1-5-21-9".into()), ..p.clone() };
        assert!(evaluate(&as_user, Some(&s), EXE).unwrap().contains("runs as S-1-5-21-9"));
        let image = PipeServerFacts { process_image_path: Some(r"C:\temp\x.exe".into()), ..p };
        assert!(evaluate(&image, Some(&s), EXE).unwrap().contains("pipe server is"));
    }

    #[test]
    fn image_paths() {
        assert!(same_image(Some(EXE), EXE));
        assert!(same_image(Some(&format!("  \"{EXE}\"  ")), EXE));
        assert!(same_image(Some(&format!("\\\\?\\{EXE}")), EXE));
        assert!(same_image(Some(r"c:\program files\AUDIOMIXER\helper\..\helper\audiomixer.helper.exe"), EXE));
        assert!(!same_image(Some(&format!("\"{EXE}\" --evil")), EXE));
        assert!(!same_image(Some(&format!("{EXE} --evil")), EXE));
        assert!(!same_image(Some(&format!("\"{EXE}")), EXE));
        assert!(!same_image(Some("   "), EXE));
        assert!(!same_image(None, EXE));
    }

    #[test]
    fn local_system_names() {
        assert!(is_local_system(Some("LocalSystem")));
        assert!(is_local_system(Some(".\\localsystem")));
        assert!(is_local_system(Some("NT AUTHORITY\\SYSTEM")));
        assert!(!is_local_system(Some("NT AUTHORITY\\LocalService")));
        assert!(!is_local_system(None));
    }

    #[test]
    fn frames() {
        let f = Request::ping().encode();
        let len = u32::from_le_bytes([f[0], f[1], f[2], f[3]]) as usize;
        assert_eq!(len, f.len() - 4);
        assert_eq!(std::str::from_utf8(&f[4..]).unwrap(), r#"{"v":1,"op":"ping","endpointId":null,"name":null}"#);
        let r = Request::rename("{0.0.0.00000000}.{x}", "Game");
        assert_eq!(serde_json::to_string(&r).unwrap(), r#"{"v":1,"op":"rename","endpointId":"{0.0.0.00000000}.{x}","name":"Game"}"#);
        assert_eq!(frame_length(5i32.to_le_bytes()), Ok(5));
        assert_eq!(frame_length(0i32.to_le_bytes()).unwrap_err(), "Empty request.");
        assert!(frame_length((-1i32).to_le_bytes()).is_err());
        assert!(frame_length(((MAX_RESPONSE_BYTES + 1) as i32).to_le_bytes()).unwrap_err().contains("the limit is 65536"));
    }

    #[test]
    fn responses() {
        let r = parse_response(
            br#"{"ok":true,"code":null,"message":null,"helperVersion":"0.1.0","method":"propertyStore","changes":[{"endpointId":"e","previousName":"Line 1","name":"Game","originalName":"Line 1"}]}"#,
        )
        .unwrap();
        assert!(r.ok);
        assert_eq!(r.helper_version.as_deref(), Some("0.1.0"));
        assert_eq!(r.changes[0].name, "Game");
        let e =
            parse_response(br#"{"ok":false,"code":"rate_limited","message":"slow down","helperVersion":"0.1.0","method":"","changes":[]}"#)
                .unwrap();
        assert_eq!(e.code.as_deref(), Some("rate_limited"));
        assert!(parse_response(br#"{"ok":true,"extra":1}"#).is_err());
        assert!(parse_response(b"not json").is_err());
    }
}

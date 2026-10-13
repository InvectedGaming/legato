//! Request pipeline, in the order of API.md "Security" and "Authentication": Host and Origin checks (403), the token (401,
//! before routing), repeated JSON properties (400), then the API routes or the static UI with the token injected.

use crate::mixer::Mixer;
use crate::options::Options;
use crate::problem::{parse_strict, ApiError};
use axum::body::{to_bytes, Body};
use axum::extract::{Request, State};
use axum::http::{header, HeaderMap, HeaderValue, Method, StatusCode};
use axum::response::Response;
use include_dir::{include_dir, Dir};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::sync::{Arc, Mutex, MutexGuard};

pub const PREFIX: &str = "/api/v1";
pub const WS_PROTOCOL: &str = "audiomixer.bearer";
const TOKEN_PLACEHOLDER: &str = "__AUDIOMIXER_TOKEN__";
const MAX_BODY: usize = 16 * 1024 * 1024;

static WWWROOT: Dir = include_dir!("$CARGO_MANIFEST_DIR/../../../src/AudioMixer.App/wwwroot");

pub struct App {
    pub mixer: Mutex<Mixer>,
    pub opts: Options,
    pub token: String,
    token_hash: [u8; 32],
    hosts: [String; 2],
}

impl App {
    pub fn new(mixer: Mixer, opts: Options, token: String) -> App {
        let token_hash = Sha256::digest(token.as_bytes()).into();
        let port = opts.port;
        App { mixer: Mutex::new(mixer), opts, token, token_hash, hosts: [format!("127.0.0.1:{port}"), format!("localhost:{port}")] }
    }

    pub fn lock(&self) -> MutexGuard<'_, Mixer> {
        self.mixer.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Constant-time token check: SHA-256 of both sides, then a fixed-length comparison.
    pub fn verify(&self, candidate: Option<&str>) -> bool {
        let c = candidate.unwrap_or("");
        let h: [u8; 32] = Sha256::digest(c.as_bytes()).into();
        let diff = h.iter().zip(self.token_hash.iter()).fold(0u8, |acc, (a, b)| acc | (a ^ b));
        diff == 0 && !c.is_empty()
    }
}

/// 32 random bytes from the OS CSPRNG, base64url without padding (43 characters).
pub fn generate_token() -> String {
    let mut b = [0u8; 32];
    getrandom::getrandom(&mut b).expect("OS random number generator");
    base64url(&b)
}

fn base64url(bytes: &[u8]) -> String {
    const A: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    let mut out = String::new();
    for chunk in bytes.chunks(3) {
        let n = (u32::from(chunk[0]) << 16) | (u32::from(*chunk.get(1).unwrap_or(&0)) << 8) | u32::from(*chunk.get(2).unwrap_or(&0));
        let chars = chunk.len() + 1;
        for i in 0..chars {
            out.push(A[((n >> (18 - 6 * i)) & 63) as usize] as char);
        }
    }
    out
}

pub fn problem(status: u16, code: &'static str, detail: &str, instance: &str) -> Response {
    error_response(&ApiError::new(status, code, detail), instance)
}

pub fn error_response(e: &ApiError, instance: &str) -> Response {
    let mut r = Response::new(Body::from(e.body(instance).to_string()));
    *r.status_mut() = StatusCode::from_u16(e.status).unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
    r.headers_mut().insert(header::CONTENT_TYPE, HeaderValue::from_static("application/problem+json"));
    if e.status == 401 {
        r.headers_mut().insert(header::WWW_AUTHENTICATE, HeaderValue::from_static("Bearer"));
    }
    r
}

pub fn json_response(v: &Value, version: Option<u64>) -> Response {
    let mut r = Response::new(Body::from(v.to_string()));
    r.headers_mut().insert(header::CONTENT_TYPE, HeaderValue::from_static("application/json; charset=utf-8"));
    if let Some(v) = version {
        r.headers_mut().insert("x-state-version", HeaderValue::from(v));
    }
    r
}

/// True for `/api/v1` and paths below it (case-insensitive, as ASP.NET's StartsWithSegments).
pub fn is_api(path: &str) -> bool {
    let p = path.to_ascii_lowercase();
    p == PREFIX || p.starts_with("/api/v1/")
}

fn header_str(h: &HeaderMap, name: header::HeaderName) -> &str {
    h.get(name).and_then(|v| v.to_str().ok()).unwrap_or("")
}

/// `Bearer <token>` (scheme case-insensitive).
fn from_authorization(h: &str) -> Option<&str> {
    (h.len() >= 7 && h[..7].eq_ignore_ascii_case("bearer ")).then(|| h[7..].trim())
}

/// `audiomixer.bearer, <token>` in Sec-WebSocket-Protocol.
fn from_subprotocol(h: &str) -> Option<&str> {
    let parts: Vec<&str> = h.split(',').map(str::trim).filter(|p| !p.is_empty()).collect();
    let i = parts.iter().position(|p| *p == WS_PROTOCOL)?;
    parts.get(i + 1).copied()
}

fn is_protected(path: &str, method: &Method) -> bool {
    let p = path.trim_end_matches('/').to_ascii_lowercase();
    let exempt = p == "/api/v1/version" || p == "/api/v1/health";
    !((method == Method::GET || method == Method::HEAD) && exempt)
}

pub fn is_json_content_type(ct: Option<&str>) -> bool {
    let Some(ct) = ct else { return false };
    let mime = ct.split(';').next().unwrap_or("").trim().to_ascii_lowercase();
    mime == "application/json" || mime.ends_with("+json")
}

pub async fn handle(State(app): State<Arc<App>>, req: Request) -> Response {
    let (parts, body) = req.into_parts();
    let path = parts.uri.path().to_string();
    let headers = &parts.headers;

    // DNS rebinding and cross-site protection, on every route.
    let host = header_str(headers, header::HOST);
    let origin = header_str(headers, header::ORIGIN);
    let host_ok = app.hosts.iter().any(|h| h.eq_ignore_ascii_case(host));
    let origin_ok = origin.is_empty() || app.hosts.iter().any(|h| origin.eq_ignore_ascii_case(&format!("http://{h}")));
    if !host_ok || !origin_ok {
        return problem(403, "forbidden", "Only same-origin requests to the loopback address are allowed.", &path);
    }

    let api = is_api(&path);
    if api && is_protected(&path, &parts.method) {
        let presented = from_authorization(header_str(headers, header::AUTHORIZATION))
            .or_else(|| from_subprotocol(header_str(headers, header::SEC_WEBSOCKET_PROTOCOL)));
        if !app.verify(presented) {
            let detail = if presented.is_none() {
                "The API token is missing. Send 'Authorization: Bearer <token>'."
            } else {
                "The API token is not valid."
            };
            return problem(401, "unauthorized", detail, &path);
        }
    }

    let bytes = match to_bytes(body, MAX_BODY).await {
        Ok(b) => b,
        Err(_) => return problem(400, "bad_request", "The request body could not be read.", &path),
    };
    let content_type = parts.headers.get(header::CONTENT_TYPE).and_then(|v| v.to_str().ok()).map(str::to_string);
    if api && is_json_content_type(content_type.as_deref()) && !bytes.is_empty() {
        if let Err(e) = parse_strict(&bytes) {
            if e.contains("appears more than once") {
                let msg = e.split(" at line").next().unwrap_or(&e).to_string();
                return problem(400, "bad_request", &msg, &path);
            }
        }
    }

    let mut resp = if api {
        crate::api::dispatch(app.clone(), parts, bytes, content_type).await
    } else {
        serve_static(&app, &parts.method, &path, headers)
    };
    if api && resp.status().is_success() && !resp.headers().contains_key("x-state-version") {
        let v = app.lock().version();
        resp.headers_mut().insert("x-state-version", HeaderValue::from(v));
    }
    resp
}

fn content_type_for(path: &str) -> &'static str {
    match path.rsplit('.').next().unwrap_or("").to_ascii_lowercase().as_str() {
        "html" => "text/html; charset=utf-8",
        "js" | "mjs" => "text/javascript",
        "css" => "text/css",
        "json" => "application/json",
        "svg" => "image/svg+xml",
        "png" => "image/png",
        "ico" => "image/x-icon",
        "woff2" => "font/woff2",
        "woff" => "font/woff",
        "map" => "application/json",
        "txt" => "text/plain",
        _ => "application/octet-stream",
    }
}

/// `/` and `/index.html` with the token written into the meta tag (same-origin loads only); other files as they are.
fn serve_static(app: &App, method: &Method, path: &str, headers: &HeaderMap) -> Response {
    if method != Method::GET && method != Method::HEAD {
        return problem(405, "method_not_allowed", "Only GET is supported here.", path);
    }
    let head = method == Method::HEAD;
    if path == "/" || path == "/index.html" {
        if let Some(f) = WWWROOT.get_file("index.html") {
            let site = header_str(headers, "sec-fetch-site".parse().expect("header name"));
            let same_origin = matches!(site, "" | "same-origin" | "none");
            let html = String::from_utf8_lossy(f.contents()).replace(TOKEN_PLACEHOLDER, if same_origin { &app.token } else { "" });
            let mut r = Response::new(if head { Body::empty() } else { Body::from(html) });
            let h = r.headers_mut();
            h.insert(header::CONTENT_TYPE, HeaderValue::from_static("text/html; charset=utf-8"));
            h.insert(header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
            h.insert("x-frame-options", HeaderValue::from_static("DENY"));
            h.insert("content-security-policy", HeaderValue::from_static("frame-ancestors 'none'"));
            h.insert("referrer-policy", HeaderValue::from_static("no-referrer"));
            h.insert("x-content-type-options", HeaderValue::from_static("nosniff"));
            return r;
        }
    }
    let rel = path.trim_start_matches('/');
    if !rel.is_empty() && !rel.contains("..") && rel != "index.html" {
        if let Some(f) = WWWROOT.get_file(rel) {
            let mut r = Response::new(if head { Body::empty() } else { Body::from(f.contents()) });
            r.headers_mut().insert(header::CONTENT_TYPE, HeaderValue::from_static(content_type_for(rel)));
            return r;
        }
    }
    problem(404, "not_found", "Not found.", path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64url_tokens() {
        assert_eq!(generate_token().len(), 43);
        assert_eq!(base64url(b"\xff\xfe\xfd"), "__79");
        assert_eq!(base64url(b"ab"), "YWI");
    }

    #[test]
    fn auth_headers() {
        assert_eq!(from_authorization("bearer abc"), Some("abc"));
        assert_eq!(from_authorization("Basic abc"), None);
        assert_eq!(from_subprotocol("audiomixer.bearer, tok"), Some("tok"));
        assert_eq!(from_subprotocol("audiomixer.bearer"), None);
        assert_eq!(from_subprotocol("tok"), None);
        assert!(!is_protected("/api/v1/health/", &Method::GET));
        assert!(is_protected("/api/v1/health", &Method::POST));
        assert!(is_protected("/api/v1/health/extra", &Method::GET));
    }
}

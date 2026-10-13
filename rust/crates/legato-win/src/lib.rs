//! Legato's Windows platform layer (stage 2b-A): the implementations of the `legato-platform` traits for a real machine.
//!
//! - [`WinEndpoints`]: MMDevice endpoints (render and capture, active, unplugged or disabled) with their properties, the
//!   console defaults and the shared-mode format; an IMMNotificationClient moves [`EndpointSource::generation`] on every
//!   change so the server re-reads them.
//! - [`WinSessions`]: audio sessions of every active render endpoint (IAudioSessionManager2), grouped per process; new
//!   sessions move [`SessionSource::generation`]. Sessions are only enumerated when asked (the server asks while a client is
//!   subscribed, BEHAVIOUR.md 12).
//! - [`WinRouting`]: per-app default render endpoints through IAudioPolicyConfigFactory (persistent in Windows).
//! - [`PipeHelper`]: the rename-helper named-pipe client with the server identity check.
//!
//! All COM objects live on one MTA worker thread ([`com`]); every `unsafe` block of the Windows layer is in this crate and
//! carries a SAFETY comment. On other platforms only the pure logic ([`logic`], [`protocol`]) is built.

#![deny(unsafe_op_in_unsafe_fn)]
#![warn(clippy::undocumented_unsafe_blocks)]

pub mod logic;
pub mod protocol;

#[cfg(windows)]
mod com;
#[cfg(windows)]
mod pipe;
#[cfg(windows)]
mod policy;

#[cfg(windows)]
pub use windows_impl::*;

#[cfg(windows)]
mod windows_impl {
    use crate::com::{Shared, Worker};
    use crate::logic;
    use crate::policy::{FLOW_RENDER, ROLE_CONSOLE, ROLE_MULTIMEDIA};
    use crate::protocol::{self, Request, Response};
    use legato_core::devices::{EndpointInfo, Flow};
    use legato_platform::{
        EndpointFormat, EndpointSource, HelperChange, HelperError, HelperInfo, RawSession, RenameHelper, RoutingStore, SessionSource,
    };
    use std::sync::atomic::Ordering;
    use std::sync::{Arc, Mutex};

    /// The COM worker shared by the endpoint, session and routing sources.
    #[derive(Clone)]
    pub struct WinAudio {
        worker: Arc<Worker>,
        shared: Arc<Shared>,
    }

    impl WinAudio {
        /// Starts the COM worker and registers the endpoint notifications. Err when the MMDevice API is unavailable.
        pub fn start() -> Result<WinAudio, String> {
            let shared = Arc::new(Shared::default());
            let worker = Worker::start(shared.clone())?;
            Ok(WinAudio { worker: Arc::new(worker), shared })
        }

        pub fn endpoints(&self) -> WinEndpoints {
            WinEndpoints { audio: self.clone() }
        }

        pub fn sessions(&self) -> WinSessions {
            WinSessions { audio: self.clone() }
        }

        /// The real, persistent Windows per-app routing. Only for an instance that is allowed to change it.
        pub fn routing(&self) -> WinRouting {
            WinRouting { audio: self.clone() }
        }
    }

    pub struct WinEndpoints {
        audio: WinAudio,
    }

    impl EndpointSource for WinEndpoints {
        fn endpoints(&self) -> Vec<EndpointInfo> {
            self.audio.worker.call(|a| a.endpoints()).unwrap_or_default()
        }

        fn default_endpoint(&self, flow: Flow) -> Option<String> {
            self.audio.worker.call(move |a| a.default_endpoint(flow)).flatten()
        }

        fn generation(&self) -> u64 {
            self.audio.shared.devices.load(Ordering::SeqCst)
        }

        fn format(&self, endpoint_id: &str) -> Option<EndpointFormat> {
            let id = endpoint_id.to_string();
            self.audio.worker.call(move |a| a.format(&id)).flatten()
        }
    }

    pub struct WinSessions {
        audio: WinAudio,
    }

    impl SessionSource for WinSessions {
        fn sessions(&self) -> Vec<RawSession> {
            self.audio.worker.call(|a| a.sessions()).unwrap_or_default()
        }

        fn generation(&self) -> u64 {
            self.audio.shared.sessions.load(Ordering::SeqCst)
        }
    }

    /// Per-app routing through IAudioPolicyConfigFactory. `set` pins the console and multimedia roles of the process's
    /// render output (AppRouter.Assign / Reset); `get` reads multimedia, then console.
    pub struct WinRouting {
        audio: WinAudio,
    }

    impl WinRouting {
        /// "21H2+" or "downlevel": which interface GUID the factory answered to.
        pub fn variant(&self) -> Result<&'static str, String> {
            self.audio.worker.call(|a| a.policy().map(|p| p.variant)).unwrap_or_else(|| Err("the COM thread did not answer".into()))
        }
    }

    impl RoutingStore for WinRouting {
        fn simulated(&self) -> bool {
            false
        }

        fn set(&self, pid: u32, endpoint_id: Option<&str>) -> Result<(), String> {
            let packed = endpoint_id.filter(|s| !s.is_empty()).map(logic::pack_render);
            self.audio
                .worker
                .call(move |a| {
                    let p = a.policy()?;
                    p.set(pid, FLOW_RENDER, ROLE_CONSOLE, packed.as_deref())?;
                    p.set(pid, FLOW_RENDER, ROLE_MULTIMEDIA, packed.as_deref())
                })
                .unwrap_or_else(|| Err("the COM thread did not answer".into()))
        }

        fn get(&self, pid: u32) -> Option<String> {
            self.audio
                .worker
                .call(move |a| {
                    let p = a.policy().ok()?;
                    logic::unpack(p.get(pid, FLOW_RENDER, ROLE_MULTIMEDIA).as_deref())
                        .or_else(|| logic::unpack(p.get(pid, FLOW_RENDER, ROLE_CONSOLE).as_deref()))
                })
                .flatten()
        }

        fn clear_all(&self) -> Result<(), String> {
            self.audio.worker.call(|a| a.policy()?.clear_all()).unwrap_or_else(|| Err("the COM thread did not answer".into()))
        }
    }

    /// The rename helper service over its named pipe. One call at a time (DeviceRenameService's gate).
    #[derive(Default)]
    pub struct PipeHelper {
        gate: Mutex<()>,
    }

    impl PipeHelper {
        pub fn new() -> PipeHelper {
            PipeHelper::default()
        }

        fn send(&self, r: &Request) -> Result<Response, HelperError> {
            let _g = self.gate.lock().unwrap_or_else(|e| e.into_inner());
            crate::pipe::send(r).map_err(HelperError::Unavailable)
        }

        fn change(&self, r: &Request) -> Result<Vec<HelperChange>, HelperError> {
            let resp = self.send(r)?;
            if !resp.ok {
                return Err(HelperError::Rejected {
                    code: resp.code.unwrap_or_else(|| "failed".into()),
                    message: resp.message.unwrap_or_else(|| "The helper refused the change.".into()),
                });
            }
            Ok(resp
                .changes
                .into_iter()
                .map(|c| HelperChange { endpoint_id: c.endpoint_id, previous_name: c.previous_name, name: c.name })
                .collect())
        }
    }

    impl RenameHelper for PipeHelper {
        fn ping(&self) -> Result<HelperInfo, HelperError> {
            let r = self.send(&Request::ping())?;
            if r.ok {
                Ok(HelperInfo { version: r.helper_version, method: r.method })
            } else {
                Err(HelperError::Rejected { code: r.code.unwrap_or_else(|| "failed".into()), message: r.message.unwrap_or_default() })
            }
        }

        fn rename(&self, endpoint_id: &str, name: &str) -> Result<Vec<HelperChange>, HelperError> {
            self.change(&Request::rename(endpoint_id, name))
        }

        fn restore(&self, endpoint_id: &str) -> Result<Vec<HelperChange>, HelperError> {
            self.change(&Request::restore(endpoint_id))
        }
    }

    /// Read-only checks of the helper installation for diagnostics: the service facts and the expected image path.
    pub fn helper_service_facts() -> (Result<Option<protocol::ServiceFacts>, String>, Option<String>) {
        (crate::pipe::read_service(protocol::SERVICE_NAME), crate::pipe::expected_exe())
    }
}

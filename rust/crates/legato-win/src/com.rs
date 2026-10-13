//! The COM worker: one thread in the multithreaded apartment that owns every COM object of this crate (the MMDevice
//! enumerator, the endpoint notification client, the per-endpoint session managers and the audio policy factory). Callers
//! on other threads send it closures and wait for the answer, so no COM pointer ever crosses a thread. The notification
//! callbacks run on Windows' own MTA threads and only bump atomic counters.

use crate::logic::{self, SessionRow};
use crate::policy::PolicyFactory;
use legato_core::devices::{EndpointInfo, Flow};
use legato_platform::{EndpointFormat, RawSession};
use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{mpsc, Arc};
use std::time::Duration;
use windows::core::{implement, Interface, PCWSTR, PWSTR};
use windows::Win32::Foundation::{PROPERTYKEY, S_OK};
use windows::Win32::Media::Audio::{
    eAll, eCapture, eConsole, eRender, AudioSessionStateActive, AudioSessionStateExpired, EDataFlow, ERole, IAudioSessionControl,
    IAudioSessionControl2, IAudioSessionManager2, IAudioSessionNotification, IAudioSessionNotification_Impl, IMMDevice,
    IMMDeviceEnumerator, IMMEndpoint, IMMNotificationClient, IMMNotificationClient_Impl, MMDeviceEnumerator, DEVICE_STATE,
    DEVICE_STATE_ACTIVE,
};
use windows::Win32::System::Com::StructuredStorage::{PropVariantClear, PROPVARIANT};
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, CLSCTX_ALL, COINIT_MULTITHREADED, STGM_READ,
};
use windows::Win32::System::Variant::{VT_BLOB, VT_LPWSTR};
use windows::Win32::UI::Shell::PropertiesSystem::IPropertyStore;

/// How long a caller waits for the worker before giving up (a COM call that hangs must not hang the server).
const CALL_TIMEOUT: Duration = Duration::from_secs(10);

const fn key(a: u32, b: u16, c: u16, d: [u8; 8], pid: u32) -> PROPERTYKEY {
    PROPERTYKEY { fmtid: windows::core::GUID { data1: a, data2: b, data3: c, data4: d }, pid }
}

/// PKEY_Device_FriendlyName.
const PKEY_FRIENDLY_NAME: PROPERTYKEY = key(0xa45c254e, 0xdf1c, 0x4efd, [0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0], 14);
/// PKEY_Device_DeviceDesc ("Line 1").
const PKEY_DEVICE_DESC: PROPERTYKEY = key(0xa45c254e, 0xdf1c, 0x4efd, [0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0], 2);
/// {b3f8fa53-0004-438e-9003-51a46e139bfc},6: the interface name ("Virtual Audio Cable").
const PKEY_INTERFACE_NAME: PROPERTYKEY = key(0xb3f8fa53, 0x0004, 0x438e, [0x90, 0x03, 0x51, 0xa4, 0x6e, 0x13, 0x9b, 0xfc], 6);
/// {233164c8-1b2c-4c7d-bc68-b671687a2567},1: the KS filter device path (VAC: contains its product GUID).
const PKEY_DEVICE_PATH: PROPERTYKEY = key(0x233164c8, 0x1b2c, 0x4c7d, [0xbc, 0x68, 0xb6, 0x71, 0x68, 0x7a, 0x25, 0x67], 1);
/// PKEY_AudioEngine_DeviceFormat: the shared-mode format (a WAVEFORMATEX blob).
const PKEY_DEVICE_FORMAT: PROPERTYKEY = key(0xf19f064d, 0x082c, 0x4e27, [0xbc, 0x73, 0x68, 0x82, 0xa1, 0xbb, 0x8e, 0x4c], 0);

/// Change counters the notification callbacks bump.
#[derive(Default)]
pub struct Shared {
    pub devices: AtomicU64,
    pub sessions: AtomicU64,
}

type Job = Box<dyn FnOnce(&mut Audio) + Send>;

pub struct Worker {
    tx: mpsc::Sender<Job>,
}

impl Worker {
    /// Starts the thread, enters the MTA and registers the endpoint notifications. Err when COM or the MMDevice API is
    /// unavailable.
    pub fn start(shared: Arc<Shared>) -> Result<Worker, String> {
        let (tx, rx) = mpsc::channel::<Job>();
        let (ready_tx, ready_rx) = mpsc::channel::<Result<(), String>>();
        std::thread::Builder::new()
            .name("legato-com".into())
            .spawn(move || {
                // SAFETY: initializes COM for this thread only; balanced by CoUninitialize below, after every COM object of
                // this thread (owned by `audio`) is dropped.
                let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
                if hr.is_err() {
                    let _ = ready_tx.send(Err(format!("CoInitializeEx failed: {}", hr.message())));
                    return;
                }
                match Audio::new(shared) {
                    Ok(mut audio) => {
                        let _ = ready_tx.send(Ok(()));
                        while let Ok(job) = rx.recv() {
                            job(&mut audio);
                        }
                        drop(audio);
                    }
                    Err(e) => {
                        let _ = ready_tx.send(Err(e));
                    }
                }
                // SAFETY: matches the successful CoInitializeEx above; no COM object of this thread is alive any more.
                unsafe { CoUninitialize() };
            })
            .map_err(|e| format!("could not start the COM thread: {e}"))?;
        ready_rx.recv_timeout(CALL_TIMEOUT).map_err(|_| "the COM thread did not start".to_string())??;
        Ok(Worker { tx })
    }

    /// Runs `f` on the COM thread and returns its result; None when the thread is gone or did not answer in time.
    pub fn call<R: Send + 'static>(&self, f: impl FnOnce(&mut Audio) -> R + Send + 'static) -> Option<R> {
        let (rtx, rrx) = mpsc::sync_channel(1);
        self.tx
            .send(Box::new(move |a: &mut Audio| {
                let _ = rtx.send(f(a));
            }))
            .ok()?;
        rrx.recv_timeout(CALL_TIMEOUT).ok()
    }
}

/// IMMNotificationClient: callbacks must return fast, so they only bump counters.
#[implement(IMMNotificationClient)]
struct DeviceNotifier {
    shared: Arc<Shared>,
}

impl DeviceNotifier {
    fn bump(&self) {
        self.shared.devices.fetch_add(1, Ordering::SeqCst);
        // A new or removed render endpoint changes where sessions live.
        self.shared.sessions.fetch_add(1, Ordering::SeqCst);
    }
}

impl IMMNotificationClient_Impl for DeviceNotifier_Impl {
    fn OnDeviceStateChanged(&self, _id: &PCWSTR, _state: DEVICE_STATE) -> windows::core::Result<()> {
        self.bump();
        Ok(())
    }

    fn OnDeviceAdded(&self, _id: &PCWSTR) -> windows::core::Result<()> {
        self.bump();
        Ok(())
    }

    fn OnDeviceRemoved(&self, _id: &PCWSTR) -> windows::core::Result<()> {
        self.bump();
        Ok(())
    }

    fn OnDefaultDeviceChanged(&self, _flow: EDataFlow, _role: ERole, _id: &PCWSTR) -> windows::core::Result<()> {
        self.bump();
        Ok(())
    }

    fn OnPropertyValueChanged(&self, _id: &PCWSTR, key: &PROPERTYKEY) -> windows::core::Result<()> {
        // Names only (a rename through the helper or Sound settings); drivers report many other properties.
        let k = (key.fmtid, key.pid);
        if [PKEY_FRIENDLY_NAME, PKEY_DEVICE_DESC, PKEY_INTERFACE_NAME].iter().any(|p| (p.fmtid, p.pid) == k) {
            self.shared.devices.fetch_add(1, Ordering::SeqCst);
        }
        Ok(())
    }
}

/// IAudioSessionNotification: a new session on one render endpoint.
#[implement(IAudioSessionNotification)]
struct SessionNotifier {
    shared: Arc<Shared>,
}

impl IAudioSessionNotification_Impl for SessionNotifier_Impl {
    fn OnSessionCreated(&self, _session: windows::core::Ref<IAudioSessionControl>) -> windows::core::Result<()> {
        self.shared.sessions.fetch_add(1, Ordering::SeqCst);
        Ok(())
    }
}

/// A render endpoint's session manager with our notification registered on it.
struct Manager {
    manager: IAudioSessionManager2,
    notifier: IAudioSessionNotification,
    registered: bool,
}

impl Drop for Manager {
    fn drop(&mut self) {
        if self.registered {
            // SAFETY: the manager and notifier are live COM objects owned by this struct, used on the thread that created
            // them (the COM worker), and this is not inside a notification callback.
            let _ = unsafe { self.manager.UnregisterSessionNotification(&self.notifier) };
        }
    }
}

/// Everything COM, owned by the worker thread.
pub struct Audio {
    enumerator: IMMDeviceEnumerator,
    notifier: IMMNotificationClient,
    shared: Arc<Shared>,
    managers: HashMap<String, Manager>,
    policy: Option<Result<PolicyFactory, String>>,
}

impl Drop for Audio {
    fn drop(&mut self) {
        self.managers.clear();
        // SAFETY: the enumerator and the registered notifier are live and owned here; called on the worker thread.
        let _ = unsafe { self.enumerator.UnregisterEndpointNotificationCallback(&self.notifier) };
    }
}

/// Copies a COM-allocated string and frees it.
fn take_pwstr(p: PWSTR) -> String {
    if p.is_null() {
        return String::new();
    }
    // SAFETY: `p` is a NUL-terminated string the callee allocated with CoTaskMemAlloc; it is read once, then freed once.
    let s = unsafe { p.to_string() }.unwrap_or_default();
    // SAFETY: as above; `p` is not used after this.
    unsafe { CoTaskMemFree(Some(p.0 as *const _)) };
    s
}

/// A property as owned data: a string (VT_LPWSTR) or the bytes of a blob (VT_BLOB).
enum Prop {
    Text(String),
    Blob(Vec<u8>),
}

fn read_prop(store: &IPropertyStore, key: &PROPERTYKEY) -> Option<Prop> {
    // SAFETY: `store` is a live property store; `key` outlives the call.
    let mut v: PROPVARIANT = unsafe { store.GetValue(key) }.ok()?;
    // SAFETY: the union member read is the one `vt` says is valid; the data is copied before PropVariantClear frees it.
    let out = unsafe {
        let inner = &v.Anonymous.Anonymous;
        if inner.vt == VT_LPWSTR {
            let p = inner.Anonymous.pwszVal;
            (!p.is_null()).then(|| Prop::Text(p.to_string().unwrap_or_default()))
        } else if inner.vt == VT_BLOB {
            let b = inner.Anonymous.blob;
            (!b.pBlobData.is_null()).then(|| Prop::Blob(std::slice::from_raw_parts(b.pBlobData, b.cbSize as usize).to_vec()))
        } else {
            None
        }
    };
    // SAFETY: `v` came from GetValue and is cleared exactly once.
    let _ = unsafe { PropVariantClear(&mut v) };
    out
}

fn read_text(store: &IPropertyStore, key: &PROPERTYKEY) -> Option<String> {
    match read_prop(store, key) {
        Some(Prop::Text(s)) => Some(s),
        _ => None,
    }
}

fn device_id(d: &IMMDevice) -> windows::core::Result<String> {
    // SAFETY: `d` is a live device; GetId returns a CoTaskMem string that take_pwstr frees.
    Ok(take_pwstr(unsafe { d.GetId() }?))
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

impl Audio {
    fn new(shared: Arc<Shared>) -> Result<Audio, String> {
        // SAFETY: COM is initialized on this thread (the worker); MMDeviceEnumerator is the documented in-proc class.
        let enumerator: IMMDeviceEnumerator = unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }
            .map_err(|e| format!("MMDeviceEnumerator: {}", e.message()))?;
        let notifier: IMMNotificationClient = DeviceNotifier { shared: shared.clone() }.into();
        // SAFETY: both objects are live; the registration is undone in Drop on this same thread.
        unsafe { enumerator.RegisterEndpointNotificationCallback(&notifier) }
            .map_err(|e| format!("RegisterEndpointNotificationCallback: {}", e.message()))?;
        Ok(Audio { enumerator, notifier, shared, managers: HashMap::new(), policy: None })
    }

    fn read_endpoint(d: &IMMDevice) -> windows::core::Result<EndpointInfo> {
        let id = device_id(d)?;
        // SAFETY: `d` is a live device.
        let state = unsafe { d.GetState() }?;
        // SAFETY: every MMDevice endpoint implements IMMEndpoint.
        let flow = unsafe { d.cast::<IMMEndpoint>()?.GetDataFlow() }?;
        // SAFETY: read-only open of the endpoint's property store.
        let props = unsafe { d.OpenPropertyStore(STGM_READ) }?;
        Ok(EndpointInfo {
            friendly_name: read_text(&props, &PKEY_FRIENDLY_NAME).unwrap_or_else(|| id.clone()),
            description: read_text(&props, &PKEY_DEVICE_DESC),
            interface_name: read_text(&props, &PKEY_INTERFACE_NAME),
            device_path: read_text(&props, &PKEY_DEVICE_PATH),
            flow: if flow == eRender { Flow::Render } else { Flow::Capture },
            active: state == DEVICE_STATE_ACTIVE,
            id,
        })
    }

    fn devices(&self, flow: EDataFlow, mask: DEVICE_STATE) -> Vec<IMMDevice> {
        // SAFETY: the enumerator is live; enumeration is read-only.
        let Ok(coll) = (unsafe { self.enumerator.EnumAudioEndpoints(flow, mask) }) else { return Vec::new() };
        // SAFETY: `coll` is a live collection.
        let n = unsafe { coll.GetCount() }.unwrap_or(0);
        // SAFETY: indices below GetCount; a device that vanished in between just fails and is skipped.
        (0..n).filter_map(|i| unsafe { coll.Item(i) }.ok()).collect()
    }

    /// Every render and capture endpoint that is active, unplugged or disabled (not "not present"). A device that vanishes
    /// while it is read is skipped.
    pub fn endpoints(&self) -> Vec<EndpointInfo> {
        let mask = DEVICE_STATE(1 | 2 | 8); // ACTIVE | DISABLED | UNPLUGGED
        self.devices(eAll, mask).iter().filter_map(|d| Self::read_endpoint(d).ok()).collect()
    }

    pub fn default_endpoint(&self, flow: Flow) -> Option<String> {
        let f = if flow == Flow::Render { eRender } else { eCapture };
        let role: ERole = eConsole;
        // SAFETY: read-only query; E_NOTFOUND (no device of this flow) becomes None.
        let d = unsafe { self.enumerator.GetDefaultAudioEndpoint(f, role) }.ok()?;
        device_id(&d).ok()
    }

    pub fn format(&self, endpoint_id: &str) -> Option<EndpointFormat> {
        let w = to_wide(endpoint_id);
        // SAFETY: `w` is NUL-terminated and outlives the call.
        let d = unsafe { self.enumerator.GetDevice(PCWSTR(w.as_ptr())) }.ok()?;
        // SAFETY: read-only open of the endpoint's property store.
        let props = unsafe { d.OpenPropertyStore(STGM_READ) }.ok()?;
        match read_prop(&props, &PKEY_DEVICE_FORMAT)? {
            Prop::Blob(b) => logic::parse_wave_format(&b),
            Prop::Text(_) => None,
        }
    }

    /// The session manager of a render endpoint, created (and its notification registered) on first use.
    fn manager(&mut self, id: &str, d: &IMMDevice) -> Option<&mut Manager> {
        let k = id.to_lowercase();
        if !self.managers.contains_key(&k) {
            // SAFETY: activation of the documented session manager interface on a live device.
            let manager: IAudioSessionManager2 = unsafe { d.Activate(CLSCTX_ALL, None) }.ok()?;
            let notifier: IAudioSessionNotification = SessionNotifier { shared: self.shared.clone() }.into();
            self.managers.insert(k.clone(), Manager { manager, notifier, registered: false });
        }
        self.managers.get_mut(&k)
    }

    /// Sessions on every active render endpoint, grouped per process (see [`logic::aggregate_sessions`]).
    pub fn sessions(&mut self) -> Vec<RawSession> {
        let mut rows = Vec::new();
        let mut live = Vec::new();
        for d in self.devices(eRender, DEVICE_STATE_ACTIVE) {
            let Ok(id) = device_id(&d) else { continue };
            live.push(id.to_lowercase());
            let Some(m) = self.manager(&id, &d) else { continue };
            // SAFETY: `m.manager` is live; enumerating sessions is read-only.
            let Ok(list) = (unsafe { m.manager.GetSessionEnumerator() }) else { continue };
            if !m.registered {
                // Registered after the first GetSessionEnumerator, which is when Windows starts sending notifications.
                // SAFETY: both objects are live; unregistered in Manager::drop on this thread.
                m.registered = unsafe { m.manager.RegisterSessionNotification(&m.notifier) }.is_ok();
            }
            // SAFETY: `list` is a live session enumerator.
            let n = unsafe { list.GetCount() }.unwrap_or(0);
            for i in 0..n {
                // SAFETY: index below GetCount.
                let Ok(ctl) = (unsafe { list.GetSession(i) }) else { continue };
                if let Some(r) = Self::session_row(&ctl, &id) {
                    rows.push(r);
                }
            }
        }
        // Drop the managers of endpoints that are gone or inactive.
        self.managers.retain(|k, _| live.contains(k));
        let names = process_names();
        logic::aggregate_sessions(&rows, std::process::id(), |pid| names.get(&pid).cloned())
    }

    fn session_row(ctl: &IAudioSessionControl, device_id: &str) -> Option<SessionRow> {
        let c2: IAudioSessionControl2 = ctl.cast().ok()?;
        // SAFETY: `c2` is live. IsSystemSoundsSession answers S_OK for the system sounds session, S_FALSE otherwise.
        if unsafe { c2.IsSystemSoundsSession() } == S_OK {
            return None;
        }
        // SAFETY: `c2` is live; a multi-process session answers a success code and is kept like .NET does.
        let pid = unsafe { c2.GetProcessId() }.ok()?;
        // SAFETY: `ctl` is live.
        let state = unsafe { ctl.GetState() }.ok()?;
        // SAFETY: `ctl` is live; GetDisplayName returns a CoTaskMem string that take_pwstr frees.
        let display = unsafe { ctl.GetDisplayName() }.map(take_pwstr).unwrap_or_default();
        Some(SessionRow {
            pid,
            device_id: device_id.to_string(),
            active: state == AudioSessionStateActive,
            expired: state == AudioSessionStateExpired,
            display_name: display,
        })
    }

    /// The audio policy factory, activated on first use (and the failure remembered).
    pub fn policy(&mut self) -> Result<&PolicyFactory, String> {
        if self.policy.is_none() {
            self.policy = Some(PolicyFactory::activate());
        }
        match self.policy.as_ref() {
            Some(Ok(p)) => Ok(p),
            Some(Err(e)) => Err(e.clone()),
            None => Err("unreachable".into()),
        }
    }
}

/// Every running process's short name ("chrome"), from one toolhelp snapshot.
fn process_names() -> HashMap<u32, String> {
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
    };
    let mut out = HashMap::new();
    // SAFETY: plain snapshot creation; the handle is closed below.
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return out;
    }
    // SAFETY: PROCESSENTRY32W is plain data; zeroed is a valid value once dwSize is set.
    let mut e: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    e.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
    // SAFETY: `snap` is a valid snapshot handle and `e` a properly sized entry.
    let mut ok = unsafe { Process32FirstW(snap, &mut e) } != 0;
    while ok {
        let len = e.szExeFile.iter().position(|&c| c == 0).unwrap_or(e.szExeFile.len());
        let exe = String::from_utf16_lossy(&e.szExeFile[..len]);
        out.insert(e.th32ProcessID, logic::process_short_name(&exe));
        // SAFETY: as above.
        ok = unsafe { Process32NextW(snap, &mut e) } != 0;
    }
    // SAFETY: `snap` is a handle we own and do not use again.
    unsafe { CloseHandle(snap) };
    out
}

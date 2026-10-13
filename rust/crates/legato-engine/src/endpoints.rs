//! Read-only endpoint enumeration through the MMDevice API, and the device-change notification the engine listens to.
//!
//! [`WasapiEndpoints`] is a minimal [`EndpointSource`] so the engine can run before the platform layer's own enumeration
//! (stage 2b-A) lands; the server uses the platform's implementation when there is one. It never changes anything.

use legato_core::devices::{EndpointInfo, Flow};
use legato_platform::EndpointSource;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use windows::core::{implement, GUID, PCWSTR};
use windows::Win32::Devices::FunctionDiscovery::{PKEY_Device_DeviceDesc, PKEY_Device_FriendlyName};
use windows::Win32::Foundation::PROPERTYKEY;
use windows::Win32::Media::Audio::{
    eAll, eCapture, eConsole, eRender, EDataFlow, ERole, IMMDevice, IMMDeviceEnumerator, IMMEndpoint, IMMNotificationClient,
    IMMNotificationClient_Impl, MMDeviceEnumerator, DEVICE_STATE, DEVICE_STATE_ACTIVE, DEVICE_STATE_DISABLED, DEVICE_STATE_UNPLUGGED,
};
use windows::Win32::System::Com::StructuredStorage::PropVariantToStringAlloc;
use windows::Win32::System::Com::{CoCreateInstance, CoInitializeEx, CoTaskMemFree, CLSCTX_ALL, COINIT_MULTITHREADED, STGM_READ};

/// Interface name, e.g. "Virtual Audio Cable".
const INTERFACE_NAME: PROPERTYKEY = PROPERTYKEY { fmtid: GUID::from_u128(0xb3f8fa53_0004_438e_9003_51a46e139bfc), pid: 6 };
/// KS filter device path (contains the driver GUID and the wave filter name).
const DEVICE_PATH: PROPERTYKEY = PROPERTYKEY { fmtid: GUID::from_u128(0x233164c8_1b2c_4c7d_bc68_b671687a2567), pid: 1 };

/// Makes sure COM is usable on the calling thread (MTA). Harmless when it already is.
pub(crate) fn ensure_com() {
    // SAFETY: CoInitializeEx may be called any number of times per thread; an S_FALSE or RPC_E_CHANGED_MODE result leaves
    // COM usable. The matching uninitialise is skipped on purpose: these are long-lived server threads.
    unsafe {
        let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
    }
}

fn enumerator() -> Option<IMMDeviceEnumerator> {
    ensure_com();
    // SAFETY: COM is initialised on this thread.
    unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).ok() }
}

fn prop_string(device: &IMMDevice, key: &PROPERTYKEY) -> Option<String> {
    // SAFETY: the property store and the PROPVARIANT are valid for these calls; the string PropVariantToStringAlloc returns
    // is freed with CoTaskMemFree after it is copied.
    unsafe {
        let store = device.OpenPropertyStore(STGM_READ).ok()?;
        let v = store.GetValue(key).ok()?;
        let p = PropVariantToStringAlloc(&v).ok()?;
        let s = p.to_string().ok();
        CoTaskMemFree(Some(p.0 as *const _));
        s.filter(|s| !s.is_empty())
    }
}

/// PKEY_Device_FriendlyName of a device.
pub(crate) fn friendly_name(device: &IMMDevice) -> Option<String> {
    prop_string(device, &PKEY_Device_FriendlyName)
}

fn info(device: &IMMDevice) -> Option<EndpointInfo> {
    // SAFETY: plain getters on a valid device; the id string is freed after copying.
    unsafe {
        let id_p = device.GetId().ok()?;
        let id = id_p.to_string().ok();
        CoTaskMemFree(Some(id_p.0 as *const _));
        let id = id?;
        let state = device.GetState().ok()?;
        let ep: IMMEndpoint = windows::core::Interface::cast(device).ok()?;
        let flow = if ep.GetDataFlow().ok()? == eRender { Flow::Render } else { Flow::Capture };
        Some(EndpointInfo {
            friendly_name: friendly_name(device).unwrap_or_else(|| id.clone()),
            description: prop_string(device, &PKEY_Device_DeviceDesc),
            interface_name: prop_string(device, &INTERFACE_NAME),
            device_path: prop_string(device, &DEVICE_PATH),
            id,
            flow,
            active: state == DEVICE_STATE_ACTIVE,
        })
    }
}

/// Every audio endpoint (both flows; active, disabled and unplugged) and the console defaults, read through MMDevice.
pub struct WasapiEndpoints;

impl EndpointSource for WasapiEndpoints {
    fn endpoints(&self) -> Vec<EndpointInfo> {
        let Some(en) = enumerator() else { return Vec::new() };
        let mask = DEVICE_STATE(DEVICE_STATE_ACTIVE.0 | DEVICE_STATE_DISABLED.0 | DEVICE_STATE_UNPLUGGED.0);
        // SAFETY: enumeration on a valid enumerator; each item is a valid device (one that vanished is skipped).
        unsafe {
            let Ok(col) = en.EnumAudioEndpoints(eAll, mask) else { return Vec::new() };
            let n = col.GetCount().unwrap_or(0);
            (0..n).filter_map(|i| col.Item(i).ok()).filter_map(|d| info(&d)).collect()
        }
    }

    fn default_endpoint(&self, flow: Flow) -> Option<String> {
        let en = enumerator()?;
        let df = if flow == Flow::Render { eRender } else { eCapture };
        // SAFETY: valid enumerator; the id string is freed after copying.
        unsafe {
            let d = en.GetDefaultAudioEndpoint(df, eConsole).ok()?;
            let p = d.GetId().ok()?;
            let s = p.to_string().ok();
            CoTaskMemFree(Some(p.0 as *const _));
            s
        }
    }
}

/// IMMNotificationClient: callbacks must return fast, so they only set a flag and wake the supervisor.
#[implement(IMMNotificationClient)]
struct Notifier {
    changed: Arc<AtomicBool>,
    wake: Arc<dyn Fn() + Send + Sync>,
}

impl Notifier {
    fn hit(&self) {
        self.changed.store(true, Ordering::SeqCst);
        (self.wake)();
    }
}

impl IMMNotificationClient_Impl for Notifier_Impl {
    fn OnDeviceStateChanged(&self, _id: &PCWSTR, _state: DEVICE_STATE) -> windows::core::Result<()> {
        self.hit();
        Ok(())
    }
    fn OnDeviceAdded(&self, _id: &PCWSTR) -> windows::core::Result<()> {
        self.hit();
        Ok(())
    }
    fn OnDeviceRemoved(&self, _id: &PCWSTR) -> windows::core::Result<()> {
        self.hit();
        Ok(())
    }
    fn OnDefaultDeviceChanged(&self, _flow: EDataFlow, _role: ERole, _id: &PCWSTR) -> windows::core::Result<()> {
        self.hit();
        Ok(())
    }
    fn OnPropertyValueChanged(&self, _id: &PCWSTR, _key: &PROPERTYKEY) -> windows::core::Result<()> {
        Ok(())
    }
}

/// A registered notification client; unregisters on drop.
pub struct DeviceWatch {
    en: IMMDeviceEnumerator,
    client: IMMNotificationClient,
}

// SAFETY: the enumerator and the client are free-threaded COM objects (MTA), used here only to unregister.
unsafe impl Send for DeviceWatch {}
// SAFETY: as above; no method takes &self besides Drop.
unsafe impl Sync for DeviceWatch {}

impl DeviceWatch {
    /// Registers for endpoint notifications: `changed` is set (and `wake` called) on any add, remove, state or default change.
    pub fn register(changed: Arc<AtomicBool>, wake: Arc<dyn Fn() + Send + Sync>) -> Option<DeviceWatch> {
        let en = enumerator()?;
        let client: IMMNotificationClient = Notifier { changed, wake }.into();
        // SAFETY: registering a valid client on a valid enumerator.
        unsafe { en.RegisterEndpointNotificationCallback(&client).ok()? };
        Some(DeviceWatch { en, client })
    }
}

impl Drop for DeviceWatch {
    fn drop(&mut self) {
        // SAFETY: unregisters the client registered in `register`.
        unsafe {
            let _ = self.en.UnregisterEndpointNotificationCallback(&self.client);
        }
    }
}

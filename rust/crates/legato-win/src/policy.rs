//! Per-app default endpoints through the undocumented WinRT activation factory "Windows.Media.Internal.AudioPolicyConfig"
//! (the approach EarTrumpet uses), called through raw vtable slots like the .NET WindowsAudioPolicyConfig. Two interface
//! GUIDs exist: Windows 10 21H2+ / Windows 11, and older builds; both are tried.
//!
//! WARNING: Set and ClearAll persist in Windows per application. Only call them on an explicit user action.

use std::ffi::c_void;
use windows::core::{GUID, HRESULT};

const CLASS_NAME: &str = "Windows.Media.Internal.AudioPolicyConfig";
const IID_21H2: GUID = GUID::from_u128(0xab3d4648_e242_459f_b02f_541c70306324);
const IID_DOWNLEVEL: GUID = GUID::from_u128(0x2a59116d_6c4f_45e0_a74f_707e3fef9258);

// vtable: IUnknown (3) + IInspectable (3) + 19 methods we do not use, then:
const SLOT_SET: usize = 25;
const SLOT_GET: usize = 26;
const SLOT_CLEAR_ALL: usize = 27;
const SLOT_RELEASE: usize = 2;

/// eRender.
pub const FLOW_RENDER: i32 = 0;
/// eConsole.
pub const ROLE_CONSOLE: i32 = 0;
/// eMultimedia.
pub const ROLE_MULTIMEDIA: i32 = 1;

type HString = *mut c_void;

windows_link::link!("combase.dll" "system" fn RoGetActivationFactory(activatableclassid: HString, iid: *const GUID, factory: *mut *mut c_void) -> HRESULT);
windows_link::link!("combase.dll" "system" fn WindowsCreateString(sourcestring: *const u16, length: u32, string: *mut HString) -> HRESULT);
windows_link::link!("combase.dll" "system" fn WindowsDeleteString(string: HString) -> HRESULT);
windows_link::link!("combase.dll" "system" fn WindowsGetStringRawBuffer(string: HString, length: *mut u32) -> *const u16);

type SetFn = unsafe extern "system" fn(*mut c_void, u32, i32, i32, HString) -> HRESULT;
type GetFn = unsafe extern "system" fn(*mut c_void, u32, i32, i32, *mut HString) -> HRESULT;
type ClearFn = unsafe extern "system" fn(*mut c_void) -> HRESULT;
type ReleaseFn = unsafe extern "system" fn(*mut c_void) -> u32;

/// An owned HSTRING (null = the empty string).
struct HStr(HString);

impl HStr {
    fn new(s: &str) -> Result<HStr, String> {
        let w: Vec<u16> = s.encode_utf16().collect();
        let mut h: HString = std::ptr::null_mut();
        // SAFETY: `w` holds `w.len()` UTF-16 units and outlives the call; `h` receives a new HSTRING we own.
        let hr = unsafe { WindowsCreateString(w.as_ptr(), w.len() as u32, &mut h) };
        if hr.is_err() {
            return Err(hr.message());
        }
        Ok(HStr(h))
    }
}

impl Drop for HStr {
    fn drop(&mut self) {
        if !self.0.is_null() {
            // SAFETY: we own this HSTRING and free it once.
            let _ = unsafe { WindowsDeleteString(self.0) };
        }
    }
}

/// The activated factory. Lives on the COM worker thread only (it is created and used there).
pub struct PolicyFactory {
    ptr: *mut c_void,
    pub variant: &'static str,
}

impl Drop for PolicyFactory {
    fn drop(&mut self) {
        // SAFETY: `ptr` is a live COM object we hold one reference to; slot 2 is IUnknown::Release.
        unsafe {
            let release: ReleaseFn = std::mem::transmute(slot(self.ptr, SLOT_RELEASE));
            release(self.ptr);
        }
    }
}

/// Function pointer in slot `index` of a COM object's vtable.
///
/// # Safety
/// `obj` must be a live COM interface pointer whose vtable has more than `index` entries.
unsafe fn slot(obj: *mut c_void, index: usize) -> *const c_void {
    // SAFETY: per the contract, `obj` points at a vtable pointer and the vtable has the slot.
    unsafe {
        let vtbl = *(obj as *const *const *const c_void);
        *vtbl.add(index)
    }
}

fn check(hr: HRESULT) -> Result<(), String> {
    if hr.is_err() {
        Err(format!("{} (0x{:08X})", hr.message(), hr.0 as u32))
    } else {
        Ok(())
    }
}

impl PolicyFactory {
    /// Must run on a thread in the MTA (the COM worker).
    pub fn activate() -> Result<PolicyFactory, String> {
        let class = HStr::new(CLASS_NAME)?;
        for (iid, variant) in [(IID_21H2, "21H2+"), (IID_DOWNLEVEL, "downlevel")] {
            let mut f: *mut c_void = std::ptr::null_mut();
            // SAFETY: `class` is a valid HSTRING, `iid` lives on the stack for the call and `f` receives an owned reference.
            let hr = unsafe { RoGetActivationFactory(class.0, &iid, &mut f) };
            if hr.is_ok() && !f.is_null() {
                return Ok(PolicyFactory { ptr: f, variant });
            }
        }
        Err("IAudioPolicyConfigFactory is not available on this Windows build.".into())
    }

    /// `device_interface_id` is the full `\\?\SWD#MMDEVAPI#...` form, or None to follow the system default again.
    pub fn set(&self, pid: u32, flow: i32, role: i32, device_interface_id: Option<&str>) -> Result<(), String> {
        let hs = match device_interface_id.filter(|s| !s.is_empty()) {
            Some(s) => HStr::new(s)?,
            None => HStr(std::ptr::null_mut()),
        };
        // SAFETY: `ptr` is the live factory and slot 25 is SetPersistedDefaultAudioEndpoint with this signature on both
        // interface variants; `hs` is a valid (or null = empty) HSTRING for the call.
        let hr = unsafe {
            let f: SetFn = std::mem::transmute(slot(self.ptr, SLOT_SET));
            f(self.ptr, pid, flow, role, hs.0)
        };
        check(hr)
    }

    /// The full device interface id the process is pinned to, or None when it follows the default (or on error).
    pub fn get(&self, pid: u32, flow: i32, role: i32) -> Option<String> {
        let mut out = HStr(std::ptr::null_mut());
        // SAFETY: slot 26 is GetPersistedDefaultAudioEndpoint; `out.0` receives an HSTRING we own (freed by HStr::drop).
        let hr = unsafe {
            let f: GetFn = std::mem::transmute(slot(self.ptr, SLOT_GET));
            f(self.ptr, pid, flow, role, &mut out.0)
        };
        if hr.is_err() || out.0.is_null() {
            return None;
        }
        let mut len = 0u32;
        // SAFETY: `out.0` is a valid HSTRING; the buffer stays valid until it is freed, after the copy.
        let p = unsafe { WindowsGetStringRawBuffer(out.0, &mut len) };
        if p.is_null() || len == 0 {
            return None;
        }
        // SAFETY: WindowsGetStringRawBuffer returned `len` UTF-16 units at `p`.
        Some(String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(p, len as usize) }))
    }

    /// Clears every app's per-app device preference, including ones set outside the mixer.
    pub fn clear_all(&self) -> Result<(), String> {
        // SAFETY: slot 27 is ClearAllPersistedApplicationDefaultEndpoints, taking only `this`.
        let hr = unsafe {
            let f: ClearFn = std::mem::transmute(slot(self.ptr, SLOT_CLEAR_ALL));
            f(self.ptr)
        };
        check(hr)
    }
}

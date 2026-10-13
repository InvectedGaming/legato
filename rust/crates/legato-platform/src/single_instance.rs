//! One Legato per port (BEHAVIOUR.md 14): the per-user named mutex `Local\audiomixer-<port>`.

/// Takes the per-port mutex for the life of the process. False when another process holds it.
#[cfg(windows)]
#[allow(unsafe_code)]
pub fn try_acquire(port: u16) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS};
    use windows_sys::Win32::System::Threading::CreateMutexW;
    let name: Vec<u16> = format!("Local\\audiomixer-{port}").encode_utf16().chain(std::iter::once(0)).collect();
    // SAFETY: `name` is a NUL-terminated UTF-16 string that outlives the call; null security attributes are allowed.
    let handle = unsafe { CreateMutexW(std::ptr::null(), 1, name.as_ptr()) };
    if handle.is_null() {
        return false;
    }
    // SAFETY: called right after CreateMutexW on the same thread, as its documentation requires.
    let existed = unsafe { GetLastError() } == ERROR_ALREADY_EXISTS;
    if existed {
        // SAFETY: `handle` is a valid handle we own and do not use again.
        unsafe { CloseHandle(handle) };
        return false;
    }
    // Kept open (and owned) until the process exits; Windows releases it then.
    true
}

#[cfg(not(windows))]
pub fn try_acquire(_port: u16) -> bool {
    true
}

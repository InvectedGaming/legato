//! Named-pipe client for `\\.\pipe\audiomixer.helper.v1` (RenameHelperClient.cs). It connects at identification level
//! only, so the SYSTEM service can see who the caller is but can never act as the caller. Before sending anything it checks
//! that the process at the other end is the installed helper service (protocol::evaluate), so a process that took the pipe
//! name can neither read requests nor forge replies.

use crate::protocol::{self, PipeServerFacts, Request, Response, ServiceFacts};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_ACCESS_DENIED, ERROR_FILE_NOT_FOUND, ERROR_INSUFFICIENT_BUFFER, ERROR_IO_PENDING,
    ERROR_PIPE_BUSY, ERROR_SERVICE_DOES_NOT_EXIST, GENERIC_READ, GENERIC_WRITE, HANDLE, INVALID_HANDLE_VALUE, WAIT_TIMEOUT,
};
use windows_sys::Win32::Security::Authorization::{ConvertSidToStringSidW, GetSecurityInfo, SE_KERNEL_OBJECT};
use windows_sys::Win32::Security::{
    GetTokenInformation, TokenUser, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID, TOKEN_QUERY, TOKEN_USER,
};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, ReadFile, WriteFile, FILE_FLAG_OVERLAPPED, OPEN_EXISTING, SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT,
};
use windows_sys::Win32::System::Pipes::{GetNamedPipeServerProcessId, WaitNamedPipeW};
use windows_sys::Win32::System::Services::{
    CloseServiceHandle, OpenSCManagerW, OpenServiceW, QueryServiceConfigW, QueryServiceStatusEx, QUERY_SERVICE_CONFIGW, SC_MANAGER_CONNECT,
    SC_STATUS_PROCESS_INFO, SERVICE_QUERY_CONFIG, SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_STATUS_PROCESS,
};
use windows_sys::Win32::System::Threading::{
    CreateEventW, OpenProcess, OpenProcessToken, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION,
};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, GetOverlappedResultEx, OVERLAPPED};

pub const CONNECT_TIMEOUT: Duration = Duration::from_millis(500);
pub const CALL_TIMEOUT: Duration = Duration::from_secs(10);
/// While the pipe does not exist at all the helper is not running; give up sooner than the full connect timeout so a ping
/// never stalls the server (a busy pipe still gets the whole timeout).
const NOT_FOUND_GRACE: Duration = Duration::from_millis(100);

/// Why a call failed: the helper is unavailable (HelperUnavailableException) with this message.
pub type Unavailable = String;

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn win32_message(code: u32) -> String {
    let s = std::io::Error::from_raw_os_error(code as i32).to_string();
    match s.rfind(" (os error ") {
        Some(i) => s[..i].to_string(),
        None => s,
    }
}

fn last_error() -> u32 {
    // SAFETY: reads the calling thread's last-error value.
    unsafe { GetLastError() }
}

/// An owned kernel handle.
struct Handle(HANDLE);

impl Drop for Handle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            // SAFETY: we own the handle and close it once.
            unsafe { CloseHandle(self.0) };
        }
    }
}

/// An owned SCM handle.
struct ScHandle(windows_sys::Win32::System::Services::SC_HANDLE);

impl Drop for ScHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            // SAFETY: we own the SCM handle and close it once.
            unsafe { CloseServiceHandle(self.0) };
        }
    }
}

/// `C:\Program Files\audiomixer\helper\AudioMixer.Helper.exe`, from the known-folder API (not from environment variables).
pub fn expected_exe() -> Option<String> {
    use windows_sys::Win32::System::Com::CoTaskMemFree;
    use windows_sys::Win32::UI::Shell::{FOLDERID_ProgramFiles, SHGetKnownFolderPath, KF_FLAG_DEFAULT};
    let mut p: *mut u16 = std::ptr::null_mut();
    // SAFETY: `p` receives a CoTaskMem string we free below.
    let hr = unsafe { SHGetKnownFolderPath(&FOLDERID_ProgramFiles, KF_FLAG_DEFAULT as _, std::ptr::null_mut(), &mut p) };
    if hr < 0 || p.is_null() {
        if !p.is_null() {
            // SAFETY: free on failure too, as documented.
            unsafe { CoTaskMemFree(p as *const _) };
        }
        return None;
    }
    // SAFETY: `p` is a NUL-terminated wide string.
    let dir = unsafe { from_wide_ptr(p) };
    // SAFETY: allocated by SHGetKnownFolderPath; not used after this.
    unsafe { CoTaskMemFree(p as *const _) };
    Some(format!("{dir}\\audiomixer\\helper\\AudioMixer.Helper.exe"))
}

/// # Safety
/// `p` must be null or point at a NUL-terminated UTF-16 string.
unsafe fn from_wide_ptr(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut n = 0;
    // SAFETY: the string is NUL-terminated, so every index up to the terminator is in bounds.
    unsafe {
        while *p.add(n) != 0 {
            n += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(p, n))
    }
}

/// # Safety
/// `sid` must be a valid SID pointer.
unsafe fn sid_string(sid: PSID) -> Option<String> {
    let mut s: *mut u16 = std::ptr::null_mut();
    // SAFETY: `sid` is valid per the contract; `s` receives a LocalAlloc string freed below.
    if unsafe { ConvertSidToStringSidW(sid, &mut s) } == 0 || s.is_null() {
        return None;
    }
    // SAFETY: `s` is a NUL-terminated string; freed once after the copy.
    let out = unsafe { from_wide_ptr(s) };
    // SAFETY: as above.
    unsafe { LocalFree(s as _) };
    Some(out)
}

/// Facts about the server end of a connected pipe.
fn read_pipe_facts(pipe: HANDLE) -> PipeServerFacts {
    let mut f = PipeServerFacts::default();
    let mut pid = 0u32;
    // SAFETY: `pipe` is a connected client pipe handle.
    if unsafe { GetNamedPipeServerProcessId(pipe, &mut pid) } == 0 {
        pid = 0;
    }
    f.server_process_id = pid;
    let mut owner: PSID = std::ptr::null_mut();
    let mut sd: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
    // SAFETY: `pipe` is a valid kernel object handle; `owner` points into `sd`, which we free after converting it.
    let rc = unsafe {
        GetSecurityInfo(
            pipe,
            SE_KERNEL_OBJECT,
            OWNER_SECURITY_INFORMATION,
            &mut owner,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            &mut sd,
        )
    };
    if rc == 0 {
        if !owner.is_null() {
            // SAFETY: `owner` is a valid SID inside `sd`.
            f.pipe_owner_sid = unsafe { sid_string(owner) };
        }
        // SAFETY: `sd` was allocated by GetSecurityInfo with LocalAlloc.
        unsafe { LocalFree(sd as _) };
    }
    if pid != 0 {
        // SAFETY: plain open; a standard user usually cannot open a SYSTEM process, which leaves the facts None.
        let process = Handle(unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) });
        if !process.0.is_null() {
            let mut buf = vec![0u16; 1024];
            let mut size = buf.len() as u32;
            // SAFETY: `buf` has `size` units; on success `size` is the length written.
            if unsafe { QueryFullProcessImageNameW(process.0, 0, buf.as_mut_ptr(), &mut size) } != 0 {
                f.process_image_path = Some(String::from_utf16_lossy(&buf[..size as usize]));
            }
            let mut token: HANDLE = std::ptr::null_mut();
            // SAFETY: `process` is a valid process handle; `token` is closed by Handle.
            if unsafe { OpenProcessToken(process.0, TOKEN_QUERY, &mut token) } != 0 {
                let token = Handle(token);
                f.process_user_sid = token_user_sid(token.0);
            }
        }
    }
    f
}

fn token_user_sid(token: HANDLE) -> Option<String> {
    let mut needed = 0u32;
    // SAFETY: size query with a null buffer.
    unsafe { GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed) };
    if needed == 0 {
        return None;
    }
    let mut buf = vec![0u64; (needed as usize).div_ceil(8)];
    // SAFETY: `buf` is 8-byte aligned and at least `needed` bytes.
    if unsafe { GetTokenInformation(token, TokenUser, buf.as_mut_ptr() as *mut _, needed, &mut needed) } == 0 {
        return None;
    }
    // SAFETY: on success the buffer starts with a TOKEN_USER whose SID points inside the buffer.
    unsafe {
        let tu = &*(buf.as_ptr() as *const TOKEN_USER);
        sid_string(tu.User.Sid)
    }
}

/// Service status and configuration from the SCM; Ok(None) when the service does not exist; Err(Win32 message) when the
/// SCM cannot be asked.
pub fn read_service(name: &str) -> Result<Option<ServiceFacts>, String> {
    // SAFETY: connect-only access to the local SCM; closed by ScHandle.
    let scm = ScHandle(unsafe { OpenSCManagerW(std::ptr::null(), std::ptr::null(), SC_MANAGER_CONNECT) });
    if scm.0.is_null() {
        return Err(win32_message(last_error()));
    }
    let w = wide(name);
    // SAFETY: `w` is NUL-terminated; query-only access.
    let svc = ScHandle(unsafe { OpenServiceW(scm.0, w.as_ptr(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS) });
    if svc.0.is_null() {
        let e = last_error();
        return if e == ERROR_SERVICE_DOES_NOT_EXIST { Ok(None) } else { Err(win32_message(e)) };
    }
    // SAFETY: SERVICE_STATUS_PROCESS is plain data.
    let mut st: SERVICE_STATUS_PROCESS = unsafe { std::mem::zeroed() };
    let mut needed = 0u32;
    // SAFETY: `st` is the documented buffer for SC_STATUS_PROCESS_INFO, with its exact size.
    if unsafe {
        QueryServiceStatusEx(
            svc.0,
            SC_STATUS_PROCESS_INFO,
            &mut st as *mut _ as *mut u8,
            std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut needed,
        )
    } == 0
    {
        return Err(win32_message(last_error()));
    }
    // SAFETY: size query with a null buffer.
    unsafe { QueryServiceConfigW(svc.0, std::ptr::null_mut(), 0, &mut needed) };
    let e = last_error();
    if needed == 0 || e != ERROR_INSUFFICIENT_BUFFER {
        return Err(win32_message(e));
    }
    let mut buf = vec![0u64; (needed as usize).div_ceil(8)];
    // SAFETY: `buf` is 8-byte aligned and `needed` bytes long.
    if unsafe { QueryServiceConfigW(svc.0, buf.as_mut_ptr() as *mut QUERY_SERVICE_CONFIGW, needed, &mut needed) } == 0 {
        return Err(win32_message(last_error()));
    }
    // SAFETY: on success the buffer starts with a QUERY_SERVICE_CONFIGW whose strings point inside the buffer.
    let (binary, account) = unsafe {
        let c = &*(buf.as_ptr() as *const QUERY_SERVICE_CONFIGW);
        (from_wide_ptr(c.lpBinaryPathName), from_wide_ptr(c.lpServiceStartName))
    };
    Ok(Some(ServiceFacts {
        running: st.dwCurrentState == SERVICE_RUNNING,
        process_id: st.dwProcessId,
        account: (!account.is_empty()).then_some(account),
        binary_path: (!binary.is_empty()).then_some(binary),
    }))
}

/// Opens the pipe at identification level, waiting up to the connect timeout while it is busy.
fn connect(path: &[u16]) -> Result<Handle, Unavailable> {
    let start = Instant::now();
    loop {
        // SAFETY: `path` is NUL-terminated; SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION limits the server to
        // identifying us (it can never impersonate the caller to act).
        let h = unsafe {
            CreateFileW(
                path.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                std::ptr::null_mut(),
            )
        };
        if h != INVALID_HANDLE_VALUE {
            return Ok(Handle(h));
        }
        let e = last_error();
        let elapsed = start.elapsed();
        match e {
            ERROR_ACCESS_DENIED => return Err(protocol::REFUSED.into()),
            ERROR_PIPE_BUSY if elapsed < CONNECT_TIMEOUT => {
                let left = (CONNECT_TIMEOUT - elapsed).as_millis().max(1) as u32;
                // SAFETY: `path` is NUL-terminated.
                unsafe { WaitNamedPipeW(path.as_ptr(), left) };
            }
            ERROR_FILE_NOT_FOUND if elapsed < NOT_FOUND_GRACE => std::thread::sleep(Duration::from_millis(25)),
            _ => return Err(protocol::NOT_RUNNING.into()),
        }
    }
}

/// Overlapped read or write of the whole buffer before the deadline.
fn transfer(pipe: HANDLE, buf: &mut [u8], write: bool, deadline: Instant) -> Result<(), String> {
    // SAFETY: a manual-reset, unnamed event; closed by Handle.
    let event = Handle(unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) });
    if event.0.is_null() {
        return Err(win32_message(last_error()));
    }
    let mut done = 0usize;
    while done < buf.len() {
        // SAFETY: OVERLAPPED is plain data; zeroed is its documented initial state.
        let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
        ov.hEvent = event.0;
        let chunk = &mut buf[done..];
        let mut n = 0u32;
        // SAFETY: `chunk` and `ov` stay alive and unmoved until the operation completes or is cancelled and waited for below.
        let ok = unsafe {
            if write {
                WriteFile(pipe, chunk.as_ptr(), chunk.len() as u32, std::ptr::null_mut(), &mut ov)
            } else {
                ReadFile(pipe, chunk.as_mut_ptr(), chunk.len() as u32, std::ptr::null_mut(), &mut ov)
            }
        };
        let e = if ok == 0 { last_error() } else { ERROR_IO_PENDING };
        if e != ERROR_IO_PENDING {
            return Err(if write { win32_message(e) } else { "Connection closed mid-message.".into() });
        }
        let left = deadline.saturating_duration_since(Instant::now()).as_millis().min(u32::MAX as u128) as u32;
        // SAFETY: waits for the operation started above on the same handle and OVERLAPPED.
        if unsafe { GetOverlappedResultEx(pipe, &ov, &mut n, left, 0) } == 0 {
            let e = last_error();
            if e == WAIT_TIMEOUT || e == ERROR_IO_PENDING {
                // SAFETY: cancel our pending I/O, then wait for it to finish so `chunk` and `ov` may be released.
                unsafe {
                    CancelIoEx(pipe, &ov);
                    GetOverlappedResult(pipe, &ov, &mut n, 1);
                }
                return Err("The operation was canceled.".into());
            }
            return Err(if write { win32_message(e) } else { "Connection closed mid-message.".into() });
        }
        if n == 0 {
            return Err("Connection closed mid-message.".into());
        }
        done += n as usize;
    }
    Ok(())
}

/// One request and its response over a fresh connection, after the server check.
pub fn send(request: &Request) -> Result<Response, Unavailable> {
    let path = wide(&format!("\\\\.\\pipe\\{}", protocol::PIPE_NAME));
    let pipe = connect(&path)?;
    // Nothing is sent, and no reply is trusted, until the server is known to be the installed service.
    let service = read_service(protocol::SERVICE_NAME).map_err(|e| protocol::could_not_check(&e))?;
    let expected = expected_exe().ok_or_else(|| protocol::could_not_check("the Program Files folder is unknown"))?;
    if let Some(reason) = protocol::evaluate(&read_pipe_facts(pipe.0), service.as_ref(), &expected) {
        return Err(protocol::untrusted(&reason));
    }
    let deadline = Instant::now() + CALL_TIMEOUT;
    let call = || -> Result<Response, String> {
        let mut frame = request.encode();
        transfer(pipe.0, &mut frame, true, deadline)?;
        let mut header = [0u8; 4];
        transfer(pipe.0, &mut header, false, deadline)?;
        let n = protocol::frame_length(header)?;
        let mut body = vec![0u8; n];
        transfer(pipe.0, &mut body, false, deadline)?;
        protocol::parse_response(&body)
    };
    call().map_err(|e| protocol::bad_answer(&e))
}

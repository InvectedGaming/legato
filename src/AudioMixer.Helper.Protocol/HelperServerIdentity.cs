using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AudioMixer.Helper.Protocol;

/// <summary>Where the installer puts the helper and its configuration. Paths come from the known-folder API, not from environment variables.</summary>
public static class HelperInstall
{
    public const string ServiceName = "AudioMixerHelper";

    /// <summary>HKLM subkey with the service parameters (protected: SYSTEM and Administrators only).</summary>
    public const string ParametersKey = @"SYSTEM\CurrentControlSet\Services\AudioMixerHelper\Parameters";

    /// <summary>REG_SZ under <see cref="ParametersKey"/>: SID of the one user account the helper serves.</summary>
    public const string AllowedUserSidValue = "AllowedUserSid";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "audiomixer", "helper");

    public static string ExePath => Path.Combine(InstallDir, "AudioMixer.Helper.exe");
}

/// <summary>The process serving the helper pipe is not the installed helper service.</summary>
public sealed class HelperServerUntrustedException(string message) : Exception(message);

/// <summary>What a client can learn about the process at the other end of the pipe.</summary>
/// <param name="ServerProcessId">GetNamedPipeServerProcessId.</param>
/// <param name="PipeOwnerSid">Owner of the pipe object (only SYSTEM or an elevated administrator can make it SYSTEM/Administrators).</param>
/// <param name="ProcessUserSid">Token user of the server process, or null when the caller may not open it (a standard user cannot open a SYSTEM process).</param>
/// <param name="ProcessImagePath">Image path of the server process, or null when it cannot be read.</param>
public sealed record PipeServerFacts(uint ServerProcessId, string? PipeOwnerSid, string? ProcessUserSid, string? ProcessImagePath);

/// <summary>What the service control manager says about the helper service (readable by interactive users).</summary>
public sealed record ServiceFacts(bool Running, uint ProcessId, string? Account, string? BinaryPath);

/// <summary>Checks the pipe server before a client sends a request or trusts a reply.</summary>
public interface IHelperServerVerifier
{
    /// <summary>Throws <see cref="HelperServerUntrustedException"/> when the server is not the installed service.</summary>
    void Verify(NamedPipeClientStream pipe);
}

/// <summary>
/// The decision, kept free of Windows calls so it is unit-tested. The pipe server must be the process that the SCM reports for
/// the running <see cref="HelperInstall.ServiceName"/> service, configured as LocalSystem with the installed image path, and
/// the pipe object must be owned by SYSTEM or Administrators. When the caller can open the server process (an elevated
/// caller), its token user must be SYSTEM and its image the installed exe as well.
/// </summary>
public static class HelperServerCheck
{
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";

    /// <returns>Null when trusted, otherwise the reason.</returns>
    public static string? Evaluate(PipeServerFacts pipe, ServiceFacts? service, string expectedExe)
    {
        if (service is null) return $"the {HelperInstall.ServiceName} service is not installed";
        if (!service.Running || service.ProcessId == 0) return $"the {HelperInstall.ServiceName} service is not running";
        if (!IsLocalSystem(service.Account)) return $"the service runs as '{service.Account}', not LocalSystem";
        if (!SameImage(service.BinaryPath, expectedExe)) return $"the service image is '{service.BinaryPath}', not \"{expectedExe}\"";
        if (pipe.ServerProcessId == 0 || pipe.ServerProcessId != service.ProcessId)
            return $"the pipe is served by process {pipe.ServerProcessId}, but the service runs as process {service.ProcessId}";
        if (pipe.PipeOwnerSid is not (SystemSid or AdministratorsSid)) return $"the pipe is owned by {pipe.PipeOwnerSid ?? "an unknown account"}, not SYSTEM";
        if (pipe.ProcessUserSid is not null && pipe.ProcessUserSid != SystemSid) return $"the pipe server runs as {pipe.ProcessUserSid}, not SYSTEM";
        if (pipe.ProcessImagePath is not null && !SameImage(pipe.ProcessImagePath, expectedExe)) return $"the pipe server is '{pipe.ProcessImagePath}', not \"{expectedExe}\"";
        return null;
    }

    public static bool IsLocalSystem(string? account) =>
        account is not null && (account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || account.Equals(@".\LocalSystem", StringComparison.OrdinalIgnoreCase)
            || account.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when <paramref name="imageOrCommandLine"/> (a service binary path, quoted or not, or a process image path) names
    /// exactly <paramref name="expectedExe"/> with no arguments.
    /// </summary>
    public static bool SameImage(string? imageOrCommandLine, string expectedExe)
    {
        if (string.IsNullOrWhiteSpace(imageOrCommandLine)) return false;
        var s = imageOrCommandLine.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            if (end < 0 || s[(end + 1)..].Trim().Length != 0) return false;
            s = s[1..end];
        }
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
        try
        {
            return string.Equals(Path.GetFullPath(s), Path.GetFullPath(expectedExe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

/// <summary>The real verifier: reads the facts from Windows and applies <see cref="HelperServerCheck"/>.</summary>
public sealed class WindowsHelperServerVerifier : IHelperServerVerifier
{
    private readonly string _serviceName;
    private readonly string _expectedExe;

    public WindowsHelperServerVerifier(string? serviceName = null, string? expectedExe = null)
    {
        _serviceName = serviceName ?? HelperInstall.ServiceName;
        _expectedExe = expectedExe ?? HelperInstall.ExePath;
    }

    public void Verify(NamedPipeClientStream pipe)
    {
        var reason = HelperServerCheck.Evaluate(ReadPipeFacts(pipe.SafePipeHandle), ReadService(_serviceName), _expectedExe);
        if (reason is not null) throw new HelperServerUntrustedException("The process serving the helper pipe is not the installed helper service: " + reason + ".");
    }

    public static PipeServerFacts ReadPipeFacts(SafePipeHandle pipe)
    {
        if (!Native.GetNamedPipeServerProcessId(pipe, out var pid)) pid = 0;
        string? owner = null;
        if (Native.GetSecurityInfo(pipe, Native.SE_KERNEL_OBJECT, Native.OWNER_SECURITY_INFORMATION, out var ownerSid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var sd) == 0)
        {
            try { owner = new SecurityIdentifier(ownerSid).Value; }
            finally { Native.LocalFree(sd); }
        }
        string? user = null, image = null;
        if (pid != 0)
        {
            using var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (!process.IsInvalid)
            {
                var sb = new StringBuilder(1024);
                var size = (uint)sb.Capacity;
                if (Native.QueryFullProcessImageName(process, 0, sb, ref size)) image = sb.ToString(0, (int)size);
                if (Native.OpenProcessToken(process, Native.TOKEN_QUERY, out var token))
                {
                    using (token)
                    {
                        try
                        {
                            using var id = new WindowsIdentity(token.DangerousGetHandle());
                            user = id.User?.Value;
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
                    }
                }
            }
        }
        return new PipeServerFacts(pid, owner, user, image);
    }

    /// <summary>Service status and configuration from the SCM; null when the service does not exist.</summary>
    public static ServiceFacts? ReadService(string serviceName)
    {
        var scm = Native.OpenSCManager(null, null, Native.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var svc = Native.OpenService(scm, serviceName, Native.SERVICE_QUERY_CONFIG | Native.SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                if (err == Native.ERROR_SERVICE_DOES_NOT_EXIST) return null;
                throw new Win32Exception(err);
            }
            try
            {
                var status = new byte[36];
                if (!Native.QueryServiceStatusEx(svc, 0, status, (uint)status.Length, out _)) throw new Win32Exception();
                var state = BitConverter.ToUInt32(status, 4);
                var pid = BitConverter.ToUInt32(status, 28);
                Native.QueryServiceConfig(svc, IntPtr.Zero, 0, out var needed);
                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!Native.QueryServiceConfig(svc, buffer, needed, out _)) throw new Win32Exception();
                    var config = Marshal.PtrToStructure<Native.QUERY_SERVICE_CONFIG>(buffer);
                    return new ServiceFacts(state == Native.SERVICE_RUNNING, pid, config.lpServiceStartName, config.lpBinaryPathName);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                Native.CloseServiceHandle(svc);
            }
        }
        finally
        {
            Native.CloseServiceHandle(scm);
        }
    }

    private static class Native
    {
        public const int SE_KERNEL_OBJECT = 6;
        public const uint OWNER_SECURITY_INFORMATION = 1;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint SC_MANAGER_CONNECT = 0x0001;
        public const uint SERVICE_QUERY_CONFIG = 0x0001;
        public const uint SERVICE_QUERY_STATUS = 0x0004;
        public const uint SERVICE_RUNNING = 4;
        public const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct QUERY_SERVICE_CONFIG
        {
            public uint dwServiceType;
            public uint dwStartType;
            public uint dwErrorControl;
            public string? lpBinaryPathName;
            public string? lpLoadOrderGroup;
            public uint dwTagId;
            public IntPtr lpDependencies;
            public string? lpServiceStartName;
            public string? lpDisplayName;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern uint GetSecurityInfo(SafeHandle handle, int objectType, uint securityInfo, out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr mem);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        public static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder exeName, ref uint size);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenSCManagerW")]
        public static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenServiceW")]
        public static extern IntPtr OpenService(IntPtr scm, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, uint size, out uint needed);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryServiceConfigW")]
        public static extern bool QueryServiceConfig(IntPtr service, IntPtr config, uint size, out uint needed);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CloseServiceHandle(IntPtr handle);
    }
}

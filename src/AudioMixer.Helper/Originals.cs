using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace AudioMixer.Helper;

/// <summary>The name an endpoint had before the helper first renamed it.</summary>
/// <param name="Name">Original device description, e.g. "Line 1".</param>
/// <param name="IsRender">Flow, for the audit log.</param>
/// <param name="SavedUtc">When the original was recorded.</param>
public sealed record OriginalName(string Name, bool IsRender, DateTime SavedUtc);

/// <summary>Endpoint id to original name. Used by restore; written before the first rename of an endpoint.</summary>
public interface IOriginalsStore
{
    OriginalName? Get(string endpointId);
    void Set(string endpointId, OriginalName original);
    void Remove(string endpointId);
    IReadOnlyDictionary<string, OriginalName> All();
}

/// <summary>
/// JSON file store, by default %ProgramData%\audiomixer\helper\originals.json. The folder ACL is protected and grants
/// only SYSTEM and Administrators (full control), so a user cannot plant a different "original" to be restored later.
/// Writes are atomic (temp file + replace).
/// </summary>
public sealed class OriginalsFileStore : IOriginalsStore
{
    private const int MaxFileBytes = 64 * 1024;
    private const int MaxEntries = 256;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly bool _applyAcl;
    private Dictionary<string, OriginalName>? _cache;

    /// <param name="path">File path.</param>
    /// <param name="applyAcl">True in the service: lock the folder down to SYSTEM and Administrators. Tests pass false.</param>
    public OriginalsFileStore(string path, bool applyAcl)
    {
        _path = path;
        _applyAcl = applyAcl;
    }

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "audiomixer", "helper", "originals.json");

    /// <summary>Protected DACL: SYSTEM and Administrators full control, inherited by files. Nobody else has access.</summary>
    public static DirectorySecurity FolderSecurity()
    {
        var s = new DirectorySecurity();
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return s;
    }

    /// <summary>The folder must exist, must not be a reparse point, and must be owned by SYSTEM or Administrators.</summary>
    private static void RequireTrustedFolder(DirectoryInfo d)
    {
        d.Refresh();
        if (!d.Exists) throw new InvalidOperationException($"{d.FullName} does not exist. Run scripts\\install-helper.ps1.");
        if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException($"{d.FullName} is a reparse point; refusing to write.");
        var owner = d.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            throw new InvalidOperationException($"{d.FullName} is not owned by SYSTEM or Administrators; refusing to write.");
    }

    public OriginalName? Get(string endpointId)
    {
        lock (_lock) return Load().GetValueOrDefault(endpointId);
    }

    public IReadOnlyDictionary<string, OriginalName> All()
    {
        lock (_lock) return new Dictionary<string, OriginalName>(Load(), StringComparer.OrdinalIgnoreCase);
    }

    public void Set(string endpointId, OriginalName original)
    {
        lock (_lock)
        {
            var d = Load();
            if (!d.ContainsKey(endpointId) && d.Count >= MaxEntries) throw new InvalidOperationException("Too many stored originals.");
            d[endpointId] = original;
            Save(d);
        }
    }

    public void Remove(string endpointId)
    {
        lock (_lock)
        {
            var d = Load();
            if (d.Remove(endpointId)) Save(d);
        }
    }

    private Dictionary<string, OriginalName> Load()
    {
        if (_cache is not null) return _cache;
        var d = new Dictionary<string, OriginalName>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(_path))
        {
            if (_applyAcl) RequireTrustedFolder(new DirectoryInfo(Path.GetDirectoryName(_path)!));
            var info = new FileInfo(_path);
            if (info.Length > MaxFileBytes) throw new InvalidDataException($"{_path} is larger than {MaxFileBytes} bytes.");
            var loaded = JsonSerializer.Deserialize<Dictionary<string, OriginalName>>(File.ReadAllText(_path), Json);
            if (loaded is not null)
                foreach (var (k, v) in loaded)
                    if (Protocol.EndpointIdRules.IsWellFormed(k) && v?.Name is { Length: > 0 and <= 256 }) d[k] = v;
        }
        return _cache = d;
    }

    private void Save(Dictionary<string, OriginalName> d)
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (_applyAcl)
        {
            // %ProgramData% lets users create folders. Refuse to write through a folder a user created or redirected
            // (junction), so SYSTEM never writes where a user points it. install-helper.ps1 creates both folders.
            var di = new DirectoryInfo(dir);
            RequireTrustedFolder(di.Parent!);
            if (!di.Exists) di.Create(FolderSecurity());
            RequireTrustedFolder(di);
            di.SetAccessControl(FolderSecurity());
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(d, Json));
        File.Move(tmp, _path, overwrite: true);
        _cache = d;
    }
}

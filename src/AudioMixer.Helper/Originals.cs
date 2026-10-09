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
    private readonly Action<string>? _onInvalid;
    private Dictionary<string, OriginalName>? _cache;

    /// <param name="path">File path.</param>
    /// <param name="applyAcl">True in the service: lock the folder down to SYSTEM and Administrators. Tests pass false.</param>
    /// <param name="onInvalid">Told about each entry skipped on load (the service writes it to the audit log).</param>
    public OriginalsFileStore(string path, bool applyAcl, Action<string>? onInvalid = null)
    {
        _path = path;
        _applyAcl = applyAcl;
        _onInvalid = onInvalid;
    }

    /// <summary>
    /// An entry is loaded only if its key is a well-formed endpoint id and its name passes <see cref="Protocol.NameRules"/>
    /// unchanged and is a driver line label ("Line N"): the helper only ever stores such names, so anything else was not
    /// written by it and is never restored.
    /// </summary>
    public static string? EntryProblem(string endpointId, OriginalName? original)
    {
        if (!Protocol.EndpointIdRules.IsWellFormed(endpointId)) return "the key is not an endpoint id";
        if (original?.Name is null) return "no name";
        if (!Protocol.NameRules.TryNormalize(original.Name, out var normalized, out var why)) return why;
        if (!string.Equals(normalized, original.Name, StringComparison.Ordinal)) return "the name is not in normalized form";
        if (!Protocol.NameRules.IsLineLabel(original.Name)) return "the name is not a driver line label (\"Line N\")";
        return null;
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

    /// <summary>
    /// The folder must exist, no folder on its path may be a reparse point, its owner must be SYSTEM, Administrators or
    /// TrustedInstaller, and its DACL must not let anyone else write, delete or change permissions (<see cref="FolderTrust"/>).
    /// </summary>
    private static void RequireTrustedFolder(DirectoryInfo d) => FolderTrust.Require(d);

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
                {
                    var problem = EntryProblem(k, v);
                    if (problem is null) d[k] = v;
                    else _onInvalid?.Invoke($"Ignored an entry in {_path}: {problem} (key {(Protocol.EndpointIdRules.IsWellFormed(k) ? k : "?")}).");
                }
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

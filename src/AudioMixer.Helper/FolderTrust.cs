using System.Security.AccessControl;
using System.Security.Principal;

namespace AudioMixer.Helper;

/// <summary>
/// Is a folder safe for SYSTEM to read state from and write state to? Trusted means:
/// - no reparse point (junction, symlink, mount point) on the folder or any of its ancestors;
/// - owner is SYSTEM, Administrators or TrustedInstaller;
/// - no allow entry that applies to the folder itself gives any other account a right that changes it:
///   write data / add file, append data / add subfolder, write attributes, delete, delete child, change permissions,
///   take ownership (or the generic rights that map to them).
/// Deny entries and inherit-only entries (they do not apply to the folder itself) are ignored.
/// <c>allowUserCreate</c> relaxes the rule for a parent such as %ProgramData%, where Users may create files and folders
/// but may not delete, rename or re-permission what others created there.
/// </summary>
public static class FolderTrust
{
    public static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    public static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    public static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    private const FileSystemRights Takeover = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const FileSystemRights Write = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes;

    public static bool IsTrustedPrincipal(SecurityIdentifier? sid) =>
        sid is not null && (sid == LocalSystem || sid == Administrators || sid == TrustedInstaller);

    /// <summary>Owner problem, or null.</summary>
    public static string? OwnerProblem(FileSystemSecurity sd)
    {
        var owner = sd.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return IsTrustedPrincipal(owner) ? null : $"owner is {owner?.Value ?? "unknown"}, not SYSTEM, Administrators or TrustedInstaller";
    }

    /// <summary>Every allow entry that lets an untrusted account change the folder.</summary>
    public static IReadOnlyList<string> DaclProblems(FileSystemSecurity sd, bool allowUserCreate = false)
    {
        var problems = new List<string>();
        var forbidden = Takeover | (allowUserCreate ? 0 : Write);
        foreach (FileSystemAccessRule rule in sd.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
            var sid = rule.IdentityReference as SecurityIdentifier;
            if (IsTrustedPrincipal(sid)) continue;
            var rights = rule.FileSystemRights;
            var raw = (int)rights;
            if ((raw & GenericAll) != 0) rights |= Takeover | Write;
            if ((raw & GenericWrite) != 0) rights |= Write;
            var bad = rights & forbidden;
            if (bad != 0) problems.Add($"{sid?.Value ?? rule.IdentityReference.Value} may {bad}");
        }
        return problems;
    }

    /// <summary>The folder or an ancestor that is a reparse point, or null.</summary>
    public static string? ReparsePointOnPath(DirectoryInfo d)
    {
        for (var x = d; x is not null; x = x.Parent)
        {
            x.Refresh();
            if (x.Exists && x.Attributes.HasFlag(FileAttributes.ReparsePoint)) return x.FullName;
        }
        return null;
    }

    /// <summary>All problems with the folder (empty when trusted).</summary>
    public static IReadOnlyList<string> Problems(DirectoryInfo d, bool allowUserCreate = false)
    {
        d.Refresh();
        if (!d.Exists) return [$"{d.FullName} does not exist"];
        var problems = new List<string>();
        var reparse = ReparsePointOnPath(d);
        if (reparse is not null) problems.Add($"{reparse} is a reparse point (junction or link)");
        var sd = d.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (OwnerProblem(sd) is { } owner) problems.Add(owner);
        problems.AddRange(DaclProblems(sd, allowUserCreate));
        return problems;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming every problem when the folder is not trusted.</summary>
    public static void Require(DirectoryInfo d, bool allowUserCreate = false)
    {
        var problems = Problems(d, allowUserCreate);
        if (problems.Count > 0)
            throw new InvalidOperationException($"{d.FullName} is not a trusted folder ({string.Join("; ", problems)}); refusing to use it. Run scripts\\install-helper.ps1.");
    }
}

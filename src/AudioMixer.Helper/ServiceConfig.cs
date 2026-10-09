using System.Security.AccessControl;
using System.Security.Principal;
using AudioMixer.Helper.Protocol;
using Microsoft.Win32;

namespace AudioMixer.Helper;

/// <summary>
/// The service's configuration: the one user account it serves. install-helper.ps1 writes it to
/// HKLM\<see cref="HelperInstall.ParametersKey"/>, value <see cref="HelperInstall.AllowedUserSidValue"/>, and gives the key a
/// protected DACL (SYSTEM and Administrators only). The service refuses to start when the value is missing or invalid, or
/// when the key is writable by anyone else.
/// </summary>
public static class ServiceConfig
{
    private const RegistryRights Forbidden = RegistryRights.SetValue | RegistryRights.CreateSubKey | RegistryRights.CreateLink
        | RegistryRights.Delete | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership;

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    public static SecurityIdentifier ReadAllowedUser()
    {
        using var key = Registry.LocalMachine.OpenSubKey(HelperInstall.ParametersKey, writable: false)
            ?? throw new InvalidOperationException($@"HKLM\{HelperInstall.ParametersKey} is missing. Run scripts\install-helper.ps1.");
        var problems = KeyProblems(key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        if (problems.Count > 0)
            throw new InvalidOperationException($@"HKLM\{HelperInstall.ParametersKey} is not protected ({string.Join("; ", problems)}). Run scripts\install-helper.ps1.");
        return ParseAllowedUser(key.GetValue(HelperInstall.AllowedUserSidValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
    }

    /// <summary>Owner must be SYSTEM/Administrators/TrustedInstaller; nobody else may write, delete or re-permission the key.</summary>
    public static IReadOnlyList<string> KeyProblems(RegistrySecurity sd)
    {
        var problems = new List<string>();
        var owner = sd.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!FolderTrust.IsTrustedPrincipal(owner)) problems.Add($"owner is {owner?.Value ?? "unknown"}");
        foreach (RegistryAccessRule rule in sd.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) continue;
            var sid = rule.IdentityReference as SecurityIdentifier;
            if (FolderTrust.IsTrustedPrincipal(sid)) continue;
            var raw = (int)rule.RegistryRights;
            var rights = rule.RegistryRights;
            if ((raw & (GenericAll | GenericWrite)) != 0) rights |= Forbidden;
            if ((rights & Forbidden) != 0) problems.Add($"{sid?.Value ?? rule.IdentityReference.Value} may {rights & Forbidden}");
        }
        return problems;
    }

    /// <summary>
    /// A single user account SID: a local or domain account (S-1-5-21-...) or an Entra ID account (S-1-12-1-...).
    /// Well-known and group SIDs (Everyone, Users, INTERACTIVE, ...) are refused.
    /// </summary>
    public static SecurityIdentifier ParseAllowedUser(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{HelperInstall.AllowedUserSidValue} is not set. Run scripts\\install-helper.ps1.");
        SecurityIdentifier sid;
        try { sid = new SecurityIdentifier(value.Trim()); }
        catch (ArgumentException) { throw new InvalidOperationException($"{HelperInstall.AllowedUserSidValue} is not a SID."); }
        var s = sid.Value;
        if (!(s.StartsWith("S-1-5-21-", StringComparison.Ordinal) || s.StartsWith("S-1-12-1-", StringComparison.Ordinal)))
            throw new InvalidOperationException($"{HelperInstall.AllowedUserSidValue} {s} is not a user account SID.");
        return sid;
    }
}

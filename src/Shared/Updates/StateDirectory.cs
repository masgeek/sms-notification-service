using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FeeSyncer.Shared;

/// <summary>
/// The Updater's state and download directory feeds a SYSTEM process, so only SYSTEM and administrators may
/// touch it. Inheritance is cut explicitly: the ProgramData default would let any user create files here.
/// </summary>
[SupportedOSPlatform("windows")]
public static class StateDirectory
{
    public static void Secure(string path, params SecurityIdentifier[] additionalFullControl)
    {
        Directory.CreateDirectory(path);

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var owners = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        owners.AddRange(additionalFullControl);

        foreach (var sid in owners)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }
}

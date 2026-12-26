using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Warden.Infrastructure.Storage;

/// <summary>
/// Finds out what every user of a Windows computer can do with a folder.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFolderRights
{
    /// <summary>
    /// Groups to which people belong without anyone deciding it. An account or a group that an administrator has added is not
    /// one of them, so Warden does not warn about it.
    /// </summary>
    private static readonly WellKnownSidType[] AllUsers =
    [
        WellKnownSidType.WorldSid, // Everyone
        WellKnownSidType.AuthenticatedUserSid,
        WellKnownSidType.BuiltinUsersSid,
        WellKnownSidType.AccountDomainUsersSid,
        WellKnownSidType.InteractiveSid,
        WellKnownSidType.LocalSid,
        WellKnownSidType.NetworkSid,
        WellKnownSidType.BuiltinGuestsSid,
        WellKnownSidType.AnonymousSid
    ];

    // Windows can also save these general rights, for example in C:\Program Files. FileSystemRights does not know them.
    private const FileSystemRights GenericRead = unchecked((FileSystemRights)0x80000000);
    private const FileSystemRights GenericWrite = (FileSystemRights)0x40000000;
    private const FileSystemRights GenericAll = (FileSystemRights)0x10000000;

    private const FileSystemRights ReadRights = FileSystemRights.ReadData | GenericRead | GenericAll;

    /// <summary>
    /// Whoever can delete the files or change their rights can replace them as well.
    /// </summary>
    private const FileSystemRights ChangeRights = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | GenericWrite | GenericAll;

    public static (bool CanRead, bool CanChange) GetRightsOfAllUsers(string folder)
    {
        AuthorizationRuleCollection rules = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));

        FileSystemRights rights = rules.Cast<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow && IsForAllUsers((SecurityIdentifier)rule.IdentityReference))
            .Aggregate(default(FileSystemRights), (all, rule) => all | rule.FileSystemRights);

        return ((rights & ReadRights) != 0, (rights & ChangeRights) != 0);
    }

    private static bool IsForAllUsers(SecurityIdentifier account) => AllUsers.Any(account.IsWellKnown);
}

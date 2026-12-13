using System.Security.AccessControl;
using System.Security.Principal;
using SudoMcp.Shared;

namespace SudoMcp.Host;

internal static class InstalledFiles
{
    internal static void CheckDirectory(DirectoryInfo directory, bool created = false)
    {
        CheckPath(directory, created);
        foreach (var file in directory.GetFiles()) CheckPath(file, created);
    }

    internal static void CheckPath(FileSystemInfo item, bool created = false)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException(AdminNames.Protected);
#if PWMC_TEST_CHANNEL
        if (!Releases.Same(Releases.Root, AdminNames.Directory)) return;
#endif
        FileSystemSecurity acl = item is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)item).GetAccessControl();
        if (created)
        {
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            if (item is DirectoryInfo folder) folder.SetAccessControl((DirectorySecurity)acl);
            else ((FileInfo)item).SetAccessControl((FileSecurity)acl);
        }
        CheckAcl(acl);
    }

    static void CheckAcl(FileSystemSecurity acl)
    {
        var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        if (!Equals(owner, admin) && !Equals(owner, system)) throw new UnauthorizedAccessException(AdminNames.Protected);
        const FileSystemRights write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & write) != 0 && !Equals(rule.IdentityReference, admin) && !Equals(rule.IdentityReference, system)) throw new UnauthorizedAccessException(AdminNames.Protected);
    }
}

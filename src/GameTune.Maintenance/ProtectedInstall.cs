using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Maintenance;

internal sealed class ProtectedInstall : IDisposable
{
    internal const string WorkerFilename = "GameTune.Maintenance.Worker.exe";
    private static readonly Guid ProgramFilesX64 = new("6D809377-6AF0-444B-8957-A3773F02200E");
    private const uint ExpectedRead = 0x00020081; // READ_CONTROL | FILE_READ_ATTRIBUTES | FILE_READ_DATA/FILE_LIST_DIRECTORY
    private const int CanMutate = 0x520D0156; // Generic write/all, maximum allowed, delete, write ACL/owner, file writes.
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier InstallerSid = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private readonly List<SafeFileHandle> handles = [];
    internal string WorkerPath { get; private set; } = "";

    internal static ProtectedInstall Open()
    {
        var hr = Native.SHGetKnownFolderPath(in ProgramFilesX64, 0, IntPtr.Zero, out var buffer);
        string? programFiles;
        try { programFiles = hr == 0 ? Marshal.PtrToStringUni(buffer) : null; }
        finally { Marshal.FreeCoTaskMem(buffer); }
        if (string.IsNullOrEmpty(programFiles) || !Path.IsPathFullyQualified(programFiles))
            throw UnsafeInstall();

        var install = new ProtectedInstall();
        try
        {
            var path = Path.GetFullPath(Path.Combine(programFiles, "GameTune", "Maintenance", WorkerFilename));
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
                Native.GetDriveType(root) != 3) // DRIVE_FIXED
                throw UnsafeInstall();

            install.LockObject(root, isDirectory: true, isRoot: true);
            var components = path[root.Length..].Split('\\');
            var current = root;
            for (var i = 0; i < components.Length; ++i)
            {
                current = Path.Combine(current, components[i]);
                install.LockObject(current, isDirectory: i < components.Length - 1, isRoot: false);
            }
            install.WorkerPath = path;
            return install;
        }
        catch
        {
            install.Dispose();
            throw;
        }
    }

    private void LockObject(string path, bool isDirectory, bool isRoot)
    {
        const uint shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = Native.CreateFile(path, ExpectedRead, shareRead, IntPtr.Zero, openExisting,
            openReparsePoint | backupSemantics, IntPtr.Zero);
        handles.Add(handle);
        const uint directory = 0x10, reparsePoint = 0x400;
        if (handle.IsInvalid || !Native.GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & reparsePoint) != 0 || ((info.Attributes & directory) != 0) != isDirectory ||
            (!isDirectory && info.NumberOfLinks != 1))
            throw UnsafeInstall();

        var finalPath = new StringBuilder(32768);
        var length = Native.GetFinalPathNameByHandle(handle, finalPath, (uint)finalPath.Capacity, 0);
        if (length == 0 || length >= finalPath.Capacity ||
            !string.Equals(@"\\?\" + path, finalPath.ToString(), StringComparison.OrdinalIgnoreCase))
            throw UnsafeInstall();

        const uint fileObject = 1, ownerAndDacl = 5;
        var error = Native.GetSecurityInfo(handle, fileObject, ownerAndDacl, out _, out _, out _, out _, out var descriptor);
        try
        {
            if (error != 0 || descriptor == IntPtr.Zero)
                throw UnsafeInstall();
            var lengthBytes = Native.GetSecurityDescriptorLength(descriptor);
            if (lengthBytes is < 20 or > 131072)
                throw UnsafeInstall();
            var data = new byte[lengthBytes];
            Marshal.Copy(descriptor, data, 0, data.Length);
            if (!IsProtected(new RawSecurityDescriptor(data, 0), isRoot))
                throw UnsafeInstall();
        }
        finally { Native.LocalFree(descriptor); }
    }

    internal static bool IsProtected(RawSecurityDescriptor descriptor, bool isRoot)
    {
        if (!IsTrusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } dacl ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent))
            return false;

        // Drive roots can allow creating new entries, but not replacing the pinned Program Files child.
        var deniedRights = isRoot ? CanMutate & ~0x6 : CanMutate;
        foreach (GenericAce ace in dacl)
        {
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0)
                continue;
            if (ace is not QualifiedAce rule)
                return false;
            if (rule.AceQualifier == AceQualifier.AccessDenied)
                continue;
            if (rule.AceQualifier != AceQualifier.AccessAllowed ||
                (!IsTrusted(rule.SecurityIdentifier) && (rule.AccessMask & deniedRights) != 0))
                return false;
        }
        return true;
    }

    private static bool IsTrusted(SecurityIdentifier? sid) => sid == SystemSid || sid == AdminSid || sid == InstallerSid;

    private static Win32Exception UnsafeInstall() => new(5, "The dedicated worker is not in a verified protected installation.");

    public void Dispose()
    {
        for (var i = handles.Count - 1; i >= 0; --i)
            handles[i].Dispose();
    }
}

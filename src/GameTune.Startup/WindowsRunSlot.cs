using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Startup;

internal sealed class WindowsRunSlot : IStartupSlot
{
    private static readonly nint Users = new(unchecked((int)0x80000003));
    private static readonly string[] RunPath = StartupVmTrial.RunSubKey.Split('\\');
    private const uint QueryValue = 0x0001, SetValue = 0x0002, View64 = 0x0100, OpenLink = 0x0008, RegLink = 6;
    private const int NotFound = 2, PathNotFound = 3, AccessDenied = 5, MoreData = 234, KeyDeleted = 1018;
    private const int TransactionNotActive = 6701, TransactionAborted = 6704, TransactionConflict = 6800;
    private readonly string _sid;
    private readonly StartupPolicy _policy;

    private WindowsRunSlot(string sid, StartupPolicy policy) => (_sid, _policy) = (sid, policy);

    internal static StartupTrial? OpenTrial()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || !Environment.UserInteractive)
            return null;

        try
        {
            using var impersonation = WindowsIdentity.GetCurrent(ifImpersonating: true);
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (impersonation is not null || identity.User is not { } sid || identity.IsAnonymous || identity.IsSystem ||
                sid.IsWellKnown(WellKnownSidType.LocalServiceSid) || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid) ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return null;

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            var system = Environment.SystemDirectory;
            if (local.Length == 0 || system.Length < 4 || !char.IsAsciiLetter(system[0]) || system[1..3] != @":\" ||
                system.IndexOfAny(['%', '"']) >= 0 || system.Any(char.IsControl))
                return null;

            // The literal protected Windows path is the only approved image, even for REG_EXPAND_SZ.
            var policy = new StartupPolicy($"{Environment.MachineName}\0{sid.Value}", $"\"{Path.Combine(system, "notepad.exe")}\"");
            var directory = Path.Combine(local, "GameTune.StartupVm");
            return new StartupTrial(policy, new WindowsRunSlot(sid.Value, policy), access => StartupJournal.Open(directory, policy, access));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ArgumentException or
            DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public SlotImage Read()
    {
        using var key = OpenCurrentRun();
        return key is null ? SlotImage.MissingKey : ReadValue(key);
    }

    public bool CompareExchange(SlotImage expected, SlotImage replacement)
    {
        if (!((expected is { State: SlotState.Present, Image: { } original } && _policy.Allows(original) && replacement == SlotImage.Absent) ||
              (expected == SlotImage.Absent && replacement is { State: SlotState.Present, Image: { } restore } && _policy.Allows(restore))))
            throw new InvalidOperationException("Unsupported startup slot transition.");

        try
        {
            using var key = OpenCurrentRun();
            if (key is null)
                return false;

            const uint doNotPromote = 1, timeoutMilliseconds = 5000;
            using var transaction = CreateTransaction(0, 0, doNotPromote, 0, 0, timeoutMilliseconds, "GameTune startup VM trial");
            if (transaction.IsInvalid)
                throw new StartupRegistryException(Marshal.GetLastPInvokeError());

            // The empty subkey reopens the already-validated key object, not a path that could be redirected.
            var error = RegOpenKeyTransactedW(key, "", 0, QueryValue | SetValue | View64, out var staged, transaction, 0);
            using (staged)
            {
                Check(error);
                return StartupExchange.Try(new Mutation(key, staged, transaction), expected, replacement);
            }
            // Closing an uncommitted transaction rolls back its staged change.
        }
        catch (StartupRegistryException ex) when (ex.Error is NotFound or PathNotFound or KeyDeleted or
            TransactionNotActive or TransactionAborted or TransactionConflict)
        {
            return false;
        }
    }

    private SafeRegistryHandle? OpenCurrentRun()
    {
        // HKU\<token SID> is this user's loaded HKCU and cannot silently fall back to .DEFAULT.
        using var root = new SafeRegistryHandle(Users, ownsHandle: false);
        SafeRegistryHandle? key = null;
        try
        {
            foreach (var part in RunPath.Prepend(_sid))
            {
                var error = RegOpenKeyExW(key ?? root, part, OpenLink, QueryValue | View64, out var next);
                key?.Dispose();
                key = next;
                if (error is NotFound or PathNotFound or KeyDeleted)
                    return null;
                Check(error);

                uint size = 0;
                error = RegQueryValueExW(key, "SymbolicLinkValue", 0, out var kind, null, ref size);
                if (error != NotFound)
                {
                    Check(error);
                    if (kind == RegLink)
                        throw new StartupRegistryException(AccessDenied);
                }
            }

            var verified = key;
            key = null;
            return verified;
        }
        finally { key?.Dispose(); }
    }

    private static SlotImage ReadValue(SafeRegistryHandle key)
    {
        var bytes = new byte[StartupImage.MaxBytes];
        var count = (uint)bytes.Length;
        var error = RegQueryValueExW(key, StartupVmTrial.ValueName, 0, out var type, bytes, ref count);
        if (error == NotFound)
            return SlotImage.Absent;
        if (error == KeyDeleted)
            return SlotImage.MissingKey;
        if (error == MoreData)
            return SlotImage.Present(null);
        Check(error);
        return SlotImage.Present(new(type, Convert.ToHexString(bytes.AsSpan(0, checked((int)count)))));
    }

    private static void Check(int error)
    {
        if (error != 0)
            throw new StartupRegistryException(error);
    }

    private sealed class Mutation(SafeRegistryHandle committed, SafeRegistryHandle staged, SafeFileHandle transaction) : IStagedStartupMutation
    {
        public SlotImage ReadStaged() => ReadValue(staged);
        public SlotImage ReadCommitted() => ReadValue(committed);

        public bool Stage(SlotImage replacement)
        {
            if (replacement == SlotImage.Absent)
            {
                var error = RegDeleteValueW(staged, StartupVmTrial.ValueName);
                if (error == NotFound)
                    return false;
                Check(error);
            }
            else
            {
                var image = replacement.Image!;
                var bytes = Convert.FromHexString(image.RawHex);
                Check(RegSetValueExW(staged, StartupVmTrial.ValueName, 0, image.Type, bytes, (uint)bytes.Length));
            }

            return true;
        }

        public bool Commit()
        {
            if (!CommitTransaction(transaction))
                throw new StartupRegistryException(Marshal.GetLastPInvokeError());
            return true;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle key, string subKey, uint options, uint access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegOpenKeyTransactedW(SafeRegistryHandle key, string subKey, uint options, uint access,
        out SafeRegistryHandle result, SafeFileHandle transaction, nint reserved);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out uint type,
        [Out] byte[]? data, ref uint size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegDeleteValueW(SafeRegistryHandle key, string name);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, uint reserved, uint type, byte[] data, uint size);

    [DllImport("ktmw32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options, uint isolationLevel,
        uint isolationFlags, uint timeout, string description);

    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
}

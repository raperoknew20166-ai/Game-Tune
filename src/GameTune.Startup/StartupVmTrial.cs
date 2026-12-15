namespace GameTune.Startup;

public enum StartupScope { None, ExplicitlyAuthorizedDisposableVm }
public enum StartupStringKind : byte { String = 1, ExpandString = 2 }
public enum StartupPhase : byte { Prepared = 1, Disabled, Restoring, Restored }

public enum StartupStatus
{
    NotEnabled, ApprovalRequired, EnvironmentUnavailable, Ready, KeyMissing, ValueMissing, UnsupportedValue,
    NoBackup, BackupFound, BackupExists, Disabled, Restored, AlreadyRestored, Conflict, NeedsReview,
    RegistryUnavailable, InvalidJournal, StorageUnavailable, Busy
}

public sealed class StartupEntryApproval
{
    internal StartupEntryApproval(string scope, StartupImage original, string rawText) =>
        (Scope, Original, RawText) = (scope, original, rawText);

    internal string Scope { get; }
    internal StartupImage Original { get; }
    public StartupStringKind Kind => (StartupStringKind)Original.Type;
    public string RawText { get; }
}

public sealed record StartupBackup(Guid Id, StartupPhase Phase, StartupStringKind Kind);
public sealed record StartupResult(StartupStatus Status, StartupEntryApproval? Entry = null,
    StartupBackup? Backup = null, int? NativeError = null);

/// <summary>A standalone, synchronous trial for one pre-seeded entry. No API seeds an entry or runs its contents.</summary>
public static class StartupVmTrial
{
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "GameTune.Startup.VmFixture";

#if GAMETUNE_STARTUP_VM_TRIAL
    public static bool NativeIncluded => true;
#else
    public static bool NativeIncluded => false;
#endif

    public static StartupResult Inspect(StartupScope scope) => Run(scope, static trial => trial.Inspect());

    public static StartupResult ReadBackup(StartupScope scope) => Run(scope, static trial => trial.ReadBackup());

    // Pass the exact entry presented for approval. The image is checked again inside the write transaction.
    public static StartupResult Disable(StartupScope scope, StartupEntryApproval? approvedEntry) =>
        Run(scope, trial => trial.Disable(approvedEntry));

    // Pass the exact backup ID presented for approval. Only a completed disable is eligible for restoration.
    public static StartupResult Restore(StartupScope scope, Guid approvedBackupId) =>
        Run(scope, trial => trial.Restore(approvedBackupId));

    private static StartupResult Run(StartupScope scope, Func<StartupTrial, StartupResult> action)
    {
#if GAMETUNE_STARTUP_VM_TRIAL
        // This is explicit operator attestation, not automatic hypervisor detection or host authorization.
        if (scope != StartupScope.ExplicitlyAuthorizedDisposableVm)
            return new(StartupStatus.ApprovalRequired);

        return WindowsRunSlot.OpenTrial() is { } trial ? action(trial) : new(StartupStatus.EnvironmentUnavailable);
#else
        return new(StartupStatus.NotEnabled);
#endif
    }
}

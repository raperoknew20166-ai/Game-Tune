using GameTune.Windows.Power;

namespace GameTune.Recovery;

public sealed record RecoveryState(string Code, bool CanRestore);
public sealed record RecoveryOutcome(string Code, bool Changed, bool Restored);

public sealed class PowerRecovery(IPowerProfile profile, string? journalDirectory = null)
{
    private const string None = "none", Retained = "retained", Interrupted = "interrupted", Drift = "drift",
        Corrupt = "corrupt", Failed = "failed", Restored = "restored", NotApplicable = "not-applicable",
        Cancelled = "cancelled", Busy = "busy", NoChange = "no-change";

    private readonly IPowerProfile _profile = profile ?? throw new ArgumentNullException(nameof(profile));
    private readonly string? _directory = journalDirectory;

    // Inspection may settle journal metadata, but it never sets a scheme.
    public RecoveryState Inspect()
    {
        try
        {
            using var journal = PowerJournal.Open(_directory, create: false);
            return journal is null ? new(None, false) : Inspect(journal, journal.Read());
        }
        catch (Exception error) when (IsStorageError(error)) { return new(StorageCode(error), false); }
    }

    // Calling this method is the caller's action/consent gate. The delegate is read-only measurement, not consent.
    public Task<RecoveryOutcome> TryApplyAsync(Func<CancellationToken, Task<bool>> keepChange, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keepChange);
        return Task.Run(() => ApplyAsync(keepChange, ct));
    }

    public Task<RecoveryOutcome> RestoreAsync(CancellationToken ct) => Task.Run(() => Restore(ct));

    private async Task<RecoveryOutcome> ApplyAsync(Func<CancellationToken, Task<bool>> keepChange, CancellationToken ct)
    {
        var changed = false;
        try
        {
            if (ct.IsCancellationRequested)
                return new(Cancelled, false, false);

            using var journal = PowerJournal.Open(_directory, create: true)!;
            var existing = journal.Read();
            if (existing is { IsClosed: false })
                return new(Inspect(journal, existing).Code, false, false);

            var before = ReadProfile();
            if (before is null || before.ActiveScheme is null)
                return new(Failed, false, false);
            if (!IsEligible(before))
                return new(NotApplicable, false, false);

            var entry = new PowerEntry(Guid.NewGuid(), before.ActiveScheme.Value, PowerSchemes.Balanced, PowerPhase.Prepared);
            journal.Save(entry, existing);

            // Windows does not provide a scheme compare-and-set. Keep this check next to the write.
            var current = ReadProfile();
            if (ct.IsCancellationRequested || !IsEligible(current))
                return Finish(journal, entry, PowerPhase.Closed,
                    ct.IsCancellationRequested ? Cancelled : current?.ActiveScheme is null ? Failed : NotApplicable);

            var acknowledged = SetActive(entry.Target);
            current = ReadProfile();
            if (current?.ActiveScheme == entry.Before)
                return Finish(journal, entry, PowerPhase.Closed, ct.IsCancellationRequested ? Cancelled : Failed);
            if (current?.ActiveScheme is Guid observed && observed != entry.Target)
                return Finish(journal, entry, PowerPhase.Drifted, Drift);
            if (!acknowledged)
                return new(Failed, false, false); // An ambiguous write stays pending for explicit recovery.
            if (current?.ActiveScheme is null)
                return RestoreUnderLock(journal, entry, ct.IsCancellationRequested ? Cancelled : Failed, changed, default);

            changed = true;
            if (ct.IsCancellationRequested)
                return RestoreUnderLock(journal, entry, Cancelled, changed, default);
            if (!IsSafeToKeep(current))
                return RestoreUnderLock(journal, entry, Restored, changed, default);

            var keep = false;
            var rollbackCode = Restored;
            try
            {
                // Let cooperative measurement cleanup finish before rollback and releasing the writer.
                keep = await keepChange(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { rollbackCode = Cancelled; }
            catch (Exception error) when (IsOperationalError(error)) { rollbackCode = Failed; }

            if (keep && !ct.IsCancellationRequested)
            {
                current = ReadProfile();
                if (current?.ActiveScheme is Guid active && active != entry.Target)
                    return SealConflict(journal, entry, active, changed);
                if (IsSafeToKeep(current) && !ct.IsCancellationRequested)
                {
                    var retained = entry with { Phase = PowerPhase.Retained };
                    try { journal.Save(retained, entry); }
                    catch (IOException)
                    {
                        return RestoreUnderLock(journal, entry, ct.IsCancellationRequested ? Cancelled : Failed, changed, default);
                    }
                    return ct.IsCancellationRequested
                        ? RestoreUnderLock(journal, retained, Cancelled, changed, default)
                        : new(Retained, true, false);
                }
                if (current?.ActiveScheme is null)
                    rollbackCode = Failed;
            }

            return RestoreUnderLock(journal, entry, ct.IsCancellationRequested ? Cancelled : rollbackCode, changed, default);
        }
        catch (Exception error) when (IsStorageError(error)) { return new(StorageCode(error), changed, false); }
    }

    private RecoveryOutcome Restore(CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return new(Cancelled, false, false);
            using var journal = PowerJournal.Open(_directory, create: false);
            var entry = journal?.Read();
            if (entry?.Phase == PowerPhase.NoChange)
                return new(NoChange, false, false);
            if (journal is null || entry is null || entry.IsClosed)
                return new(None, false, false);
            return RestoreUnderLock(journal, entry, Restored, changed: false, ct);
        }
        catch (Exception error) when (IsStorageError(error)) { return new(StorageCode(error), false, false); }
    }

    private RecoveryState Inspect(PowerJournal journal, PowerEntry? entry)
    {
        if (entry is null || entry.Phase == PowerPhase.Closed)
            return new(None, false);
        if (entry.Phase == PowerPhase.NoChange)
            return new(NoChange, false);
        if (entry.Phase == PowerPhase.Drifted)
            return new(Drift, false);

        var active = ReadProfile()?.ActiveScheme;
        if (active is null)
            return new(Failed, false);
        if (active == entry.Target)
            return new(entry.Phase == PowerPhase.Retained ? Retained : Interrupted, true);
        var result = SealConflict(journal, entry, active.Value, changed: false);
        return new(result.Code, false);
    }

    private RecoveryOutcome RestoreUnderLock(PowerJournal journal, PowerEntry entry, string code, bool changed,
        CancellationToken ct)
    {
        var restored = false;
        try
        {
            if (entry.Phase == PowerPhase.Drifted)
                return new(Drift, changed, false);
            if (ct.IsCancellationRequested)
                return new(Cancelled, changed, false);
            var active = ReadProfile()?.ActiveScheme;
            if (active is null)
                return new(Failed, changed, false);
            if (active != entry.Target)
                return SealConflict(journal, entry, active.Value, changed);

            var restoring = entry with { Phase = PowerPhase.Restoring };
            journal.Save(restoring, entry);

            // Restore does not require AC. Only the exact expected post-image permits an inverse.
            active = ReadProfile()?.ActiveScheme;
            if (ct.IsCancellationRequested)
                return new(Cancelled, changed, false);
            if (active is null)
                return new(Failed, changed, false);
            if (active != restoring.Target)
                return SealConflict(journal, restoring, active.Value, changed, knownTarget: true);

            var acknowledged = SetActive(restoring.Before);
            active = ReadProfile()?.ActiveScheme;
            if (active == restoring.Before)
            {
                restored = acknowledged;
                journal.Save(restoring with { Phase = PowerPhase.Closed }, restoring);
                return new(restored ? code : Failed, changed, restored);
            }
            if (active is Guid observed && observed != restoring.Target)
                return Finish(journal, restoring, PowerPhase.Drifted, Drift, changed);
            return new(Failed, changed, false);
        }
        catch (Exception error) when (IsStorageError(error)) { return new(StorageCode(error), changed, restored); }
    }

    private static RecoveryOutcome SealConflict(PowerJournal journal, PowerEntry entry, Guid active, bool changed,
        bool knownTarget = false) =>
        !changed && !knownTarget && active == entry.Before && entry.Phase is (PowerPhase.Prepared or PowerPhase.Restoring)
            ? Finish(journal, entry, PowerPhase.NoChange, NoChange, changed)
            : Finish(journal, entry, PowerPhase.Drifted, Drift, changed);

    private static RecoveryOutcome Finish(PowerJournal journal, PowerEntry entry, PowerPhase phase, string code,
        bool changed = false)
    {
        journal.Save(entry with { Phase = phase }, entry);
        return new(code, changed, false);
    }

    private PowerSnapshot? ReadProfile()
    {
        try { return _profile.Read(); }
        catch (Exception error) when (IsOperationalError(error)) { return null; }
    }

    private bool SetActive(Guid scheme)
    {
        try { return _profile.TrySetActive(scheme); }
        catch (Exception error) when (IsOperationalError(error)) { return false; }
    }

    private static bool IsEligible(PowerSnapshot? snapshot) => snapshot?.ActiveScheme == PowerSchemes.PowerSaver &&
        snapshot.BalancedAvailable && snapshot.OnAcPower is true;

    private static bool IsSafeToKeep(PowerSnapshot? snapshot) => snapshot?.ActiveScheme == PowerSchemes.Balanced &&
        snapshot.BalancedAvailable && snapshot.OnAcPower is true;

    private static bool IsOperationalError(Exception error) => error is not (OutOfMemoryException or AccessViolationException);

    private static bool IsStorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;

    private static string StorageCode(Exception error) => error switch
    {
        InvalidDataException => Corrupt,
        JournalBusyException => Busy,
        _ => Failed
    };
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
using GameTune.Windows.Power;

[assembly: InternalsVisibleTo("GameTune.CopiedPower.Tests")]

namespace GameTune.Recovery;

public sealed record CopiedPowerTrialState(string Code, bool NeedsRecovery)
{
    public Guid? OriginalScheme { get; init; }
    public Guid? TemporaryScheme { get; init; }
}

public sealed record CopiedPowerTrialOutcome(string Code, bool Activated, bool Restored, bool CopyDeleted, bool NeedsRecovery);

/// <summary>A temporary, AC-only trial. No outcome retains an active trial scheme intentionally.</summary>
public sealed class CopiedPowerTrial
{
    public const uint TrialAcEpp = CopiedSchemePolicy.AcEpp;
    private static readonly TimeSpan MeasurementLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(250);
    private readonly ICopiedPowerScheme? _power;
    private readonly string? _directory;

    public CopiedPowerTrial() { }

    internal CopiedPowerTrial(ICopiedPowerScheme? power, string? journalDirectory = null)
    {
        _power = power;
        _directory = journalDirectory;
    }

    public bool IsEnabled => _power is not null;

    /// <summary>Requires an internal build and explicit operator confirmation of a disposable Windows 11 x64 VM.</summary>
    public static CopiedPowerTrial CreateForInternalVm(bool disposableVmConfirmed) =>
        new(WindowsPowerProfile.CreateCopiedSchemeBackend(disposableVmConfirmed));

    public CopiedPowerTrialState Inspect()
    {
        if (!IsEnabled)
            return new("disabled", false);
        try
        {
            using var journal = CopiedPowerJournal.Open(_directory, create: false);
            var entry = journal?.Read();
            if (entry is null or { Phase: CopiedPowerPhase.Closed })
                return new(journal?.LegacyPending() == true ? "legacy-pending" : "none", false);
            return new(entry.Flags.HasFlag(CopiedPowerFlags.PreserveCopy) ? "conflict" : "recovery-pending", true)
            {
                OriginalScheme = entry.Original,
                TemporaryScheme = entry.Copy
            };
        }
        catch (Exception error) when (IsOperational(error)) { return new(ErrorCode(error), true); }
    }

    /// <summary>Runs read-only measurement after verified activation. Always attempts cleanup before returning.</summary>
    public Task<CopiedPowerTrialOutcome> RunAsync(bool consent, Func<CancellationToken, Task> measure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(measure);
        return Task.Run(() => RunCore(consent, measure, cancellationToken));
    }

    /// <summary>Recovers a pending trial without replaying any forward steps.</summary>
    public Task<CopiedPowerTrialOutcome> RecoverAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (_power is not { } power)
            return Result("disabled");
        if (cancellationToken.IsCancellationRequested)
            return Result("cancelled");
        var progress = new Progress();
        try
        {
            using var journal = CopiedPowerJournal.Open(_directory, create: false);
            var entry = journal?.Read();
            return journal is null || entry is null or { Phase: CopiedPowerPhase.Closed }
                ? Result("none")
                : CleanUp(power, journal, entry, "recovered", progress);
        }
        catch (Exception error) when (IsOperational(error)) { return progress.Result(ErrorCode(error), pending: true); }
    });

    private async Task<CopiedPowerTrialOutcome> RunCore(bool consent, Func<CancellationToken, Task> measure, CancellationToken ct)
    {
        if (_power is not { } power)
            return Result("disabled");
        if (!consent)
            return Result("consent-required");
        if (ct.IsCancellationRequested)
            return Result("cancelled");

        var progress = new Progress();
        try
        {
            using var journal = CopiedPowerJournal.Open(_directory, create: true)!;
            var previous = journal.Read();
            if (previous is not null and not { Phase: CopiedPowerPhase.Closed })
                return Result("recovery-pending", pending: true);
            if (journal.LegacyPending())
                return Result("legacy-pending");

            if (power.ReadActive() is not Guid original || original == Guid.Empty || power.ReadAc() != true ||
                power.ReadImage(original) is not { AcEpp: <= 100 } before)
                return Result("not-applicable");
            if (before.AcEpp == TrialAcEpp)
                return Result("no-change");

            var entry = new CopiedPowerEntry(Guid.NewGuid(), original, Guid.NewGuid(), before.AcEpp, before.Fingerprint,
                CopiedPowerPhase.Prepared);
            if (power.Exists(entry.Copy) != false)
                return Result("unavailable");
            if (ct.IsCancellationRequested)
                return Result("cancelled");

            string code;
            try
            {
                journal.Save(entry, previous);
                code = await ApplyAndMeasure(power, journal, entry, before, measure, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { code = "cancelled"; }
            catch (Exception error) when (IsOperational(error)) { code = ErrorCode(error); }

            // A write or journal commit can fail after taking effect. Use the last durable phase, not local intent.
            var durable = journal.Read();
            if (durable is { Phase: not CopiedPowerPhase.Closed } && durable.Owner == entry.Owner)
                return CleanUp(power, journal, durable, code, progress);
            if (durable is { Phase: not CopiedPowerPhase.Closed })
                return progress.Result("corrupt", pending: true);
            return progress.Result(code);
        }
        catch (Exception error) when (IsOperational(error)) { return progress.Result(ErrorCode(error), pending: true); }
    }

    private static async Task<string> ApplyAndMeasure(ICopiedPowerScheme power, CopiedPowerJournal journal,
        CopiedPowerEntry entry, CopiedSchemeImage before, Func<CancellationToken, Task> measure, Progress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (power.ReadImage(entry.Original) != before || power.ReadAc() != true || power.ReadActive() != entry.Original)
            return "conflict";
        var created = power.Duplicate(entry.Original, entry.Copy);
        if (created == CopyCreation.Collision)
        {
            Close(journal, entry); // A reported collision is never owned.
            return "conflict";
        }
        if (created != CopyCreation.Created || power.ReadImage(entry.Copy) is not { } unmarked ||
            unmarked.Fingerprint != before.Fingerprint || unmarked.AcEpp != before.AcEpp ||
            !power.Mark(entry.Original, entry.Copy, entry.Owner, unmarked))
            return "failed";

        var marked = unmarked with { Name = entry.Name };
        if (!VerifyCopy(power.ReadImage(entry.Copy), marked, progress))
            return "conflict";
        ct.ThrowIfCancellationRequested();

        var editing = entry with { Phase = CopiedPowerPhase.Editing };
        journal.Save(editing, entry);
        ct.ThrowIfCancellationRequested();
        var configured = marked with { AcEpp = TrialAcEpp };
        var wroteIndex = power.WriteFixedAcEpp(entry.Original, entry.Copy, entry.Owner, marked);
        var indexed = power.ReadImage(entry.Copy);
        if (indexed == marked || !VerifyCopy(indexed, configured, progress) || !wroteIndex)
            return "failed";
        ct.ThrowIfCancellationRequested();

        if (power.ReadImage(entry.Original) != before || power.ReadAc() != true || power.ReadActive() != entry.Original)
            return "conflict";
        var activating = editing with { Phase = CopiedPowerPhase.Activating };
        journal.Save(activating, editing);
        ct.ThrowIfCancellationRequested();
        var acknowledged = power.Activate(entry.Original, entry.Copy, entry.Owner, configured);
        var active = power.ReadActive();
        progress.Activated = active == entry.Copy;
        if (active is Guid observed && observed != entry.Copy)
        {
            progress.ExternalSelection = acknowledged || observed != entry.Original;
            return progress.ExternalSelection ? "conflict" : "failed";
        }
        if (!acknowledged || !progress.Activated)
            return "failed";

        if (!VerifyCopy(power.ReadImage(entry.Copy), configured, progress) || power.ReadAc() != true)
            return "conflict";
        return await Measure(power, activating, measure, progress, ct).ConfigureAwait(false);
    }

    private static async Task<string> Measure(ICopiedPowerScheme power, CopiedPowerEntry entry,
        Func<CancellationToken, Task> measure, Progress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stop = new CancellationTokenSource();
        var work = Task.Run(() => measure(stop.Token), stop.Token);
        var clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var active = power.ReadActive();
                if (active != entry.Copy)
                {
                    progress.ExternalSelection = active.HasValue;
                    return active.HasValue ? "conflict" : "failed";
                }
                if (power.ReadAc() != true)
                    return "power-changed";
                var name = power.ReadName(entry.Copy);
                if (name != entry.Name)
                {
                    progress.OwnershipLost = name is not null;
                    return name is null ? "failed" : "conflict";
                }
                var index = power.ReadAcEpp(entry.Copy);
                if (index != TrialAcEpp)
                {
                    progress.CopyDrift = index.HasValue;
                    return index.HasValue ? "conflict" : "failed";
                }
                if (work.IsCompleted)
                {
                    await work.ConfigureAwait(false);
                    return "completed";
                }
                var remaining = MeasurementLimit - clock.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return "timed-out";
                await Task.WhenAny(work, Task.Delay(remaining < WatchInterval ? remaining : WatchInterval, ct)).ConfigureAwait(false);
            }
        }
        finally
        {
            _ = StopMeasurement(stop, work);
        }
    }

    private static async Task StopMeasurement(CancellationTokenSource stop, Task work)
    {
        try { await stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error)) { }
        finally { stop.Dispose(); }
        try { await work.ConfigureAwait(false); }
        catch (Exception error) when (IsOperational(error)) { }
    }

    private static CopiedPowerTrialOutcome CleanUp(ICopiedPowerScheme power, CopiedPowerJournal journal,
        CopiedPowerEntry entry, string code, Progress progress)
    {
        var flags = CopiedPowerFlags.None;
        if (progress.ExternalSelection || progress.OwnershipLost)
            flags |= CopiedPowerFlags.SkipRestore;
        if (progress.CopyDrift || progress.OwnershipLost)
            flags |= CopiedPowerFlags.PreserveCopy;
        entry = AddFlags(journal, entry, flags);

        var active = power.ReadActive();
        var exists = power.Exists(entry.Copy);
        if (active is null || exists is null)
            return progress.Result("recovery-pending", pending: true);
        if (exists == false)
        {
            if (active == entry.Copy)
                return progress.Result("recovery-pending", pending: true);
            Close(journal, entry);
            return progress.Result(active != entry.Original ? "conflict" : code);
        }

        var name = power.ReadName(entry.Copy);
        if (name is null)
            return progress.Result("recovery-pending", pending: true);
        if (name != entry.Name)
        {
            AddFlags(journal, entry, CopiedPowerFlags.SkipRestore | CopiedPowerFlags.PreserveCopy);
            return progress.Result("conflict", pending: true);
        }

        if (active != entry.Copy)
            entry = AddFlags(journal, entry, CopiedPowerFlags.SkipRestore);
        var image = power.ReadImage(entry.Copy);
        if (image is not null && !entry.Matches(image))
            entry = AddFlags(journal, entry, CopiedPowerFlags.PreserveCopy);

        if (active == entry.Copy)
        {
            if (entry.Phase != CopiedPowerPhase.Activating || entry.Flags.HasFlag(CopiedPowerFlags.SkipRestore))
                return progress.Result("conflict", pending: true);
            var restored = power.Restore(entry.Original, entry.Copy, entry.Owner);
            active = power.ReadActive();
            if (active is null || active == entry.Copy)
                return progress.Result("recovery-pending", pending: true);
            progress.Restored = restored && active == entry.Original;
            entry = AddFlags(journal, entry, CopiedPowerFlags.SkipRestore);
        }

        if (active != entry.Original)
            code = "conflict";
        if (entry.Flags.HasFlag(CopiedPowerFlags.PreserveCopy))
            return progress.Result("conflict", pending: true);
        if (image is null)
            return progress.Result("recovery-pending", pending: true);

        // Delete rechecks the complete expected image and live inactivity at the native boundary.
        var deleted = power.Delete(entry.Copy, entry.Owner, image);
        if (power.Exists(entry.Copy) != false)
        {
            if (power.ReadImage(entry.Copy) is { } remaining && remaining != image)
            {
                AddFlags(journal, entry, CopiedPowerFlags.PreserveCopy);
                return progress.Result("conflict", pending: true);
            }
            return progress.Result("recovery-pending", pending: true);
        }
        progress.CopyDeleted = deleted;
        Close(journal, entry);
        return progress.Result(power.ReadActive() is Guid final && final != entry.Original ? "conflict" : code);
    }

    private static CopiedPowerEntry AddFlags(CopiedPowerJournal journal, CopiedPowerEntry entry, CopiedPowerFlags flags)
    {
        var next = entry with { Flags = entry.Flags | flags };
        if (next != entry)
            journal.Save(next, entry);
        return next;
    }

    private static void Close(CopiedPowerJournal journal, CopiedPowerEntry entry) =>
        journal.Save(entry with { Phase = CopiedPowerPhase.Closed }, entry);

    private static bool VerifyCopy(CopiedSchemeImage? actual, CopiedSchemeImage expected, Progress progress)
    {
        if (actual == expected)
            return true;
        if (actual is not null)
        {
            progress.OwnershipLost |= actual.Name != expected.Name;
            progress.CopyDrift = true;
        }
        return false;
    }

    private static bool IsOperational(Exception error) => error is not (OutOfMemoryException or AccessViolationException);

    private static string ErrorCode(Exception error) => error switch
    {
        InvalidDataException => "corrupt",
        JournalBusyException => "busy",
        _ => "failed"
    };

    private static CopiedPowerTrialOutcome Result(string code, bool pending = false) => new(code, false, false, false, pending);

    private sealed class Progress
    {
        internal bool Activated, Restored, CopyDeleted, ExternalSelection, OwnershipLost, CopyDrift;

        internal CopiedPowerTrialOutcome Result(string code, bool pending = false) =>
            new(code, Activated, Restored, CopyDeleted, pending);
    }
}

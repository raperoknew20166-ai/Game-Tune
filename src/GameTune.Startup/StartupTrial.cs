using System.Security.Cryptography;
using System.Text;

namespace GameTune.Startup;

internal sealed record StartupImage(uint Type, string RawHex)
{
    internal const int MaxBytes = 520;
}

internal sealed class StartupPolicy
{
    internal StartupPolicy(string identity, string rawText)
    {
        RawText = rawText;
        Scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"GameTune.Startup.VmTrial/v1\0{StartupVmTrial.RunSubKey}\0{StartupVmTrial.ValueName}\0{identity}")));
        RawHex = Convert.ToHexString(Encoding.Unicode.GetBytes(rawText + '\0'));
        if (RawHex.Length > StartupImage.MaxBytes * 2)
            throw new ArgumentException("The fixture image is too long.", nameof(rawText));
    }

    internal string RawText { get; }
    internal string Scope { get; }
    private string RawHex { get; }

    internal bool Allows(StartupImage image) =>
        (image.Type is (uint)StartupStringKind.String or (uint)StartupStringKind.ExpandString) && image.RawHex == RawHex;
}

internal enum SlotState { KeyMissing, Absent, Present }
internal readonly record struct SlotImage(SlotState State, StartupImage? Image = null)
{
    internal static SlotImage MissingKey => new(SlotState.KeyMissing);
    internal static SlotImage Absent => new(SlotState.Absent);
    internal static SlotImage Present(StartupImage? image) => new(SlotState.Present, image);
}

internal interface IStartupSlot
{
    SlotImage Read();
    bool CompareExchange(SlotImage expected, SlotImage replacement);
}

internal interface IStagedStartupMutation
{
    SlotImage ReadStaged();
    bool Stage(SlotImage replacement);
    SlotImage ReadCommitted();
    bool Commit();
}

internal static class StartupExchange
{
    // TxR is read-committed. Stage first, then compare against the still-visible committed image.
    // A conflicting writer after staging must abort or be excluded by TxR; never fall back to an ordinary write.
    internal static bool Try(IStagedStartupMutation mutation, SlotImage expected, SlotImage replacement) =>
        mutation.ReadStaged() == expected && mutation.Stage(replacement) &&
        mutation.ReadCommitted() == expected && mutation.ReadStaged() == replacement && mutation.Commit();
}

internal sealed class StartupRegistryException(int error) : Exception
{
    internal int Error { get; } = error;
}

internal sealed record StartupJournalEntry(Guid Id, StartupPhase Phase, StartupImage Original)
{
    internal StartupBackup Backup => new(Id, Phase, (StartupStringKind)Original.Type);
}

internal interface IStartupJournal : IDisposable
{
    StartupJournalEntry? Read();
    void Save(StartupJournalEntry entry, StartupJournalEntry? expected);
}

internal enum JournalAccess { Read, Disable, Restore }
internal sealed class JournalBusyException : IOException;

internal sealed class StartupTrial(StartupPolicy policy, IStartupSlot slot, Func<JournalAccess, IStartupJournal?> openJournal)
{
    internal StartupResult Inspect() => Report(() =>
    {
        var current = slot.Read();
        return current switch
        {
            { State: SlotState.KeyMissing } => new(StartupStatus.KeyMissing),
            { State: SlotState.Absent } => new(StartupStatus.ValueMissing),
            { Image: { } image } when policy.Allows(image) =>
                new(StartupStatus.Ready, new(policy.Scope, image, policy.RawText)),
            _ => new(StartupStatus.UnsupportedValue)
        };
    });

    internal StartupResult ReadBackup() => Report(() =>
    {
        using var journal = openJournal(JournalAccess.Read);
        return journal?.Read() is { } entry ? With(StartupStatus.BackupFound, entry) : new(StartupStatus.NoBackup);
    });

    internal StartupResult Disable(StartupEntryApproval? approval) => Report(() =>
    {
        if (approval is null || approval.Scope != policy.Scope || !policy.Allows(approval.Original))
            return new(StartupStatus.ApprovalRequired);

        using var journal = openJournal(JournalAccess.Disable) ?? throw new IOException("Journal is unavailable.");
        if (journal.Read() is { } previous)
            return With(StartupStatus.BackupExists, previous);

        var original = SlotImage.Present(approval.Original);
        if (slot.Read() != original)
            return new(StartupStatus.Conflict);

        var staged = new StartupJournalEntry(Guid.NewGuid(), StartupPhase.Prepared, approval.Original);
        journal.Save(staged, null);
        return Commit(journal, staged, StartupPhase.Disabled, original, SlotImage.Absent, StartupStatus.Disabled);
    });

    internal StartupResult Restore(Guid approvedId) => Report(() =>
    {
        if (approvedId == Guid.Empty)
            return new(StartupStatus.ApprovalRequired);

        using var journal = openJournal(JournalAccess.Restore);
        if (journal?.Read() is not { } entry)
            return new(StartupStatus.NoBackup);
        if (entry.Id != approvedId)
            return new(StartupStatus.ApprovalRequired);
        if (entry.Phase == StartupPhase.Restored)
            return With(StartupStatus.AlreadyRestored, entry);
        // An interrupted attempt is intentionally not replayed: absence alone cannot establish who removed a value.
        if (entry.Phase != StartupPhase.Disabled)
            return With(StartupStatus.NeedsReview, entry);

        if (slot.Read() != SlotImage.Absent)
            return With(StartupStatus.Conflict, entry);

        var staged = entry with { Phase = StartupPhase.Restoring };
        journal.Save(staged, entry);
        return Commit(journal, staged, StartupPhase.Restored, SlotImage.Absent, SlotImage.Present(entry.Original), StartupStatus.Restored);
    });

    private StartupResult Commit(IStartupJournal journal, StartupJournalEntry staged, StartupPhase complete,
        SlotImage before, SlotImage after, StartupStatus success)
    {
        return Report(() =>
        {
            if (!slot.CompareExchange(before, after))
                return With(StartupStatus.Conflict, staged);
            if (slot.Read() != after)
                return With(StartupStatus.NeedsReview, staged);

            var verified = staged with { Phase = complete };
            journal.Save(verified, staged);
            return With(success, verified);
        }, staged);
    }

    private static StartupResult With(StartupStatus status, StartupJournalEntry entry) => new(status, Backup: entry.Backup);

    private static StartupResult Report(Func<StartupResult> run, StartupJournalEntry? staged = null)
    {
        try { return run(); }
        catch (StartupRegistryException ex)
        {
            return new(staged is null ? StartupStatus.RegistryUnavailable : StartupStatus.NeedsReview,
                Backup: staged?.Backup, NativeError: ex.Error);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new(staged is null ? StartupStatus.RegistryUnavailable : StartupStatus.NeedsReview, Backup: staged?.Backup);
        }
        catch (JournalBusyException) { return new(StartupStatus.Busy); }
        catch (InvalidDataException) { return new(StartupStatus.InvalidJournal, Backup: staged?.Backup); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(StartupStatus.StorageUnavailable, Backup: staged?.Backup);
        }
    }
}

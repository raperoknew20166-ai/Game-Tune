using System.Collections.Immutable;
using System.Text.Json;

namespace GameTune.Transactions;

// Intentionally has no provider, command runner, or configurable storage path.
public sealed class TransactionPrototype
{
    private readonly FixtureStore _store;
    private readonly ModeledAuthority _authority;
    private readonly FixtureFacts? _facts;
    private readonly Action<Checkpoint, OperationId?>? _checkpoint;
    private readonly Predicate<OperationId>? _fixtureRejectsBeforeWrite;

    public TransactionPrototype(ModeledAuthority authority, FixtureFacts? facts)
        : this(authority, facts, null, null) { }

    internal TransactionPrototype(ModeledAuthority authority, FixtureFacts? facts,
        Action<IoPoint>? beforeIo, Action<Checkpoint, OperationId?>? checkpoint,
        Predicate<OperationId>? fixtureRejectsBeforeWrite = null)
    {
        _authority = authority;
        _facts = facts;
        _checkpoint = checkpoint;
        _fixtureRejectsBeforeWrite = fixtureRejectsBeforeWrite;
        _store = new FixtureStore(authority.Fixture, beforeIo);
    }

    public static FixtureIdentity CreateTemporaryFixture() => FixtureStore.Create();

    public TransactionResult Execute(TransactionRequest? request, ModeledGrant grant)
    {
        if (request is null || !request.IsWellFormed())
            return new(TransactionStatus.InvalidRequest);
        if (request.Fixture != _authority.Fixture || !_authority.Consume(request, grant))
            return new(TransactionStatus.AuthorizationDenied);

        try
        {
            using var writer = _store.Lock();
            var journal = _store.ReadJournal();
            if (!journal.CanAccountFor(_store.ReadState()))
                return new(TransactionStatus.CorruptStorage);
            return request.Command switch
            {
                TransactionCommand.Inspect => Result(TransactionStatus.Inspected, journal),
                TransactionCommand.Apply => Apply(journal, request),
                TransactionCommand.Reconcile => Describe(Reconcile(journal)),
                TransactionCommand.Rollback => Rollback(journal, request.TransactionId!.Value),
                _ => new(TransactionStatus.InvalidRequest)
            };
        }
        catch (FixtureBusyException) { return new(TransactionStatus.Busy); }
        catch (UnsafeFixtureException) { return new(TransactionStatus.UnsafeStorage); }
        catch (InvalidDataException) { return new(TransactionStatus.CorruptStorage); }
        catch (JsonException) { return new(TransactionStatus.CorruptStorage); }
        catch (UnauthorizedAccessException) { return new(TransactionStatus.StorageDenied); }
        catch (FileNotFoundException) { return new(TransactionStatus.MissingStorage); }
        catch (DirectoryNotFoundException) { return new(TransactionStatus.MissingStorage); }
        catch (IOException error) when ((error.HResult & 0xffff) is 39 or 112)
        { return new(TransactionStatus.StorageFull); }
        catch (IOException) { return new(TransactionStatus.StorageUnavailable); }
    }

    private TransactionResult Apply(Journal journal, TransactionRequest request)
    {
        if (journal.Active?.Phase is not (null or TransactionPhase.RolledBack or TransactionPhase.NoChange))
            return Result(TransactionStatus.Blocked, journal);

        var ordered = request.Operations.OrderBy(operation => OperationRegistry.Find(operation.Operation)!.Order);
        var state = _store.ReadState();
        var entries = ImmutableArray.CreateBuilder<Entry>();
        foreach (var operation in ordered)
        {
            var rule = OperationRegistry.Find(operation.Operation)!;
            if (!CanApply(rule))
                return Result(TransactionStatus.Incompatible, journal);

            var before = state.Get(operation.Operation);
            if (before.Value == operation.Target)
                continue;
            if (before.Revision > long.MaxValue - 2)
                return Result(TransactionStatus.Incompatible, journal);

            entries.Add(new(rule.Id, rule.Version, rule.Verification, before, operation.Target, EntryProgress.Planned));
        }

        if (entries.Count == 0)
            return new(TransactionStatus.NoChange);

        journal = Save(journal, new(Guid.NewGuid(), state.LastMutation, TransactionPhase.Applying, entries.ToImmutable()));
        At(Checkpoint.Prepared);
        for (var i = 0; i < entries.Count; i++)
        {
            var active = journal.Active!;
            var entry = active.Entries[i];
            journal = Advance(journal, i, EntryProgress.WriteIntent);
            At(Checkpoint.WriteIntent, entry.Operation);

            if (_fixtureRejectsBeforeWrite?.Invoke(entry.Operation) == true)
                return HandleKnownRejection(journal, request.CompensateOnKnownRejection);

            var after = entry.After(active.Id);
            if (!_store.CompareExchange(entry.Operation, entry.Before, after))
                return Review(journal);
            At(Checkpoint.ForwardWrite, entry.Operation);
            if (_store.ReadState().Get(entry.Operation) != after)
                return Review(journal);
            journal = Advance(journal, i, EntryProgress.Applied);
            At(Checkpoint.ForwardVerified, entry.Operation);
        }

        var final = journal.Active!;
        var verification = _store.ReadState();
        if (final.Entries.Any(entry => verification.Get(entry.Operation) != entry.After(final.Id)))
            return Review(journal);

        return Describe(Save(journal, final with { Phase = TransactionPhase.Verified }));
    }

    private TransactionResult HandleKnownRejection(Journal journal, bool compensate)
    {
        // Only the fixture's explicit no-write verdict can reach this path. I/O errors and CAS drift cannot.
        journal = Reconcile(journal);
        if (journal.Active!.Phase == TransactionPhase.NeedsReview)
            return Describe(journal);
        if (journal.Active.Phase != TransactionPhase.RecoveryAvailable || !compensate)
            return Result(TransactionStatus.ApplyRejected, journal);

        var result = Rollback(journal, journal.Active.Id);
        return result.Status == TransactionStatus.RolledBack
            ? result with { Status = TransactionStatus.Compensated }
            : result;
    }

    private TransactionResult Rollback(Journal journal, Guid id)
    {
        if (journal.Active is not { } active || active.Id != id)
            return Result(TransactionStatus.NotCurrent, journal);
        if (active.Phase is TransactionPhase.RolledBack or TransactionPhase.NoChange or TransactionPhase.NeedsReview)
            return Describe(journal);
        if (active.Entries.Any(entry => !CanRestore(OperationRegistry.Find(entry.Operation)!)))
            return Result(TransactionStatus.Incompatible, journal);

        journal = Reconcile(journal);
        active = journal.Active!;
        if (active.Phase is not (TransactionPhase.Verified or TransactionPhase.RecoveryAvailable or TransactionPhase.RollingBack))
            return Describe(journal);
        if (active.Phase != TransactionPhase.RollingBack)
            journal = Save(journal, active with { Phase = TransactionPhase.RollingBack });

        for (var i = active.Entries.Length - 1; i >= 0; i--)
        {
            var entry = journal.Active!.Entries[i];
            if (entry.Progress is EntryProgress.Unchanged or EntryProgress.Restored)
                continue;
            if (entry.Progress != EntryProgress.RollbackIntent)
            {
                journal = Advance(journal, i, EntryProgress.RollbackIntent);
                At(Checkpoint.RollbackIntent, entry.Operation);
            }

            var restored = entry.Restored(id);
            if (!_store.CompareExchange(entry.Operation, entry.After(id), restored))
                return Review(journal);
            At(Checkpoint.InverseWrite, entry.Operation);
            if (_store.ReadState().Get(entry.Operation) != restored)
                return Review(journal);
            journal = Advance(journal, i, EntryProgress.Restored);
            At(Checkpoint.InverseVerified, entry.Operation);
        }

        return Describe(Reconcile(journal));
    }

    private Journal Reconcile(Journal journal)
    {
        if (journal.Active is not { } active ||
            active.Phase is TransactionPhase.NeedsReview or TransactionPhase.NoChange or TransactionPhase.RolledBack)
            return journal;

        var state = _store.ReadState();
        if (!journal.CanAccountFor(state))
            throw new InvalidDataException();
        var entries = active.Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var current = state.Get(entry.Operation);
            var observed = entry.Progress switch
            {
                EntryProgress.Planned or EntryProgress.Unchanged when current == entry.Before => EntryProgress.Unchanged,
                EntryProgress.WriteIntent when current == entry.Before => EntryProgress.Unchanged,
                EntryProgress.WriteIntent or EntryProgress.Applied when current == entry.After(active.Id) => EntryProgress.Applied,
                EntryProgress.RollbackIntent when current == entry.After(active.Id) => EntryProgress.RollbackIntent,
                EntryProgress.RollbackIntent or EntryProgress.Restored when current == entry.Restored(active.Id) => EntryProgress.Restored,
                _ => (EntryProgress?)null
            };
            if (observed is null)
                return Save(journal, active with { Phase = TransactionPhase.NeedsReview });
            if (observed != entry.Progress)
                entries = entries.SetItem(i, entry with { Progress = observed.Value });
        }

        var phase = active.Phase switch
        {
            TransactionPhase.Applying when entries.Any(entry => entry.Progress == EntryProgress.Applied)
                => TransactionPhase.RecoveryAvailable,
            TransactionPhase.Applying => TransactionPhase.NoChange,
            TransactionPhase.RollingBack when entries.All(entry => entry.Progress is EntryProgress.Restored or EntryProgress.Unchanged)
                => TransactionPhase.RolledBack,
            _ => active.Phase
        };
        if (phase == active.Phase && entries == active.Entries)
            return journal;

        var reconciled = active with { Phase = phase, Entries = entries };
        if (!(journal with { Active = reconciled }).CanAccountFor(state))
            throw new InvalidDataException();
        return Save(journal, reconciled);
    }

    private bool CanApply(OperationRule rule) =>
        _facts is not null && !rule.RequiresReboot && rule.Verification == VerificationMethod.ExactStampedReadBack &&
        rule.Compatibility.AllowsApply(_facts);

    private bool CanRestore(OperationRule rule) =>
        _facts is not null && !rule.RequiresReboot && rule.Verification == VerificationMethod.ExactStampedReadBack &&
        rule.Compatibility.AllowsInverse(_facts);

    private Journal Save(Journal journal, TransactionRecord transaction)
    {
        var updated = journal with { Active = transaction };
        _store.WriteJournal(updated);
        return updated;
    }

    private Journal Advance(Journal journal, int index, EntryProgress progress)
    {
        var active = journal.Active!;
        return Save(journal, active with { Entries = active.Entries.SetItem(index, active.Entries[index] with { Progress = progress }) });
    }

    private TransactionResult Review(Journal journal) =>
        Describe(Save(journal, journal.Active! with { Phase = TransactionPhase.NeedsReview }));

    private void At(Checkpoint checkpoint, OperationId? operation = null) => _checkpoint?.Invoke(checkpoint, operation);

    private static TransactionResult Describe(Journal journal) => Result(journal.Active?.Phase switch
    {
        null => TransactionStatus.Ready,
        TransactionPhase.Verified => TransactionStatus.Verified,
        TransactionPhase.RecoveryAvailable => TransactionStatus.RecoveryAvailable,
        TransactionPhase.RollingBack => TransactionStatus.RollbackPending,
        TransactionPhase.RolledBack => TransactionStatus.RolledBack,
        TransactionPhase.NoChange => TransactionStatus.NoChange,
        TransactionPhase.NeedsReview => TransactionStatus.NeedsReview,
        _ => TransactionStatus.Blocked
    }, journal);

    private static TransactionResult Result(TransactionStatus status, Journal journal) =>
        new(status, journal.Active?.Id, journal.Active?.Phase);
}

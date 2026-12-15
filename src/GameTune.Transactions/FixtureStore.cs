using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace GameTune.Transactions;

internal enum EntryProgress { Planned = 1, WriteIntent, Applied, Unchanged, RollbackIntent, Restored }
internal enum IoPoint { Lock, ReadJournal, WriteJournal, ReadState, WriteState }
internal enum Checkpoint { Prepared, WriteIntent, ForwardWrite, ForwardVerified, RollbackIntent, InverseWrite, InverseVerified }

internal readonly record struct SlotImage(MockValue Value, long Revision, Guid Writer)
{
    public SlotImage Next(MockValue value, Guid writer) => new(value, checked(Revision + 1), writer);

    public bool IsValid(OperationRule rule) =>
        rule.SupportsImage(Value) && Revision >= 0 &&
        (Revision == 0 ? Writer == Guid.Empty && Value == MockValue.Missing : Writer != Guid.Empty);
}

internal sealed record FixtureState(
    FixtureIdentity Fixture, Guid LastMutation, SlotImage FramePacing, SlotImage BackgroundWork)
{
    public SlotImage Get(OperationId id) => id switch
    {
        OperationId.FramePacing => FramePacing,
        OperationId.BackgroundWork => BackgroundWork,
        _ => throw new InvalidDataException()
    };

    public FixtureState With(OperationId id, SlotImage image) => id switch
    {
        OperationId.FramePacing => this with { FramePacing = image },
        OperationId.BackgroundWork => this with { BackgroundWork = image },
        _ => throw new InvalidDataException()
    };

    public bool IsValid(FixtureIdentity fixture) =>
        Fixture == fixture && OperationRegistry.Rules.All(rule => Get(rule.Id).IsValid(rule));
}

internal sealed record Entry(
    OperationId Operation, int RuleVersion, VerificationMethod Verification, SlotImage Before,
    MockValue Target, EntryProgress Progress)
{
    public SlotImage After(Guid id) => Before.Next(Target, id);
    public SlotImage Restored(Guid id) => After(id).Next(Before.Value, id);

    public bool IsValid(Guid id) =>
        OperationRegistry.Find(Operation) is { } rule && RuleVersion == rule.Version &&
        Verification == rule.Verification && rule.Targets.Contains(Target) &&
        Before.IsValid(rule) && Before.Value != Target && Before.Writer != id &&
        Before.Revision <= long.MaxValue - 2 && Enum.IsDefined(Progress);
}

internal sealed record TransactionRecord(Guid Id, Guid PriorMutation, TransactionPhase Phase, ImmutableArray<Entry> Entries)
{
    public bool IsValid()
    {
        if (Id == Guid.Empty || Id == PriorMutation || Entries.IsDefaultOrEmpty || Entries.Length > OperationRegistry.Rules.Length ||
            Entries.Any(entry => entry is null || !entry.IsValid(Id)))
            return false;

        var rules = Entries.Select(entry => OperationRegistry.Find(entry.Operation)!.Order);
        if (!rules.SequenceEqual(rules.Distinct().Order()))
            return false;

        return Phase switch
        {
            TransactionPhase.Applying => Ordered(EntryProgress.Applied, EntryProgress.WriteIntent, EntryProgress.Planned) &&
                Count(EntryProgress.WriteIntent) <= 1,
            TransactionPhase.Verified => Count(EntryProgress.Applied) == Entries.Length,
            TransactionPhase.RecoveryAvailable => Count(EntryProgress.Applied) > 0 &&
                Ordered(EntryProgress.Applied, EntryProgress.Unchanged),
            TransactionPhase.RollingBack => Ordered(EntryProgress.Applied, EntryProgress.RollbackIntent,
                EntryProgress.Restored, EntryProgress.Unchanged) && Count(EntryProgress.RollbackIntent) <= 1 &&
                Count(EntryProgress.Applied) + Count(EntryProgress.RollbackIntent) + Count(EntryProgress.Restored) > 0,
            TransactionPhase.RolledBack => Count(EntryProgress.Restored) > 0 &&
                Ordered(EntryProgress.Restored, EntryProgress.Unchanged),
            TransactionPhase.NoChange => Count(EntryProgress.Unchanged) == Entries.Length,
            TransactionPhase.NeedsReview => (this with { Phase = TransactionPhase.Applying }).IsValid() ||
                (this with { Phase = TransactionPhase.RecoveryAvailable }).IsValid() ||
                (this with { Phase = TransactionPhase.RollingBack }).IsValid(),
            _ => false
        };
    }

    private int Count(EntryProgress progress) => Entries.Count(entry => entry.Progress == progress);

    private bool Ordered(params EntryProgress[] states)
    {
        var previous = 0;
        foreach (var entry in Entries)
        {
            var index = Array.IndexOf(states, entry.Progress);
            if (index < previous)
                return false;
            previous = index;
        }
        return true;
    }
}

internal sealed record Journal(FixtureIdentity Fixture, TransactionRecord? Active)
{
    public bool IsValid(FixtureIdentity fixture) => Fixture == fixture && (Active is null || Active.IsValid());

    public bool CanAccountFor(FixtureState state)
    {
        if (Active is not { } active)
            return state.LastMutation == Guid.Empty;

        return active.Phase switch
        {
            TransactionPhase.NoChange => state.LastMutation == active.PriorMutation &&
                active.Entries.All(entry => IsAtOrAfter(state.Get(entry.Operation), entry.Before)),
            TransactionPhase.RolledBack => state.LastMutation == active.Id &&
                active.Entries.All(entry => IsAtOrAfter(state.Get(entry.Operation),
                    entry.Progress == EntryProgress.Restored ? entry.Restored(active.Id) : entry.Before)),
            TransactionPhase.Verified or TransactionPhase.RollingBack or TransactionPhase.RecoveryAvailable =>
                state.LastMutation == active.Id,
            TransactionPhase.Applying when active.Entries.Any(entry => entry.Progress == EntryProgress.Applied) =>
                state.LastMutation == active.Id,
            TransactionPhase.Applying when active.Entries.All(entry => entry.Progress == EntryProgress.Planned) =>
                state.LastMutation == active.PriorMutation,
            _ => state.LastMutation == active.Id || state.LastMutation == active.PriorMutation
        };
    }

    private static bool IsAtOrAfter(SlotImage current, SlotImage recorded) =>
        current == recorded || current.Revision > recorded.Revision;
}

internal sealed class FixtureStore(FixtureIdentity identity, Action<IoPoint>? beforeIo = null)
{
    private const int MaximumBytes = 8192;
    private const int DigestBytes = 32;
    private static ReadOnlySpan<byte> Header => "GT-FIXTURE-1\n"u8;

    internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"GameTune.Transactions-{identity.ScopeId:N}");
    internal string JournalPath => Path.Combine(Root, "journal.bin");
    internal string StatePath => Path.Combine(Root, "fixture.bin");
    private string LockPath => Path.Combine(Root, "writer.lock");

    public static FixtureIdentity Create()
    {
        var identity = new FixtureIdentity(Guid.NewGuid(), Guid.NewGuid());
        var store = new FixtureStore(identity);
        Directory.CreateDirectory(store.Root);
        CheckPath(store.Root, directory: true);
        using var writer = new FileStream(store.LockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        store.Write(store.StatePath, new FixtureState(identity, Guid.Empty, default, default), initializing: true);
        store.Write(store.JournalPath, new Journal(identity, null), initializing: true);
        return identity;
    }

    public FileStream Lock()
    {
        beforeIo?.Invoke(IoPoint.Lock);
        CheckPath(Root, directory: true);
        CheckPath(LockPath);
        try
        {
            return new FileStream(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new FixtureBusyException();
        }
    }

    public Journal ReadJournal()
    {
        beforeIo?.Invoke(IoPoint.ReadJournal);
        return Read<Journal>(JournalPath, journal => journal.IsValid(identity));
    }

    public FixtureState ReadState()
    {
        beforeIo?.Invoke(IoPoint.ReadState);
        return Read<FixtureState>(StatePath, state => state.IsValid(identity));
    }

    public void WriteJournal(Journal journal)
    {
        if (!journal.IsValid(identity))
            throw new InvalidDataException();
        beforeIo?.Invoke(IoPoint.WriteJournal);
        Write(JournalPath, journal);
    }

    public void WriteState(FixtureState state)
    {
        if (!state.IsValid(identity))
            throw new InvalidDataException();
        beforeIo?.Invoke(IoPoint.WriteState);
        Write(StatePath, state);
    }

    // Callers hold the fixture writer lock across the compare and the atomic replacement.
    public bool CompareExchange(OperationId operation, SlotImage expected, SlotImage desired)
    {
        var state = ReadState();
        if (state.Get(operation) != expected)
            return false;
        WriteState(state.With(operation, desired) with { LastMutation = desired.Writer });
        return true;
    }

    private static T Read<T>(string path, Func<T, bool> isValid)
    {
        CheckPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var prefix = Header.Length + DigestBytes;
        var length = stream.Length;
        if (length <= prefix || length > MaximumBytes)
            throw new InvalidDataException();

        var bytes = new byte[(int)length];
        try
        {
            stream.ReadExactly(bytes);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException();
        }
        var payload = bytes.AsSpan(prefix);
        if (stream.ReadByte() != -1 || !bytes.AsSpan(0, Header.Length).SequenceEqual(Header) ||
            !bytes.AsSpan(Header.Length, DigestBytes).SequenceEqual(SHA256.HashData(payload)))
            throw new InvalidDataException();

        var value = JsonSerializer.Deserialize<T>(payload);
        // Reject unknown, missing, or duplicate fields even if the checksum is valid.
        if (value is null || !isValid(value) || !payload.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value)))
            throw new InvalidDataException();
        return value;
    }

    private void Write<T>(string path, T value, bool initializing = false)
    {
        CheckPath(Root, directory: true);
        if (!initializing)
            CheckPath(path);

        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (Header.Length + DigestBytes + payload.Length > MaximumBytes)
            throw new InvalidDataException();

        var staging = Path.Combine(Root, $"stage-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                created = true;
                stream.Write(Header);
                stream.Write(SHA256.HashData(payload));
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            if (!initializing)
                CheckPath(path);
            // Same-directory replacement. Tested for process interruption, not VM power loss.
            File.Move(staging, path, overwrite: !initializing);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(staging); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void CheckPath(string path, bool directory = false)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            directory != attributes.HasFlag(FileAttributes.Directory))
            throw new UnsafeFixtureException();
    }
}

internal sealed class FixtureBusyException : IOException;
internal sealed class UnsafeFixtureException : IOException;

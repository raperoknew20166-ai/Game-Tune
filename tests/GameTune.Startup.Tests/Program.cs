using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GameTune.Startup;

var cases = new (string Name, Action Run)[]
{
    ("native adapter absent from the default assembly", DefaultGate),
    ("exact REG_SZ round trip", () => RoundTrip(StartupStringKind.String)),
    ("exact REG_EXPAND_SZ round trip", () => RoundTrip(StartupStringKind.ExpandString)),
    ("missing key and missing value are distinct", Missing),
    ("unsupported types, strings and malformed encodings", Unsupported),
    ("scope, stale approval and backup ID are checked", Approval),
    ("restore does not touch occupied values or a missing key", Occupied),
    ("concurrent replacement before transactional staging", ReplacementBeforeStage),
    ("concurrent replacement after transactional staging", ReplacementAfterStage),
    ("concurrent replacement during disable", DisableRace),
    ("journal failure prevents a transaction", PrewriteFailure),
    ("unverified disable is preserved without replay", InterruptedDisable),
    ("read-back mismatch preserves the prepared backup", ReadbackDrift),
    ("unverified restore is preserved without replay", InterruptedRestore),
    ("blocked backup finalization preserves the original", FinalizationFailure),
    ("corrupt, forged out-of-policy and foreign journals fail closed", InvalidJournals),
    ("journal hard links are refused", HardLink),
    ("single writer and read-only inspection", JournalLease)
};

var failed = 0;
foreach (var (name, run) in cases)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {name}: {ex}"); }
}
Console.WriteLine($"{cases.Length - failed}/{cases.Length} isolated startup fixtures passed. No native registry adapter was exercised.");
return failed == 0 ? 0 : 1;

static void DefaultGate()
{
    Equal(false, StartupVmTrial.NativeIncluded);
    Equal<Type?>(null, typeof(StartupVmTrial).Assembly.GetType("GameTune.Startup.WindowsRunSlot"));
    const StartupScope attested = StartupScope.ExplicitlyAuthorizedDisposableVm;
    Equal(StartupStatus.NotEnabled, StartupVmTrial.Inspect(attested).Status);
    Equal(StartupStatus.NotEnabled, StartupVmTrial.ReadBackup(attested).Status);
    Equal(StartupStatus.NotEnabled, StartupVmTrial.Disable(attested, null).Status);
    Equal(StartupStatus.NotEnabled, StartupVmTrial.Restore(attested, Guid.NewGuid()).Status);
}

static void RoundTrip(StartupStringKind kind)
{
    using var fixture = new Fixture(kind);
    Equal(StartupStatus.NoBackup, fixture.Trial.ReadBackup().Status);
    Equal(false, Directory.Exists(fixture.DirectoryPath));
    var approval = fixture.Approval();
    Equal(kind, approval.Kind);
    Equal(Fixture.RawText, approval.RawText);
    fixture.Slot.BeforeStage = () =>
    {
        Equal(StartupPhase.Prepared, fixture.Reopen().ReadBackup().Backup!.Phase);
        Equal(fixture.Original, fixture.Slot.Current);
    };
    var disabled = fixture.Trial.Disable(approval);
    Equal(StartupStatus.Disabled, disabled.Status);
    Equal(SlotImage.Absent, fixture.Slot.Current);
    Equal(new StartupBackup(disabled.Backup!.Id, StartupPhase.Disabled, kind), fixture.Reopen().ReadBackup().Backup);

    fixture.Slot.BeforeStage = () =>
    {
        Equal(StartupPhase.Restoring, fixture.Reopen().ReadBackup().Backup!.Phase);
        Equal(SlotImage.Absent, fixture.Slot.Current);
    };
    var reopened = fixture.Reopen();
    Equal(StartupStatus.Restored, reopened.Restore(disabled.Backup.Id).Status);
    Equal(fixture.Original, fixture.Slot.Current);
    Equal(StartupPhase.Restored, fixture.Reopen().ReadBackup().Backup!.Phase);
    fixture.Slot.Current = SlotImage.Absent;
    Equal(StartupStatus.AlreadyRestored, reopened.Restore(disabled.Backup.Id).Status);
    Equal(StartupStatus.BackupExists, reopened.Disable(approval).Status);
    Equal(2, fixture.Slot.Writes);
}

static void Missing()
{
    using var fixture = new Fixture();
    fixture.Slot.Current = SlotImage.MissingKey;
    Equal(StartupStatus.KeyMissing, fixture.Trial.Inspect().Status);
    fixture.Slot.Current = SlotImage.Absent;
    Equal(StartupStatus.ValueMissing, fixture.Trial.Inspect().Status);
    Equal(StartupStatus.NoBackup, fixture.Trial.Restore(Guid.NewGuid()).Status);
    Equal(false, Directory.Exists(fixture.DirectoryPath));
    Equal(0, fixture.Slot.Writes);
}

static void Unsupported()
{
    using var fixture = new Fixture();
    var original = fixture.Original.Image!;
    foreach (var value in new StartupImage?[]
    {
        original with { Type = 4 }, original with { RawHex = original.RawHex[..^4] },
        original with { RawHex = original.RawHex + "0000" }, original with { RawHex = "00" },
        Fixture.Image(StartupStringKind.ExpandString, "\"%SystemRoot%\\System32\\fixture.exe\""),
        Fixture.Image(StartupStringKind.String, Fixture.RawText + " /arguments"), null
    })
    {
        fixture.Slot.Current = SlotImage.Present(value);
        var inspected = fixture.Trial.Inspect();
        Equal(StartupStatus.UnsupportedValue, inspected.Status);
        Equal<StartupEntryApproval?>(null, inspected.Entry);
        Equal(StartupStatus.ApprovalRequired, fixture.Trial.Disable(inspected.Entry).Status);
    }

    Equal(false, Directory.Exists(fixture.DirectoryPath));
    Equal(0, fixture.Slot.Writes);
}

static void Approval()
{
    using var fixture = new Fixture();
    using var foreign = new Fixture(owner: "synthetic-other-owner");
    Equal(StartupStatus.ApprovalRequired, fixture.Trial.Disable(foreign.Approval()).Status);
    Equal(false, Directory.Exists(fixture.DirectoryPath));
    var approval = fixture.Approval();
    fixture.Slot.Current = SlotImage.Present(fixture.Original.Image! with { Type = 2 });
    Equal(StartupStatus.Conflict, fixture.Trial.Disable(approval).Status);
    Equal(StartupStatus.NoBackup, fixture.Trial.ReadBackup().Status);
    fixture.Slot.Current = fixture.Original;
    fixture.Disable();
    Equal(StartupStatus.ApprovalRequired, fixture.Trial.Restore(Guid.Empty).Status);
    Equal(StartupStatus.ApprovalRequired, fixture.Trial.Restore(Guid.NewGuid()).Status);
    Equal(1, fixture.Slot.Writes);
}

static void Occupied()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    foreach (var occupied in new[] { Fixture.Replacement, fixture.Original, SlotImage.Present(null), SlotImage.MissingKey })
    {
        fixture.Slot.Current = occupied;
        Equal(StartupStatus.Conflict, fixture.Reopen().Restore(id).Status);
        Equal(occupied, fixture.Slot.Current);
        Equal(StartupPhase.Disabled, fixture.Trial.ReadBackup().Backup!.Phase);
    }
    Equal(1, fixture.Slot.Writes);
}

static void ReplacementBeforeStage()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    fixture.Slot.BeforeStage = () => fixture.Slot.Current = Fixture.Replacement;
    Equal(StartupStatus.Conflict, fixture.Trial.Restore(id).Status);
    Equal(Fixture.Replacement, fixture.Slot.Current);
    Equal(1, fixture.Slot.Writes);
    Equal(StartupPhase.Restoring, fixture.Reopen().ReadBackup().Backup!.Phase);
}

static void ReplacementAfterStage()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    fixture.Slot.BeforeCommit = () => fixture.Slot.Current = Fixture.Replacement;
    Equal(StartupStatus.Conflict, fixture.Trial.Restore(id).Status);
    Equal(Fixture.Replacement, fixture.Slot.Current);
    Equal(1, fixture.Slot.Writes);
}

static void DisableRace()
{
    using var fixture = new Fixture();
    var approval = fixture.Approval();
    fixture.Slot.BeforeStage = () => fixture.Slot.Current = Fixture.Replacement;
    var result = fixture.Trial.Disable(approval);
    Equal(StartupStatus.Conflict, result.Status);
    Equal(StartupPhase.Prepared, result.Backup!.Phase);
    Equal(Fixture.Replacement, fixture.Slot.Current);
    Equal(0, fixture.Slot.Writes);
}

static void PrewriteFailure()
{
    using var fixture = new Fixture();
    var trial = fixture.Reopen(failSave: StartupPhase.Prepared);
    Equal(StartupStatus.StorageUnavailable, trial.Disable(fixture.Approval()).Status);
    Equal(0, fixture.Slot.Writes);
    Equal(StartupStatus.NoBackup, fixture.Trial.ReadBackup().Status);
    var id = fixture.Disable();
    Equal(StartupStatus.StorageUnavailable, fixture.Reopen(failSave: StartupPhase.Restoring).Restore(id).Status);
    Equal(1, fixture.Slot.Writes);
    Equal(StartupPhase.Disabled, fixture.Trial.ReadBackup().Backup!.Phase);
}

static void InterruptedDisable()
{
    using var fixture = new Fixture();
    fixture.Slot.AfterCommit = () => throw new StartupRegistryException(5);
    var result = fixture.Trial.Disable(fixture.Approval());
    Equal(StartupStatus.NeedsReview, result.Status);
    Equal<int?>(5, result.NativeError);
    Equal(SlotImage.Absent, fixture.Slot.Current);
    var restarted = fixture.Reopen();
    Equal(StartupPhase.Prepared, restarted.ReadBackup().Backup!.Phase);
    Equal(StartupStatus.NeedsReview, restarted.Restore(result.Backup!.Id).Status);
    Equal(1, fixture.Slot.Writes);
}

static void ReadbackDrift()
{
    using var fixture = new Fixture();
    fixture.Slot.AfterCommit = () => fixture.Slot.Current = Fixture.Replacement;
    var result = fixture.Trial.Disable(fixture.Approval());
    Equal(StartupStatus.NeedsReview, result.Status);
    Equal(Fixture.Replacement, fixture.Slot.Current);
    Equal(StartupPhase.Prepared, fixture.Trial.ReadBackup().Backup!.Phase);
}

static void InterruptedRestore()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    fixture.Slot.AfterCommit = () => throw new StartupRegistryException(5);
    Equal(StartupStatus.NeedsReview, fixture.Trial.Restore(id).Status);
    Equal(fixture.Original, fixture.Slot.Current);
    var restarted = fixture.Reopen();
    Equal(StartupPhase.Restoring, restarted.ReadBackup().Backup!.Phase);
    fixture.Slot.Current = SlotImage.Absent;
    Equal(StartupStatus.NeedsReview, restarted.Restore(id).Status);
    Equal(2, fixture.Slot.Writes);
}

static void FinalizationFailure()
{
    using var fixture = new Fixture();
    var outcome = fixture.Reopen(failSave: StartupPhase.Disabled).Disable(fixture.Approval());
    Equal(StartupStatus.StorageUnavailable, outcome.Status);
    Equal(SlotImage.Absent, fixture.Slot.Current);
    Equal(StartupPhase.Prepared, fixture.Reopen().ReadBackup().Backup!.Phase);
    Equal(StartupStatus.NeedsReview, fixture.Reopen().Restore(outcome.Backup!.Id).Status);
}

static void InvalidJournals()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    var bytes = File.ReadAllBytes(fixture.JournalPath);
    Equal(StartupStatus.InvalidJournal, fixture.Reopen(owner: "other-synthetic-owner").Restore(id).Status);
    foreach (var bad in new[] { bytes[..^1], [.. bytes, (byte)0], new byte[700] })
    {
        File.WriteAllBytes(fixture.JournalPath, bad);
        Equal(StartupStatus.InvalidJournal, fixture.Trial.Restore(id).Status);
    }

    foreach (var (index, xor) in new[] { (0, 0x01), (40, 0x80), (56, 0x80), (57, 0x40), (58, 0x01), (60, 0x01) })
    {
        var corrupt = (byte[])bytes.Clone();
        corrupt[index] ^= (byte)xor;
        File.WriteAllBytes(fixture.JournalPath, corrupt);
        Equal(StartupStatus.InvalidJournal, fixture.Trial.ReadBackup().Status);
        SHA256.HashData(corrupt.AsSpan(0, corrupt.Length - 32), corrupt.AsSpan(corrupt.Length - 32));
        File.WriteAllBytes(fixture.JournalPath, corrupt);
        Equal(index == 40 ? StartupStatus.ApprovalRequired : StartupStatus.InvalidJournal, fixture.Trial.Restore(id).Status);
    }

    var emptyId = (byte[])bytes.Clone();
    emptyId.AsSpan(40, 16).Clear();
    SHA256.HashData(emptyId.AsSpan(0, emptyId.Length - 32), emptyId.AsSpan(emptyId.Length - 32));
    File.WriteAllBytes(fixture.JournalPath, emptyId);
    Equal(StartupStatus.InvalidJournal, fixture.Trial.Restore(id).Status);

    Equal(1, fixture.Slot.Writes);
}

static void HardLink()
{
    using var fixture = new Fixture();
    var id = fixture.Disable();
    var alias = Path.Combine(fixture.DirectoryPath, "journal-alias");
    Equal(true, FixtureFiles.CreateHardLinkW(alias, fixture.JournalPath, 0));
    Equal(StartupStatus.InvalidJournal, fixture.Trial.Restore(id).Status);
    Equal(1, fixture.Slot.Writes);
}

static void JournalLease()
{
    using var fixture = new Fixture();
    var approval = fixture.Approval();
    using (var held = StartupJournal.Open(fixture.DirectoryPath, fixture.Policy, JournalAccess.Disable))
    {
        Equal(StartupStatus.Busy, fixture.Trial.Disable(approval).Status);
        Equal(StartupStatus.NoBackup, fixture.Trial.ReadBackup().Status);
    }
    Equal(0, fixture.Slot.Writes);
    fixture.Disable();
    Equal(1, fixture.Slot.Writes);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

internal sealed class Fixture : IDisposable
{
    internal const string RawText = "\"X:\\SyntheticOS\\System32\\fixture.exe\"";
    internal static SlotImage Replacement => SlotImage.Present(Image(StartupStringKind.String, "synthetic replacement"));
    private readonly DirectoryInfo _parent = Directory.CreateTempSubdirectory("gt-startup-fixture-");

    internal Fixture(StartupStringKind kind = StartupStringKind.String, string owner = "synthetic-owner")
    {
        Policy = new(owner, RawText);
        Original = SlotImage.Present(Image(kind, RawText));
        Slot = new(Original);
        Trial = Reopen();
    }

    internal StartupPolicy Policy { get; }
    internal SlotImage Original { get; }
    internal FakeSlot Slot { get; }
    internal StartupTrial Trial { get; }
    internal string DirectoryPath => Path.Combine(_parent.FullName, "trial");
    internal string JournalPath => Path.Combine(DirectoryPath, StartupJournal.FileName);

    internal static StartupImage Image(StartupStringKind kind, string text) =>
        new((uint)kind, Convert.ToHexString(Encoding.Unicode.GetBytes(text + '\0')));

    internal StartupTrial Reopen(string? owner = null, StartupPhase? failSave = null)
    {
        var policy = owner is null ? Policy : new StartupPolicy(owner, RawText);
        return new(policy, Slot, access =>
        {
            var journal = StartupJournal.Open(DirectoryPath, policy, access);
            return journal is not null && failSave is { } phase ? new FailingJournal(journal, phase) : journal;
        });
    }

    internal StartupEntryApproval Approval() => Trial.Inspect().Entry ?? throw new InvalidOperationException("No fixture approval.");

    internal Guid Disable()
    {
        var result = Trial.Disable(Approval());
        return result.Status == StartupStatus.Disabled ? result.Backup!.Id
            : throw new InvalidOperationException($"Fixture disable failed: {result.Status}.");
    }

    public void Dispose()
    {
        if (Directory.Exists(DirectoryPath))
        {
            foreach (var file in Directory.EnumerateFiles(DirectoryPath))
                File.Delete(file);
            Directory.Delete(DirectoryPath);
        }
        _parent.Delete();
    }

    private sealed class FailingJournal(IStartupJournal inner, StartupPhase fail) : IStartupJournal
    {
        public StartupJournalEntry? Read() => inner.Read();
        public void Save(StartupJournalEntry entry, StartupJournalEntry? expected)
        {
            if (entry.Phase == fail)
                throw new IOException("Synthetic journal write failure.");
            inner.Save(entry, expected);
        }
        public void Dispose() => inner.Dispose();
    }
}

internal sealed class FakeSlot(SlotImage initial) : IStartupSlot
{
    internal SlotImage Current { get; set; } = initial;
    internal int Writes { get; private set; }
    internal Action? BeforeStage { get; set; }
    internal Action? BeforeCommit { get; set; }
    internal Action? AfterCommit { get; set; }
    public SlotImage Read() => Current;
    public bool CompareExchange(SlotImage expected, SlotImage replacement) => StartupExchange.Try(new Mutation(this), expected, replacement);

    private sealed class Mutation(FakeSlot slot) : IStagedStartupMutation
    {
        private SlotImage? _staged;
        private SlotImage _committedAtStage;

        public SlotImage ReadCommitted() => slot.Current;
        public SlotImage ReadStaged() => _staged ?? slot.Current;

        public bool Stage(SlotImage replacement)
        {
            slot.BeforeStage?.Invoke();
            _committedAtStage = slot.Current;
            _staged = replacement;
            return true;
        }

        public bool Commit()
        {
            slot.BeforeCommit?.Invoke();
            if (_committedAtStage != slot.Current || _staged is not { } replacement)
                return false;
            slot.Current = replacement;
            slot.Writes++;
            slot.AfterCommit?.Invoke();
            return true;
        }
    }
}

internal static class FixtureFiles
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateHardLinkW(string newName, string existingName, nint security);
}

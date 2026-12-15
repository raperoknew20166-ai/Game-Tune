using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GameTune.Transactions;

internal static class Program
{
    private const ModeledPermissions All = ModeledPermissions.Inspect | ModeledPermissions.Apply |
        ModeledPermissions.Reconcile | ModeledPermissions.Rollback;
    private static readonly FixtureFacts Healthy = new(FixturePlatform.SyntheticWindows, 1,
        FixtureAdapter.SyntheticAdapter, Stable: true, OnExternalPower: true, ConflictPresent: false);
    private static readonly OperationRequest Pace = new(OperationId.FramePacing, MockValue.PacingSteady);
    private static readonly OperationRequest Work = new(OperationId.BackgroundWork, MockValue.WorkQuiet);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 0)
            return RunCrashChild(args);

        var tests = new (string Type, string Name, Action Run)[]
        {
            ("fixture", "closed request allowlist and modeled authorization", Authorization),
            ("fixture", "all prerequisites evaluated before preparing a group", Prerequisites),
            ("fixture", "durable pre-image, ordered write/read-back and reverse rollback", RoundTrip),
            ("fixture", "rollback ignores apply-only instability but still checks identity and rights", InversePrerequisites),
            ("fixture", "certified pre-write rejection compensates only with bound consent and no drift", Compensation),
            ("fixture", "no-op target leaves journal and fixture byte-for-byte unchanged", NoOp),
            ("injected", "disk full at prepare, intent and after a landed write", DiskFull),
            ("injected", "access denied and read-back unavailable after a write", AccessDenied),
            ("injected", "disk full before inverse or after inverse lands", RollbackDiskFull),
            ("fixture", "pre-write and rollback CAS reject drift and preserve third-party writes", Drift),
            ("fixture", "forward and inverse read-back mismatch enter sticky review", ReadBackMismatch),
            ("actual temporary files", "missing, truncated, oversized or corrupt files block new work", BadFiles),
            ("actual temporary files", "checksum-valid foreign, malformed or stale records are rejected", InvalidRecords)
        };

        var failed = 0;
        foreach (var test in tests)
        {
            try
            {
                test.Run();
                Console.WriteLine($"PASS [{test.Type}] {test.Name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL [{test.Type}] {test.Name}: {error}");
            }
        }

        var crashCases = Enum.GetValues<Checkpoint>();
        foreach (var point in crashCases)
        {
            try
            {
                await CrashAndRestart(point);
                Console.WriteLine($"PASS [actual child kill + cross-process contention] {point}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL [actual child kill] {point}: {error}");
            }
        }

        var total = tests.Length + crashCases.Length;
        Console.WriteLine($"{total - failed}/{total} passed. State: temporary fixtures only. " +
            "Authorization: modeled. Disk-full/access-denied errors: injected. No VM power-cut test.");
        return failed == 0 ? 0 : 1;
    }

    private static void Authorization()
    {
        using var fixture = new TestFixture();
        var clock = new TestClock();
        var authority = new ModeledAuthority(fixture.Identity, All) { Clock = clock };
        var probe = new TransactionPrototype(authority, Healthy, _ => throw new IOException(), null);
        var request = fixture.Apply(Pace);
        var wrongOwner = request with { Fixture = fixture.Identity with { OwnerId = Guid.NewGuid() } };
        var wrongScope = request with { Fixture = fixture.Identity with { ScopeId = Guid.NewGuid() } };
        Equal<ModeledGrant?>(null, authority.Authorize(request));
        Equal<ModeledGrant?>(null, new ModeledAuthority(fixture.Identity, ModeledPermissions.Inspect).Authorize(request, true));
        Equal<ModeledGrant?>(null, new ModeledAuthority(fixture.Identity, (ModeledPermissions)255).Authorize(request, true));
        Equal<ModeledGrant?>(null, authority.Authorize(wrongOwner, true));
        Equal<ModeledGrant?>(null, authority.Authorize(wrongScope, true));
        Status(TransactionStatus.InvalidRequest, probe.Execute(null, default));
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(request, default));

        TransactionRequest[] malformed =
        [
            request with { Version = 2 },
            request with { Command = (TransactionCommand)100 },
            request with { TransactionId = Guid.NewGuid() },
            request with { Operations = default },
            request with { Operations = [] },
            fixture.Apply(Pace, Pace),
            fixture.Apply(Pace, Work, Pace),
            fixture.Apply(new((OperationId)99, MockValue.PacingSteady), Work),
            fixture.Apply(new OperationRequest(OperationId.FramePacing, MockValue.WorkQuiet)),
            fixture.Apply(new OperationRequest(OperationId.FramePacing, MockValue.Missing)),
            fixture.Request(TransactionCommand.Rollback, Guid.Empty)
        ];
        foreach (var bad in malformed)
        {
            Equal<ModeledGrant?>(null, authority.Authorize(bad, true));
            Status(TransactionStatus.InvalidRequest, probe.Execute(bad, default));
        }

        var exact = authority.Authorize(request, true)!.Value;
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(wrongOwner, exact));
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(wrongScope, exact));
        Status(TransactionStatus.AuthorizationDenied, fixture.Open().Execute(request, exact));
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(fixture.Apply(Work), exact));
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(request, exact));

        var compensation = request with { CompensateOnKnownRejection = true };
        Equal<ModeledGrant?>(null, new ModeledAuthority(fixture.Identity, ModeledPermissions.Apply).Authorize(compensation, true));
        var noCompensation = authority.Authorize(request, true)!.Value;
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(compensation, noCompensation));

        var expired = authority.Authorize(request, true)!.Value;
        clock.Now += 30;
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(request, expired));
        var valid = authority.Authorize(request, true)!.Value;
        Status(TransactionStatus.StorageUnavailable, probe.Execute(request, valid));
        Status(TransactionStatus.AuthorizationDenied, probe.Execute(request, valid));
        Equal<TransactionRecord?>(null, fixture.Store.ReadJournal().Active);
    }

    private static void Prerequisites()
    {
        using var fixture = new TestFixture();
        Equal(2, OperationRegistry.Rules.Length);
        Equal(OperationRisk.Moderate, OperationRegistry.Rules[1].Risk);
        foreach (var facts in new[]
        {
            Healthy with { Stable = null }, Healthy with { Stable = false },
            Healthy with { Adapter = FixtureAdapter.Unknown }, Healthy with { Build = 2 },
            Healthy with { Platform = FixturePlatform.Unknown },
            Healthy with { ConflictPresent = true }, Healthy with { ConflictPresent = null },
            Healthy with { OnExternalPower = null }, Healthy with { OnExternalPower = false }
        })
        {
            Status(TransactionStatus.Incompatible, fixture.Send(fixture.Apply(Pace, Work), facts: facts));
            Equal<TransactionRecord?>(null, fixture.Store.ReadJournal().Active);
            Equal(default, fixture.Store.ReadState().FramePacing);
        }
        Status(TransactionStatus.Incompatible, fixture.Send(fixture.Apply(Pace),
            engine: new TransactionPrototype(fixture.Authority, null)));
    }

    private static void RoundTrip()
    {
        using var fixture = new TestFixture();
        fixture.Drift(Pace.Operation, MockValue.PacingStandard);
        var before = fixture.Store.ReadState();
        var forward = new List<OperationId>();
        var inverse = new List<OperationId>();
        var armed = fixture.Open(checkpoint: (point, operation) =>
        {
            var journal = fixture.Store.ReadJournal().Active!;
            var state = fixture.Store.ReadState();
            if (point == Checkpoint.Prepared)
            {
                Equal(before, state);
                Equal(2, journal.Entries.Length);
                foreach (var entry in journal.Entries)
                {
                    Equal(EntryProgress.Planned, entry.Progress);
                    Equal(before.Get(entry.Operation), entry.Before);
                    Equal(VerificationMethod.ExactStampedReadBack, entry.Verification);
                }
                return;
            }
            var current = journal.Entries.Single(entry => entry.Operation == operation);
            var image = state.Get(operation!.Value);
            switch (point)
            {
                case Checkpoint.WriteIntent:
                    Equal(EntryProgress.WriteIntent, current.Progress);
                    Equal(current.Before, image);
                    break;
                case Checkpoint.ForwardWrite:
                    Equal(EntryProgress.WriteIntent, current.Progress);
                    Equal(current.After(journal.Id), image);
                    forward.Add(operation.Value);
                    break;
                case Checkpoint.ForwardVerified:
                    Equal(EntryProgress.Applied, current.Progress);
                    break;
                case Checkpoint.RollbackIntent:
                    Equal(EntryProgress.RollbackIntent, current.Progress);
                    Equal(current.After(journal.Id), image);
                    break;
                case Checkpoint.InverseWrite:
                    Equal(EntryProgress.RollbackIntent, current.Progress);
                    Equal(current.Restored(journal.Id), image);
                    inverse.Add(operation.Value);
                    break;
                case Checkpoint.InverseVerified:
                    Equal(EntryProgress.Restored, current.Progress);
                    break;
            }
        });
        var applied = fixture.Send(fixture.Apply(Work, Pace), engine: armed);
        Status(TransactionStatus.Verified, applied);
        True(applied.UsesTemporaryFixture && applied.UsesModeledAuthorization);
        Equal(TransactionPhase.Verified, applied.JournalPhase);
        Equal(applied.TransactionId, fixture.Send(fixture.Request(TransactionCommand.Inspect)).TransactionId);
        Status(TransactionStatus.Blocked, fixture.Send(fixture.Apply(Pace)));
        Status(TransactionStatus.NotCurrent, fixture.Send(fixture.Request(TransactionCommand.Rollback, Guid.NewGuid())));

        var rollback = fixture.Request(TransactionCommand.Rollback, applied.TransactionId);
        Status(TransactionStatus.RolledBack, fixture.Send(rollback, engine: armed));
        Status(TransactionStatus.RolledBack, fixture.Send(rollback));
        True(forward.SequenceEqual(new[] { Pace.Operation, Work.Operation }));
        True(inverse.SequenceEqual(forward.AsEnumerable().Reverse()));
        Equal(MockValue.PacingStandard, fixture.Store.ReadState().FramePacing.Value);
        Equal(MockValue.Missing, fixture.Store.ReadState().BackgroundWork.Value);
        Status(TransactionStatus.Verified, fixture.Send(fixture.Apply(Pace)));
    }

    private static void InversePrerequisites()
    {
        using var fixture = new TestFixture();
        var nowUnsafeToApply = Healthy with { Stable = false, OnExternalPower = null, ConflictPresent = true };
        var applied = fixture.Send(fixture.Apply(Pace, Work));
        Status(TransactionStatus.Verified, applied);
        var rollback = fixture.Request(TransactionCommand.Rollback, applied.TransactionId);
        var unauthorized = new ModeledAuthority(fixture.Identity, ModeledPermissions.Apply);
        Equal<ModeledGrant?>(null, unauthorized.Authorize(rollback, true));
        Status(TransactionStatus.AuthorizationDenied,
            new TransactionPrototype(unauthorized, nowUnsafeToApply).Execute(rollback, default));
        Status(TransactionStatus.Incompatible, fixture.Send(rollback,
            facts: nowUnsafeToApply with { Adapter = FixtureAdapter.Unknown }));
        Equal(MockValue.WorkQuiet, fixture.Store.ReadState().BackgroundWork.Value);
        Status(TransactionStatus.RolledBack, fixture.Send(rollback, facts: nowUnsafeToApply));
        Equal(MockValue.Missing, fixture.Store.ReadState().FramePacing.Value);
        Equal(MockValue.Missing, fixture.Store.ReadState().BackgroundWork.Value);
        Status(TransactionStatus.Incompatible, fixture.Send(fixture.Apply(Pace, Work), facts: nowUnsafeToApply));
    }

    private static void NoOp()
    {
        using var fixture = new TestFixture();
        fixture.Drift(Pace.Operation, Pace.Target);
        var before = fixture.ReadFiles();
        Status(TransactionStatus.NoChange, fixture.Send(fixture.Apply(Pace)));
        fixture.AssertFiles(before);
        Status(TransactionStatus.Ready, fixture.Send(fixture.Request(TransactionCommand.Reconcile)));
    }

    private static void Compensation()
    {
        foreach (var optIn in new[] { false, true })
        {
            using var fixture = new TestFixture();
            var request = fixture.Apply(Pace, Work) with { CompensateOnKnownRejection = optIn };
            var engine = fixture.Open(rejects: operation => operation == Work.Operation);
            var result = fixture.Send(request, engine: engine);
            Status(optIn ? TransactionStatus.Compensated : TransactionStatus.ApplyRejected, result);
            Equal(optIn ? TransactionPhase.RolledBack : TransactionPhase.RecoveryAvailable, result.JournalPhase);
            Equal(optIn ? MockValue.Missing : Pace.Target, fixture.Store.ReadState().FramePacing.Value);
            Equal(0L, fixture.Store.ReadState().BackgroundWork.Revision);
            if (!optIn)
                Status(TransactionStatus.RolledBack, fixture.Send(fixture.Request(TransactionCommand.Rollback, result.TransactionId)));
        }

        using var drift = new TestFixture();
        var expectsCompensation = drift.Apply(Pace, Work) with { CompensateOnKnownRejection = true };
        var drifted = drift.Open(rejects: operation =>
        {
            if (operation != Work.Operation)
                return false;
            drift.Drift(Pace.Operation, Pace.Target);
            return true;
        });
        Status(TransactionStatus.NeedsReview, drift.Send(expectsCompensation, engine: drifted));
        Equal(Pace.Target, drift.Store.ReadState().FramePacing.Value);
        Equal(0L, drift.Store.ReadState().BackgroundWork.Revision);

        using var full = new TestFixture();
        var rejected = false;
        var unavailable = full.Open(
            io: point => { if (rejected && point == IoPoint.WriteJournal) throw Full(); },
            rejects: operation => rejected = operation == Work.Operation);
        Status(TransactionStatus.StorageFull, full.Send(
            full.Apply(Pace, Work) with { CompensateOnKnownRejection = true }, engine: unavailable));
        var before = full.Store.ReadState();
        Equal(Pace.Target, before.FramePacing.Value);
        Status(TransactionStatus.RecoveryAvailable, full.Send(full.Request(TransactionCommand.Reconcile)));
        Equal(before, full.Store.ReadState());
    }

    private static void DiskFull()
    {
        foreach (var failedWrite in new[] { 1, 2, 3, 4 })
        {
            using var fixture = new TestFixture();
            var journalWrites = 0;
            var engine = fixture.Open(io: point =>
            {
                if (point == IoPoint.WriteJournal && ++journalWrites == failedWrite)
                    throw Full();
            });
            Status(TransactionStatus.StorageFull,
                fixture.Send(fixture.Apply(Pace) with { CompensateOnKnownRejection = true }, engine: engine));
            Equal(failedWrite <= 2 ? MockValue.Missing : Pace.Target, fixture.Store.ReadState().FramePacing.Value);
            Equal<TransactionPhase?>(failedWrite == 1 ? null : TransactionPhase.Applying, fixture.Store.ReadJournal().Active?.Phase);
            var status = failedWrite switch
            {
                1 => TransactionStatus.Ready,
                2 => TransactionStatus.NoChange,
                _ => TransactionStatus.RecoveryAvailable
            };
            Status(status, fixture.Send(fixture.Request(TransactionCommand.Reconcile)));
        }
    }

    private static void AccessDenied()
    {
        foreach (var point in new[] { IoPoint.Lock, IoPoint.ReadJournal, IoPoint.WriteJournal, IoPoint.WriteState })
        {
            using var fixture = new TestFixture();
            var engine = fixture.Open(io: actual => { if (actual == point) throw new UnauthorizedAccessException(); });
            Status(TransactionStatus.StorageDenied, fixture.Send(fixture.Apply(Pace), engine: engine));
            Equal(default, fixture.Store.ReadState().FramePacing);
            Status(point == IoPoint.WriteState ? TransactionStatus.NoChange : TransactionStatus.Ready,
                fixture.Send(fixture.Request(TransactionCommand.Reconcile)));
        }
        using var readBack = new TestFixture();
        var landed = false;
        var denied = readBack.Open(
            io: point => { if (landed && point == IoPoint.ReadState) throw new UnauthorizedAccessException(); },
            checkpoint: (point, _) => landed |= point == Checkpoint.ForwardWrite);
        Status(TransactionStatus.StorageDenied, readBack.Send(readBack.Apply(Pace), engine: denied));
        Equal(Pace.Target, readBack.Store.ReadState().FramePacing.Value);
        Status(TransactionStatus.Blocked, readBack.Send(readBack.Apply(Work)));
        Status(TransactionStatus.RecoveryAvailable, readBack.Send(readBack.Request(TransactionCommand.Reconcile)));
    }

    private static void RollbackDiskFull()
    {
        foreach (var failedWrite in new[] { 1, 2, 3 })
        {
            using var fixture = new TestFixture();
            var applied = fixture.Send(fixture.Apply(Pace));
            var rollback = fixture.Request(TransactionCommand.Rollback, applied.TransactionId);
            var journalWrites = 0;
            var engine = fixture.Open(io: point =>
            {
                if (point == IoPoint.WriteJournal && ++journalWrites == failedWrite)
                    throw Full();
            });
            Status(TransactionStatus.StorageFull, fixture.Send(rollback, engine: engine));
            Equal(failedWrite < 3 ? Pace.Target : MockValue.Missing, fixture.Store.ReadState().FramePacing.Value);
            var observed = fixture.Send(fixture.Request(TransactionCommand.Reconcile));
            Status(failedWrite switch
            {
                1 => TransactionStatus.Verified,
                2 => TransactionStatus.RollbackPending,
                _ => TransactionStatus.RolledBack
            }, observed);
            Status(TransactionStatus.RolledBack, fixture.Send(rollback));
        }
    }

    private static void Drift()
    {
        using var forward = new TestFixture();
        var betweenIntentAndCas = forward.Open(checkpoint: (point, _) =>
        {
            if (point == Checkpoint.WriteIntent)
                forward.Drift(Pace.Operation, MockValue.PacingStandard);
        });
        Status(TransactionStatus.NeedsReview, forward.Send(forward.Apply(Pace), engine: betweenIntentAndCas));
        Equal(MockValue.PacingStandard, forward.Store.ReadState().FramePacing.Value);
        Status(TransactionStatus.Blocked, forward.Send(forward.Apply(Work)));

        using var sameValue = new TestFixture();
        var applied = sameValue.Send(sameValue.Apply(Pace, Work));
        sameValue.Drift(Pace.Operation, Pace.Target);
        var thirdParty = sameValue.Store.ReadState();
        Status(TransactionStatus.NeedsReview,
            sameValue.Send(sameValue.Request(TransactionCommand.Rollback, applied.TransactionId)));
        Equal(thirdParty, sameValue.Store.ReadState());

        using var duringInverse = new TestFixture();
        applied = duringInverse.Send(duringInverse.Apply(Pace));
        var injected = duringInverse.Open(checkpoint: (point, _) =>
        {
            if (point == Checkpoint.RollbackIntent)
                duringInverse.Drift(Pace.Operation, MockValue.PacingStandard);
        });
        Status(TransactionStatus.NeedsReview, duringInverse.Send(
            duringInverse.Request(TransactionCommand.Rollback, applied.TransactionId), engine: injected));
        Equal(MockValue.PacingStandard, duringInverse.Store.ReadState().FramePacing.Value);
        Status(TransactionStatus.NeedsReview, duringInverse.Send(duringInverse.Request(TransactionCommand.Reconcile)));
    }

    private static void ReadBackMismatch()
    {
        foreach (var direction in new[] { Checkpoint.ForwardWrite, Checkpoint.InverseWrite })
        {
            using var fixture = new TestFixture();
            var engine = fixture.Open(checkpoint: (point, _) =>
            {
                if (point == direction)
                    fixture.Drift(Pace.Operation, MockValue.PacingStandard);
            });
            var request = direction == Checkpoint.ForwardWrite ? fixture.Apply(Pace) :
                fixture.Request(TransactionCommand.Rollback, fixture.Send(fixture.Apply(Pace)).TransactionId);
            Status(TransactionStatus.NeedsReview, fixture.Send(request, engine: engine));
            Equal(MockValue.PacingStandard, fixture.Store.ReadState().FramePacing.Value);
            Status(TransactionStatus.NeedsReview, fixture.Send(fixture.Request(TransactionCommand.Reconcile)));
        }
    }

    private static void BadFiles()
    {
        foreach (var damage in new[] { "missing-journal", "missing-lock", "corrupt-journal", "short-journal",
                     "large-journal", "journal-is-directory", "missing-state", "corrupt-state" })
        {
            using var fixture = new TestFixture();
            var applied = fixture.Send(fixture.Apply(Pace));
            var journal = fixture.Store.JournalPath;
            var state = fixture.Store.StatePath;
            var status = TransactionStatus.CorruptStorage;
            switch (damage)
            {
                case "missing-journal": File.Delete(journal); status = TransactionStatus.MissingStorage; break;
                case "missing-lock": File.Delete(Path.Combine(fixture.Store.Root, "writer.lock")); status = TransactionStatus.MissingStorage; break;
                case "missing-state": File.Delete(state); status = TransactionStatus.MissingStorage; break;
                case "short-journal": File.WriteAllBytes(journal, [0, 1]); break;
                case "large-journal": File.WriteAllBytes(journal, new byte[8193]); break;
                case "journal-is-directory": File.Delete(journal); Directory.CreateDirectory(journal); status = TransactionStatus.UnsafeStorage; break;
                case "corrupt-journal": FlipByte(journal); break;
                case "corrupt-state": FlipByte(state); break;
            }
            var before = File.Exists(state) ? File.ReadAllBytes(state) : null;
            Status(status, fixture.Send(fixture.Apply(Work)));
            Status(status, fixture.Send(fixture.Request(TransactionCommand.Reconcile)));
            Status(status, fixture.Send(fixture.Request(TransactionCommand.Rollback, applied.TransactionId)));
            if (before is not null)
                True(before.SequenceEqual(File.ReadAllBytes(state)));
            else
                True(!File.Exists(state));
        }
    }

    private static void InvalidRecords()
    {
        using var fixture = new TestFixture();
        using var other = new TestFixture();
        var journal = fixture.Store.JournalPath;
        var before = File.ReadAllBytes(fixture.Store.StatePath);
        var foreign = File.ReadAllBytes(other.Store.JournalPath);
        File.WriteAllBytes(journal, foreign);
        Status(TransactionStatus.CorruptStorage, fixture.Send(fixture.Apply(Pace)));
        var identity = System.Text.Json.JsonSerializer.Serialize(fixture.Identity);
        string[] invalidPayloads =
        [
            $$"""{"Fixture":{{identity}},"Active":null,"Unexpected":true}""",
            $$"""{"Fixture":{{identity}},"Active":null,"Active":null}""",
            $$$"""{"Fixture":{{{identity}}},"Active":{"Id":"{{{Guid.NewGuid()}}}","Phase":1,"Entries":null}}"""
        ];
        foreach (var json in invalidPayloads)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(journal, [.. "GT-FIXTURE-1\n"u8, .. SHA256.HashData(payload), .. payload]);
            Status(TransactionStatus.CorruptStorage, fixture.Send(fixture.Apply(Pace)));
        }
        True(before.SequenceEqual(File.ReadAllBytes(fixture.Store.StatePath)));

        using var stale = new TestFixture();
        var empty = stale.ReadFiles();
        var applied = stale.Send(stale.Apply(Pace));
        var appliedFiles = stale.ReadFiles();
        Status(TransactionStatus.RolledBack, stale.Send(stale.Request(TransactionCommand.Rollback, applied.TransactionId)));
        var rolledBack = stale.ReadFiles();
        File.WriteAllBytes(stale.Store.JournalPath, empty.Journal);
        Status(TransactionStatus.CorruptStorage, stale.Send(stale.Apply(Work)));
        True(rolledBack.State.SequenceEqual(File.ReadAllBytes(stale.Store.StatePath)));
        File.WriteAllBytes(stale.Store.JournalPath, rolledBack.Journal);
        File.WriteAllBytes(stale.Store.StatePath, appliedFiles.State);
        Status(TransactionStatus.CorruptStorage, stale.Send(stale.Apply(Work)));
        True(appliedFiles.State.SequenceEqual(File.ReadAllBytes(stale.Store.StatePath)));
    }

    private static async Task CrashAndRestart(Checkpoint point)
    {
        using var fixture = new TestFixture();
        var apply = point is Checkpoint.Prepared or Checkpoint.WriteIntent or Checkpoint.ForwardWrite or Checkpoint.ForwardVerified;
        Guid? id = null;
        if (!apply)
        {
            var applied = fixture.Send(fixture.Apply(Pace, Work));
            Status(TransactionStatus.Verified, applied);
            id = applied.TransactionId!.Value;
        }
        var dotnet = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test host path.");
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--crash-child", fixture.Identity.ScopeId.ToString("N"),
                     fixture.Identity.OwnerId.ToString("N"), point.ToString(), id?.ToString("N") ?? "-" })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Test child did not start.");
        try
        {
            Equal($"paused:{point}", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Status(TransactionStatus.Busy, fixture.Send(fixture.Request(TransactionCommand.Inspect)));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForWriterRelease(fixture.Store);
        }
        True(child.ExitCode != 0 && child.ExitCode != 3);

        var before = fixture.Store.ReadState();
        fixture.Restart();
        var audit = fixture.Send(fixture.Request(TransactionCommand.Inspect));
        Status(TransactionStatus.Inspected, audit);
        Equal(apply ? TransactionPhase.Applying : TransactionPhase.RollingBack, audit.JournalPhase);
        Status(TransactionStatus.Blocked, fixture.Send(fixture.Apply(Pace)));
        var observed = fixture.Send(fixture.Request(TransactionCommand.Reconcile));
        var expected = point switch
        {
            Checkpoint.Prepared or Checkpoint.WriteIntent => TransactionStatus.NoChange,
            Checkpoint.ForwardWrite or Checkpoint.ForwardVerified => TransactionStatus.RecoveryAvailable,
            _ => TransactionStatus.RollbackPending
        };
        Status(expected, observed);
        Equal(before, fixture.Store.ReadState()); // Restart never writes fixture state.
        if (expected != TransactionStatus.NoChange)
            Status(TransactionStatus.RolledBack, fixture.Send(fixture.Request(TransactionCommand.Rollback, observed.TransactionId)));
        var after = fixture.Store.ReadState();
        Equal(MockValue.Missing, after.FramePacing.Value);
        Equal(MockValue.Missing, after.BackgroundWork.Value);
        Equal(expected == TransactionStatus.NoChange ? 0L : 2L, after.FramePacing.Revision);
        Equal(apply ? 0L : 2L, after.BackgroundWork.Revision);
    }

    private static async Task WaitForWriterRelease(FixtureStore store)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var writer = store.Lock();
                return;
            }
            catch (FixtureBusyException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                // A signaled Windows process can still have its file handles torn down asynchronously.
                await Task.Delay(25);
            }
        }
    }

    private static int RunCrashChild(string[] args)
    {
        if (args.Length != 5 || args[0] != "--crash-child" ||
            !Guid.TryParseExact(args[1], "N", out var scope) || !Guid.TryParseExact(args[2], "N", out var owner) ||
            !Enum.TryParse<Checkpoint>(args[3], out var stop) || !Enum.IsDefined(stop))
            return 3;
        var identity = new FixtureIdentity(scope, owner);
        var authority = new ModeledAuthority(identity, All);
        var engine = new TransactionPrototype(authority, Healthy, null, (point, _) =>
        {
            if (point != stop)
                return;
            Console.WriteLine($"paused:{point}");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        var request = Guid.TryParseExact(args[4], "N", out var id)
            ? new TransactionRequest(TransactionRequest.CurrentVersion, identity, TransactionCommand.Rollback, id, [])
            : new TransactionRequest(TransactionRequest.CurrentVersion, identity, TransactionCommand.Apply, null, [Pace, Work]);
        var result = engine.Execute(request, authority.Authorize(request, true)!.Value);
        Console.Error.WriteLine($"Child did not reach {stop}: {result.Status}");
        return 3;
    }

    private static IOException Full() => new("Injected disk full.", unchecked((int)0x80070070));

    private static void FlipByte(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
    }

    private static void Status(TransactionStatus expected, TransactionResult result) => Equal(expected, result.Status);

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException($"Expected {expected}; got {actual}.");
    }

    private static void True(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Assertion failed.");
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    private sealed class TestFixture : IDisposable
    {
        public FixtureIdentity Identity { get; } = TransactionPrototype.CreateTemporaryFixture();
        public FixtureStore Store => new(Identity);
        private ModeledAuthority? _authority;
        public ModeledAuthority Authority => _authority ??= new(Identity, All);

        public void Restart() => _authority = null;

        public TransactionRequest Request(TransactionCommand command, Guid? id = null) =>
            new(TransactionRequest.CurrentVersion, Identity, command, id, []);

        public TransactionRequest Apply(params OperationRequest[] operations) =>
            Request(TransactionCommand.Apply) with { Operations = ImmutableArray.Create(operations) };

        public TransactionPrototype Open(FixtureFacts? facts = null, Action<IoPoint>? io = null,
            Action<Checkpoint, OperationId?>? checkpoint = null, Predicate<OperationId>? rejects = null) =>
            new(Authority, facts ?? Healthy, io, checkpoint, rejects);

        public TransactionResult Send(TransactionRequest request, FixtureFacts? facts = null, TransactionPrototype? engine = null) =>
            (engine ?? Open(facts)).Execute(request, Authority.Authorize(request, explicitConsent: true) ??
                throw new InvalidOperationException("Fixture request could not be authorized."));

        // Checkpoint tests call this synchronously while the test thread holds the writer lock.
        public void Drift(OperationId operation, MockValue value)
        {
            var state = Store.ReadState();
            Store.WriteState(state.With(operation, state.Get(operation).Next(value, Guid.NewGuid())));
        }

        public (byte[] Journal, byte[] State) ReadFiles() =>
            (File.ReadAllBytes(Store.JournalPath), File.ReadAllBytes(Store.StatePath));

        public void AssertFiles((byte[] Journal, byte[] State) expected)
        {
            var files = ReadFiles();
            True(expected.Journal.SequenceEqual(files.Journal) && expected.State.SequenceEqual(files.State));
        }

        public void Dispose()
        {
            var temp = Path.GetFullPath(Path.GetTempPath());
            var expected = Path.Combine(temp, $"GameTune.Transactions-{Identity.ScopeId:N}");
            var actual = Path.GetFullPath(Store.Root);
            if (actual != expected || File.GetAttributes(actual).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Refusing to remove a non-fixture directory.");
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Directory.Delete(actual, recursive: true);
                    return;
                }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 &&
                    elapsed.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Thread.Sleep(25);
                }
            }
        }
    }
}

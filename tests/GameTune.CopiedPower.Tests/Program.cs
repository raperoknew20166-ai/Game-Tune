using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using GameTune.Recovery;
using GameTune.Windows.Power;

internal static class Program
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(20);
    private static readonly Guid Original = new("185bb0b7-501c-4d59-b27f-4bed94cb5df1");
    private static readonly Guid External = new("f021093f-cc12-4e81-9cdd-e8e2b0f139e5");
    private static readonly CopiedSchemeImage OriginalImage = new("Custom original", new string('A', 64), 76);
    private static readonly CopiedSchemeImage ExternalImage = new("External", new string('B', 64), 29);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--fake-crash", var checkpoint, var root])
        {
            var fake = new FakePower(root) { ExitAt = checkpoint };
            await new CopiedPowerTrial(fake, root).RunAsync(true, _ => Task.CompletedTask);
            return 3;
        }

        (string Name, Func<string, Task> Test)[] tests =
        [
            ("default and per-run consent gates; AC and EPP eligibility", Gates),
            ("durable phases precede writes; only the copy is tuned; exact rollback", Temporary),
            ("cancel, measurement failure, and AC loss still clean up", Interrupted),
            ("external active selection wins; original in-place edits survive", ActiveDrift),
            ("renamed, replaced and edited copies are preserved", CopyDrift),
            ("unowned collision and ambiguous activation", Ambiguous),
            ("retry recovery without replay; original must still exist; single writer", Retry),
            ("corruption fails closed", Corrupt),
            ("process exit before and after each fake write", Crashes)
        ];
        var failed = 0;
        foreach (var (name, run) in tests)
        {
            var path = Directory.CreateTempSubdirectory("gametune-copied-power-").FullName;
            try
            {
                await run(path).WaitAsync(TestLimit);
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
            finally
            {
                var temp = Path.GetFullPath(Path.GetTempPath());
                var relative = Path.GetRelativePath(temp, Path.GetFullPath(path));
                if (relative.StartsWith("gametune-copied-power-", StringComparison.Ordinal) && relative == Path.GetFileName(relative))
                    Directory.Delete(path, recursive: true);
            }
        }
        return failed == 0 ? 0 : 1;
    }

    private static async Task Gates(string path)
    {
        var disabled = new CopiedPowerTrial();
        Equal(false, disabled.IsEnabled);
        Equal(false, CopiedPowerTrial.CreateForInternalVm(false).IsEnabled);
#if !GAMETUNE_INTERNAL_VM_POWER_TRIAL
        Equal(false, CopiedPowerTrial.CreateForInternalVm(true).IsEnabled);
#endif
        Equal("disabled", disabled.Inspect().Code);
        Equal("disabled", (await disabled.RunAsync(true, Never)).Code);
        Equal("disabled", (await disabled.RecoverAsync()).Code);
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        Equal("consent-required", (await trial.RunAsync(false, Never)).Code);
        Equal("cancelled", (await trial.RunAsync(true, Never, new CancellationToken(true))).Code);
        fake.Ac = null;
        Equal("not-applicable", (await trial.RunAsync(true, Never)).Code);
        fake.Ac = true;
        fake.Schemes[Original] = OriginalImage with { AcEpp = CopiedPowerTrial.TrialAcEpp };
        Equal("no-change", (await trial.RunAsync(true, Never)).Code);
        Equal(0, fake.Writes.Count);
        Equal(false, File.Exists(JournalPath(path)));

        using (var legacy = PowerJournal.Open(path, create: true)!)
            legacy.Save(new(Guid.NewGuid(), PowerSchemes.PowerSaver, PowerSchemes.Balanced, PowerPhase.Prepared), null);
        Equal("legacy-pending", (await trial.RunAsync(true, Never)).Code);
        Equal(0, fake.Writes.Count);
    }

    private static async Task Temporary(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        fake.OnWrite = (name, copy) =>
        {
            var bytes = File.ReadAllBytes(JournalPath(path));
            Equal(Original, new Guid(bytes.AsSpan(26, 16)));
            Equal(copy, new Guid(bytes.AsSpan(42, 16)));
            Equal(name switch { "duplicate" or "mark" => (byte)1, "index" => (byte)2, _ => (byte)3 }, bytes[8]);
            if (name == "delete")
                Equal((byte)CopiedPowerFlags.SkipRestore, bytes[9]);
        };
        Equal(new CopiedPowerTrialOutcome("completed", true, true, true, false), await trial.RunAsync(true, _ =>
        {
            Check(fake.Active != Original && fake.Active != External);
            Equal(OriginalImage with { Name = fake.Schemes[fake.Active].Name, AcEpp = 50 }, fake.Schemes[fake.Active]);
            Equal(OriginalImage, fake.Schemes[Original]);
            Equal(ExternalImage, fake.Schemes[External]);
            return Task.CompletedTask;
        }));
        Equal("duplicate,mark,index,activate,restore,delete", string.Join(',', fake.Writes));
        Equal(Original, fake.Active);
        Equal(2, fake.Schemes.Count);
        Equal(new CopiedPowerTrialState("none", false), trial.Inspect());
        Equal("none", (await trial.RecoverAsync()).Code);
    }

    private static async Task Interrupted(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        using var cancel = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = trial.RunAsync(true, _ => { started.SetResult(); return release.Task; }, cancel.Token);
        try
        {
            await started.Task.WaitAsync(TestLimit);
            cancel.Cancel();
            Equal(new CopiedPowerTrialOutcome("cancelled", true, true, true, false), await run.WaitAsync(TestLimit));
        }
        finally { release.TrySetResult(); }
        Equal(new CopiedPowerTrialOutcome("failed", true, true, true, false),
            await trial.RunAsync(true, _ => throw new IOException("synthetic measurement error")));
        Equal(new CopiedPowerTrialOutcome("power-changed", true, true, true, false), await trial.RunAsync(true, _ =>
        {
            fake.Ac = false;
            return Task.CompletedTask;
        }));
        Equal(Original, fake.Active);
    }

    private static async Task ActiveDrift(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        Equal(new CopiedPowerTrialOutcome("conflict", true, false, true, false), await trial.RunAsync(true, _ =>
        {
            fake.Active = External;
            return Task.CompletedTask;
        }));
        Equal(External, fake.Active);
        Check(!fake.Writes.Contains("restore"));

        fake.Active = Original;
        var edited = OriginalImage with { Name = "Edited original", AcEpp = 61 };
        Equal(new CopiedPowerTrialOutcome("completed", true, true, true, false), await trial.RunAsync(true, _ =>
        {
            fake.Schemes[Original] = edited;
            return Task.CompletedTask;
        }));
        Equal(Original, fake.Active);
        Equal(edited, fake.Schemes[Original]);
    }

    private static async Task CopyDrift(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        Guid copy = default;
        Equal(new CopiedPowerTrialOutcome("conflict", true, true, false, true), await trial.RunAsync(true, _ =>
        {
            copy = fake.Active;
            fake.Schemes[copy] = fake.Schemes[copy] with { Fingerprint = ExternalImage.Fingerprint };
            return Task.CompletedTask;
        }));
        Equal(Original, fake.Active);
        fake.Schemes[copy] = fake.Schemes[copy] with { Fingerprint = OriginalImage.Fingerprint };
        Equal(new CopiedPowerTrialOutcome("conflict", false, false, false, true), await trial.RecoverAsync());
        Check(fake.Schemes.TryRemove(copy, out _));
        Equal("recovered", (await trial.RecoverAsync()).Code);

        Equal(new CopiedPowerTrialOutcome("conflict", true, true, false, true), await trial.RunAsync(true, ct =>
        {
            copy = fake.Active;
            fake.Schemes[copy] = fake.Schemes[copy] with { AcEpp = 85 };
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }));
        Equal(85u, fake.Schemes[copy].AcEpp);
        Check(fake.Schemes.TryRemove(copy, out _));
        Equal("recovered", (await trial.RecoverAsync()).Code);

        Equal(new CopiedPowerTrialOutcome("conflict", true, false, false, true), await trial.RunAsync(true, _ =>
        {
            fake.Schemes[fake.Active] = ExternalImage; // Including the case of a replacement using the same GUID.
            return Task.CompletedTask;
        }));
        Equal(ExternalImage, fake.Schemes[fake.Active]);
        Equal("conflict", (await trial.RecoverAsync()).Code);
        Equal(3, fake.Schemes.Count);
        Check(!fake.Writes.Contains("delete"));
    }

    private static async Task Ambiguous(string path)
    {
        var fake = new FakePower(path) { Collision = true };
        var trial = new CopiedPowerTrial(fake, path);
        Equal(new CopiedPowerTrialOutcome("conflict", false, false, false, false), await trial.RunAsync(true, Never));
        Equal("duplicate", string.Join(',', fake.Writes));
        Check(fake.Schemes.Values.Count(image => image == ExternalImage) == 2);
        fake.Collision = false;
        fake.ActivationAcknowledged = false;
        Equal(new CopiedPowerTrialOutcome("failed", true, true, true, false), await trial.RunAsync(true, Never));
        Check(fake.Schemes.Values.Count(image => image == ExternalImage) == 2);
    }

    private static async Task Retry(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = trial.RunAsync(true, _ => { started.SetResult(); return finish.Task; });
        await started.Task.WaitAsync(TestLimit);
        try
        {
            Equal("busy", trial.Inspect().Code);
            Equal("busy", (await trial.RecoverAsync()).Code);
            Equal("busy", (await trial.RunAsync(true, Never)).Code);
            Check(fake.Schemes.TryRemove(Original, out _));
        }
        finally { finish.TrySetResult(); }
        Equal(new CopiedPowerTrialOutcome("recovery-pending", true, false, false, true), await run);
        var restarted = new CopiedPowerTrial(fake, path);
        Equal("recovery-pending", (await restarted.RunAsync(true, Never)).Code);
        Equal("recovery-pending", (await restarted.RecoverAsync()).Code);
        Check(fake.Schemes.TryAdd(Original, OriginalImage));
        fake.DeleteDenied = true;
        Equal(new CopiedPowerTrialOutcome("recovery-pending", false, true, false, true), await restarted.RecoverAsync());
        var copy = fake.Schemes.Keys.Single(key => key != Original && key != External);
        fake.Active = copy;
        fake.DeleteDenied = false;
        Equal("conflict", (await restarted.RecoverAsync()).Code);
        Equal(copy, fake.Active);
        fake.Active = External;
        Equal(new CopiedPowerTrialOutcome("conflict", false, false, true, false), await restarted.RecoverAsync());
        Equal(External, fake.Active);
        Equal(1, fake.Writes.Count(write => write == "activate"));
        Equal(1, fake.Writes.Count(write => write == "restore"));
    }

    private static async Task Corrupt(string path)
    {
        var fake = new FakePower(path);
        var trial = new CopiedPowerTrial(fake, path);
        File.WriteAllBytes(JournalPath(path), "not a journal"u8.ToArray());
        Equal(new CopiedPowerTrialState("corrupt", true), trial.Inspect());
        Equal("corrupt", (await trial.RecoverAsync()).Code);
        Equal("corrupt", (await trial.RunAsync(true, Never)).Code);
        Equal(0, fake.Writes.Count);
    }

    private static async Task Crashes(string path)
    {
        foreach (var (checkpoint, expected) in new[]
        {
            ("before-duplicate", ""), ("after-duplicate", ""), ("after-mark", "delete"),
            ("after-index", "delete"), ("before-activate", "delete"), ("after-activate", "restore,delete"),
            ("after-restore", "delete"), ("after-delete", "")
        })
        {
            var root = Directory.CreateDirectory(Path.Combine(path, checkpoint)).FullName;
            var host = Environment.ProcessPath!;
            var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("--fake-crash");
            start.ArgumentList.Add(checkpoint);
            start.ArgumentList.Add(root);
            using var child = Process.Start(start)!;
            try { await child.WaitForExitAsync().WaitAsync(TestLimit); }
            finally { if (!child.HasExited) child.Kill(); }
            Equal(42, child.ExitCode);
            var fake = new FakePower(root);
            var restarted = new CopiedPowerTrial(fake, root);
            Check(restarted.Inspect().NeedsRecovery);
            var result = await restarted.RecoverAsync();
            Equal(checkpoint == "after-duplicate" ? "conflict" : "recovered", result.Code);
            Equal(checkpoint == "after-duplicate", result.NeedsRecovery);
            Equal(checkpoint == "after-duplicate" ? 3 : 2, fake.Schemes.Count);
            Equal(expected, string.Join(',', fake.Writes));
            Equal(Original, fake.Active);
            Equal(OriginalImage, fake.Schemes[Original]);
            Equal(ExternalImage, fake.Schemes[External]);
        }
    }

    private static Task Never(CancellationToken _) => throw new InvalidOperationException("Unexpected measurement.");
    private static string JournalPath(string path) => Path.Combine(path, "copied-power-scheme.journal");

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Check failed.");
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, found {actual}.");
    }

    private sealed record Snapshot(Guid Active, Dictionary<Guid, CopiedSchemeImage> Schemes);

    private sealed class FakePower : ICopiedPowerScheme
    {
        private readonly string _fixture;
        internal readonly List<string> Writes = [];
        internal readonly ConcurrentDictionary<Guid, CopiedSchemeImage> Schemes;
        private readonly object _activeLock = new();
        private Guid _active;
        internal Guid Active
        {
            get { lock (_activeLock) return _active; }
            set { lock (_activeLock) _active = value; }
        }
        internal bool? Ac = true;
        internal bool Collision, DeleteDenied;
        internal bool ActivationAcknowledged = true;
        internal string? ExitAt;
        internal Action<string, Guid>? OnWrite;

        internal FakePower(string path)
        {
            _fixture = Path.Combine(path, "fake-machine.json");
            var saved = File.Exists(_fixture) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_fixture)) : null;
            Active = saved?.Active ?? Original;
            Schemes = new(saved?.Schemes ?? new() { [Original] = OriginalImage, [External] = ExternalImage });
        }

        public Guid? ReadActive() => Active;
        public bool? ReadAc() => Ac;
        public bool? Exists(Guid scheme) => Schemes.ContainsKey(scheme);
        public string? ReadName(Guid scheme) => ReadImage(scheme)?.Name;
        public uint? ReadAcEpp(Guid scheme) => ReadImage(scheme)?.AcEpp;
        public CopiedSchemeImage? ReadImage(Guid scheme) => Schemes.GetValueOrDefault(scheme);

        public CopyCreation Duplicate(Guid original, Guid copy)
        {
            Write("duplicate", copy, () => Check(Schemes.TryAdd(copy, Collision ? ExternalImage : Schemes[original])));
            return Collision ? CopyCreation.Collision : CopyCreation.Created;
        }

        public bool Mark(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected) =>
            Active == original && ReadImage(copy) == expected && Write("mark", copy,
                () => Schemes[copy] = expected with { Name = CopiedSchemePolicy.Name(owner) });

        public bool WriteFixedAcEpp(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected) =>
            Active == original && Ac == true && Owned(copy, owner) && ReadImage(copy) == expected && Write("index", copy,
                () => Schemes[copy] = expected with { AcEpp = CopiedSchemePolicy.AcEpp });

        public bool Activate(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected) =>
            Active == original && Ac == true && Owned(copy, owner) && ReadImage(copy) == expected &&
            Write("activate", copy, () => Active = copy) && ActivationAcknowledged;

        public bool Restore(Guid original, Guid copy, Guid owner) => Active == copy && Owned(copy, owner) &&
            Schemes.ContainsKey(original) && Write("restore", copy, () => Active = original);

        public bool Delete(Guid copy, Guid owner, CopiedSchemeImage expected) => Active != copy && Owned(copy, owner) &&
            ReadImage(copy) == expected && !DeleteDenied && Write("delete", copy, () => Check(Schemes.TryRemove(copy, out _)));

        private bool Owned(Guid copy, Guid owner) => copy != Original && copy != External && ReadName(copy) == CopiedSchemePolicy.Name(owner);

        private bool Write(string name, Guid copy, Action operation)
        {
            if (ExitAt == $"before-{name}")
                Environment.Exit(42);
            OnWrite?.Invoke(name, copy);
            Writes.Add(name);
            operation();
            File.WriteAllText(_fixture, JsonSerializer.Serialize(new Snapshot(Active, new(Schemes))));
            if (ExitAt == $"after-{name}")
                Environment.Exit(42);
            return true;
        }
    }
}

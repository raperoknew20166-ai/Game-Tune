using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using GameTune.Recovery;
using GameTune.Windows.Power;

internal static class Program
{
    private static readonly Guid Saver = PowerSchemes.PowerSaver;
    private static readonly Guid Balanced = PowerSchemes.Balanced;
    private static readonly Guid Other = Guid.Parse("667c8050-0e86-42e1-89a9-79ab41ff7d01");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--simulate-exit", var checkpoint, var root])
            return await ExitingChild(checkpoint, root);

        (string Name, Func<TestRoot, Task> Run)[] tests =
        [
            ("explicit action, persisted pre-image, retained restart and exact restore", RetainAndRestore),
            ("forward eligibility and immediate re-read", Eligibility),
            ("non-beneficial, failed, and invalidated measurement compensates", Compensate),
            ("cancellation waits for measurement cleanup and still compensates", CancelAndCleanUp),
            ("denial, ambiguous forward write, readback and inverse failures", ProviderFailures),
            ("drift at inspection, measurement and immediate inverse re-read", Drift),
            ("per-directory single writer", SingleWriter),
            ("corruption, foreign version, unknown phase and unsupported operation", Corruption),
            ("unsafe path and file rejection", UnsafePaths),
            ("abrupt exit before the fake write settles as no-change", RestartBeforeWrite),
            ("abrupt exit after the fake write never replays", RestartAfterWrite),
            ("abrupt exit after the fake inverse never replays", RestartAfterInverse)
        ];

        var failures = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                using var test = new TestRoot();
                await run(test).WaitAsync(Timeout);
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static async Task RetainAndRestore(TestRoot test)
    {
        var fake = test.FileProfile();
        var recovery = test.Recovery(fake);
        Equal(new RecoveryState("none", false), recovery.Inspect());
        Equal(new RecoveryOutcome("none", false, false), await recovery.RestoreAsync(default));
        Writes(fake);

        fake.OnSet = scheme =>
        {
            var bytes = File.ReadAllBytes(test.Journal);
            Equal(Saver, new Guid(bytes.AsSpan(26, 16)));
            Equal(Balanced, new Guid(bytes.AsSpan(42, 16)));
            Equal(scheme == Balanced ? (byte)1 : (byte)3, bytes[9]);
            Check(SHA256.HashData(bytes.AsSpan(0, 58)).SequenceEqual(bytes[58..]), "Invalid digest before write.");
            return fake.Set(scheme);
        };
        Equal(new RecoveryOutcome("retained", true, false), await recovery.TryApplyAsync(_ =>
        {
            Equal(Balanced, fake.Active);
            return Keep(default);
        }, default));
        Writes(fake, Balanced);

        var restarted = test.Recovery(fake);
        Equal(new RecoveryState("retained", true), restarted.Inspect());
        Equal(new RecoveryOutcome("retained", false, false), await restarted.TryApplyAsync(NeverMeasure, default));
        fake.Ac = false;
        fake.BalancedAvailable = false;
        Equal(new RecoveryOutcome("restored", false, true), await restarted.RestoreAsync(default));
        Equal(Saver, fake.Active);
        Writes(fake, Balanced, Saver);
        Equal(new RecoveryState("none", false), test.Recovery(fake).Inspect());
        Equal(new RecoveryOutcome("none", false, false), await restarted.RestoreAsync(default));
        Writes(fake, Balanced, Saver);
    }

    private static async Task Eligibility(TestRoot test)
    {
        foreach (var (active, available, ac, code) in new (Guid?, bool, bool?, string)[]
        {
            (Saver, true, false, "not-applicable"), (Saver, true, null, "not-applicable"),
            (Saver, false, true, "not-applicable"), (Other, true, true, "not-applicable"),
            (Balanced, true, true, "not-applicable"), (null, true, true, "failed")
        })
        {
            var fake = new FakeProfile(active) { Ac = ac, BalancedAvailable = available };
            Equal(new RecoveryOutcome(code, false, false), await test.Recovery(fake).TryApplyAsync(NeverMeasure, default));
            Writes(fake);
        }

        var race = new FakeProfile(Saver);
        race.OnRead = n => n == 1 ? race.Snapshot() : new(Other, true, true);
        Equal(new RecoveryOutcome("not-applicable", false, false), await test.Recovery(race).TryApplyAsync(NeverMeasure, default));
        Equal(new RecoveryState("none", false), test.Recovery(race).Inspect());
        Writes(race);
    }

    private static async Task Compensate(TestRoot test)
    {
        var fake = test.FileProfile();
        var recovery = test.Recovery(fake);
        Equal(new RecoveryOutcome("restored", true, true), await recovery.TryApplyAsync(_ => Task.FromResult(false), default));
        Equal(new RecoveryOutcome("failed", true, true), await recovery.TryApplyAsync(_ => throw new IOException("measurement"), default));
        Equal(new RecoveryOutcome("restored", true, true), await recovery.TryApplyAsync(_ =>
        {
            fake.Ac = false;
            return Keep(default);
        }, default));
        Writes(fake, Balanced, Saver, Balanced, Saver, Balanced, Saver);
        Equal(Saver, fake.Active);
        Equal(new RecoveryState("none", false), recovery.Inspect());
    }

    private static async Task CancelAndCleanUp(TestRoot test)
    {
        var fake = test.FileProfile();
        var recovery = test.Recovery(fake);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Equal(new RecoveryOutcome("cancelled", false, false), await recovery.TryApplyAsync(NeverMeasure, cancelled.Token));
        Equal(new RecoveryOutcome("cancelled", false, false), await recovery.RestoreAsync(cancelled.Token));
        Writes(fake);

        using var beforeWrite = new CancellationTokenSource();
        fake.OnRead = _ =>
        {
            if (File.Exists(test.Journal))
                beforeWrite.Cancel();
            return fake.Snapshot();
        };
        Equal(new RecoveryOutcome("cancelled", false, false), await recovery.TryApplyAsync(NeverMeasure, beforeWrite.Token));
        Writes(fake);
        fake.OnRead = null;

        using var during = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFinished = false;
        fake.OnSet = scheme =>
        {
            if (scheme == Saver && !cleanupFinished)
                return false;
            return fake.Set(scheme);
        };
        var pending = recovery.TryApplyAsync(async ct =>
        {
            started.SetResult();
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                cleaning.SetResult();
                await finishCleanup.Task;
                cleanupFinished = true;
            }
            return true;
        }, during.Token);

        try
        {
            await started.Task.WaitAsync(Timeout);
            during.Cancel();
            await cleaning.Task.WaitAsync(Timeout);
            Equal(new RecoveryOutcome("busy", false, false), await test.Recovery(fake).RestoreAsync(default));
            Check(!pending.IsCompleted, "Workflow completed before callback cleanup.");
            Writes(fake, Balanced);
        }
        finally { finishCleanup.TrySetResult(); }

        Equal(new RecoveryOutcome("cancelled", true, true), await pending);
        Writes(fake, Balanced, Saver);
        Equal(new RecoveryState("none", false), recovery.Inspect());
    }

    private static async Task ProviderFailures(TestRoot test)
    {
        var fake = test.FileProfile();
        var recovery = test.Recovery(fake);
        fake.OnSet = _ => false;
        Equal(new RecoveryOutcome("failed", false, false), await recovery.TryApplyAsync(NeverMeasure, default));
        Equal(new RecoveryState("none", false), recovery.Inspect());
        fake.OnSet = _ => true; // An acknowledgement without readback is not success.
        Equal(new RecoveryOutcome("failed", false, false), await recovery.TryApplyAsync(NeverMeasure, default));

        fake.OnSet = scheme =>
        {
            fake.Set(scheme);
            return false;
        };
        Equal(new RecoveryOutcome("failed", false, false), await recovery.TryApplyAsync(NeverMeasure, default));
        Equal(new RecoveryState("interrupted", true), recovery.Inspect());
        fake.OnSet = _ => false;
        Equal(new RecoveryOutcome("failed", false, false), await recovery.RestoreAsync(default));
        Equal(new RecoveryState("interrupted", true), recovery.Inspect());
        fake.OnRead = _ => throw new IOException("profile unavailable");
        Equal(new RecoveryState("failed", false), recovery.Inspect());
        Equal(new RecoveryOutcome("failed", false, false), await recovery.RestoreAsync(default));
        Writes(fake, Balanced, Balanced, Balanced, Saver);
        fake.OnRead = null;
        fake.OnSet = null;
        Equal(new RecoveryOutcome("restored", false, true), await recovery.RestoreAsync(default));
    }

    private static async Task Drift(TestRoot test)
    {
        var measured = new FakeProfile(Saver);
        var duringTrial = new PowerRecovery(measured, Path.Combine(test.Root, "trial"));
        Equal(new RecoveryOutcome("drift", true, false), await duringTrial.TryApplyAsync(_ =>
        {
            measured.Active = Saver; // Another actor already selected the original scheme.
            return Task.FromResult(false);
        }, default));
        Writes(measured, Balanced);

        var inspected = new FakeProfile(Saver);
        var retained = new PowerRecovery(inspected, Path.Combine(test.Root, "retained"));
        Equal("retained", (await retained.TryApplyAsync(Keep, default)).Code);
        inspected.Active = Other;
        Equal(new RecoveryState("drift", false), retained.Inspect());
        inspected.Active = Balanced;
        Equal(new RecoveryOutcome("drift", false, false), await retained.RestoreAsync(default));
        Equal(new RecoveryOutcome("drift", false, false), await retained.TryApplyAsync(NeverMeasure, default));
        Writes(inspected, Balanced);

        var race = new FakeProfile(Saver);
        var recovery = test.Recovery(race);
        Equal("retained", (await recovery.TryApplyAsync(Keep, default)).Code);
        var expected = race.ReadCount + 1;
        race.OnRead = n => n == expected ? race.Snapshot() : new(Other, true, true);
        Equal(new RecoveryOutcome("drift", false, false), await recovery.RestoreAsync(default));
        Writes(race, Balanced);
    }

    private static async Task SingleWriter(TestRoot test)
    {
        var fake = new FakeProfile(Saver);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = test.Recovery(fake).TryApplyAsync(_ =>
        {
            entered.SetResult();
            return release.Task;
        }, default);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            var other = test.Recovery(fake);
            Equal(new RecoveryState("busy", false), other.Inspect());
            Equal(new RecoveryOutcome("busy", false, false), await other.TryApplyAsync(NeverMeasure, default));
            Equal(new RecoveryOutcome("busy", false, false), await other.RestoreAsync(default));
        }
        finally { release.TrySetResult(true); }
        Equal(new RecoveryOutcome("retained", true, false), await active);
        Writes(fake, Balanced);
    }

    private static async Task Corruption(TestRoot test)
    {
        var fake = new FakeProfile(Saver);
        var recovery = test.Recovery(fake);
        Equal("retained", (await recovery.TryApplyAsync(Keep, default)).Code);
        var valid = File.ReadAllBytes(test.Journal);
        foreach (var (modify, rehash) in new (Action<byte[]>, bool)[]
        {
            (b => b[57] ^= 1, false), (b => b[8] = 2, true), (b => b[9] = 100, true),
            (b => Other.TryWriteBytes(b.AsSpan(26, 16)), true), (b => Other.TryWriteBytes(b.AsSpan(42, 16)), true)
        })
        {
            var data = (byte[])valid.Clone();
            modify(data);
            if (rehash)
                SHA256.HashData(data.AsSpan(0, 58), data.AsSpan(58));
            await Reject(data);
        }
        await Reject(valid[..50]);
        Writes(fake, Balanced);

        async Task Reject(byte[] bytes)
        {
            File.WriteAllBytes(test.Journal, bytes);
            Equal(new RecoveryState("corrupt", false), recovery.Inspect());
            Equal(new RecoveryOutcome("corrupt", false, false), await recovery.RestoreAsync(default));
            Equal(new RecoveryOutcome("corrupt", false, false), await recovery.TryApplyAsync(NeverMeasure, default));
            Check(File.ReadAllBytes(test.Journal).SequenceEqual(bytes), "Corrupt journal was replaced.");
        }
    }

    private static async Task UnsafePaths(TestRoot test)
    {
        var fake = new FakeProfile(Saver);
        foreach (var path in new[] { "relative", @"C:drive-relative", @"\\example.invalid\share\journal",
                     @"\\?\C:\device", Path.Combine(test.Root, "..", "sibling"), Path.Combine(test.Root, "journal:stream") })
            await Reject(path);

        const string link = "junction";
        const string target = "target";
        Directory.CreateDirectory(Path.Combine(test.Root, target));
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /v:off /c mklink /J {link} {target}")
        {
            WorkingDirectory = test.Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        await process.WaitForExitAsync().WaitAsync(Timeout);
        Check(process.ExitCode == 0, $"Junction setup failed: {await process.StandardOutput.ReadToEndAsync()} {await process.StandardError.ReadToEndAsync()}");
        var junction = Path.Combine(test.Root, link);
        try
        {
            await Reject(junction);
            await Reject(Path.Combine(junction, "child"));
            Check(!Directory.EnumerateFileSystemEntries(Path.Combine(test.Root, target)).Any(), "Reparse target was touched.");
        }
        finally { Directory.Delete(junction); }

        Directory.CreateDirectory(test.DirectoryPath);
        var original = Path.Combine(test.Root, "lock-target");
        File.WriteAllText(original, "do not touch");
        var lockPath = Path.Combine(test.DirectoryPath, "power-scheme.lock");
        Check(CreateHardLink(lockPath, original, IntPtr.Zero), $"Hard link setup failed: {Marshal.GetLastPInvokeError()}");
        await Reject(test.DirectoryPath);
        Equal("do not touch", File.ReadAllText(original));
        Writes(fake);

        async Task Reject(string path)
        {
            var engine = new PowerRecovery(fake, path);
            Equal(new RecoveryState("failed", false), engine.Inspect());
            Equal(new RecoveryOutcome("failed", false, false), await engine.TryApplyAsync(NeverMeasure, default));
            Equal(new RecoveryOutcome("failed", false, false), await engine.RestoreAsync(default));
        }
    }

    private static async Task RestartBeforeWrite(TestRoot test)
    {
        await RunExitingChild("before-forward", test.Root);
        var fake = test.FileProfile();
        var restarted = test.Recovery(fake);
        Equal(new RecoveryState("no-change", false), restarted.Inspect());
        Equal(new RecoveryOutcome("no-change", false, false), await restarted.RestoreAsync(default));
        Writes(fake);
        Equal("retained", (await restarted.TryApplyAsync(Keep, default)).Code);
        Writes(fake, Balanced);
    }

    private static async Task RestartAfterWrite(TestRoot test)
    {
        await RunExitingChild("after-forward", test.Root);
        var fake = test.FileProfile();
        var restarted = test.Recovery(fake);
        Equal(Balanced, fake.Active);
        Equal(new RecoveryState("interrupted", true), restarted.Inspect());
        Equal(new RecoveryOutcome("interrupted", false, false), await restarted.TryApplyAsync(NeverMeasure, default));
        Writes(fake);
        Equal(new RecoveryOutcome("restored", false, true), await restarted.RestoreAsync(default));
        Writes(fake, Saver);
    }

    private static async Task RestartAfterInverse(TestRoot test)
    {
        Equal("retained", (await test.Recovery(test.FileProfile()).TryApplyAsync(Keep, default)).Code);
        await RunExitingChild("after-inverse", test.Root);
        var fake = test.FileProfile();
        var restarted = test.Recovery(fake);
        Equal(Saver, fake.Active);
        Equal(new RecoveryState("no-change", false), restarted.Inspect());
        Equal(new RecoveryOutcome("no-change", false, false), await restarted.RestoreAsync(default));
        Writes(fake);
    }

    private static async Task RunExitingChild(string checkpoint, string root)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--simulate-exit");
        start.ArgumentList.Add(checkpoint);
        start.ArgumentList.Add(root);
        using var child = Process.Start(start)!;
        try { await child.WaitForExitAsync().WaitAsync(Timeout); }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
        Equal(42, child.ExitCode);
    }

    private static async Task<int> ExitingChild(string checkpoint, string root)
    {
        var fake = TestRoot.FileProfile(root);
        fake.OnSet = scheme =>
        {
            if (checkpoint != "before-forward")
                fake.Set(scheme);
            Environment.Exit(42); // Skip unwind/disposal at the fake external-write boundary.
            return false;
        };
        var engine = new PowerRecovery(fake, Path.Combine(root, "journal"));
        if (checkpoint == "after-inverse")
            await engine.RestoreAsync(default);
        else
            await engine.TryApplyAsync(NeverMeasure, default);
        return 1;
    }

    private static Task<bool> Keep(CancellationToken _) => Task.FromResult(true);
    private static Task<bool> NeverMeasure(CancellationToken _) => throw new InvalidOperationException("Unexpected measurement.");
    private static void Writes(FakeProfile fake, params Guid[] expected) =>
        Check(fake.Writes.SequenceEqual(expected), $"Expected writes [{string.Join(", ", expected)}], got [{string.Join(", ", fake.Writes)}].");

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}; got {actual}.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeProfile(Guid? active) : IPowerProfile
    {
        public Guid? Active { get; set; } = active;
        public bool? Ac { get; set; } = true;
        public bool BalancedAvailable { get; set; } = true;
        public int ReadCount { get; private set; }
        public List<Guid> Writes { get; } = [];
        public Func<int, PowerSnapshot>? OnRead { get; set; }
        public Func<Guid, bool>? OnSet { get; set; }
        public Action<Guid>? Save { get; init; }

        public PowerSnapshot Snapshot() => new(Active, BalancedAvailable, Ac);
        public PowerSnapshot Read()
        {
            ReadCount++;
            return OnRead?.Invoke(ReadCount) ?? Snapshot();
        }
        public bool TrySetActive(Guid scheme)
        {
            Writes.Add(scheme);
            return OnSet?.Invoke(scheme) ?? Set(scheme);
        }
        public bool Set(Guid scheme)
        {
            Active = scheme;
            Save?.Invoke(scheme);
            return true;
        }
    }

    private sealed class TestRoot : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("GameTune.Recovery.Tests-").FullName;
        public string DirectoryPath => Path.Combine(Root, "journal");
        public string Journal => Path.Combine(DirectoryPath, "power-scheme.journal");
        public PowerRecovery Recovery(FakeProfile fake) => new(fake, DirectoryPath);
        public FakeProfile FileProfile() => FileProfile(Root);

        public static FakeProfile FileProfile(string root)
        {
            var path = Path.Combine(root, "fake-active-scheme.txt");
            return new(File.Exists(path) ? Guid.Parse(File.ReadAllText(path)) : Saver)
            {
                Save = scheme =>
                {
                    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                    stream.Write(System.Text.Encoding.ASCII.GetBytes(scheme.ToString("D")));
                    stream.Flush(flushToDisk: true);
                }
            };
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existingPath, IntPtr security);
}

using GameTune.Benchmarks;
using GameTune.Diagnostics;
using GameTune.Optimization;
using GameTune.Recovery;
using GameTune.Windows.Power;

var checks = new (string Name, Func<Task> Check)[]
{
    ("Unknown systems do not qualify", UnknownSystem),
    ("Custom plans, battery and missing plans are preserved", CheckPowerEligibility),
    ("Unclean shutdowns and unavailable events block a trial", ReviewEvents),
    ("Read-only mode makes no writes and requests no consent", AuditMode),
    ("Declining consent preserves the original plan", DeclineConsent),
    ("A fresh warning stops changes after consent", WarnBeforeWriting),
    ("Measurable benefit is retained and can be restored after restart", KeepAndRestore),
    ("No clear benefit restores the original scheme", RejectGain),
    ("New stability findings trigger rollback", RejectStability),
};

var failures = 0;
foreach (var (name, check) in checks)
{
    try { await check(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{checks.Length - failures}/{checks.Length} checks passed. No Windows power writes; all trials use a fake profile.");
return failures == 0 ? 0 : 1;

static Task UnknownSystem()
{
    Expect(PlanDecision.UnsupportedWindows, PowerRule.Evaluate(Healthy(), Eligible(), false, true));
    Expect(PlanDecision.RecoveryRequired, PowerRule.Evaluate(Healthy(), Eligible(), true, false));
    return Task.CompletedTask;
}

static Task CheckPowerEligibility()
{
    Expect(PlanDecision.CustomPlan, PowerRule.Evaluate(Healthy(), Eligible() with { ActiveScheme = Guid.NewGuid() }, true, true));
    Expect(PlanDecision.AlreadyBalanced, PowerRule.Evaluate(Healthy(), Eligible() with { ActiveScheme = PowerSchemes.Balanced }, true, true));
    Expect(PlanDecision.MainsRequired, PowerRule.Evaluate(Healthy(), Eligible() with { OnAcPower = false }, true, true));
    Expect(PlanDecision.BalancedUnavailable, PowerRule.Evaluate(Healthy(), Eligible() with { BalancedAvailable = false }, true, true));
    return Task.CompletedTask;
}

static Task ReviewEvents()
{
    Expect(PlanDecision.HealthReview, PowerRule.Evaluate(UncleanShutdown(), Eligible(), true, true));
    var partial = Healthy() with { Findings = [new("events_partial", "", FindingLevel.Information)] };
    Expect(PlanDecision.DiagnosticsIncomplete, PowerRule.Evaluate(partial, Eligible(), true, true));
    return Task.CompletedTask;
}

static Task AuditMode() => WithFixtureAsync(async fixture =>
{
    var result = await fixture.Run(false, _ => throw new InvalidOperationException("Read-only mode prompted."), RecheckHealthy);
    Expect("OptAuditOnly", result.Stage);
    Expect(0, fixture.Profile.Writes.Count);
    Expect(0, fixture.Measurements);
});

static Task DeclineConsent() => WithFixtureAsync(async fixture =>
{
    var result = await fixture.Run(true, _ => Task.FromResult(false), RecheckHealthy);
    Expect("OptDeclined", result.Stage);
    Expect(0, fixture.Profile.Writes.Count);
    Expect(1, fixture.Measurements);
});

static Task WarnBeforeWriting() => WithFixtureAsync(async fixture =>
{
    var result = await fixture.Run(true, Approve, _ => Task.FromResult(UncleanShutdown()));
    Expect(PlanDecision.HealthReview, result.Plan.Decision);
    Expect(0, fixture.Profile.Writes.Count);
});

static Task KeepAndRestore() => WithFixtureAsync(async fixture =>
{
    var result = await fixture.Run(true, Approve, RecheckHealthy);
    Expect("retained", result.Operation?.Code);
    Expect(true, result.Comparison?.ConfirmedImprovement);
    Expect(PowerSchemes.Balanced, fixture.Profile.Current);
    var recovered = new PowerRecovery(fixture.Profile, fixture.Directory);
    Expect(true, recovered.Inspect().CanRestore);
    var restored = await recovered.RestoreAsync(default);
    Expect(true, restored.Restored);
    Expect(PowerSchemes.PowerSaver, fixture.Profile.Current);
});

static Task RejectGain() => WithFixtureAsync(async fixture =>
{
    fixture.After = 99;
    var result = await fixture.Run(true, Approve, RecheckHealthy);
    Expect(false, result.Comparison?.ConfirmedImprovement);
    Expect(true, result.Operation?.Restored);
    Expect(PowerSchemes.PowerSaver, fixture.Profile.Current);
});

static Task RejectStability() => WithFixtureAsync(async fixture =>
{
    var checks = 0;
    var result = await fixture.Run(true, Approve,
        _ => Task.FromResult(++checks == 1 ? Healthy() : UncleanShutdown()));
    Expect(true, result.Operation?.Restored);
    Expect(PowerSchemes.PowerSaver, fixture.Profile.Current);
});

static Task<bool> Approve(CancellationToken _) => Task.FromResult(true);
static Task<DiagnosticReport> RecheckHealthy(CancellationToken _) => Task.FromResult(Healthy());
static DiagnosticReport Healthy() => new(DateTimeOffset.UtcNow, [], [], 7);
static PowerSnapshot Eligible() => new(PowerSchemes.PowerSaver, true, true);
static DiagnosticReport UncleanShutdown() =>
    Healthy() with { Findings = [new("unexpected_shutdowns", "", FindingLevel.Warning)] };

static async Task WithFixtureAsync(Func<TrialFixture, Task> check)
{
    using var fixture = new TrialFixture();
    await check(fixture);
}

static void Expect<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; got {actual}.");
}

sealed class FakeProfile : IPowerProfile
{
    public Guid Current { get; private set; } = PowerSchemes.PowerSaver;
    public List<Guid> Writes { get; } = [];
    public PowerSnapshot Read() => new(Current, true, true);

    public bool TrySetActive(Guid scheme)
    {
        Writes.Add(scheme);
        Current = scheme;
        return true;
    }
}

sealed class TrialFixture : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "GameTune-Optimization-" + Guid.NewGuid().ToString("N"));
    public FakeProfile Profile { get; } = new();
    public int Measurements { get; private set; }
    public double After { get; set; } = 70;

    public Task<OptimizationUpdate> Run(bool allow, Func<CancellationToken, Task<bool>> consent,
        Func<CancellationToken, Task<DiagnosticReport>> recheck)
    {
        var run = new OptimizationWorkflow(Profile, new PowerRecovery(Profile, Directory),
            _ => Task.FromResult(new BenchmarkReading(Measurements++ == 0 ? 100 : After, .1)), () => true);
        return run.RunAsync(new DiagnosticReport(DateTimeOffset.UtcNow, [], [], 7), allow, consent, recheck, null, default);
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(Directory))
            System.IO.Directory.Delete(Directory, recursive: true);
    }
}

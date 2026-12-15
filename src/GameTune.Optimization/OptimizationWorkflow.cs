using GameTune.Advisors;
using GameTune.Benchmarks;
using GameTune.Diagnostics;
using GameTune.Recovery;
using GameTune.Windows.Power;

namespace GameTune.Optimization;

public sealed record OptimizationPlan(PlanDecision Decision, PowerSnapshot Power,
    IReadOnlyList<Advice> Repairs, IReadOnlyList<Advice> Bios);

public sealed record OptimizationUpdate(string Stage, OptimizationPlan Plan,
    BenchmarkReading? Before = null, BenchmarkReading? After = null,
    BenchmarkComparison? Comparison = null, RecoveryOutcome? Operation = null,
    PlanDecision? ValidationDecision = null);

public sealed class OptimizationWorkflow(IPowerProfile power, PowerRecovery recovery,
    Func<CancellationToken, Task<BenchmarkReading>> measure, Func<bool>? platformSupported = null)
{
    private readonly Func<bool> _platformSupported = platformSupported ?? WindowsPowerProfile.SupportsTrialPlatform;

    public async Task<OptimizationUpdate> RunAsync(DiagnosticReport report, bool allowChanges,
        Func<CancellationToken, Task<bool>> confirm, Func<CancellationToken, Task<DiagnosticReport>> recheck,
        IProgress<OptimizationUpdate>? progress, CancellationToken ct)
    {
        var state = recovery.Inspect();
        var current = power.Read();
        var plan = new OptimizationPlan(
            PowerRule.Evaluate(report, current, _platformSupported(), JournalAllowsTrial(state)),
            current, RepairAdvisor.Evaluate(report), BiosAdvisor.Evaluate(report));

        ct.ThrowIfCancellationRequested();
        if (plan.Decision != PlanDecision.Ready)
            return new("OptNoChange", plan);
        if (!allowChanges)
            return new("OptAuditOnly", plan);

        progress?.Report(new("OptBaseline", plan));
        var before = await measure(ct).ConfigureAwait(false);
        var measuredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        progress?.Report(new("OptConsent", plan, before));
        if (!await confirm(ct).ConfigureAwait(false))
            return new("OptDeclined", plan, before);

        ct.ThrowIfCancellationRequested();
        if (System.Diagnostics.Stopwatch.GetElapsedTime(measuredAt) > TimeSpan.FromMinutes(2))
            return new("OptExpired", plan, before);

        progress?.Report(new("OptPreflight", plan, before));
        var fresh = await recheck(ct).ConfigureAwait(false);
        var health = PowerRule.ReviewHealth(fresh);
        if (health != PlanDecision.Ready)
            return new("OptNoChange", plan with { Decision = health }, before);

        progress?.Report(new("OptApplying", plan, before));
        BenchmarkReading? after = null;
        BenchmarkComparison? comparison = null;
        PlanDecision? validation = null;
        var operation = await recovery.TryApplyAsync(async trialToken =>
        {
            progress?.Report(new("OptRetest", plan, before));
            after = await measure(trialToken).ConfigureAwait(false);
            comparison = LocalBenchmark.Compare(before, after);
            if (!comparison.ConfirmedImprovement)
                return false;
            if (power.Read().OnAcPower is not true)
            {
                validation = PlanDecision.MainsRequired;
                return false;
            }

            progress?.Report(new("OptValidation", plan, before, after, comparison));
            var verification = await recheck(trialToken).ConfigureAwait(false);
            validation = PowerRule.ReviewHealth(verification);
            if (validation == PlanDecision.Ready && power.Read().OnAcPower is not true)
                validation = PlanDecision.MainsRequired;
            return validation == PlanDecision.Ready;
        }, ct).ConfigureAwait(false);

        return new("OptFinished", plan, before, after, comparison, operation, validation);
    }

    private static bool JournalAllowsTrial(RecoveryState state) =>
        state.Code is "none" or "restored" or "rolled-back" or "no-change";
}

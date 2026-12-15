using System.Windows.Input;
using GameTune.Advisors;
using GameTune.Benchmarks;
using GameTune.Diagnostics;
using GameTune.Network;
using GameTune.Optimization;
using GameTune.Recovery;
using GameTune.Storage;
using GameTune.Windows.Power;

namespace GameTune.App;

public sealed partial class MainViewModel
{
    // Native activation/restore must pass the disposable Windows acceptance gate before release enables new trials.
    private const bool NativePowerTrialsVerified = false;
    private readonly WindowsPowerProfile _power = new();
    private readonly LocalBenchmark _benchmark = new();
    private readonly LocalNetworkBenchmark _localNetwork = new();
    private readonly PowerRecovery _recovery;
    private readonly OptimizationWorkflow _optimization;
    private Task? _optimizationTask;
    private Task? _restoreTask;
    private Task? _benchmarkTask;
    private Task? _networkTask;
    private CancellationTokenSource? _optimizationCancellation;
    private TaskCompletionSource<bool>? _optConsent;
    private OptimizationUpdate? _optimizationUpdate;
    private IReadOnlyList<OptimizationRun> _optimizationHistory = [];
    private RecoveryState? _recoveryState;
    private RecoveryOutcome? _restoreOutcome;
    private BenchmarkReading? _toolBenchmark;
    private LocalNetworkReading? _networkReading;
    private string? _toolNotice;
    private string _optimizationStage = "OptAnalyzing";
    private bool _optimizationOpened;
    private bool _restoring;
    private bool _benchmarking;
    private bool _measuringNetwork;

    public ICommand OptimizeCommand { get; }
    /// <summary>Прежний анализ Codex: диагностика, проверка возможности исправления и советы по BIOS. Теперь на странице «Инструменты».</summary>
    public ICommand DeepAnalysisCommand { get; }
    public ICommand ConfirmOptimizationCommand { get; }
    public ICommand DeclineOptimizationCommand { get; }
    public ICommand CancelOptimizationCommand { get; }
    public ICommand RestorePowerCommand { get; }
    public ICommand BenchmarkCommand { get; }
    public ICommand NetworkCommand { get; }

    private bool ExtraWork => _optimizationCancellation is not null || _restoring || _benchmarking || _measuringNetwork || _inspecting ||
        _gatewayRunning || _healthRunning || FrameCaptureRunning || TuningBusy;
    private bool CanBeginDiagnostic => !_closing && !_initializing && !IsRunning && !ExtraWork;
    private bool CanUseMeasurementTools => CanBeginDiagnostic && !_sampling;
    public bool OptimizationInProgress => _optimizationCancellation is not null;
    public bool IsAwaitingConsent => !_closing && _optimizationCancellation is { IsCancellationRequested: false } &&
        _optimizationStage == "OptConsent" && _optConsent is { Task.IsCompleted: false };
    public bool CanRestorePower => CanBeginDiagnostic && _recoveryState?.CanRestore is true && _audit is null;
    public bool IsTools => CurrentPage == PageId.Tools;
    public bool ShowRestoreAction => CurrentPage == PageId.Recovery && _recoveryState?.CanRestore is true && _audit is null;
    public string OptimizationStage => L[_optimizationStage];

    public IReadOnlyList<DisplayRow> OptimizationRows
    {
        get
        {
            if (_optimizationUpdate is not { } update)
                return [];

            var plan = update.Plan;
            var rows = new List<DisplayRow>
            {
                new(L["OptPowerPlan"], PlanLabel(plan.Power.ActiveScheme)),
                new(L["OptDecision"], L["Decision." + plan.Decision], Source: PowerRule.Documentation),
            };
            if (update.Before is { } before)
                rows.Add(new(L["OptBefore"], FormatBenchmark(before)));
            if (update.After is { } after)
                rows.Add(new(L["OptAfter"], FormatBenchmark(after)));
            if (update.Comparison is { } result)
                rows.Add(new(L["OptComparison"], L.Format(result.ConfirmedImprovement
                    ? "OptPercentImprovement" : "OptNoMeasuredGain", result.ImprovementPercent)));
            if (update.Operation is { } operation)
                rows.Add(new(L["OptOperation"], operation.Restored ? RecoveryLabel("restored") : RecoveryLabel(operation.Code)));
            if (update.ValidationDecision is { } validation && validation != PlanDecision.Ready)
                rows.Add(new(L["OptValidationResult"], L["Decision." + validation]));
            return rows;
        }
    }

    public IReadOnlyList<DisplayRow> RepairRows => _optimizationUpdate?.Plan.Repairs.Select(AdviceRow).ToArray() ?? [];
    public IReadOnlyList<DisplayRow> BiosRows => _optimizationUpdate?.Plan.Bios.Select(AdviceRow).ToArray() ?? [];
    public bool HasOptimizationPlan => _optimizationUpdate is not null;

    private async Task OptimizeAsync()
    {
        if (!CanBeginDiagnostic || _sampling)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var started = DateTimeOffset.UtcNow;
        _optimizationCancellation = cancellation;
        _optConsent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _optimizationUpdate = null;
        _optimizationInspection = null;
        _optimizationStage = "OptAnalyzing";
        if (!_optimizationOpened)
        {
            _optimizationOpened = true;
            RebuildNavigation();
        }
        Navigate(PageId.Optimization);
        Refresh();

        try
        {
            var report = await _diagnostics.ScanAsync(null, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _report = report;
            _inventoryOnly = false;
            _optimizationStage = "OptInspection";
            Refresh();
            _optimizationInspection = await CollectInspectionAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _systemInspection = _optimizationInspection;
            if (_optimizationInspection.Memory?.MismatchedWords > 0)
                report = report with { Findings = [..report.Findings, new("MemoryPattern", "", FindingLevel.Error)] };
            var progress = new Progress<OptimizationUpdate>(update =>
            {
                if (_optimizationCancellation != cancellation || _closing || cancellation.IsCancellationRequested)
                    return;
                _optimizationUpdate = update;
                _optimizationStage = update.Stage;
                Refresh();
            });
            var consent = _optConsent.Task;
            var result = await Task.Run(() => _optimization.RunAsync(report, NativePowerTrialsVerified && _audit is null,
                ct => consent.WaitAsync(ct), ct => _diagnostics.ScanAsync(null, ct), progress, cancellation.Token),
                cancellation.Token);
            _optimizationUpdate = result;
            _optimizationStage = result.Stage;
            await RecordOptimizationAsync(started, result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _optimizationStage = "OptCancelled";
        }
        catch (Exception)
        {
            _optimizationStage = "OptFailed";
        }
        finally
        {
            if (!_closing)
                await RefreshRecoveryAsync();
            _optimizationCancellation = null;
            _optConsent = null;
            Refresh();
        }
    }

    private void SetConsent(bool allow)
    {
        if (!IsAwaitingConsent)
            return;
        _optConsent?.TrySetResult(allow);
        Refresh();
    }

    private async Task RefreshRecoveryAsync()
    {
        try { _recoveryState = await Task.Run(_recovery.Inspect); }
        catch (Exception) { _recoveryState = new RecoveryState("failed", false); }
        Refresh();
    }

    private async Task RecordOptimizationAsync(DateTimeOffset started, OptimizationUpdate result)
    {
        var run = new OptimizationRun(started, result.Stage, result.Plan.Decision.ToString(),
            result.Operation is { Restored: true } ? "restored" : result.Operation?.Code ?? "none",
            Microseconds(result.Before), Microseconds(result.After));
        try
        {
            await Task.Run(() => _store.AddOptimizationRun(run));
            if (!_closing)
                await RefreshHistoryAsync();
        }
        catch (Exception) { _notice = "StoreError"; }
    }

    private IReadOnlyList<DisplayRow> HistoryRows()
    {
        var diagnosticRows = _history.Select(run =>
        {
            var date = run.Timestamp.ToLocalTime().ToString("g", L.Culture);
            var detail = run.Status == "completed" ? L.Format("HistoryRow", date, run.ComponentsChecked, run.Findings) :
                L.Format("HistoryIncomplete", date);
            return (run.Timestamp, Row: new DisplayRow(L[run.Status], detail));
        });
        var optimizationRows = _optimizationHistory.Select(run =>
        {
            var parts = new List<string>
            {
                run.Timestamp.ToLocalTime().ToString("g", L.Culture),
                L[run.Stage],
                run.Outcome != "none" ? RecoveryLabel(run.Outcome) : L["Decision." + run.Decision],
            };
            if (run.BeforeMicroseconds >= 0 && run.AfterMicroseconds >= 0)
                parts.Add(L.Format("HistoryBench", run.BeforeMicroseconds / 1000d, run.AfterMicroseconds / 1000d));
            return (run.Timestamp, Row: new DisplayRow(L["Optimization"], string.Join(" · ", parts)));
        });
        var rows = diagnosticRows.Concat(optimizationRows).OrderByDescending(entry => entry.Timestamp)
            .Take(100).Select(entry => entry.Row).ToArray();
        return rows.Length == 0 ? [new(L["EmptyHistory"], L["HistoryHint"])] : rows;
    }

    private static long Microseconds(BenchmarkReading? reading) => reading?.MedianMs is >= 0 and <= 60_000 and var value
        ? (long)Math.Round(value * 1000) : -1;

    private async Task RestorePowerAsync()
    {
        if (!CanRestorePower)
            return;
        _restoring = true;
        Refresh();
        try { _restoreOutcome = await Task.Run(() => _recovery.RestoreAsync(_lifetime.Token)); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _restoreOutcome = new RecoveryOutcome("failed", false, false); }
        finally
        {
            if (!_closing)
                await RefreshRecoveryAsync();
            _restoring = false;
            Refresh();
        }
    }

    private async Task MeasureBenchmarkAsync()
    {
        if (!CanUseMeasurementTools)
            return;
        _benchmarking = true;
        _toolBenchmark = null;
        _toolNotice = null;
        Refresh();
        try { _toolBenchmark = await _benchmark.MeasureAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _toolNotice = "MeasurementUnavailable"; }
        finally { _benchmarking = false; Refresh(); }
    }

    private async Task MeasureNetworkAsync()
    {
        if (!CanUseMeasurementTools)
            return;
        _measuringNetwork = true;
        _networkReading = null;
        _toolNotice = null;
        Refresh();
        try { _networkReading = await _localNetwork.MeasureAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _toolNotice = "MeasurementUnavailable"; }
        finally { _measuringNetwork = false; Refresh(); }
    }

    private IReadOnlyList<DisplayRow> ToolRows()
    {
        var rows = new List<DisplayRow>
        {
            new(L["CpuLoad"], FormatSample(_sample?.CpuPercent)),
            new(L["RamLoad"], FormatSample(_sample?.MemoryPercent)),
            new(L["BenchTool"], _toolBenchmark is { } sample ? FormatBenchmark(sample) : L[_benchmarking ? "Active" : "NotMeasured"]),
            new(L["NetworkTool"], L["LoopbackScope"]),
        };
        if (_networkReading is { } network)
        {
            rows.Add(new(L["NetworkLatency"], FormatNumber(network.MedianLatencyMs, "ValueMs")));
            rows.Add(new(L["NetworkJitter"], FormatNumber(network.JitterMs, "ValueMs")));
            rows.Add(new(L["NetworkLoss"], FormatNumber(network.PacketLossPercent, "ValuePercent")));
            rows.Add(new(L["NetworkThroughput"], FormatNumber(network.ThroughputMiBPerSecond, "ValueMiBs")));
        }
        else if (_measuringNetwork)
            rows.Add(new(L["NetworkTool"], L["Active"]));
        if (_toolNotice is { } notice)
            rows.Add(new(L["Finding"], L[notice]));
        if (_gatewayRunning || _gateway is not null)
            rows.AddRange(GatewayRows());
        rows.AddRange(BuildInspectionRows(_systemInspection, includeAllProcesses: true));
        return rows;
    }

    private IReadOnlyList<DisplayRow> RecoveryRows()
    {
        var rows = new List<DisplayRow>
        {
            new(L["RecoveryActive"], _recoveryState is { } state ? RecoveryLabel(state.Code) : L["Initializing"]),
        };
        if (_restoreOutcome is { } outcome)
            rows.Add(new(L["OptOperation"], RecoveryLabel(outcome.Code)));
        return rows;
    }

    private DisplayRow AdviceRow(Advice advice)
    {
        var title = L.Contains(advice.Key) ? L[advice.Key] : L["Finding"];
        var detail = string.IsNullOrEmpty(advice.Detail) ? "" :
            L.Contains(advice.Detail) ? L[advice.Detail] : advice.Detail;
        if (advice.Key.EndsWith("_events", StringComparison.Ordinal) || advice.Key == "repair_unexpected_shutdowns")
            detail = L.Format("OptEvidenceCount", detail);
        return new DisplayRow(title, detail, Source: advice.Source);
    }

    private string RecoveryLabel(string code)
    {
        var key = "PowerRecovery." + code;
        return L.Contains(key) ? L[key] : L.Format("RecoveryOther", code);
    }

    private string PlanLabel(Guid? scheme) =>
        L[scheme == PowerSchemes.Balanced ? "OptBalanced" :
            scheme == PowerSchemes.PowerSaver ? "OptSaver" :
            scheme is null ? "Unavailable" : "OptOtherPlan"];

    private string FormatBenchmark(BenchmarkReading sample) =>
        L.Format("BenchValue", sample.MedianMs, sample.VariationPercent);

    private string FormatNumber(double? value, string key) =>
        value is double number && double.IsFinite(number) ? L.Format(key, number) : L["Unavailable"];
}

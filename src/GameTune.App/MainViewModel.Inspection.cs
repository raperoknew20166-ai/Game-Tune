using System.ComponentModel;
using System.Windows.Input;
using GameTune.Benchmarks;
using GameTune.Diagnostics;
using GameTune.Gpu;
using GameTune.Telemetry;
using GameTune.Windows.Gpu;
using GameTune.Windows.Power;
using GameTune.Windows.Workload;

namespace GameTune.App;

public sealed partial class MainViewModel
{
    private readonly MemoryBenchmark _memoryBenchmark = new(WindowsDiagnostics.ReadAvailableMemoryBytes);
    private readonly ProcessWorkload _processWorkload = new();
    private readonly NvidiaSensorReader _nvidia = new();
    private readonly WindowsTelemetryReader _platformTelemetry = new();
    private SystemInspection? _systemInspection;
    private SystemInspection? _optimizationInspection;
    private bool _inspecting;
    private Task? _inspectionTask;

    public ICommand InspectSystemCommand { get; }
    public bool HasSystemInspection => _optimizationInspection is not null;
    public IReadOnlyList<DisplayRow> InspectionRows => BuildInspectionRows(_optimizationInspection, includeAllProcesses: false);

    private async Task InspectSystemAsync()
    {
        if (!CanUseMeasurementTools)
            return;
        _inspecting = true;
        _systemInspection = null;
        Refresh();
        try { _systemInspection = await CollectInspectionAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { _inspecting = false; Refresh(); }
    }

    private async Task<SystemInspection> CollectInspectionAsync(CancellationToken ct)
    {
        // Finish the foreground probes before running the memory or CPU benchmarks to avoid skewing them.
        var power = await Optional(() => Task.Run(() => _power.ReadPolicy(ct), ct), ct).ConfigureAwait(false);
        var nvidia = await Optional(() => Task.Run(() => _nvidia.ReadAsync(ct), ct), ct).ConfigureAwait(false);
        var topology = await Optional(() => _platformTelemetry.ReadCpuTopologyAsync(ct), ct).ConfigureAwait(false);
        var drs = nvidia is { Status: NvidiaReadStatus.Ready }
            ? await Optional(() => Task.Run(() => NvidiaDrsReader.ReadGlobalProfile(ct), ct), ct).ConfigureAwait(false) : null;
        var processes = await Optional(() => _processWorkload.MeasureAsync(ct), ct).ConfigureAwait(false);
        var memory = await Optional(() => _memoryBenchmark.MeasureAsync(ct), ct).ConfigureAwait(false);
        return new(power, nvidia, processes, memory, topology, drs);
    }

    private static async Task<T?> Optional<T>(Func<Task<T>> measure, CancellationToken ct) where T : class?
    {
        try { return await measure().ConfigureAwait(false); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private IReadOnlyList<DisplayRow> BuildInspectionRows(SystemInspection? report, bool includeAllProcesses)
    {
        if (report is null)
            return includeAllProcesses && _inspecting ? [new(L["InspectSystem"], L["Active"])] : [];

        var rows = new List<DisplayRow>();
        if (report.Power is { } power)
        {
            rows.Add(new(L["SavedPowerPolicy"], power.SchemeCount is int count
                ? L.Format("PowerPolicySummary", power.ActiveName ?? L["Unavailable"], count)
                : power.ActiveName ?? L["Unavailable"]));
            foreach (var index in power.Settings)
            {
                var ac = FormatSetting(index.Setting, index.Ac);
                var dc = FormatSetting(index.Setting, index.Dc);
                rows.Add(new(L["PowerSetting." + index.Setting], L.Format("PowerPolicyValue", ac, dc)));
            }
        }
        else
            rows.Add(new(L["SavedPowerPolicy"], L["Unavailable"]));

        if (report.Gpu is { Status: NvidiaReadStatus.Ready } gpu)
        {
            foreach (var card in gpu.Adapters)
            {
                string memoryUsage = card.UsedMiB is double used && card.TotalMiB is double total && used <= total
                    ? L.Format("GpuMemory", used, total) : L["Unavailable"];
                rows.Add(new(card.Name, L.Format("GpuSensors", FormatNumber(card.TemperatureCelsius, "GpuTemp"),
                    FormatNumber(card.UtilizationPercent, "GpuUtil"), FormatNumber(card.GraphicsClockMhz, "GpuClock"),
                    FormatNumber(card.PowerWatts, "GpuPower"), memoryUsage)));
            }
        }
        else
            rows.Add(new(L["NvidiaSensors"], L[report.Gpu is { } reportGpu ? "GpuSensor." + reportGpu.Status : "Unavailable"]));

        if (report.Topology?.Topology is { } topology)
            rows.Add(new(L["CpuTopology"], L.Format("CpuTopologySummary", topology.PhysicalCoreCount,
                topology.LogicalProcessorCount, topology.PackageCount)));
        if (report.Drs is { Profile: { } profile } drs)
            rows.Add(new(L["NvidiaGlobalProfile"], drs.VSync is { } sync
                ? L.Format("NvidiaGlobalProfileVsync", profile.Name, $"0x{sync.CurrentValue:X8}") : profile.Name));

        if (report.Memory is { Status: MemoryBenchmarkStatus.Complete } memory)
        {
            var wrong = memory.MismatchedWords is long mismatches ? L.Format("MemoryPatternValue", mismatches) : L["Unavailable"];
            rows.Add(new(L["MemoryCopy"], FormatNumber(memory.CopyMiBPerSecond, "ValueMiBs")));
            rows.Add(new(L["MemoryLatency"], FormatNumber(memory.DependentReadNs, "ValueNs")));
            rows.Add(new(L.Format("MemoryPattern", memory.AllocatedMiB), wrong,
                memory.MismatchedWords > 0 ? "#FF785A" : "#F4F2EF"));
        }
        else
            rows.Add(new(L["MemoryTest"], L[report.Memory is { } reportMemory ? "MemoryTest." + reportMemory.Status : "Unavailable"]));

        if (report.Processes is { } workload)
        {
            rows.Add(new(L["ProcessMeasure"], L.Format(workload.Truncated ? "ProcessCoverageLimited" : "ProcessCoverage",
                workload.Observed, workload.Unavailable)));
            foreach (var load in workload.Processes.Take(includeAllProcesses ? 8 : 3))
                rows.Add(new(load.Name, L.Format("ProcessLoad", FormatNumber(load.CpuPercentOfOneCore, "ValuePercent"),
                    load.WorkingSetBytes / (1024d * 1024))));
        }
        else
            rows.Add(new(L["ProcessMeasure"], L["Unavailable"]));
        return rows;
    }

    private string FormatSetting(PowerSetting setting, uint? index) => index is not uint value ? L["Unavailable"] :
        setting is PowerSetting.CpuMinimum or PowerSetting.CpuMaximum or PowerSetting.CpuEnergyPreference ? L.Format("ValuePercent", value) :
        setting == PowerSetting.UsbSelectiveSuspend ? L[value == 0 ? "Disabled" : "Enabled"] :
        L.Format("PolicyIndex", value);

    private sealed record SystemInspection(PowerPolicyReading? Power, NvidiaSensorReading? Gpu,
        WorkloadReading? Processes, MemoryBenchmarkReading? Memory, CpuTopologyReading? Topology, NvidiaDrsGlobalRead? Drs);
}

using System.ComponentModel;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using static GameTune.Diagnostics.ProbeJson;

namespace GameTune.Diagnostics;

public sealed class WindowsDiagnostics
{
    private const int StageCount = 3;
    private const ulong GiB = 1UL << 30;
    private readonly Providers providers;

    public WindowsDiagnostics() : this(new Providers { VideoMemory = DxgiInventory.Read }) { }

    internal WindowsDiagnostics(Providers providers) => this.providers = providers;

    internal sealed record Providers
    {
        internal Func<PowerShellProbe.Kind, CancellationToken, Task<JsonDocument>> Probe { get; init; } = PowerShellProbe.ReadAsync;
        internal Func<uint> LogicalProcessors { get; init; } = WindowsMetrics.LogicalProcessorCount;
        internal Func<WindowsMetrics.MemoryReading?> Memory { get; init; } = WindowsMetrics.ReadMemory;
        internal Func<string> OperatingSystem { get; init; } = ReadOsVersion;
        internal Func<(int Active, int Total)> Network { get; init; } = ReadNetworkCounts;
        internal Func<CancellationToken, HardwareRow[]> Displays { get; init; } = DisplayModes.Read;
        internal Func<CancellationToken, HardwareRow[]> VideoMemory { get; init; } = _ => [];
    }

    /// <summary>Runs local, read-only checks and returns any usable data even if a collector fails.</summary>
    /// <remarks>
    /// Progress (completed/total/key): 0/3/inventory, 1/3/events, 2/3/summary, 3/3/summary.
    /// Cancellation aborts the scan without returning a report. Await the task to finish helper cleanup.
    /// </remarks>
    public Task<DiagnosticReport> ScanAsync(IProgress<ScanStep>? progress, CancellationToken ct) =>
        Task.Run(() => ScanCoreAsync(progress, ct), ct);

    /// <summary>Runs the same local, read-only inventory checks as a scan, without reading events or writing history.</summary>
    /// <remarks>Up to six checks contribute to the report. Await the task on cancellation to finish helper cleanup.</remarks>
    public Task<DiagnosticReport> InventoryAsync(CancellationToken ct) =>
        Task.Run(async () =>
        {
            var (inventory, details) = await ReadInventoryAsync(ct).ConfigureAwait(false);
            var report = BuildReport(inventory, details);
            ct.ThrowIfCancellationRequested();
            return report;
        }, ct);

    /// <summary>Measures CPU busy time over 300 ms and reads current physical memory usage.</summary>
    /// <remarks>CPU is unavailable on hosts with multiple processor groups.</remarks>
    public static ulong? ReadAvailableMemoryBytes() => WindowsMetrics.ReadMemory()?.Available;

    public static async Task<LoadSample> SampleAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cpu = await WindowsMetrics.SampleCpuAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var memory = WindowsMetrics.ReadMemory()?.UsedPercent;
        ct.ThrowIfCancellationRequested();
        return new LoadSample(cpu, memory);
    }

    private async Task<DiagnosticReport> ScanCoreAsync(IProgress<ScanStep>? progress, CancellationToken ct)
    {
        Report(0, "inventory");
        var (inventory, details) = await ReadInventoryAsync(ct).ConfigureAwait(false);

        Report(1, "events");
        var events = await IsolateAsync(ReadEventsAsync, "events_unavailable", "Recent system events could not be checked.", ct)
            .ConfigureAwait(false);

        Report(2, "summary");
        var report = BuildReport(inventory.Append(events), details);
        Report(3, "summary");
        ct.ThrowIfCancellationRequested();
        return report;

        void Report(int completed, string key)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new ScanStep(completed, StageCount, key));
        }
    }

    private async Task<(Check[] Inventory, HardwareRow[][] Details)> ReadInventoryAsync(CancellationToken ct)
    {
        // Snapshot RAM before starting the short-lived inventory processes.
        var ram = IsolateAsync(_ => Task.FromResult(ReadRam()), "ram_unavailable", "Physical memory status is unavailable.", ct);
        var cpu = IsolateAsync(ReadCpuAsync, "cpu_details_unavailable", "Processor details are unavailable.", ct);
        var gpu = IsolateAsync(ReadGpuAsync, "gpu_unavailable", "Display adapter inventory is unavailable.", ct);
        var disk = IsolateAsync(ReadDiskAsync, "disk_unavailable", "Fixed volume capacity is unavailable.", ct);
        var os = IsolateAsync(_ => Task.FromResult(Check.Inventory("os", providers.OperatingSystem())), "os_unavailable", "Windows version details are unavailable.", ct);
        var network = IsolateAsync(_ => Task.FromResult(ReadNetwork()), "network_unavailable", "Network adapter status is unavailable.", ct);
        var platform = ReadOptionalAsync(ReadPlatformAsync, ct);
        var displays = ReadOptionalAsync(token => Task.FromResult(providers.Displays(token)), ct);
        var videoMemory = ReadOptionalAsync(token => Task.FromResult(providers.VideoMemory(token)), ct);
        var inventoryRead = Task.WhenAll(cpu, gpu, ram, os, disk, network);
        var detailsRead = Task.WhenAll(platform, displays, videoMemory);
        await Task.WhenAll(inventoryRead, detailsRead).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (await inventoryRead.ConfigureAwait(false), await detailsRead.ConfigureAwait(false));
    }

    private static DiagnosticReport BuildReport(IEnumerable<Check> checks, HardwareRow[][] details)
    {
        var results = checks.ToArray();
        return new DiagnosticReport(
            DateTimeOffset.UtcNow,
            Array.AsReadOnly(results.Select(check => check.Row).OfType<HardwareRow>()
                .Concat(details.SelectMany(rows => rows)).ToArray()),
            Array.AsReadOnly(results.SelectMany(check => check.Findings).OrderByDescending(finding => finding.Level).ToArray()),
            results.Count(check => check.Success));
    }

    private async Task<HardwareRow[]> ReadPlatformAsync(CancellationToken ct)
    {
        using var data = await providers.Probe(PowerShellProbe.Kind.Platform, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return PlatformInventory.Parse(data.RootElement);
    }

    private async Task<Check> ReadCpuAsync(CancellationToken ct)
    {
        try
        {
            using var data = await providers.Probe(PowerShellProbe.Kind.Cpu, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var rows = Entries(data.RootElement, 16).ToArray();
            var models = rows.Select(row => DeviceText(row, "name")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (models.Length > 0)
            {
                var counts = rows.Select(row => (Cores: Int(row, "cores"), Threads: Int(row, "threads"))).ToArray();
                var hasCores = counts.All(count => count.Cores > 0 && count.Cores <= count.Threads);
                var threadCount = counts.All(count => count.Threads > 0)
                    ? counts.Sum(count => (long)count.Threads!.Value) : ReadLogicalProcessorCount();
                var model = string.Join("; ", models);
                var value = hasCores && threadCount > 0
                    ? $"{model} ({counts.Sum(count => (long)count.Cores!.Value)} cores / {threadCount} logical processors)"
                    : threadCount > 0 ? $"{model} ({threadCount} logical processors)" : model;
                return hasCores
                    ? Check.Inventory("cpu", value)
                    : Check.Inventory("cpu", value, new Finding("cpu_details_unavailable", "Some processor details could not be read.", FindingLevel.Information));
            }
        }
        catch (Exception ex) when (IsCollectionFailure(ex)) { }

        ct.ThrowIfCancellationRequested();
        var logical = ReadLogicalProcessorCount();
        const string detail = "Processor model and core details could not be read.";
        return logical > 0
            ? Check.Inventory("cpu", $"{logical} logical processors", new Finding("cpu_details_unavailable", detail, FindingLevel.Information))
            : Check.Unavailable("cpu_details_unavailable", detail);
    }

    private uint ReadLogicalProcessorCount()
    {
        try { return providers.LogicalProcessors(); }
        catch (Exception ex) when (IsCollectionFailure(ex)) { return 0; }
    }

    private async Task<Check> ReadGpuAsync(CancellationToken ct)
    {
        using var data = await providers.Probe(PowerShellProbe.Kind.Gpu, ct).ConfigureAwait(false);
        var adapters = new List<string>();
        var codes = new SortedSet<int>();
        var basicDriver = false;
        foreach (var row in Entries(data.RootElement, 16))
        {
            var model = DeviceText(row, "name");
            if (model is not null)
            {
                basicDriver |= model.Equals("Microsoft Basic Display Adapter", StringComparison.OrdinalIgnoreCase);
                adapters.Add(Version.TryParse(DeviceText(row, "driver", 32), out var version) ? $"{model} ({version})" : model);
            }

            // Configuration Manager problem codes; 22 is disabled, not necessarily a fault.
            if (Int(row, "errorCode") is >= 1 and <= 57 and not 22 and var code)
                codes.Add(code);
        }

        var findings = new List<Finding>();
        if (codes.Count != 0)
        {
            var codeList = string.Join(", ", codes);
            findings.Add(new("gpu_device_problem", $"Windows reported display device problem code(s): {codeList}.", FindingLevel.Warning)
            { Arguments = [codeList] });
        }
        if (basicDriver)
            findings.Add(new("gpu_basic_driver", "A display device is using the Microsoft Basic Display Adapter driver.", FindingLevel.Warning));
        if (adapters.Count == 0)
            findings.Add(new("gpu_unavailable", "No display adapter models could be read.", FindingLevel.Information));

        return new Check(adapters.Count != 0 || codes.Count != 0,
            adapters.Count == 0 ? null : new HardwareRow("gpu", string.Join("; ", adapters)), findings);
    }

    private Check ReadRam()
    {
        if (providers.Memory() is not { } memory)
            return Check.Unavailable("ram_unavailable", "Physical memory status is unavailable.");

        var value = $"{FormatGiB(memory.Total)} usable; {FormatGiB(memory.Available)} available";
        return memory.Available < 2 * GiB && memory.UsedPercent >= 85
            ? Check.Inventory("ram", value, new Finding("low_memory", $"Only {FormatGiB(memory.Available)} of physical memory was available at scan start.", FindingLevel.Warning)
            { Arguments = [ToGiB(memory.Available)] })
            : Check.Inventory("ram", value);
    }

    private static string ReadOsVersion()
    {
        var version = Environment.OSVersion.Version;
        var identifier = version.ToString(3);
        var release = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key?.GetValue("UBR") is int revision && revision >= 0)
                identifier += $".{revision}";
            if (key?.GetValue("DisplayVersion") is string { Length: 4 } marker &&
                char.IsAsciiDigit(marker[0]) && char.IsAsciiDigit(marker[1]) && marker[2] == 'H' && marker[3] is '1' or '2')
            {
                release = $" {marker}";
            }
        }
        catch (Exception ex) when (IsCollectionFailure(ex)) { }

        return $"Windows{release} (build {identifier}, {RuntimeInformation.OSArchitecture})";
    }

    private async Task<Check> ReadDiskAsync(CancellationToken ct)
    {
        using var data = await providers.Probe(PowerShellProbe.Kind.Disk, ct).ConfigureAwait(false);
        var volumes = new List<(bool? System, ulong Size, ulong Free)>();
        foreach (var row in Entries(data.RootElement, 26))
        {
            if (UInt64(row, "size") is > 0 and < ulong.MaxValue and var sizeBytes &&
                UInt64(row, "free") is ulong freeBytes && freeBytes <= sizeBytes)
            {
                var isSystem = Property(row, "system").ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => (bool?)null
                };
                volumes.Add((isSystem, sizeBytes, freeBytes));
            }
        }

        if (volumes.Count == 0)
            return Check.Unavailable("disk_unavailable", "No fixed volumes with usable capacity readings were found.");

        var rows = new List<string>();
        var findings = new List<Finding>();
        foreach (var volume in volumes.OrderByDescending(volume => volume.System).ThenByDescending(volume => volume.Size))
        {
            rows.Add($"{(volume.System == true ? "System: " : "")}{FormatGiB(volume.Free)} free / {FormatGiB(volume.Size)}");
            var freeRatio = volume.Free / (double)volume.Size;
            if (volume.System is bool isSystem &&
                (isSystem ? volume.Free < 10 * GiB || (freeRatio < 0.05 && volume.Free < 20 * GiB)
                : volume.Free < 10 * GiB && freeRatio < 0.10))
            {
                var label = isSystem ? "The Windows volume" : "A fixed volume";
                findings.Add(new("low_disk_space", $"{label} has {FormatGiB(volume.Free)} free of {FormatGiB(volume.Size)}.", FindingLevel.Warning)
                { Arguments = [isSystem, ToGiB(volume.Free), ToGiB(volume.Size)] });
            }
        }

        return new Check(true, new HardwareRow("disk", string.Join("; ", rows)), findings);
    }

    private static (int Active, int Total) ReadNetworkCounts()
    {
        var adapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .ToArray();
        return (adapters.Count(adapter => adapter.OperationalStatus == OperationalStatus.Up), adapters.Length);
    }

    private Check ReadNetwork()
    {
        var (active, total) = providers.Network();
        var value = $"{active} active / {total} adapters";
        return active == 0
            ? Check.Inventory("network", value, new Finding("network_disconnected", "No active non-loopback, non-tunnel adapters were detected.", FindingLevel.Information))
            : Check.Inventory("network", value);
    }

    private async Task<Check> ReadEventsAsync(CancellationToken ct)
    {
        using var data = await providers.Probe(PowerShellProbe.Kind.Events, ct).ConfigureAwait(false);
        var findings = new List<Finding>();
        var available = 0;
        foreach (var (key, label, level) in EventKinds)
        {
            if (Int(data.RootElement, key) is not int count || count is < 0 or > 100)
                continue;
            available++;
            if (count > 0)
            {
                var countText = count == 100 ? "100+" : count.ToString(CultureInfo.CurrentCulture);
                findings.Add(new(key, $"{countText} {label} in the last 7 days.", level) { Arguments = [count] });
            }
        }

        if (available == 0)
            return Check.Unavailable("events_unavailable", "Recent system events could not be checked.");
        if (available < EventKinds.Length)
            findings.Add(new("events_partial", "Some recent system event categories could not be checked.", FindingLevel.Information));

        return new Check(true, null, findings);
    }

    private static readonly (string Key, string Label, FindingLevel Level)[] EventKinds =
    [
        ("unexpected_shutdowns", "unexpected shutdown event(s)", FindingLevel.Warning),
        ("hardware_error_events", "Windows hardware error report(s), including corrected errors", FindingLevel.Warning),
        ("disk_error_events", "disk bad-block event(s)", FindingLevel.Error),
        ("disk_io_events", "disk I/O or retry event(s)", FindingLevel.Warning),
        ("display_reset_events", "display driver recovery event(s)", FindingLevel.Warning),
        ("memory_pressure_events", "Windows resource exhaustion event(s)", FindingLevel.Warning)
    ];

    private static async Task<HardwareRow[]> ReadOptionalAsync(Func<CancellationToken, Task<HardwareRow[]>> read, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return await read(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCollectionFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            return [];
        }
    }

    private static async Task<Check> IsolateAsync(Func<CancellationToken, Task<Check>> collect, string key, string detail, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return await collect(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCollectionFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            return Check.Unavailable(key, detail);
        }
    }

    private static bool IsCollectionFailure(Exception ex) => ex is
        Win32Exception or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException or
        SecurityException or TimeoutException or DllNotFoundException or EntryPointNotFoundException;

    private static double ToGiB(ulong bytes) => bytes / (double)GiB;

    private static string FormatGiB(ulong bytes) => $"{ToGiB(bytes):0.0} GiB";

    private sealed record Check(bool Success, HardwareRow? Row, IReadOnlyList<Finding> Findings)
    {
        internal static Check Inventory(string key, string value, params Finding[] findings) =>
            new(true, new HardwareRow(key, value), findings);

        internal static Check Unavailable(string key, string detail) =>
            new(false, null, [new Finding(key, detail, FindingLevel.Information)]);
    }
}

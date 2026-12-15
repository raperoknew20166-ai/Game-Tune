using System.ComponentModel;
using System.Text.Json;
using GameTune.Diagnostics;
using static TestSupport;
using Kind = GameTune.Diagnostics.PowerShellProbe.Kind;

internal static class DiagnosticChecks
{
    private const ulong GiB = 1UL << 30;
    private const string PrivateFixture = @"synthetic-user@example.invalid\fixture";

    internal static async Task InventoryAsync()
    {
        var calls = new List<Kind>();
        var diagnostics = new WindowsDiagnostics(Synthetic((kind, _) =>
        {
            calls.Add(kind);
            return Data(kind);
        }));

        var inventory = await diagnostics.InventoryAsync(CancellationToken.None);
        Assert(calls.SequenceEqual(new[] { Kind.Cpu, Kind.Gpu, Kind.Disk, Kind.Platform }), "Startup invoked an unexpected probe.");
        var progress = new StepLog();
        var scan = await diagnostics.ScanAsync(progress, CancellationToken.None);
        Assert(calls.Count(kind => kind == Kind.Events) == 1, "The explicit scan should read events once.");
        Assert(scan.Hardware.SequenceEqual(inventory.Hardware), "Startup and the explicit scan used different inventory.");
        Assert(inventory.ComponentsChecked == 6 && scan.ComponentsChecked == 7, "Event/supplemental check accounting is wrong.");
        Assert(inventory.Findings.Count == 0 && scan.Findings.Count == 0, "Real zero event counts should not produce warnings.");
        Assert(progress.Steps.SequenceEqual(CompletedSteps), "Scan progress changed.");
    }

    internal static async Task FailuresAsync()
    {
        var diagnostics = new WindowsDiagnostics(Synthetic((kind, _) => kind switch
        {
            Kind.Cpu => Task.FromException<JsonDocument>(new UnauthorizedAccessException(PrivateFixture)),
            Kind.Gpu => Task.FromException<JsonDocument>(new Win32Exception(2, PrivateFixture)),
            Kind.Disk => Task.FromException<JsonDocument>(new TimeoutException(PrivateFixture)),
            Kind.Platform => Json("{"),
            _ => Data(kind)
        }) with
        {
            Network = () => throw new IOException(PrivateFixture),
            Displays = _ => throw new UnauthorizedAccessException(PrivateFixture)
        });
        var report = await diagnostics.ScanAsync(null, CancellationToken.None);
        Assert(report.ComponentsChecked == 4, "CPU fallback, memory, OS and events should survive independent failures.");
        Assert(report.Hardware.Select(row => row.Key).SequenceEqual(new[] { "cpu", "ram", "os" }) &&
            report.Hardware[0].Value == "8 logical processors", "CPU fallback or surviving hardware rows were lost.");
        Assert(report.Findings.Select(finding => finding.Key).ToHashSet().SetEquals(
            ["cpu_details_unavailable", "gpu_unavailable", "disk_unavailable", "network_unavailable"]),
            "Failures did not map to collection gaps.");
        Assert(report.Findings.All(finding => finding.Level == FindingLevel.Information &&
            !finding.Detail.Contains(PrivateFixture)), "Provider errors leaked raw details or became warnings.");
    }

    internal static async Task MixedRecordsAsync()
    {
        var diagnostics = new WindowsDiagnostics(Synthetic((kind, _) => kind switch
        {
            Kind.Cpu => Json("""[null,{"name":"Synthetic CPU","cores":4,"threads":8},{"name":"Unknown","cores":[],"threads":"8"}]"""),
            Kind.Gpu => Json("""
                [7,{"name":"\uD800"},{"name":"Synthetic GPU","driver":"1.2.3.4","errorCode":0},
                {"name":"Microsoft Basic Display Adapter","driver":{},"errorCode":22},
                {"name":"synthetic-user@example.invalid","errorCode":2147483647},
                {"name":null,"errorCode":43}]
                """),
            Kind.Disk => Json("""
                [false,{"system":true,"size":"99","free":0},{"size":5,"free":9},
                {"system":"true","size":107374182400,"free":0},
                {"system":true,"size":107374182400,"free":0}]
                """),
            Kind.Platform => Json("""
                {"board":[false, {"maker":"Synthetic","product":"Unknown","model":"Board-A"}],
                 "bios":[{"maker":"Synthetic","version":"1.0","smbiosMajor":3,"smbiosMinor":null}],
                 "memory":[null,{"size":"99"},{"size":0},{"size":18446744073709551615},
                           {"size":8589934592,"type":31},{"size":8589934592,"type":34,"rate":4800,"part":"AA/BB"}]}
                """),
            _ => Json("""
                {"unexpected_shutdowns":0,"hardware_error_events":100,"disk_error_events":2,
                 "disk_io_events":"3","display_reset_events":101,"memory_pressure_events":null}
                """)
        }));
        var report = await diagnostics.ScanAsync(null, CancellationToken.None);
        var rows = report.Hardware.ToDictionary(row => row.Key, row => row.Value);
        var findings = report.Findings.ToDictionary(finding => finding.Key);
        Assert(report.ComponentsChecked == 7 && rows.Count == 10, "Valid sibling inventory was discarded.");
        Assert(rows["cpu"] == "Synthetic CPU (8 logical processors)" && findings.ContainsKey("cpu_details_unavailable"),
            "Malformed CPU counts lost the model or invented a core count.");
        Assert(rows["gpu"] == "Synthetic GPU (1.2.3.4); Microsoft Basic Display Adapter" &&
            findings["gpu_device_problem"].Arguments.SequenceEqual(new object[] { "43" }) &&
            findings.ContainsKey("gpu_basic_driver"), "GPU parsing accepted malformed data or missed a valid problem.");
        Assert(rows["disk"].StartsWith("System: ", StringComparison.Ordinal) &&
            findings["low_disk_space"].Arguments.SequenceEqual(new object[] { true, 0d, 100d }),
            "Disk parsing guessed a system role or rejected a genuine zero-free volume.");
        Assert(rows["board"] == "Synthetic Board-A" && rows["bios"] == "Synthetic 1.0" &&
            rows["ram_modules"] == "1 x 8 GiB DDR5 (AA/BB)", "Malformed platform data or an ambiguous memory rate was rendered.");
        Assert(findings["hardware_error_events"].Detail.StartsWith("100+", StringComparison.Ordinal) &&
            findings["hardware_error_events"].Arguments.SequenceEqual(new object[] { 100 }) &&
            findings.ContainsKey("events_partial") && report.Findings[0].Key == "disk_error_events",
            "Event coverage, capped count, or severity ordering is wrong.");
        Assert(!findings.ContainsKey("unexpected_shutdowns") && !findings.ContainsKey("disk_io_events") &&
            !findings.ContainsKey("display_reset_events") && !findings.ContainsKey("memory_pressure_events"),
            "Zero, missing, or invalid event counts produced findings.");
    }

    internal static async Task UnavailableAsync()
    {
        var diagnostics = new WindowsDiagnostics(Synthetic((kind, _) => kind switch
        {
            Kind.Cpu => Json("""[{"name":"Unknown Processor","cores":99,"threads":99}]"""),
            Kind.Gpu => Json("""[null,{"name":"Unknown Device","errorCode":22},{"name":123,"errorCode":0}]"""),
            Kind.Disk => Json("""{"size":50,"free":10}"""),
            Kind.Platform => Json("""{"board":[{"product":"Default string"}],"bios":[{"version":"N/A"}],"memory":{}}"""),
            _ => Task.FromException<JsonDocument>(new UnauthorizedAccessException(PrivateFixture))
        }) with
        {
            LogicalProcessors = () => 0,
            Memory = () => null,
            OperatingSystem = () => throw new UnauthorizedAccessException(),
            Network = () => throw new Win32Exception(5),
            Displays = _ => []
        });
        var report = await diagnostics.ScanAsync(null, CancellationToken.None);
        Assert(report.ComponentsChecked == 0 && report.Hardware.Count == 0 && report.Findings.Count == 7,
            "Unknown inventory should not create rows, count as checked, or omit collection gaps.");
        Assert(report.Findings.All(finding => finding.Level == FindingLevel.Information) &&
            report.Findings.Any(finding => finding.Key == "events_unavailable"),
            "Denied events must not look like zero events or a successful check.");
    }

    internal static async Task CancellationAsync()
    {
        var calls = new List<Kind>();
        var diagnostics = new WindowsDiagnostics(Synthetic((kind, _) =>
        {
            calls.Add(kind);
            return Data(kind);
        }));

        var alreadyCancelled = new CancellationToken(true);
        var cancelled = await ThrowsAsync<OperationCanceledException>(() => diagnostics.InventoryAsync(alreadyCancelled));
        Assert(cancelled.CancellationToken == alreadyCancelled && calls.Count == 0, "Pre-cancelled inventory invoked a provider.");
        cancelled = await ThrowsAsync<OperationCanceledException>(() => diagnostics.ScanAsync(null, alreadyCancelled));
        Assert(cancelled.CancellationToken == alreadyCancelled && calls.Count == 0, "Pre-cancelled scan invoked a provider.");

        using var source = new CancellationTokenSource();
        var progress = new StepLog(step => { if (step.Completed == 1) source.Cancel(); });
        cancelled = await ThrowsAsync<OperationCanceledException>(() => diagnostics.ScanAsync(progress, source.Token));
        Assert(cancelled.CancellationToken == source.Token && progress.Steps.SequenceEqual(CompletedSteps.Take(2)) &&
            !calls.Contains(Kind.Events), "Cancellation at the events boundary started a probe or reported completion.");
    }

    internal static WindowsDiagnostics.Providers Synthetic(Func<Kind, CancellationToken, Task<JsonDocument>> probe) => new()
    {
        Probe = probe,
        LogicalProcessors = () => 8,
        Memory = () => new(16 * GiB, 9 * GiB),
        OperatingSystem = () => "Synthetic Windows",
        Network = () => (1, 2),
        Displays = _ => [new("display_modes", "Synthetic display mode")]
    };

    internal static Task<JsonDocument> Data(Kind kind) => Json(kind switch
    {
        Kind.Cpu => """[{"name":"Synthetic CPU","cores":4,"threads":8}]""",
        Kind.Gpu => """[{"name":"Synthetic GPU","errorCode":0}]""",
        Kind.Disk => """[{"system":true,"size":107374182400,"free":53687091200}]""",
        Kind.Platform => """{"board":[{"product":"Synthetic board"}]}""",
        _ => """
            {"unexpected_shutdowns":0,"hardware_error_events":0,"disk_error_events":0,
             "disk_io_events":0,"display_reset_events":0,"memory_pressure_events":0}
            """
    });

    private static Task<JsonDocument> Json(string text) => Task.FromResult(JsonDocument.Parse(text));
}

using System.Globalization;
using GameTune.Advisors;
using GameTune.Diagnostics;

// Synthetic reports only. Product names and specifications identify rule coverage, not live test hardware.
const string board = "Micro-Star International Co., Ltd. MAG X870 TOMAHAWK WIFI (MS-7E51) (rev 1.0)";
const string firmware = "American Megatrends International, LLC. 1.A71";
const string cpu = "AMD Ryzen 7 9800X3D 8-Core Processor (8 cores / 16 logical processors)";
const string dimms = "2 x 16 GiB DDR5 @ 6000 MT/s (Synthetic Model/16)";

(string Name, Action Run)[] tests =
[
    ("Repair actions distinguish and prioritize the collected event categories", RepairEventActions),
    ("Repair actions preserve inventory evidence and multiple volume scopes", RepairInventoryActions),
    ("A complete, empty report has bounded no-findings status", RepairComplete),
    ("Partial and inventory-only reports are not presented as healthy", RepairPartial),
    ("Unknown findings and missing arguments do not acquire invented diagnoses", RepairUnknown),
    ("Exact board, CPU and DIMM evidence give documented references", BiosExact),
    ("Similar board names and unsupported manufacturer prefixes do not match", BiosSimilar),
    ("Ambiguous board, firmware and CPU do not produce model matches", BiosAmbiguous),
    ("Missing firmware, board, CPU or DIMM readings stay unavailable", BiosMissing),
    ("DIMM group counts select documented comparisons but never infer rates", BiosRates),
    ("WHEA or Kernel-Power puts stability review ahead of tuning", BiosStability),
    ("Evidence formatting is stable across UI cultures", CultureIndependent)
];

var failures = 0;
foreach (var (name, run) in tests)
{
    try
    {
        run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {name}: {error}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} checks passed.");
return failures == 0 ? 0 : 1;

static void RepairEventActions()
{
    var plan = RepairAdvisor.Evaluate(Report(findings:
    [
        Finding("memory_pressure_events", 5), Finding("display_reset_events", 4),
        Finding("unexpected_shutdowns", 3), Finding("hardware_error_events", 100),
        Finding("disk_io_events", 2), Finding("disk_error_events", 1)
    ]));
    Keys(plan, "repair_status_follow_up", "repair_disk_error_events", "repair_disk_io_events", "repair_hardware_error_events",
        "repair_unexpected_shutdowns", "repair_display_reset_events", "repair_memory_pressure_events");
    Assert(plan.Skip(1).Select(row => row.Detail).SequenceEqual(["1", "2", "100+", "3", "4", "5"]), "Event evidence was lost.");
    Assert(plan.Skip(1).All(row => OfficialLink(row, "learn.microsoft.com")), "An event action lacked its official source.");
}

static void RepairInventoryActions()
{
    var plan = RepairAdvisor.Evaluate(Report(findings:
    [
        Finding("low_disk_space", false, 2d, 500d), Finding("gpu_device_problem", "28, 43"),
        Finding("low_disk_space", true, 5d, 256d), Finding("low_disk_space", false, 3d, 100d),
        Finding("gpu_basic_driver"), Finding("low_memory", 1.25d), Finding("network_disconnected")
    ]));
    Keys(plan, "repair_status_follow_up", "repair_gpu_device_problem", "repair_gpu_basic_driver", "repair_low_memory",
        "repair_low_system_disk_space", "repair_low_fixed_disk_space", "repair_low_fixed_disk_space", "repair_network_disconnected");
    Assert(Row(plan, "repair_gpu_device_problem").Detail == "28, 43", "The device problem codes were lost.");
    Assert(Row(plan, "repair_low_system_disk_space").Detail == "5.0 / 256.0 GiB", "The system volume scope or capacity was lost.");
    Assert(plan.Where(row => row.Key == "repair_low_fixed_disk_space").Select(row => row.Detail)
        .SequenceEqual(["2.0 / 500.0 GiB", "3.0 / 100.0 GiB"]), "Multiple volumes were collapsed.");
}

static void RepairComplete() => Keys(RepairAdvisor.Evaluate(Report()), "repair_status_no_findings");

static void RepairPartial()
{
    Keys(RepairAdvisor.Evaluate(Report(checks: 6)), "repair_status_incomplete");
    Keys(RepairAdvisor.Evaluate(Report(findings: [Finding("events_unavailable"), Finding("cpu_details_unavailable")], checks: 5)),
        "repair_status_incomplete", "repair_events_unavailable", "repair_cpu_details_unavailable");
    Keys(RepairAdvisor.Evaluate(Report(findings: [Finding("events_partial"), Finding("display_reset_events", 2), Finding("gpu_unavailable")])),
        "repair_status_follow_up", "repair_display_reset_events", "repair_coverage_incomplete", "repair_events_partial", "repair_gpu_unavailable");
}

static void RepairUnknown()
{
    Keys(RepairAdvisor.Evaluate(Report(findings: [Finding("synthetic_future_key")])),
        "repair_status_incomplete", "repair_unmapped_findings");
    var plan = RepairAdvisor.Evaluate(Report(findings: [Finding("unexpected_shutdowns"), Finding("low_disk_space", true, double.NaN, 20d)]));
    Keys(plan, "repair_status_follow_up", "repair_unexpected_shutdowns", "repair_low_disk_space");
    Assert(plan.Skip(1).All(row => row.Detail == "Synthetic evidence fallback"), "Invalid argument shapes generated made-up evidence.");
}

static void BiosExact()
{
    var advice = BiosAdvisor.Evaluate(Report([new("board", board), new("bios", firmware), new("cpu", cpu), new("ram_modules", dimms)]));
    Keys(advice, "bios_board_documented", "bios_version_reported", "bios_cpu_reported", "bios_dimms_reported", "bios_settings_unverified",
        "bios_ryzen_9800x3d_specs", "bios_msi_x870_memory_compatibility", "bios_msi_x870_two_dimm_slots", "bios_9800x3d_memory_rate_above_reference");
    Assert(Row(advice, "bios_board_documented").Detail == board && OfficialLink(Row(advice, "bios_board_documented"), "www.msi.com"),
        "The exact board or its support link was lost.");
    Assert(Row(advice, "bios_version_reported").Detail == firmware && Row(advice, "bios_cpu_reported").Detail == cpu &&
        Row(advice, "bios_dimms_reported").Detail == dimms, "Raw firmware/CPU/DIMM evidence was altered.");
    Assert(Row(advice, "bios_msi_x870_two_dimm_slots").Detail == "DIMMA2 / DIMMB2" &&
        OfficialLink(Row(advice, "bios_msi_x870_two_dimm_slots"), "download.msi.com"), "The slot layout lacked its manual.");
    Assert(Row(advice, "bios_9800x3d_memory_rate_above_reference").Detail == "6000 MT/s / 5600 MT/s" &&
        OfficialLink(Row(advice, "bios_9800x3d_memory_rate_above_reference"), "www.amd.com"), "The documented reference was not distinguished from the reported rate.");
}

static void BiosSimilar()
{
    foreach (var value in new[] { "MSI MAG X870E TOMAHAWK WIFI (rev 1.0)", "MSI MAG X870 TOMAHAWK WIFI II", "MSI MS-7E51",
        "MAG X870 TOMAHAWK WIFI (MS-7E52)", "Synthetic OEM MAG X870 TOMAHAWK WIFI", "MAG X870 TOMAHAWK WIFI; Other board" })
    {
        var advice = BiosAdvisor.Evaluate(Report([new("board", value), new("cpu", "AMD Ryzen 7 9800X3D2"), new("ram_modules", dimms)]));
        Assert(advice.All(row => row.Source is null), $"An unverified identity selected vendor documentation: {value}");
    }
}

static void BiosAmbiguous()
{
    var advice = BiosAdvisor.Evaluate(Report([
        new("board", board), new("board", "Synthetic different board"), new("bios", $"{firmware}; 2.0"),
        new("cpu", $"Synthetic CPU; {cpu}"), new("ram_modules", dimms)
    ]));
    Keys(advice, "bios_board_ambiguous", "bios_version_ambiguous", "bios_cpu_reported", "bios_dimms_reported", "bios_settings_unverified");
    Assert(advice.All(row => row.Source is null), "Evidence from one candidate was treated as the platform identity.");
}

static void BiosMissing()
{
    var advice = BiosAdvisor.Evaluate(Report([new("board", "To Be Filled By O.E.M."), new("bios", "Not Specified"),
        new("cpu", "16 logical processors"), new("ram_modules", "Unknown")], checks: 0));
    Keys(advice, "bios_board_unavailable", "bios_version_unavailable", "bios_cpu_unavailable", "bios_dimms_unavailable", "bios_settings_unverified");
    Assert(advice.All(row => row.Detail.Length == 0 && row.Source is null), "An unknown field was filled with a guess.");
}

static void BiosRates()
{
    IReadOnlyList<Advice> For(string value) => BiosAdvisor.Evaluate(Report([new("board", board), new("cpu", cpu), new("ram_modules", value)]));
    var four = For("2 x 16 GiB DDR5 @ 4800 MT/s (Synthetic A); 2 x 16 GiB DDR5 @ 5200 MT/s (Synthetic B)");
    Assert(Row(four, "bios_9800x3d_memory_rate_above_reference").Detail == "5200 MT/s / 3600 MT/s" &&
        four.All(row => row.Key != "bios_msi_x870_two_dimm_slots"), "Four modules were evaluated as two.");
    Assert(Row(For("2 x 16 GiB DDR5 (Synthetic no rate)"), "bios_msi_x870_two_dimm_slots").Detail.Length > 0,
        "Missing rate should not erase observed DIMM count.");
    foreach (var value in new[] { "2 x 16 GiB DDR5 (Synthetic no rate)", "2 x 16 GiB DDR5 @ 5600 MT/s", "1 x 16 GiB DDR5 @ 8000 MT/s",
        "2 x 16 GiB DDR4 @ 6000 MT/s", "2 x 16 GiB DDR5 @ 3000 MHz", "2 x 16 GiB DDR5 @ 99999999999 MT/s",
        "2 x 16 GiB DDR5 @ 6000 MT/s; Unrecognized inventory" })
    {
        Assert(For(value).All(row => row.Key != "bios_9800x3d_memory_rate_above_reference"), $"A rate comparison was invented for: {value}");
    }
}

static void BiosStability()
{
    var whea = BiosAdvisor.Evaluate(Report([new("board", board), new("cpu", cpu)], [Finding("hardware_error_events", 2)]));
    Assert(whea.ToList().FindIndex(row => row.Key == "bios_stability_review_first") <
        whea.ToList().FindIndex(row => row.Key == "bios_ryzen_9800x3d_specs"), "Stability advice should precede model references.");
    Assert(Row(whea, "bios_stability_review_first").Source?.Contains("/whea/", StringComparison.Ordinal) == true, "Wrong WHEA link.");
    var shutdown = BiosAdvisor.Evaluate(Report(findings: [Finding("unexpected_shutdowns", 1)]));
    Assert(Row(shutdown, "bios_stability_review_first").Source?.EndsWith("event-id-41-restart", StringComparison.Ordinal) == true,
        "Unexpected shutdowns should link to Event 41 guidance without a firmware diagnosis.");
}

static void CultureIndependent()
{
    var previous = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("uk-UA");
        Assert(Row(RepairAdvisor.Evaluate(Report(findings: [Finding("low_memory", 1.2d)])), "repair_low_memory").Detail == "1.2 GiB",
            "Evidence varied with culture.");
        var advice = BiosAdvisor.Evaluate(Report([new("board", board.ToLowerInvariant()), new("cpu", cpu),
            new("ram_modules", "2 x 15,75 GiB DDR5 @ 6000 MT/s (Synthetic Part)")]));
        Assert(Row(advice, "bios_9800x3d_memory_rate_above_reference").Detail == "6000 MT/s / 5600 MT/s", "A local decimal separator suppressed valid DIMM counts.");
    }
    finally
    {
        CultureInfo.CurrentCulture = previous;
    }
}

static DiagnosticReport Report(HardwareRow[]? hardware = null, Finding[]? findings = null, int checks = 7) =>
    new(DateTimeOffset.UnixEpoch, hardware ?? [], findings ?? [], checks);

static Finding Finding(string key, params object[] arguments) =>
    new(key, "Synthetic evidence fallback", FindingLevel.Warning) { Arguments = arguments };

static Advice Row(IReadOnlyList<Advice> advice, string key) => advice.Single(row => row.Key == key);

static bool OfficialLink(Advice row, string host) =>
    Uri.TryCreate(row.Source, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.Host == host;

static void Keys(IReadOnlyList<Advice> advice, params string[] expected) =>
    Assert(advice.Select(row => row.Key).SequenceEqual(expected), $"Unexpected keys: {string.Join(", ", advice.Select(row => row.Key))}");

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

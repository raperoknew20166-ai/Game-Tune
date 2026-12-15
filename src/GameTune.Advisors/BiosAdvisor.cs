using System.Globalization;
using System.Text.RegularExpressions;
using GameTune.Diagnostics;

namespace GameTune.Advisors;

/// <summary>Matches reported hardware to curated documentation without reading or setting firmware options.</summary>
public static class BiosAdvisor
{
    private const string MsiSupport = "https://www.msi.com/Motherboard/MAG-X870-TOMAHAWK-WIFI/support";
    private const string MsiSpecification = "https://www.msi.com/Motherboard/MAG-X870-TOMAHAWK-WIFI/Specification";
    private const string MsiManual = "https://download.msi.com/archive/mnu_exe/mb/MAGX870TOMAHAWKWIFI_English.pdf";
    private const string AmdSpecification = "https://www.amd.com/en/products/processors/desktops/ryzen/9000-series/amd-ryzen-7-9800x3d.html";

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private static readonly Regex MsiBoard = new(
        @"\A(?:(?:MSI|Micro-Star International Co\., Ltd\.?) )?MAG X870 TOMAHAWK WIFI(?: \(MS-7E51\))?(?: \(rev [A-Z0-9][A-Z0-9._-]*\))?\z",
        IgnoreCase);
    private static readonly Regex Ryzen9800X3D = new(
        @"\A(?:AMD )?Ryzen 7 9800X3D(?: 8-Core Processor)?\z", IgnoreCase);
    private static readonly Regex CpuCounts = new(
        @" \((?:[0-9]+ cores / )?[0-9]+ logical processors\)\z", IgnoreCase);
    private static readonly Regex CpuCountsOnly = new(@"\A[0-9]+ logical processors\z", IgnoreCase);
    private static readonly Regex Dimm = new(
        @"\A(?<count>[1-9][0-9]*) x [0-9]+(?:[.,\u066B][0-9]{1,2})? GiB(?: (?<type>[A-Z0-9 -]+?))?(?: @ (?<rate>[1-9][0-9]*) MT/s)?(?: \(.+\))?\z",
        IgnoreCase);

    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "To Be Filled By O.E.M.", "To Be Filled By OEM", "Default string", "Not Specified", "Not Available",
        "Unknown", "Unknown Processor", "None", "N/A", "OEM", "Not Applicable", "Unspecified",
        "System Manufacturer", "System Product Name", "System Version", "Base Board Manufacturer",
        "Base Board Product Name", "Base Board Version"
    };

    public static IReadOnlyList<Advice> Evaluate(DiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var hardware = report.Hardware.ToLookup(row => row.Key, StringComparer.Ordinal);
        var boards = ReadEntries("board");
        var firmware = ReadEntries("bios");
        var processors = ReadEntries("cpu").Where(value => !CpuCountsOnly.IsMatch(value)).ToArray();
        var memory = ReadEntries("ram_modules");
        var isMsi = boards is [var board] && MsiBoard.IsMatch(board);
        var isRyzen = processors is [var processor] && Ryzen9800X3D.IsMatch(CpuCounts.Replace(processor, ""));

        var advice = new List<Advice>
        {
            new(boards.Length switch
            {
                0 => "bios_board_unavailable",
                > 1 => "bios_board_ambiguous",
                _ => isMsi ? "bios_board_documented" : "bios_board_unmatched"
            }, Join(boards), isMsi ? MsiSupport : null),
            new(firmware.Length switch
            {
                0 => "bios_version_unavailable",
                1 => "bios_version_reported",
                _ => "bios_version_ambiguous"
            }, Join(firmware)),
            new(processors.Length == 0 ? "bios_cpu_unavailable" : "bios_cpu_reported", Join(processors)),
            new(memory.Length == 0 ? "bios_dimms_unavailable" : "bios_dimms_reported", Join(memory)),
            new("bios_settings_unverified", "")
        };

        if (report.Findings.Any(finding => finding.Key == "hardware_error_events"))
            advice.Add(new("bios_stability_review_first", "", RepairAdvisor.Whea));
        else if (report.Findings.Any(finding => finding.Key == "unexpected_shutdowns"))
            advice.Add(new("bios_stability_review_first", "", RepairAdvisor.KernelPower));

        if (isRyzen)
            advice.Add(new("bios_ryzen_9800x3d_specs", "", AmdSpecification));

        // Only the collector's grouped DIMM format can qualify for a count- or rate-dependent reference.
        var modules = memory.Select(ParseDimm).ToArray();
        if (isMsi && modules.Length > 0 && modules.All(module => module is { Count: <= 4, IsDdr5: true }))
        {
            var count = modules.Sum(module => module!.Count);
            if (count <= 4)
                advice.Add(new("bios_msi_x870_memory_compatibility", "", MsiSpecification));
            if (count == 2)
                advice.Add(new("bios_msi_x870_two_dimm_slots", "DIMMA2 / DIMMB2", MsiManual));

            // AMD lists the same published maximum for both rank layouts at each of these module counts.
            var publishedRate = count switch { 2 => 5600, 4 => 3600, _ => (int?)null };
            var highestReportedRate = modules.Max(module => module!.Rate);
            if (isRyzen && publishedRate is int reference && highestReportedRate is int observed && observed > reference)
            {
                advice.Add(new("bios_9800x3d_memory_rate_above_reference",
                    FormattableString.Invariant($"{observed} MT/s / {reference} MT/s"), AmdSpecification));
            }
        }

        return advice.AsReadOnly();

        string[] ReadEntries(string key) => hardware[key]
            .SelectMany(row => row.Value.Split("; ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(value => !Placeholders.Contains(value) && value.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static DimmGroup? ParseDimm(string value)
    {
        var match = Dimm.Match(value);
        if (!match.Success || !TryInt(match, "count", out var count))
            return null;

        int? rate = null;
        if (match.Groups["rate"].Success)
        {
            if (!TryInt(match, "rate", out var reported) || reported is <= 0 or >= ushort.MaxValue)
                return null;
            rate = reported;
        }
        return new(count, match.Groups["type"].Value.Equals("DDR5", StringComparison.OrdinalIgnoreCase), rate);
    }

    private static bool TryInt(Match match, string group, out int value) =>
        int.TryParse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static string Join(IEnumerable<string> values) => string.Join("; ", values);

    private sealed record DimmGroup(int Count, bool IsDdr5, int? Rate);
}

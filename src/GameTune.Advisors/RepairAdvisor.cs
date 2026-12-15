using System.Globalization;
using GameTune.Diagnostics;

namespace GameTune.Advisors;

/// <summary>Maps scan observations to a prioritized, manual investigation plan. Executes nothing.</summary>
public static class RepairAdvisor
{
    private const string Storage = "https://learn.microsoft.com/en-us/troubleshoot/windows-server/backup-and-storage/troubleshoot-refs-volumes";
    private const string LowSpace = "https://support.microsoft.com/en-us/windows/experience/storage-filemanagement/free-up-drive-space-in-windows";
    internal const string Whea = "https://learn.microsoft.com/en-us/windows-hardware/drivers/whea/hardware-errors-and-error-sources";
    internal const string KernelPower = "https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/event-id-41-restart";

    private static readonly (string Key, string Source)[] EventActions =
    [
        ("disk_error_events", Storage),
        ("disk_io_events", Storage),
        ("hardware_error_events", Whea),
        ("unexpected_shutdowns", KernelPower),
        ("display_reset_events", "https://learn.microsoft.com/en-us/windows-hardware/drivers/display/timeout-detection-and-recovery"),
        ("memory_pressure_events", "https://learn.microsoft.com/en-us/troubleshoot/windows-server/performance/troubleshoot-application-service-memory-leaks")
    ];

    private static readonly string[] CoverageGaps =
    [
        "events_unavailable", "events_partial", "disk_unavailable", "gpu_unavailable",
        "ram_unavailable", "cpu_details_unavailable", "os_unavailable", "network_unavailable"
    ];

    public static IReadOnlyList<Advice> Evaluate(DiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var findings = report.Findings.ToLookup(finding => finding.Key, StringComparer.Ordinal);
        var actions = new List<Advice>();
        var handled = new HashSet<string>(CoverageGaps, StringComparer.Ordinal);

        foreach (var (key, source) in EventActions)
            Add(key, source, EventCount);

        Add("gpu_device_problem", "https://support.microsoft.com/en-us/windows/hardware/drivers/error-codes-in-device-manager-in-windows",
            finding => finding.Arguments is [string codes] && !string.IsNullOrWhiteSpace(codes) ? codes : finding.Detail);
        Add("gpu_basic_driver", "https://support.microsoft.com/en-us/windows/hardware/display-graphics/microsoft-basic-display-adapter-in-windows");
        Add("low_memory", "https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/introduction-to-the-page-file",
            finding => finding.Arguments is [double available] && double.IsFinite(available) && available >= 0
                ? FormattableString.Invariant($"{available:0.0} GiB") : finding.Detail);

        handled.Add("low_disk_space");
        foreach (var finding in findings["low_disk_space"].OrderByDescending(f => f.Arguments is [true, ..]))
        {
            if (finding.Arguments is [bool isSystem, double free, double total] &&
                double.IsFinite(free) && double.IsFinite(total) && total > 0 && free >= 0 && free <= total)
            {
                actions.Add(new(isSystem ? "repair_low_system_disk_space" : "repair_low_fixed_disk_space",
                    FormattableString.Invariant($"{free:0.0} / {total:0.0} GiB"), LowSpace));
            }
            else
            {
                actions.Add(new("repair_low_disk_space", finding.Detail, LowSpace));
            }
        }

        Add("network_disconnected", "https://support.microsoft.com/en-us/windows/experience/connectivity-networking/connect-to-a-wi-fi-network-in-windows");

        var gaps = CoverageGaps.Where(key => findings.Contains(key)).ToArray();
        var incomplete = report.ComponentsChecked != 7 || gaps.Length > 0;
        var unmapped = report.Findings.Count(finding => !handled.Contains(finding.Key));
        var status = actions.Count > 0 ? "repair_status_follow_up" :
            incomplete || unmapped > 0 ? "repair_status_incomplete" : "repair_status_no_findings";
        var plan = new List<Advice> { new(status, "") };
        plan.AddRange(actions);
        if (incomplete && actions.Count > 0)
            plan.Add(new("repair_coverage_incomplete", ""));
        foreach (var key in gaps)
            plan.Add(new($"repair_{key}", ""));
        if (unmapped > 0)
            plan.Add(new("repair_unmapped_findings", unmapped.ToString(CultureInfo.InvariantCulture)));
        return plan.AsReadOnly();

        void Add(string key, string source, Func<Finding, string>? evidence = null)
        {
            handled.Add(key);
            foreach (var finding in findings[key])
                actions.Add(new($"repair_{key}", evidence?.Invoke(finding) ?? "", source));
        }
    }

    private static string EventCount(Finding finding) => finding.Arguments switch
    {
        [100] => "100+",
        [int count and > 0 and < 100] => count.ToString(CultureInfo.InvariantCulture),
        _ => finding.Detail
    };
}

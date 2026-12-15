namespace GameTune.Diagnostics;

/// <summary>A local scan snapshot; the timestamp is UTC and marks scan completion.</summary>
/// <param name="Timestamp">Time at which the scan finished.</param>
/// <param name="Hardware">Available inventory rows; unavailable rows are omitted.</param>
/// <param name="Findings">Observations and collection gaps, not prescriptions or root-cause diagnoses.</param>
/// <param name="ComponentsChecked">Number of successful inventory and event checks (0 to 7).
/// A check that returned usable partial data counts once. Supplemental hardware rows do not add to this count.</param>
public sealed record DiagnosticReport(
    DateTimeOffset Timestamp,
    IReadOnlyList<HardwareRow> Hardware,
    IReadOnlyList<Finding> Findings,
    int ComponentsChecked);

/// <summary>A localization key and display-ready inventory value.</summary>
/// <remarks>Keys: cpu, gpu, ram, os, disk, network, board, bios, ram_modules, display_modes.</remarks>
public sealed record HardwareRow(string Key, string Value);

/// <summary>A localization key with display-ready detail that excludes personal identifiers.</summary>
public sealed record Finding(string Key, string Detail, FindingLevel Level)
{
    /// <summary>Optional localization arguments. Use Detail as the display fallback.</summary>
    /// <remarks>
    /// gpu_device_problem: [string codes]. low_memory: [double availableGiB].
    /// low_disk_space: [bool isSystem, double freeGiB, double totalGiB].
    /// Event findings: [int count] (100 means at least 100). Other findings: empty.
    /// </remarks>
    public IReadOnlyList<object> Arguments { get; init; } = [];
}

public enum FindingLevel { Information, Warning, Error }

/// <summary>Work units completed out of three; the key is inventory, events, or summary.</summary>
public sealed record ScanStep(int Completed, int Total, string Key);

/// <summary>System-wide CPU busy time and physical RAM usage, each 0-100 or null if unavailable.</summary>
public sealed record LoadSample(double? CpuPercent, double? MemoryPercent);

# GameTune.Advisors

`RepairAdvisor.Evaluate(report)` and `BiosAdvisor.Evaluate(report)` return ordered advisory rows from a `DiagnosticReport`. Neither evaluator performs checks, opens links, runs commands (including SFC/DISM), or changes Windows, drivers, files, hardware, or firmware. The outputs are not test results, root-cause verdicts, repair outcomes, or permission to apply settings.

## Localization contract

Localize `Advice.Key` in the presentation layer. `Detail` is optional display evidence, not a second localization key or a template: render nonempty text separately and do not parse it. Structured evidence has invariant formatting; if a repair finding lacks the expected arguments, its existing `Finding.Detail` may be used as-is. Keys can repeat, especially for multiple low-space volumes. `Source` is an optional, fixed HTTPS documentation URL, never a URL derived from inventory or an executable action. The wording below describes the intended meaning, not shipped UI text.

### Repair keys

| Key | Status or manual next step | Detail |
| --- | --- | --- |
| `repair_status_follow_up` | Review the findings below. No repairs were performed. | None |
| `repair_status_no_findings` | The completed checks reported no findings in their scope. This is not proof of system health or a file-integrity check. | None |
| `repair_status_incomplete` | Evidence is incomplete or not mapped; no actionable finding was produced by this plan. | None |
| `repair_disk_error_events` | Disk Event 7 (bad-block reports): back up important data first. Identify the affected device from the local event and review its vendor diagnostics or seek support. The counter does not identify a drive or prove media failure. | Seven-day count |
| `repair_disk_io_events` | Disk Events 51/153: verify backups, then identify the affected drive/path and review recurring I/O errors or retries with the storage vendor. Investigate the drive, controller and connection as applicable. Not evidence of low disk space or a confirmed failed drive. | Seven-day count |
| `repair_hardware_error_events` | WHEA reports can include corrected errors. Inspect the local WHEA records for the reported source and whether the problem recurs; seek hardware/OEM support if it does. The count alone cannot identify a failed component. | Seven-day count |
| `repair_unexpected_shutdowns` | Kernel-Power Event 41 records a reboot after an unclean shutdown. Compare incident times, bug-check information if present, and nearby events; it does not establish a power-supply or firmware fault. | Seven-day count |
| `repair_display_reset_events` | Display Event 4101 records graphics recovery. Note the affected workload and check the installed driver against the exact GPU or PC vendor's support information if it recurs. Do not treat the recovery as a hardware diagnosis. | Seven-day count |
| `repair_memory_pressure_events` | Resource Exhaustion Detector Event 2004 indicates system commit pressure. Compare committed memory versus its limit in Task Manager and review high-commit apps. This is not a DIMM failure or proof of low physical RAM. | Seven-day count |
| `repair_gpu_device_problem` | Look up the reported Device Manager codes and verify which adapter they apply to. The report does not map codes to individual adapters. | Code list |
| `repair_gpu_basic_driver` | Windows reported a generic display driver. Identify the actual adapter or PC model and check the vendor's supported driver options. | None |
| `repair_low_memory` | Little physical memory was available at scan start. Review app memory usage while the symptom occurs; a single snapshot is not proof of a leak. | Available physical memory in GiB |
| `repair_low_system_disk_space` | Windows volume has limited free space. Review Windows Storage and verify what can safely be moved or removed. | Free / total GiB |
| `repair_low_fixed_disk_space` | A non-Windows fixed volume has limited free space. Identify the volume in Windows Storage and review large files; the scan does not name it. | Free / total GiB |
| `repair_low_disk_space` | Limited free space was reported, but no structured volume scope is available to the advisor. Review the supplied observation and Windows Storage. | Original finding |
| `repair_network_disconnected` | No active non-loopback, non-tunnel adapter was seen. If a connection was expected, check the local connection. This does not test Internet access. | None |
| `repair_coverage_incomplete` | Follow-up is based on partial coverage; other issues may not have been checked. | None |
| `repair_events_unavailable` | Recent system events are unavailable. | None |
| `repair_events_partial` | Some recent event categories were not accessible; do not assume they were clear. | None |
| `repair_disk_unavailable` | Fixed-volume capacity is unavailable. This is separate from disk event coverage. | None |
| `repair_gpu_unavailable` | Display adapter inventory is unavailable or incomplete. | None |
| `repair_ram_unavailable` | Physical-memory status is unavailable. | None |
| `repair_cpu_details_unavailable` | Some processor details were not read. | None |
| `repair_os_unavailable` | Windows version details are unavailable. | None |
| `repair_network_unavailable` | Network adapter status is unavailable. | None |
| `repair_unmapped_findings` | The report has observations not covered by this advisor; review the original scan. | Unmapped finding count |

Event counts are for the collected seven-day window, with `100+` meaning at least 100. The plan does not infer a common cause or correlate events it cannot timestamp. A short report with no explicit event finding is insufficient to declare that events were checked, because inventory-only reports use the same model. A seven-check report with explicit collection gaps is also incomplete.

### BIOS keys

| Key | Status or manual next step | Detail |
| --- | --- | --- |
| `bios_board_documented` | Exact curated board match. Consult the model support page for documentation and confirm the physical model and revision before relying on it. This is not a firmware compatibility claim. | Reported board and revision if present |
| `bios_board_unmatched` | No exact model reference is curated. For OEM/prebuilt systems, use the PC maker's documentation for the exact system model. No nearby-model substitutions. | Reported board |
| `bios_board_ambiguous` | Multiple board identities were reported; no board-specific advice is selected. | Reported identities |
| `bios_board_unavailable` | Board identity could not be determined from the report. | None |
| `bios_version_reported` | Firmware identity as reported by Windows. It is not compared against vendor release IDs. | Reported BIOS maker/version string |
| `bios_version_ambiguous` | Multiple firmware identities were reported; no installed version is selected. | Reported identities |
| `bios_version_unavailable` | Installed BIOS version was not reported. | None |
| `bios_cpu_reported` | Processor inventory from the report. | Reported CPU name(s), with counts if present |
| `bios_cpu_unavailable` | CPU model is unavailable; logical processor count alone does not identify it. | None |
| `bios_dimms_reported` | Reported module groups, capacity, type, configured rate and part text where available. A configured rate does not identify the active profile. | Windows DIMM inventory |
| `bios_dimms_unavailable` | Module inventory was not reported. Do not infer it from total RAM. | None |
| `bios_settings_unverified` | Actual EXPO/XMP, PBO, Curve Optimizer, timings, voltages, slot occupancy and other firmware settings were not verified. No firmware settings are recommended or changed. | None |
| `bios_stability_review_first` | Investigate the WHEA or unexpected-shutdown finding before considering tuning. This does not tie the event to BIOS or memory. | None |
| `bios_ryzen_9800x3d_specs` | Official AMD specifications for the detected processor, including the documented memory and tuning capabilities. Not evidence of active settings. | None |
| `bios_msi_x870_memory_compatibility` | The exact board documents DDR5 and EXPO support. Review its Memory Compatibility List for the CPU and exact DIMM part/configuration; support for this kit and profile is not verified. | None |
| `bios_msi_x870_two_dimm_slots` | The exact board manual documents this pair for a two-DIMM installation. The scan does not read the occupied slots and does not tell the user to move them. | Documented slot labels |
| `bios_9800x3d_memory_rate_above_reference` | The highest reported configured rate exceeds AMD's published maximum for the documented configuration with that module count. This is a reference, not a target, setting change, stability result, or proof of EXPO. | Highest reported rate / published reference |

## Evidence and decision

- Curate only the matching [MSI MAG X870 TOMAHAWK WIFI support page](https://www.msi.com/Motherboard/MAG-X870-TOMAHAWK-WIFI/support), [specifications](https://www.msi.com/Motherboard/MAG-X870-TOMAHAWK-WIFI/Specification), and [manual](https://download.msi.com/archive/mnu_exe/mb/MAGX870TOMAHAWKWIFI_English.pdf), and the exact [Ryzen 7 9800X3D specifications](https://www.amd.com/en/products/processors/desktops/ryzen/9000-series/amd-ryzen-7-9800x3d.html). The manual shows the two-module layout and identifies 7E51. AMD lists 5600 MT/s for the two-module configurations and 3600 MT/s for the four-module configurations at either listed rank. Rate comparison requires the curated board and CPU, parseable DDR5 groups with a total count of two or four, and numeric MT/s evidence. No kit, ranks, actual occupied slots, firmware menu, or BIOS release equivalence is inferred.
- Consume the current report contract rather than adding another collector or changing the diagnostics API. Preserve display-ready inventory, treat the BIOS manufacturer/version as opaque, and match only the known board and CPU identities before emitting dependent references. This keeps the recommendations offline, reproducible, and separable from presentation and system changes.
- Verification uses synthetic reports only. From the repository root, run `dotnet run --project tests/GameTune.Advisors.Tests/GameTune.Advisors.Tests.csproj -c Release`. The test executable does not read or act on the host's diagnostics or hardware.

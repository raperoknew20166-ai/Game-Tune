# Architecture

## Optimization preflight (0.3.0-preview.1)

`GameTune.App` runs `PowrProf` reads, the optional NVIDIA driver query, the short workload snapshot, and the bounded memory sample off the WPF thread before the existing optimization workflow. The probes run sequentially so their own activity does not overlap the CPU candidate benchmark. A confirmed pattern mismatch is passed into the existing health gate as an error. On-demand Tools readings and the optimization report hold separate in-memory snapshots; the SQLite schema and the durable power journal are unchanged.

## Stage 1 layout

| Project | Responsibility | Dependencies |
| --- | --- | --- |
| `src/GameTune.App` | Native WPF views, MVVM state and commands, localization, composition, scan cancellation, foreground sampling | Diagnostics, Storage, Windows Desktop framework |
| `src/GameTune.Diagnostics` | Local read-only inventory, event summaries, Win32 and WMI/CIM adapters, typed results | Windows inbox APIs and providers; no WPF or Storage |
| `src/GameTune.Storage` | Per-user settings and scan summaries, migrations, cleanup and bounded persistence | `System.Text.Json`, inbox `winsqlite3.dll`; no WPF or Diagnostics |
| `tests/GameTune.Tests` | Standalone exit-code test runner, deterministic fixtures, isolated temporary persistence | Projects under test; no host configuration mutations |
| `src/GameTune.Transactions` | Separate Stage 2 fixture engine: typed rules, compatibility, exact pre-images, write intent, verification and reconciliation | Temporary files and in-process modeled authority; excluded from the WPF publish |
| `tests/GameTune.Transactions.Tests` | Fault injection and actual child-process crash boundaries for the fixture engine | Temporary fixture storage and an x64 .NET host |

Platform target `net10.0-windows`, WPF only in the app, publish RID `win-x64`. The app runs as the invoking user. No IPC, elevated process, persistent service, driver, remote rule feed, or plugin loader in Stage 1. The architecture choices and alternatives are in [ADR 0001](adr/0001-read-only-native-baseline.md).

## Data flow and failure contracts

1. The view model starts a read-only inventory without an event sweep, then runs full scans on request. It owns one manual scan token and publishes real stage transitions. Closing cancels active collection and awaits cleanup and queued persistence. UI publication uses the WPF thread; provider work and I/O run off it.
2. Diagnostics reads local sources and returns a session report with inventory rows, findings and counts. Stable keys and numeric arguments drive localized findings. Some inventory values carry provider text. A missing, denied, timed-out or failed provider is an availability condition. See [diagnostic limits](HARDWARE_COMPATIBILITY.md).
3. The app writes a history summary containing only timestamp, checked/findings counts and outcome. The full report is intended for current-session display, not persistence. Store JSON preferences and SQLite history under the current user's `%LOCALAPPDATA%\GameTune`, irrespective of EXE location. Storage errors are separate from diagnosis outcomes. Use prepared statements, bounded retention and concurrency, and avoid destructive reset on migration errors.
4. Foreground CPU/memory sampling is independent of a scan, with at most one outstanding sample. Stop timers, cancel outstanding operations and release native handles on close. Do not silently treat an uninterruptible provider call as instant cancellation; isolate it, bound waits and ignore stale completions.

### Initial provider paths (source inventory, not test results)

- System Win32 calls supply CPU load on single-group systems and physical memory; the Windows registry is read only for version details. Network reporting counts adapters and status, not traffic, IPs or MACs.
- Fixed app-owned invocations of Windows PowerShell under the system directory wrap CPU/GPU/fixed-volume, motherboard, BIOS and memory-module CIM reads, plus metadata-only System log counts. Collectors wait for a handshake and are attached to private Windows jobs with kill-on-close. Output, runtime, and cleanup are bounded. Win32 display enumeration provides current resolution and nominal refresh where supported.
- `inventory`, `events` and `summary` are the reported progress keys. `componentsChecked` counts successful checks, not all devices or each event record. The event probe uses a seven-day lookback, capped at 100 per queried category; it does not read dumps or raw event text.

## Evolution boundaries

**0.2.0 experiment pipeline.** `GameTune.Optimization` combines the existing diagnostic report with `GameTune.Advisors`, applies a conservative compatibility policy, measures in `GameTune.Benchmarks` and waits for request-local consent. It checks current evidence again before invoking `GameTune.Recovery`. Recovery alone sequences the local intent, the closed `GameTune.Windows` adapter, post-image verification and inverse. A positive synthetic comparison and a clean follow-up check are required to retain the candidate. The original fixture transaction project continues to test generic state transitions and is not loaded into WPF. The independent `GameTune.Network` tools use loopback only. Optimization summaries and diagnostic history have separate SQLite tables. Reports do not store hardware data or external addresses. See [ADR 0002](adr/0002-transactional-power-trial.md).

Keep hardware/CPU/memory/GPU/motherboard/Windows/network/peripherals as logical adapters inside Diagnostics until they justify separate projects. Separate `Core`/`Optimization`, `Benchmarks`/`Stability`, `Recovery`/`Security`, `Updates`, `Donations` and `Installer` only as their gates are funded by evidence. Localization starts in App. Keep provider fixtures and capability detection at module boundaries; tag samples by source, scope, period, and availability, and version serialized contracts before they cross processes.

The Stage 2 prototype accepts typed fixture requests only. The temporary backend is intentionally not configurable and cannot run arbitrary commands. The same API exercises compatibility and risk, modeled consent and exact recovery across failure windows. A future production worker requires a separate OS trust boundary: Verify launcher identity, peer identity and consent independently, constrain commands and protect the journal from the UI user. See [recovery](RECOVERY.md) and [threat model](THREAT_MODEL.md).

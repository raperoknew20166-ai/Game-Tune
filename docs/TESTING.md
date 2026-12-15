# Testing

## 0.3.0-preview.2 verification

- Self-contained x64 EXE SHA-256: `aaf0657a788e6e222f7075611baefbb305b3aa8bf491b30d03202efb1419ed72`. The Release solution and the final EXE were built without warnings or errors. The 15 runners reported 146 passing cases/groups, counting the one-line NVAPI, gateway and topology suites as one each.
- Real WPF startup: an invisible, non-activated primary smoke reached `rendered` and `ready`; a synthetic missing saved display fell back to `DISPLAY1`; a secondary-only smoke chose `DISPLAY2`. A persisted `820 x 610` layout at offset `96,88` reopened with those exact bounds. The physical unplug path was not exercised. Visible tests and four screenshots used only the second monitor, 1080 x 720 window. The main action reported no system changes; helper availability reported unavailable without UAC.
- Real PresentMon invocation: Intel Authenticode validated, GitHub release hash matched, and the official CLI was launched via the integrated capture adapter for the exact isolated GameTune PID with its start time pinned. The live test returned `TraceUnavailable`; no frames or FPS were obtained. The CLI and app closed with no remaining test processes. No elevation or OS tracing permissions were changed.
- Native NVIDIA DRS read on RTX 5070: `Base Profile`, 72 settings, V-Sync `0x08416747`. Both DRS database hashes were unchanged by the probe. Windows CPU topology reported 8 physical and 16 logical processors, one processor group and one package. The IPv4 gateway was located, but it was not pinged during this host audit.
- Recovery: nine copied-power fixture groups and eighteen startup fixture cases passed, including process interruption, external changes and exact backup handling. Their internal native adapters compiled, but neither performed a live power or registry write. An isolated Windows VM was unavailable. Original active plan was still Maximum Performance (`b6569e21-931d-45b9-8b1a-663d42d8b335`).
- The separate native x64 maintenance helper compiled and passed protocol/ACL and IPC testing without elevation. A protected and signed installation, end-to-end UAC acceptance/refusal and real DISM/SFC execution were not tested. Repair execution remains excluded.

## 0.3.0-preview.1 verification

- Release build: zero warnings and errors, self-contained Windows x64. Eight test runners passed **93 checks** (previous 86, three memory checks and four NVIDIA/workload checks). The power rollback suites used temporary files and simulated power adapters. No Windows write or real UAC test was run.
- Native read-only harness: Windows reported four installed plans and Maximum Performance still active. Observed AC/DC indices: min CPU `0/5`, max CPU `100/100`, EPP `10/50`, boost `2/2`, PCIe `0/2`, USB `1/1`. The adapter cross-checked the current scheme and plan count with `powercfg`.
- Actual vendor sample: [NVIDIA SMI](https://docs.nvidia.com/deploy/nvidia-smi/index.html) read RTX 5070 at 44.7 C, 1% load, 2580 MHz, 34.6 W and 765/12227 MiB at one instant. The optional process sampler returned 253 processes with working-set readings and one without at that instant, without persisting names.
- Actual synthetic measurements: CPU median 1.863 ms; 32-MiB buffer test, copy median 28865.2 MiB/s, dependent-read median 10.6 ns with cache effects, zero mismatched words in the tested patterns. These are not game or system stability metrics.
- No ready disposable Windows VM was identified. Sandbox/Hyper-V launch tools and Hyper-V PowerShell module were not found; some feature-state queries were denied. Nothing was enabled. The packaged second-screen-only launch exited before rendering in this session; it did not fall back to the primary display. No new visual evidence was recorded.
- SHA-256: `ffb2fa46cb52f02fb6dc70d7b7bbb7391a4a8d26abc4d0ea07a966c3ee461b9a`.

## 0.2.0 verification

The published Windows x64 EXE has SHA-256 `373857c148cf9c7619fe0ab7cf4bdd2bc0539c9659601c00a7dcd48e08b9a20e`. Release built with zero warnings and errors. Seven runners passed **86 checks**: Windows diagnostics and stores (21), generic transaction fixtures (20), CPU benchmark (8), repair/BIOS advisors (12), localhost network (4), integrated optimization policy (9), and the real-file power journal with fake power adapter (12). The separate native read harness agreed with PowerCfg, confirmed AC and Balanced availability, and confirmed a supported Windows client.

The integration runner verified decline without a write, a last-minute safety block, keep with adequate synthetic improvement, no-gain rollback, rollback after new events, and restoring from a new engine instance. Recovery tested abrupt process exits before and after fake native changes, journal corruption, unsafe path rejection, concurrent writers, ambiguous responses, failed read-back, cancellation cleanup and drift. These were isolated simulations and real file/process interruptions, not native Windows power-setting changes or VM power cuts.

**Live evidence:** The packaged WPF window was verified entirely on the second monitor. The physical host reported seven primary checks and one finding, plus optional DXGI VRAM. Its active power plan was reported by Windows as Maximum Performance, outside the Power Saver trial. The main action built an advisory report without changing it; the history then recorded the no-change result. Independent Tools smoke measurements showed CPU median 1.96 ms with 4.1% spread, and loopback TCP 764.4 MiB/s with 0% ICMP loss in that run. These are task/loopback observations; they do not predict game FPS, LAN performance, or a gain from tuning this PC. Screenshots are under `artifacts/win-x64-0.2.0/screenshots`.

Physical Windows writes have not been authorized or exercised. A compatible Windows VM is still needed for true activation/restore certification and an isolated power-loss test. See the [functionality matrix](FUNCTIONALITY_MATRIX.md) for unimplemented equipment and repair modules.

Stage 0 defines the tests; an unchecked scenario is **not run**, not a pass. Keep deterministic, VM and physical evidence separate. Log date, immutable commit/artifact, exact SDK/runtime, OS edition/build, privilege, test type, exit code, and redacted evidence.

## 0.1.1 verification

Host: Windows 11 Pro x64 build 26300, no elevated Windows token, .NET SDK 10.0.404. The solution built with zero warnings and errors. The two standalone runners each passed **20/20**. Test-only inputs and app launches used independent temporary state. Final autonomous EXE SHA-256: `83772754f21bd88e10b847175f62262eec5eba46e857cddd740bd0b1ca725129`.

| Area | Result |
| --- | --- |
| Provider and device handling | Tested denied/unavailable/unknown inputs, invalid provider data with valid siblings, fixed UTC event window, output limits and timeout cleanup. Real Standard User sweep returned seven primary checks, all six event categories and one finding. A restricted run returned partial results with events unavailable. |
| Cancellation and provider cleanup | Cancelled fixture inventory and an event read with real helper/child process trees. Tested a surviving descendant, timeout and forced termination through the private job. In final EXE, used Cancel, reran successfully, and confirmed active close from marker order `scan-start → closing → scan-cancelled` followed by process exit. |
| Local storage | Tested JSON defaults, malformed and oversized input, invalid language, SQLite persistence, retention, invalid summaries and preservation of corrupt history. The UI loaded the saved language and completed history from a prior process. The local app refuses known redirected targets and does not elevate. |
| UI | Real 1920 × 1080 captures, real scan and report navigation, repeated scans, unavailable sensor values, measured CPU/RAM, truthful recovery and unavailable payment controls. Verified the dark language menu, arrow-key highlight, Enter and explicit Ukrainian apply. |
| Stage 2 fixture engine | Tested typed requests, one-use request-bound modeled grants, compatibility, no-op and reversible order, successful automatic compensation after a certified pre-write refusal, preserved drift, corrupt/truncated/missing files, conflict and competing writers. Disk-full and access-denied were injected. Actual child kills covered all seven journal boundaries. The separate runner also passed ten consecutive runs in its isolated audit. |

Performance method and counters are in [Performance](PERFORMANCE_011.md).

## 0.1.0 baseline evidence

27 November 2026, Windows 11 Pro x64 build 26300, standard user, .NET SDK 10.0.404 and bundled runtime 10.0.15.

- **Build:** Release build passed with zero warnings/errors. Self-contained publish succeeded. SHA-256 matched `SHA256SUMS.txt` and `GameTune.cdx.json`.
- **Automated runner:** 7/7 passed. JSON preferences, SQLite history, three values per localization key, cancellation before scan and at a live stage boundary, CPU/RAM load bounds, and live inventory/scan completion. The live test reported seven successful primary checks and one finding.
- **UI smoke:** Started the published EXE and opened a complete report from the main action. Observed real stage progression and the result showing zero settings changes. Opened detailed inventory and compared key fields against local CIM. Screenshots are in `artifacts/win-x64/screenshots`.
- **Still open:** Clean host without .NET installed, offline-only launch, all DPI and accessibility combinations, and compatibility outside this test PC. No game benchmark or system tuning test ran.

## Stage 1 verification checklist

- [x] Build Release, run both standalone runners, publish self-contained x64 and launch the published WPF app on the test host.
- [x] Exercise normal, denied, missing, slow, timed-out, malformed, and unknown-device providers with fixture checks and read-only host checks. Verify cancellation, retry, active close and child cleanup, including after the root helper exits.
- [x] Test JSON defaults, malformed data, SQLite persistence, retention and corruption in temporary app data. Verify a per-user record survives process restart and stored summaries omit event text, hardware data and identifiers.
- [ ] Launch as a standard user on serviced Windows 11 x64, with network disconnected and no elevation prompt; run real scan and compare reported fields to independent Windows views. Review `Unavailable` fields. On a restricted provider fixture or VM verify useful partial results. Record the host in the [matrix](HARDWARE_COMPATIBILITY.md).
- [ ] Confirm foreground CPU/memory sampling uses measured values, clamps/rejects invalid input and stops at close; exercise repeat scan, cancellation, history refresh and failure display. Use a clean baseline and record app idle/scan CPU, private memory, disk, elapsed time and network if making any resource claim.
- [ ] Check UK/EN/RU in all views, manual override across restart, long text and locale-formatted dates/numbers. Smoke keyboard, screen reader, high contrast, animation toggle, mixed DPI and supported resolutions. Capture actual screenshots only after launch and redact private details.
- [x] Verify Recovery and Support show factual availability. User-facing build creates no system transactions, checkout, updater, sign-in or overlay.
- [ ] Smoke framework-dependent output with the matching desktop runtime and self-contained output on a clean supported VM without .NET Desktop Runtime preinstalled. Record differences and what did not run.

## Later gates

Stage 2 tests every state transition of the worker journal with temp storage, operation stubs and isolated VM power-loss simulation. Verify exact rollback or documented refusal under conflict, corrupt/missing journal, full disk, insufficient rights and abrupt exit. Test authorization failures independently. Stage 3 gates measurement correctness and overhead on actual workloads; synthetic fixtures are not FPS results. Stages 4+ require per-rule compatibility, repeated A/B evidence and rollback before enablement. Stage 9 tests installer/uninstaller and checked downgrade/update behavior as separate deliverables.

## Evidence format

`Test ID | date | commit/hash | environment and privilege | type | steps | observed result | pass/fail/skipped | artifact or blocker`

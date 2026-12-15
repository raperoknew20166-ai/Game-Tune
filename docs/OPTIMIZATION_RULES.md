# Optimization rules

## Implemented preview rule

**`win.power.saver-to-balanced.v1`.** On Windows 11 x64, the compatible starting point is the active Power Saver GUID, confirmed AC, a pre-existing Balanced GUID, a complete seven-source scan and a journal with no unresolved trial. Recent unclean shutdown, WHEA, I/O trouble, display recovery or a device error blocks the experiment. Windows policy and access rules still apply. The app never treats the semantics of a customized Balanced plan as its defaults.

Read the active scheme using `PowerGetActiveScheme`, inventory existing schemes with `PowerEnumerate`, and request activation for the fixed Balanced GUID with `PowerSetActiveScheme`. Persist the original GUID and verify the exact target by reading it back. One short synthetic CPU benchmark is measured on each side. The trial is retained only if the difference exceeds both the noise threshold and the fixed margin, recent event checks remain eligible, and AC power remains confirmed. Otherwise GameTune attempts to reactivate the exact saved GUID and verifies it. The inverse is blocked on observed external drift.

Risk is scoped but meaningful: an existing plan may alter power draw, cooling, sleep policy or behavior under a user's custom settings. The app requests specific consent. Restart is not required. Microsoft documents selection mechanics; GameTune's trial is conditional and does not assume FPS benefits. [Power Scheme Management](https://learn.microsoft.com/en-us/windows/win32/power/managing-power-schemes)

There are **no enabled mutation rules** in Stage 1. A diagnostic finding is not authorization for a change. There is no automatically generated health score, benchmark delta, applied rule count other than zero, or claim of performance gain. Unknown hardware, restricted APIs and unstable systems stay diagnostics-only.

## Future rule contract

Each versioned declarative rule must identify its ID, customer-facing purpose, provenance and source revision, allowlisted operation ID, Windows editions/builds, exact hardware/driver/OEM prerequisites, power/thermal guard conditions, incompatibilities/conflicts, typed before/after values, risk, consent, verification, pre-image and exact rollback route, reboot requirement, test evidence and enabled status. No script, unknown operation, or unconstrained parameter may be loaded from a rules file. A rule's implementation, evidence and recovery are reviewed together.

| Candidate area | Initial disposition |
| --- | --- |
| Windows power policy or narrowly scoped startup option | Only after an attributable issue, valid per-OS API, opt-in when material, and Stage 2 verification and rollback; no blanket plan changes |
| Background load, paging, HAGS, Game Mode, timers and overlays | Diagnose first; no universal pagefile or timer recipes, mass debloat, standby flushing, service suppression, or BCD tweaks as a baseline |
| CPU/RAM/BIOS | Inventory first; no universal clocks, voltages or timings and no default SMT/HT/E-core/C-state disable. Verified model-specific manual firmware guidance only; never claim it was applied or promise automatic no-boot recovery |
| GPU/drivers | Read first; no driver installation under Optimize, no universal maximum-power mode, Reflex guarantee or aggressive overclock. Future supported hardware changes require separate explicit consent and verification |
| Disk/network/display/peripherals | No destructive tests or data cleanup; no router/firmware changes, security downgrade, display changes without consent, or macros/game advantage. Throughput and remote latency are not equivalent |
| Security or firmware changes | Prohibited; see [security policy](../SECURITY.md) |

## Evidence gates

1. Establish a healthy baseline and explicit compatibility. Significant WHEA, repeated unexplained crashes or unsafe thermals block experimental changes. An isolated restart event or short clean run does not explain a root cause or guarantee stability.
2. For future measurement, lock workload, build, game/scene, resolution, driver, power source, settings, run duration and warm-up; record background load and temperature. Use repeated paired baselines (e.g. A/B then B/A), prespecify a practical improvement threshold and a minimum run count, report observed spread/uncertainty and discard invalid runs with reasons. Do not select the best run or infer causality from a single before/after pair.
3. Use explicit frametime units and distinguish displayed/presented frames; record dropped-event handling. Report p95/p99 and stutter criterion, average FPS and clearly defined 1%/0.1% low only when enough valid frames exist. Do not interchange a reciprocal percentile with the mean of the slowest frames without labeling the chosen definition. Compare stable workloads and keep synthetic metrics separate from game FPS. [PresentMon](https://github.com/GameTechDev/PresentMon) and [ETW](https://learn.microsoft.com/en-us/windows/win32/etw/about-event-tracing) are candidates, not Stage 1 features.
4. Trial one versioned rule only after [durable rollback preparation](RECOVERY.md). Independently reject thermal/energy/stability regressions, revert ambiguous or neutral changes unless a separate problem is proven resolved, then re-test combined changes. Unknown effect is a valid no-change outcome. Bayes or any adaptive search may only choose allowlisted operations within verified limits after Stage 7 gates.

Future heavier tests require separate consent, bounded run time, safe stop conditions, compatible sensors, and no conflicting stressors. Do not run benchmark capture by injecting into games, bypassing anti-cheat, or fabricating frame data.

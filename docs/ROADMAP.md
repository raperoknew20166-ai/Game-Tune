# Roadmap

Status describes scope, not a completion claim. To close a milestone, attach a commit/build, automatic and physical test results (or explicit gaps), known issues, artifact path and verified screenshots if applicable.

- **Stage 0** — design, threat model, source review and compatibility policy recorded.
- **Stage 1** — version 0.1.1 local preview with an extended test suite, UI captures and a host performance audit. Clean offline/VM and broader display/accessibility gates remain open. See [testing](TESTING.md).
- **Stage 2** — isolated fixture engine and fault/restart tests are implemented. OS privilege separation, a protected worker journal, exact adapters, and VM power-loss verification remain production gates.
- **0.2.0** — the first narrow current-user adapter and a separately journaled rule are wired into the unified optimization flow. Diagnostics, benchmarks and advisory modules are independently usable. Live writes and remaining platform modules are tracked in the [functionality matrix](FUNCTIONALITY_MATRIX.md).
- **0.3.0-preview.1** — adds real NVIDIA, saved power-policy and background workload reads plus a bounded memory benchmark, available from the main flow. The 0.3.0 acceptance milestone remains open. Next native write gates on a disposable Windows snapshot: certify activation/restoration, then build and verify a duplicated test scheme with one EPP change and an isolated test-only startup entry. On a physical machine those changes need a new explicit approval for the exact operation list; do not open any existing user startup entry to write during the test.
- **0.3.0-preview.2** — ships the first PresentMon integration, protected-helper client, desktop placement fix, gateway diagnostic, and native NVAPI DRS reads. The copied EPP trial and one startup entry have native VM-only backends, not enabled public mutations. Before enabling new writes, perform independent before/apply/restore readback in a disposable Windows VM, as well as conflict and timeout tests. The privileged helper is separate pending verified/signable installation; full DISM/SFC repair and vendor tuning are not shipped.

| Stage | Deliverable | Exit gate |
| --- | --- | --- |
| 0. Research | Source-backed tools review, decisions, design, threat model, tests and compatibility | Docs are internally consistent and distinguish design, evidence and deferred work |
| 1. Native preview | Windows WPF EXE, read-only inventory and findings, CPU/RAM sampling, three UI locales, scan history, recovery/support status pages | Build and runner pass; standard-user offline launch and at least one verified hardware/OS row, smoke and DPI evidence; no system mutations |
| 2. Safety | On-demand elevated worker, durable recovery journal, rollback, recovery utility | Threat review, allowed-operation tests, power-loss simulation, drift and insufficient-rights tests; no unrecoverable automated operation |
| 3. Measurements | ETW/PresentMon feasibility, CPU/GPU/RAM workloads, frametime analysis and paired comparison | Validated capture scope and overhead, dropped-event checks, repeatable runs and honest uncertainty |
| 4. Windows changes | Allowlisted low-risk Windows changes, boot/background assessment and driver reporting | Evidence and verified rollback for each rule; high-risk or harmful changes remain disabled |
| 5. Hardware | Read-first CPU, RAM, GPU, motherboard, storage, display and peripheral adapters | Per-model capability and OEM validation; no firmware updates; advanced supported changes separately gated |
| 6. Network | Controlled latency, jitter/loss, adapter diagnostics and bounded tests | User consent, controlled endpoint and caps; reproducible distinction between local and remote bottlenecks |
| 7. Adaptation | Bounded local search, interaction effects and verified selection | All candidates pre-approved; independent stability and performance gates; safe no-change result |
| 8. Support | Optional official checkout, verified public wallet data if provided | Account eligibility, real author-approved details, UX and security tests; no paid benefits |
| 9. Public release | Installer, update/rollback, localization, security and license audits, broad hardware validation | [Public release gates](RELEASE_CHECKLIST.md) all met; not implied by portable preview |

The original design uses Rust as one future test workload, not a profile. Evaluate CPU-, GPU-, memory- and VRAM-limited scenarios across resolutions and drivers; the author's instability makes baseline diagnosis the first objective, not tuning.

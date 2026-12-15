# GameTune.Frames

## Integration

Reference `GameTune.Frames.csproj` from the Windows x64 client. After the user selects a running target and explicitly consents to this run, pass its current PID:

```csharp
using GameTune.Frames;

var result = await PresentMonFrameCapture.CaptureAsync(
    new FrameCaptureRequest(selectedProcessId, DurationSeconds: 15, UserConsented: true),
    cancellationToken);
```

Consent defaults to false. Do not reuse a stale PID or pre-consent at startup. Duration is a whole number from 1 to 60 seconds. Only one call can run at a time per GameTune process. Render `Metrics` only for `FrameCaptureStatus.Success`; other outcomes have no metrics. Cancellation throws `OperationCanceledException` after cleanup. If termination or trace cleanup cannot be confirmed, `CleanupFailed` takes precedence. `TraceUnavailable` means the CLI could not start the trace; Windows may deny ETW access to the current account. Present this as unavailable, not a prompt to elevate or change group membership.

### Packaging

Provision the [official standalone v2.6.0 Windows x64 CLI](https://github.com/GameTechDev/PresentMon/releases/download/v2.6.0/PresentMon-2.6.0-x64.exe) at `PresentMon/PresentMon-2.6.0-x64.exe` relative to `AppContext.BaseDirectory`. The module has no download, installer, path override, or discovery behavior. The asset is not checked into this component. A missing asset returns `AssetMissing`. Deploy alongside the app in a trusted installation directory, not a user-selected or shared writable folder. Do not add custom DLLs or other binaries next to the CLI. Include the [upstream MIT license](https://github.com/GameTechDev/PresentMon/blob/v2.6.0/LICENSE.txt) and applicable notices when distributing the asset.

The pin is the [SHA-256 published on GitHub](https://github.com/GameTechDev/PresentMon/releases/expanded_assets/v2.6.0): `b2a706bc6ad475749e3b7e3409263aa1e6906d45bdcf993f6dbc0f660188f1af`. Verify it during packaging as well as at runtime. Updating the pin requires reviewing the upstream command, output schema, privileges, and notices again.

## Decision: standalone ETW timing

- Use the [standalone CLI](https://github.com/GameTechDev/PresentMon/blob/v2.6.0/README-ConsoleApplication.md), not the overlay app, service, or installer. Pass exactly one PID, hold a Windows process handle to prevent reuse during the run, and reject unexpected PIDs in stdout. ETW is a Windows event source. The module does not read screen pixels, audio, video, or user input, attach a hook, show an overlay, request elevation, or persist raw events or CSV.
- Give every run a distinct ETW session name. The CLI has a timed auto-exit and the host enforces its own deadline (requested seconds plus five), with bounded stdout and stderr. On a forced stop the host confirms child exit, then uses the same pinned CLI to stop only this run's named session; reaping and cleanup have separate short deadlines. Never attach to or replace an existing session.
- Summarize `msBetweenPresents` for the swap chain with the most valid positive intervals, breaking ties by the lowest swap-chain address. Average FPS is `1000 / mean interval`; P50/P95/P99 use nearest rank; 1% low FPS is `1000 / mean of the slowest ceil(N / 100) intervals`. These are **application present timings**, not measured display refresh, displayed FPS, or video frames. A small sample count makes tail metrics less informative.

## Verification

Run `dotnet run --project tests/GameTune.Frames.Tests -c Release` from the repository root. The standalone suite uses synthetic CSV and harmless console children to exercise the safety gates, aggregate math, timeouts, cancellation, and both output limits. It does not provision or launch the official binary. For live verification, use a synthetic graphics workload on an explicitly authorized test VM. No second monitor is needed; the capture is scoped by PID, not display.

# GameTune.Benchmarks

This standalone library measures **synthetic single-threaded CPU time, not game FPS**. `LocalBenchmark.MeasureAsync` is opt-in: constructing the class does not do work. There is no memory workload, network access, file output, hardware access, or change to Windows settings. No external packages are required.

## Decision record: fixed work with a separate stop window

- Run two warmups, then time nine samples of 1,048,576 dependent integer mixing steps each. Every sample starts from the same seed. Work is fixed rather than calibrated to the machine, so the amount of work does not change between before and after readings. Only the kernel bypasses first-tier JIT compilation; no process-wide runtime setting is changed. See [Microsoft's method options reference](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.methodimploptions?view=net-10.0).
- Use a monotonic elapsed-time clock and one worker. Overlapping calls in the process are rejected rather than queued. Poll cancellation and a 250 ms work window after each block of 4,096 steps, including warmups. Timeout or cancellation returns no partial reading. The work window starts on the worker and is cooperative, not a hard end-to-end deadline; scheduler delays can extend wall time.
- Report the sample median in milliseconds and median absolute deviation divided by the median, as a percentage. Lower time is better. `Compare` computes the signed change relative to the baseline and flags it only if the gain exceeds the greater of 3% or twice the sum of both readings' variability percentages.
- Compare only readings from the same workload/build under comparable conditions. The flag clears a local heuristic, not a significance test or proof of causality. CPU boosts, background work, and scheduling can change results between runs. Use repeated paired measurements before drawing stronger conclusions.

## Standalone checks

From the repository root, using the pinned .NET SDK:

```powershell
dotnet run --project tests/GameTune.Benchmarks.Tests -c Release
```

The default checks use controlled clocks and only exercise a few compute blocks. Append `-- --live` to also run one real benchmark in the test process. The live check validates the reading without enforcing a machine-specific speed target.

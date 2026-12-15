using System.ComponentModel;
using System.Diagnostics;

namespace GameTune.Windows.Workload;

public sealed record ProcessLoad(string Name, double? CpuPercentOfOneCore, long WorkingSetBytes);

public sealed record WorkloadReading(IReadOnlyList<ProcessLoad> Processes, int Observed, int Unavailable, bool Truncated);

public sealed class ProcessWorkload
{
    private const int ProcessLimit = 512;
    private static readonly TimeSpan SampleWindow = TimeSpan.FromMilliseconds(450);

    public Task<WorkloadReading> MeasureAsync(CancellationToken cancellationToken) => Task.Run(async () =>
    {
        var before = Read(includeWorkingSet: false, cancellationToken);
        await Task.Delay(SampleWindow, cancellationToken).ConfigureAwait(false);
        var after = Read(includeWorkingSet: true, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var results = new List<ProcessLoad>();
        foreach (var (pid, current) in after.Samples)
        {
            if (current.WorkingSetBytes is not long memory)
                continue;
            var cpu = before.Samples.TryGetValue(pid, out var previous) &&
                current.StartUtcTicks is not null && previous.StartUtcTicks == current.StartUtcTicks
                ? CalculateCpu(previous.CpuTicks, current.CpuTicks, Stopwatch.GetElapsedTime(previous.Clock, current.Clock))
                : null;
            results.Add(new(current.Name, cpu, memory));
        }

        // Keep both rankings; a large idle process must not hide a CPU-heavy process and vice versa.
        var top = results.Where(p => p.CpuPercentOfOneCore >= 0.25).OrderByDescending(p => p.CpuPercentOfOneCore).Take(4)
            .Concat(results.OrderByDescending(p => p.WorkingSetBytes).Take(4)).Distinct().ToArray();
        return new WorkloadReading(top, results.Count, after.Attempted - results.Count, before.Truncated || after.Truncated);
    }, cancellationToken);

    internal static double? CalculateCpu(long? beforeTicks, long? afterTicks, TimeSpan duration) =>
        beforeTicks is long before && afterTicks is long after && before >= 0 && after >= before && duration > TimeSpan.Zero
            ? 100d * (after - before) / duration.Ticks : null;

    private static Snapshot Read(bool includeWorkingSet, CancellationToken cancellationToken)
    {
        var processes = Process.GetProcesses();
        try
        {
            var attempted = 0;
            var samples = new Dictionary<int, Sample>();
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (process.Id == 0 || process.Id == Environment.ProcessId)
                    continue;
                if (attempted == ProcessLimit)
                    return new(samples, attempted, Truncated: true);
                attempted++;

                var name = ReadProcess(() => process.ProcessName);
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var start = ReadProcess<long?>(() => process.StartTime.ToUniversalTime().Ticks);
                var cpu = start is null ? null : ReadProcess<long?>(() => process.TotalProcessorTime.Ticks);
                var clock = Stopwatch.GetTimestamp();
                var memory = includeWorkingSet ? ReadProcess<long?>(() => process.WorkingSet64) : null;
                samples[process.Id] = new(name, start, cpu, clock, memory is > 0 ? memory : null);
            }
            return new(samples, attempted, Truncated: false);
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static T? ReadProcess<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        { return default; }
    }

    private sealed record Snapshot(Dictionary<int, Sample> Samples, int Attempted, bool Truncated);
    private sealed record Sample(string Name, long? StartUtcTicks, long? CpuTicks, long Clock, long? WorkingSetBytes);
}

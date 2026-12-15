using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GameTune.Benchmarks;

public enum MemoryBenchmarkStatus { Complete, HeadroomUnavailable, InsufficientHeadroom, TimeBudget }

public sealed record MemoryBenchmarkReading(MemoryBenchmarkStatus Status, int AllocatedMiB = 0,
    double? CopyMiBPerSecond = null, double? DependentReadNs = null, long? MismatchedWords = null);

public sealed class MemoryBenchmark(Func<ulong?> availablePhysicalBytes)
{
    private const ulong MinimumHeadroom = 512UL * 1024 * 1024;
    private const int BufferMiB = 16, BufferBytes = BufferMiB * 1024 * 1024;
    private const int CycleLength = 1 << 21, Accesses = 1 << 18;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(900);
    private static int running;

    public async Task<MemoryBenchmarkReading> MeasureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            throw new InvalidOperationException("A bounded memory measurement is already in progress.");
        try { return await Task.Run(() => Measure(ct), ct).ConfigureAwait(false); }
        finally { Volatile.Write(ref running, 0); }
    }

    private MemoryBenchmarkReading Measure(CancellationToken ct)
    {
        var free = availablePhysicalBytes();
        ct.ThrowIfCancellationRequested();
        if (free is null) return new(MemoryBenchmarkStatus.HeadroomUnavailable);
        if (free < MinimumHeadroom) return new(MemoryBenchmarkStatus.InsufficientHeadroom);
        var start = Stopwatch.GetTimestamp();
        try
        {
            var source = GC.AllocateUninitializedArray<byte>(BufferBytes);
            var target = GC.AllocateUninitializedArray<byte>(BufferBytes);
            var sourceWords = MemoryMarshal.Cast<byte, ulong>(source.AsSpan());
            var targetWords = MemoryMarshal.Cast<byte, ulong>(target.AsSpan());
            Fill(sourceWords, 0, start, ct);
            source.AsSpan().CopyTo(target); // Commit both working sets before measuring copy throughput.
            Span<double> bandwidth = stackalloc double[5];
            for (int i = 0; i < bandwidth.Length; i++)
            {
                Check(start, ct);
                var copyStart = Stopwatch.GetTimestamp();
                source.AsSpan().CopyTo(target);
                var duration = Stopwatch.GetElapsedTime(copyStart).TotalSeconds;
                bandwidth[i] = duration > 0 ? BufferMiB / duration : double.NaN;
            }
            var mismatches = VerifyPattern(targetWords, 0, start, ct);
            Fill(sourceWords, ulong.MaxValue, start, ct);
            source.AsSpan().CopyTo(target);
            mismatches += VerifyPattern(targetWords, ulong.MaxValue, start, ct);

            var links = MemoryMarshal.Cast<byte, int>(source.AsSpan())[..CycleLength];
            var order = MemoryMarshal.Cast<byte, int>(target.AsSpan())[..CycleLength];
            BuildRandomCycle(links, order, start, ct);
            var position = 0;
            Span<double> latency = stackalloc double[3];
            for (int i = 0; i < latency.Length; i++)
            {
                Check(start, ct);
                var chaseStart = Stopwatch.GetTimestamp();
                position = Follow(links, position);
                latency[i] = Stopwatch.GetElapsedTime(chaseStart).TotalNanoseconds / Accesses;
            }
            GC.KeepAlive(position);
            Check(start, ct);
            bandwidth.Sort();
            latency.Sort();
            return new(MemoryBenchmarkStatus.Complete, 2 * BufferMiB, Positive(bandwidth[2]), Positive(latency[1]), mismatches);
        }
        catch (TimeoutException) { return new(MemoryBenchmarkStatus.TimeBudget); }
        catch (OutOfMemoryException) { return new(MemoryBenchmarkStatus.InsufficientHeadroom); }
    }

    private static double? Positive(double value) => double.IsFinite(value) && value > 0 ? value : null;

    private static void Fill(Span<ulong> values, ulong mask, long start, CancellationToken ct)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 0x3fff) == 0) Check(start, ct);
            values[i] = Pattern(i) ^ mask;
        }
    }

    internal static long VerifyPattern(ReadOnlySpan<ulong> values, ulong mask, long start, CancellationToken ct)
    {
        long mismatches = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 0x3fff) == 0) Check(start, ct);
            if (values[i] != (Pattern(i) ^ mask)) mismatches++;
        }
        return mismatches;
    }

    internal static ulong Pattern(int index) => unchecked((ulong)index * 0x9e3779b97f4a7c15UL + 0x243f6a8885a308d3UL);

    private static void BuildRandomCycle(Span<int> links, Span<int> order, long start, CancellationToken ct)
    {
        // Use the existing second buffer as scratch; no additional large allocation is needed.
        for (int i = 0; i < order.Length; i++)
        {
            if ((i & 0x3fff) == 0) Check(start, ct);
            order[i] = i;
        }
        uint random = 0x8f7011ee;
        for (int i = order.Length - 1; i > 0; i--)
        {
            if ((i & 0x3fff) == 0) Check(start, ct);
            random ^= random << 13; random ^= random >> 17; random ^= random << 5;
            int other = (int)(random % (uint)(i + 1));
            (order[i], order[other]) = (order[other], order[i]);
        }
        for (int i = 0; i < order.Length - 1; i++)
        {
            if ((i & 0x3fff) == 0) Check(start, ct);
            links[order[i]] = order[i + 1];
        }
        links[order[^1]] = order[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Follow(ReadOnlySpan<int> links, int index)
    {
        for (int i = 0; i < Accesses; i++) index = links[index];
        return index;
    }

    private static void Check(long start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(start) >= Budget) throw new TimeoutException();
    }
}

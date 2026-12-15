using System.Runtime.CompilerServices;

namespace GameTune.Benchmarks;

/// <summary>Elapsed time and relative sample spread for the synthetic CPU workload, not game FPS.</summary>
/// <param name="MedianMs">Median elapsed milliseconds for one fixed-work sample.</param>
/// <param name="VariationPercent">Median absolute deviation as a percentage of the median.</param>
public sealed record BenchmarkReading(double MedianMs, double VariationPercent);

/// <summary>A heuristic comparison of two readings of the same synthetic workload.</summary>
/// <param name="ImprovementPercent">Reduction in median time relative to before; negative means slower.</param>
/// <param name="ConfirmedImprovement">Whether the reduction clears the benchmark's noise margin.</param>
public sealed record BenchmarkComparison(double ImprovementPercent, bool ConfirmedImprovement);

/// <summary>Runs a short, offline, single-worker CPU benchmark without changing system settings.</summary>
public sealed class LocalBenchmark
{
    private const int WarmupCount = 2;
    private const int SampleCount = 9;
    private const int BlocksPerSample = 256;
    private const int IterationsPerBlock = 4096;
    private const ulong Seed = 0x9E3779B97F4A7C15UL;
    private const int WorkBudgetMs = 250;
    private const double MinimumImprovementPercent = 3.0;
    private const double NoiseMultiplier = 2.0;

    private static int activeRun;
    private static ulong checksumSink;
    private readonly TimeProvider clock;

    public LocalBenchmark() : this(TimeProvider.System) { }

    internal LocalBenchmark(TimeProvider clock) => this.clock = clock;

    /// <summary>Measures nine fixed-work samples after two warmups excluded from the reading.</summary>
    /// <exception cref="OperationCanceledException">The caller canceled the run.</exception>
    /// <exception cref="InvalidOperationException">A run is already active, or a sample is invalid.</exception>
    /// <exception cref="TimeoutException">The cooperative work window elapsed; no partial reading is returned.</exception>
    public async Task<BenchmarkReading> MeasureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref activeRun, 1, 0) != 0)
            throw new InvalidOperationException("A local benchmark is already running.");

        try
        {
            return await Task.Run(() => Measure(ct), ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref activeRun, 0);
        }
    }

    /// <summary>Compares matching runs using a 3% floor and twice the sum of their relative deviations.</summary>
    /// <exception cref="ArgumentNullException">A reading is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A reading or the calculated change is not valid.</exception>
    public static BenchmarkComparison Compare(BenchmarkReading before, BenchmarkReading after)
    {
        ValidateReading(before, nameof(before));
        ValidateReading(after, nameof(after));

        double improvement = (before.MedianMs - after.MedianMs) / before.MedianMs * 100.0;
        if (!double.IsFinite(improvement))
            throw new ArgumentOutOfRangeException(nameof(after), "The relative change must be finite.");

        double margin = Math.Max(MinimumImprovementPercent,
            NoiseMultiplier * (before.VariationPercent + after.VariationPercent));

        // Also check the cutoff in milliseconds so rounding a tied percentage up cannot confirm it.
        double cutoffMs = before.MedianMs * (1.0 - margin / 100.0);
        return new BenchmarkComparison(improvement, improvement > margin && after.MedianMs < cutoffMs);
    }

    private BenchmarkReading Measure(CancellationToken ct)
    {
        long runStart = clock.GetTimestamp();

        for (int i = 0; i < WarmupCount; i++)
            RunSample(runStart, ct);

        Span<double> samples = stackalloc double[SampleCount];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = RunSample(runStart, ct);

        BenchmarkReading reading = SummarizeSamples(samples);
        CheckWorkWindow(runStart, clock.GetTimestamp(), ct);
        return reading;
    }

    private double RunSample(long runStart, CancellationToken ct)
    {
        ulong state = Seed;
        long start = clock.GetTimestamp();
        long now = start;

        for (int i = 0; i < BlocksPerSample; i++)
        {
            CheckWorkWindow(runStart, now, ct);
            state = MixBlock(state);
            now = clock.GetTimestamp();
        }

        CheckWorkWindow(runStart, now, ct);
        // Consume the result outside the timed sample so the compute cannot be elided.
        Volatile.Write(ref checksumSink, state);
        return clock.GetElapsedTime(start, now).TotalMilliseconds;
    }

    private void CheckWorkWindow(long start, long now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (clock.GetElapsedTime(start, now).TotalMilliseconds >= WorkBudgetMs)
            throw new TimeoutException("The synthetic CPU benchmark exceeded its work window.");
    }

    // Keep the hot kernel in one JIT tier without changing process-wide runtime settings.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal static ulong MixBlock(ulong state)
    {
        for (int i = 0; i < IterationsPerBlock; i++)
        {
            state ^= state >> 12;
            state ^= state << 25;
            state ^= state >> 27;
            state = unchecked(state * 0x2545F4914F6CDD1DUL);
        }
        return state;
    }

    internal static BenchmarkReading SummarizeSamples(Span<double> samples)
    {
        if (samples.Length != SampleCount)
            throw new ArgumentException("A complete reading needs nine samples.", nameof(samples));

        foreach (double sample in samples)
        {
            if (!double.IsFinite(sample) || sample <= 0)
                throw new InvalidOperationException("The synthetic CPU timer produced an invalid sample.");
        }

        // The fixed sample count is odd; reuse the buffer for the absolute deviations.
        samples.Sort();
        double median = samples[samples.Length / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = Math.Abs(samples[i] - median);
        samples.Sort();
        return new BenchmarkReading(median, samples[samples.Length / 2] / median * 100.0);
    }

    private static void ValidateReading(BenchmarkReading reading, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(reading, parameterName);
        if (!double.IsFinite(reading.MedianMs) || reading.MedianMs <= 0 ||
            !double.IsFinite(reading.VariationPercent) || reading.VariationPercent < 0)
        {
            throw new ArgumentOutOfRangeException(parameterName,
                "A reading needs a finite positive median and finite nonnegative variability.");
        }
    }
}

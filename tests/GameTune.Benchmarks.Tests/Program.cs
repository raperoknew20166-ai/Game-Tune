using System.Diagnostics;
using GameTune.Benchmarks;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is not ([] or ["--live"]))
        {
            Console.Error.WriteLine("Usage: GameTune.Benchmarks.Tests [--live]");
            return 2;
        }

        var checks = new List<(string Name, Func<Task> Run)>
        {
            (nameof(KernelHasFixedOutput), () => Run(KernelHasFixedOutput)),
            (nameof(SummaryResistsOutliers), () => Run(SummaryResistsOutliers)),
            (nameof(RejectsIncompleteOrInvalidSamples), () => Run(RejectsIncompleteOrInvalidSamples)),
            (nameof(ComparisonUsesStrictNoiseMargin), () => Run(ComparisonUsesStrictNoiseMargin)),
            (nameof(ComparisonRejectsInvalidReadings), () => Run(ComparisonRejectsInvalidReadings)),
            (nameof(CancellationBeforeStarting), CancellationBeforeStarting),
            (nameof(CancellationBetweenBlocks), CancellationBetweenBlocks),
            (nameof(WorkWindowAndOverlap), WorkWindowAndOverlap),
            (nameof(MemoryBudgetWithoutHeadroom), MemoryBudgetWithoutHeadroom),
            (nameof(MemoryPatternDetectsChanges), () => Run(MemoryPatternDetectsChanges)),
            (nameof(MemoryCancellation), MemoryCancellation),
        };
        if (args is ["--live"])
        {
            checks.Add((nameof(LiveSmoke), LiveSmoke));
            checks.Add((nameof(LiveMemory), LiveMemory));
        }

        int failures = 0;
        foreach (var (name, run) in checks)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }

        Console.WriteLine($"{checks.Count - failures}/{checks.Count} passed.");
        return failures == 0 ? 0 : 1;
    }

    private static Task Run(Action check)
    {
        check();
        return Task.CompletedTask;
    }

    private static async Task MemoryBudgetWithoutHeadroom()
    {
        var unavailable = await new MemoryBenchmark(() => null).MeasureAsync(CancellationToken.None);
        var insufficient = await new MemoryBenchmark(() => 32_000_000).MeasureAsync(CancellationToken.None);
        if (unavailable is not { Status: MemoryBenchmarkStatus.HeadroomUnavailable, AllocatedMiB: 0 } ||
            insufficient is not { Status: MemoryBenchmarkStatus.InsufficientHeadroom, AllocatedMiB: 0 })
            throw new InvalidOperationException("Memory allocations were not properly gated.");
    }

    private static void MemoryPatternDetectsChanges()
    {
        const ulong mask = ulong.MaxValue;
        ulong[] words = Enumerable.Range(0, 97).Select(i => MemoryBenchmark.Pattern(i) ^ mask).ToArray();
        var timestamp = Stopwatch.GetTimestamp();
        if (MemoryBenchmark.VerifyPattern(words, mask, timestamp, CancellationToken.None) != 0)
            throw new InvalidOperationException("An intact buffer was rejected.");
        words[5] ^= 1;
        words[40] = words[41];
        if (MemoryBenchmark.VerifyPattern(words, mask, timestamp, CancellationToken.None) != 2)
            throw new InvalidOperationException("Changed words were not detected.");
    }

    private static async Task MemoryCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await new MemoryBenchmark(() => { cancellation.Cancel(); return 1024UL * 1024 * 1024; })
            .MeasureAsync(cancellation.Token).ContinueWith(task =>
            {
                if (!task.IsCanceled) throw new InvalidOperationException("The memory test ignored cancellation.");
            }, TaskScheduler.Default);
    }

    private static async Task LiveMemory()
    {
        var benchmark = new MemoryBenchmark(GameTune.Diagnostics.WindowsDiagnostics.ReadAvailableMemoryBytes);
        var reading = await benchmark.MeasureAsync(CancellationToken.None);
        if (reading is not { Status: MemoryBenchmarkStatus.Complete, AllocatedMiB: 32, CopyMiBPerSecond: > 0,
            DependentReadNs: > 0, MismatchedWords: 0 })
            throw new InvalidOperationException($"Expected a full bounded memory reading: {reading}");
        Console.WriteLine(FormattableString.Invariant($"Buffer copy {reading.CopyMiBPerSecond:F1} MiB/s; dependent reads {reading.DependentReadNs:F1} ns; allocated {reading.AllocatedMiB} MiB; mismatches {reading.MismatchedWords}."));
    }

    private static void KernelHasFixedOutput()
    {
        const ulong seed = 0x9E3779B97F4A7C15UL;
        const ulong expected = 0x34797EC5905D56E6UL;
        Assert(LocalBenchmark.MixBlock(seed) == expected, "Unexpected fixed-work checksum.");
    }

    private static void SummaryResistsOutliers()
    {
        var reading = LocalBenchmark.SummarizeSamples([11, 1000, 8, 10, 0.1, 9, 10, 12, 10]);
        Assert(reading == new BenchmarkReading(10, 10), "Expected a 10 ms median and 10% relative MAD.");

        var stable = LocalBenchmark.SummarizeSamples([4, 4, 4, 4, 4, 4, 4, 4, 4]);
        Assert(stable == new BenchmarkReading(4, 0), "Identical samples should have zero spread.");
    }

    private static void RejectsIncompleteOrInvalidSamples()
    {
        Throws<ArgumentException>(() => LocalBenchmark.SummarizeSamples([1, 2, 3]));
        foreach (double invalid in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Throws<InvalidOperationException>(() => LocalBenchmark.SummarizeSamples([1, 2, 3, 4, invalid, 6, 7, 8, 9]));
    }

    private static void ComparisonUsesStrictNoiseMargin()
    {
        var before = new BenchmarkReading(100, 0);
        Assert(LocalBenchmark.Compare(before, new(98, 0)) == new BenchmarkComparison(2, false), "Below the floor.");
        Assert(!LocalBenchmark.Compare(before, new(97, 0)).ConfirmedImprovement, "Ties must not clear the floor.");
        Assert(!LocalBenchmark.Compare(new(10, 0), new(9.7, 0)).ConfirmedImprovement, "A rounded tie must not clear the floor.");
        Assert(LocalBenchmark.Compare(before, new(96, 0)) == new BenchmarkComparison(4, true), "Above the floor.");

        var variable = new BenchmarkReading(100, 2);
        Assert(!LocalBenchmark.Compare(variable, new(94, 2)).ConfirmedImprovement, "Spread from both runs matters.");
        Assert(!LocalBenchmark.Compare(variable, new(92, 2)).ConfirmedImprovement, "Ties must not clear the noise margin.");
        Assert(LocalBenchmark.Compare(variable, new(91, 2)).ConfirmedImprovement, "Above the combined noise margin.");
        Assert(LocalBenchmark.Compare(before, before) == new BenchmarkComparison(0, false), "No change.");
        Assert(LocalBenchmark.Compare(before, new(110, 0)) == new BenchmarkComparison(-10, false), "A regression is negative.");
    }

    private static void ComparisonRejectsInvalidReadings()
    {
        var valid = new BenchmarkReading(100, 1);
        Throws<ArgumentNullException>(() => LocalBenchmark.Compare(null!, valid));
        Throws<ArgumentNullException>(() => LocalBenchmark.Compare(valid, null!));
        foreach (var invalid in new BenchmarkReading[] { new(0, 0), new(-1, 0), new(double.NaN, 0),
            new(double.PositiveInfinity, 0), new(1, -1), new(1, double.NaN), new(1, double.PositiveInfinity) })
        {
            Throws<ArgumentOutOfRangeException>(() => LocalBenchmark.Compare(invalid, valid));
            Throws<ArgumentOutOfRangeException>(() => LocalBenchmark.Compare(valid, invalid));
        }
        Throws<ArgumentOutOfRangeException>(() => LocalBenchmark.Compare(new(double.Epsilon, 0), new(1, 0)));
    }

    private static async Task CancellationBeforeStarting()
    {
        var clock = new ScriptedClock(() => throw new InvalidOperationException("Canceled work must not start."));
        var token = new CancellationToken(canceled: true);
        var error = await ThrowsAsync<OperationCanceledException>(() => new LocalBenchmark(clock).MeasureAsync(token));
        Assert(error.CancellationToken == token, "Expected the caller's token.");
    }

    private static async Task CancellationBetweenBlocks()
    {
        using var cancel = new CancellationTokenSource();
        int reads = 0;
        var clock = new ScriptedClock(() =>
        {
            if (++reads == 3)
                cancel.Cancel();
            return 0;
        });

        var error = await ThrowsAsync<OperationCanceledException>(() => new LocalBenchmark(clock).MeasureAsync(cancel.Token));
        Assert(error.CancellationToken == cancel.Token && reads == 3, "Expected cancellation at the first block boundary.");
    }

    private static async Task WorkWindowAndOverlap()
    {
        int reads = 0;
        int overlapReads = 0;
        Task<BenchmarkReading>? overlapping = null;
        var other = new LocalBenchmark(new ScriptedClock(() => ++overlapReads == 1 ? 0 : 250));
        var clock = new ScriptedClock(() =>
        {
            if (++reads == 1)
                overlapping = other.MeasureAsync(CancellationToken.None);
            return reads < 3 ? 0 : 250;
        });

        await ThrowsAsync<TimeoutException>(() => new LocalBenchmark(clock).MeasureAsync(CancellationToken.None));
        Assert(reads == 3 && overlapping is not null, "Expected the window to expire after one block.");
        await ThrowsAsync<InvalidOperationException>(() => overlapping!);
        Assert(overlapReads == 0, "An overlapping run must not do work.");

        await ThrowsAsync<TimeoutException>(() => other.MeasureAsync(CancellationToken.None));
        Assert(overlapReads == 2, "The gate must reopen after timeout.");
    }

    private static async Task LiveSmoke()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        var time = Stopwatch.StartNew();
        var reading = await new LocalBenchmark().MeasureAsync(cancel.Token);
        time.Stop();

        Assert(double.IsFinite(reading.MedianMs) && reading.MedianMs > 0, "Expected a measured positive median.");
        Assert(double.IsFinite(reading.VariationPercent) && reading.VariationPercent >= 0, "Expected finite variability.");
        Console.WriteLine(FormattableString.Invariant(
            $"Synthetic CPU smoke (not FPS): median {reading.MedianMs:F3} ms, MAD {reading.VariationPercent:F2}%, run {time.Elapsed.TotalMilliseconds:F1} ms."));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class ScriptedClock(Func<long> timestamp) : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => timestamp();
    }
}

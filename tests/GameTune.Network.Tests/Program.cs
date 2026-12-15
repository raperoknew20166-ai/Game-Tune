using System.Diagnostics;
using GameTune.Network;

TestStatistics();
Console.WriteLine("PASS [synthetic] ICMP statistics preserve timeouts, zero RTT, and missing readings.");

var benchmark = new LocalNetworkBenchmark();
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    await ExpectCancellationAsync(benchmark.MeasureAsync(cancelled.Token), cancelled.Token);
}
Console.WriteLine("PASS [actual] Pre-cancelled measurement.");

using (var running = new CancellationTokenSource())
{
    var pending = benchmark.MeasureAsync(running.Token);
    Require(!pending.IsCompleted, "Expected a loopback measurement to be in progress.");
    running.Cancel();
    await ExpectCancellationAsync(pending, running.Token);
}
Console.WriteLine("PASS [actual] In-progress cancellation.");

var start = Stopwatch.GetTimestamp();
using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var reading = await benchmark.MeasureAsync(watchdog.Token);
var elapsed = Stopwatch.GetElapsedTime(start);
Require(reading.MedianLatencyMs is >= 0 and < double.PositiveInfinity, "Missing real ICMP median.");
Require(reading.JitterMs is >= 0 and < double.PositiveInfinity, "Missing real ICMP jitter.");
Require(reading.PacketLossPercent is >= 0 and <= 100, "Missing real ICMP loss.");
Require(reading.ThroughputMiBPerSecond is > 0 and < double.PositiveInfinity, "Missing real TCP throughput.");
Console.WriteLine(FormattableString.Invariant(
    $"PASS [actual 127.0.0.1 after cancellation] RTT median {reading.MedianLatencyMs:F3} ms; jitter {reading.JitterMs:F3} ms; ICMP loss {reading.PacketLossPercent:F2}%; TCP {reading.ThroughputMiBPerSecond:F2} MiB/s; total {elapsed.TotalMilliseconds:F0} ms."));

static void TestStatistics()
{
    var mixed = LocalNetworkBenchmark.SummarizePing([8, null, 2, 11, 3, null]);
    Require(mixed.Median == 5.5 && mixed.Jitter == 23d / 3 && mixed.Loss == 200d / 6,
        "Expected a median of sorted replies, jitter in arrival order, and loss based on all attempts.");
    Require(LocalNetworkBenchmark.SummarizePing([null, 0]) == (0d, (double?)null, 50d),
        "A zero RTT is a measured value, not a missing sample.");
    Require(LocalNetworkBenchmark.SummarizePing([null, null]) == ((double?)null, (double?)null, 100d),
        "Total ICMP loss has neither latency nor jitter.");
    Require(LocalNetworkBenchmark.SummarizePing([]) == default, "No attempts should not be reported as loss.");
}

static async Task ExpectCancellationAsync(Task<LocalNetworkReading> measurement, CancellationToken token)
{
    try
    {
        await measurement.WaitAsync(TimeSpan.FromSeconds(3));
    }
    catch (OperationCanceledException ex) when (ex.CancellationToken == token)
    {
        return;
    }

    throw new InvalidOperationException("Measurement did not propagate cancellation.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

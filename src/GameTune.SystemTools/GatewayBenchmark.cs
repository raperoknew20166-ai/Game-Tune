using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;

namespace GameTune.SystemTools;

/// <summary>Measures an on-link Windows IPv4 default gateway only after explicit opt-in.</summary>
public sealed class GatewayBenchmark
{
    internal const int SampleCount = 6;
    internal static readonly TimeSpan EchoTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(3);
    private static readonly GatewayReading NotRequested = new(GatewayMeasurementStatus.NotRequested, null, null, null);
    private static readonly GatewayReading Unavailable = new(GatewayMeasurementStatus.Unavailable, null, null, null);
    private readonly IGatewayProbe probe;
    private int running;

    public GatewayBenchmark() : this(new WindowsGatewayProbe()) { }

    internal GatewayBenchmark(IGatewayProbe probe) => this.probe = probe;

    /// <summary>Call with <paramref name="userInitiated"/> true only for an explicit user action, never during a scan.</summary>
    /// <remarks>Does not use DNS, public test endpoints, or a fallback route. Caller cancellation is propagated.</remarks>
    public async Task<GatewayReading> MeasureAsync(bool userInitiated, CancellationToken cancellationToken = default)
    {
        if (!userInitiated)
            return NotRequested;

        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref running, 1) != 0)
            return Unavailable;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RunTimeout);
            var token = deadline.Token;
            try
            {
                // The route lookup is synchronous, including when a previous echo completed immediately.
                var reading = await Task.Run(() => MeasureCoreAsync(token), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return reading;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Unavailable;
            }
            catch (Exception ex) when (ex is PingException or SocketException or UnauthorizedAccessException
                or SecurityException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Unavailable;
            }
        }
        finally
        {
            Volatile.Write(ref running, 0);
        }
    }

    private async Task<GatewayReading> MeasureCoreAsync(CancellationToken token)
    {
        var samples = new double?[SampleCount];
        GatewayTarget? target = null;
        for (var i = 0; i < samples.Length; i++)
        {
            if (i > 0)
                await Task.Delay(SampleInterval, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            var current = probe.FindTarget(token);
            if (current is null || (target is not null && current != target))
                return Unavailable;

            target = current;
            token.ThrowIfCancellationRequested();
            var reply = await probe.PingAsync(current.Value, EchoTimeout, token).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success && reply.RoundTripTimeMs >= 0)
                samples[i] = reply.RoundTripTimeMs;
            else if (reply.Status != IPStatus.TimedOut)
                return Unavailable; // Local ICMP errors are not measured timeouts.
        }

        return Summarize(samples);
    }

    private static GatewayReading Summarize(ReadOnlySpan<double?> samples)
    {
        Span<double> successful = stackalloc double[SampleCount];
        var count = 0;
        var totalDifference = 0d;
        foreach (var sample in samples)
        {
            if (sample is not double rtt)
                continue;
            if (count > 0)
                totalDifference += Math.Abs(rtt - successful[count - 1]);
            successful[count++] = rtt;
        }

        var loss = (samples.Length - count) * 100d / samples.Length;
        if (count == 0)
            return new(GatewayMeasurementStatus.Completed, null, null, loss);

        successful[..count].Sort();
        var median = (successful[(count - 1) / 2] + successful[count / 2]) / 2;
        return new(GatewayMeasurementStatus.Completed, median, count > 1 ? totalDifference / (count - 1) : null, loss);
    }
}

internal readonly record struct GatewayTarget(uint Address, uint InterfaceIndex, ulong InterfaceLuid);
internal readonly record struct GatewayEcho(IPStatus Status, long RoundTripTimeMs = 0);

internal interface IGatewayProbe
{
    GatewayTarget? FindTarget(CancellationToken token);
    Task<GatewayEcho> PingAsync(GatewayTarget target, TimeSpan timeout, CancellationToken token);
}

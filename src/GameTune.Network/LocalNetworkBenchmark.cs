using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GameTune.Network;

/// <summary>Runs a short ICMP and TCP benchmark exclusively on 127.0.0.1.</summary>
public sealed class LocalNetworkBenchmark
{
    private const int PingSampleCount = 6;
    private const int TransferChunkBytes = 32 * 1024;
    private const int TransferChunkCount = 64;
    private const double TransferMiB = (double)(TransferChunkBytes * TransferChunkCount) / (1024 * 1024);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan TcpTimeout = TimeSpan.FromSeconds(1);

    public async Task<LocalNetworkReading> MeasureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (median, jitter, loss) = await MeasurePingAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var throughput = await MeasureTcpAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new LocalNetworkReading(median, jitter, loss, throughput);
    }

    private static async Task<(double? Median, double? Jitter, double? Loss)> MeasurePingAsync(CancellationToken ct)
    {
        var samples = new double?[PingSampleCount];
        var payload = new byte[32];
        try
        {
            using var ping = new Ping();
            for (var i = 0; i < samples.Length; i++)
            {
                if (i > 0)
                    await Task.Delay(PingInterval, ct).ConfigureAwait(false);

                var reply = await ping.SendPingAsync(IPAddress.Loopback, PingTimeout, payload,
                    options: null, cancellationToken: ct).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    samples[i] = reply.RoundtripTime;
                else if (reply.Status != IPStatus.TimedOut)
                    return default; // A local ICMP error is not a measured timeout.
            }
        }
        catch (Exception ex) when (ex is PingException or PlatformNotSupportedException)
        {
            return default;
        }

        return SummarizePing(samples);
    }

    internal static (double? Median, double? Jitter, double? Loss) SummarizePing(ReadOnlySpan<double?> samples)
    {
        if (samples.IsEmpty)
            return default;

        var successful = new double[samples.Length];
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
            return (null, null, loss);

        Array.Sort(successful, 0, count);
        var median = (successful[(count - 1) / 2] + successful[count / 2]) / 2;
        return (median, count > 1 ? totalDifference / (count - 1) : null, loss);
    }

    private static async Task<double?> MeasureTcpAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TcpTimeout);
        var token = deadline.Token;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            listener.Start(backlog: 1);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var sender = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await sender.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
            using var receiver = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            listener.Stop();

            // Do not exchange payload with a different local process that reached the listener first.
            if (!Equals(receiver.Client.RemoteEndPoint, sender.Client.LocalEndPoint))
                return null;

            var payload = new byte[TransferChunkBytes];
            var buffer = new byte[TransferChunkBytes];
            var receiveStream = receiver.GetStream();
            var sendStream = sender.GetStream();
            var start = Stopwatch.GetTimestamp();
            await Task.WhenAll(ReceivePayloadAsync(receiveStream, buffer, token),
                SendPayloadAsync(sendStream, payload, token)).ConfigureAwait(false);
            var elapsedSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            token.ThrowIfCancellationRequested();
            return elapsedSeconds > 0 ? TransferMiB / elapsedSeconds : null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static async Task SendPayloadAsync(NetworkStream stream, ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        for (var i = 0; i < TransferChunkCount; i++)
            await stream.WriteAsync(chunk, ct).ConfigureAwait(false);
    }

    private static async Task ReceivePayloadAsync(NetworkStream stream, Memory<byte> chunk, CancellationToken ct)
    {
        for (var i = 0; i < TransferChunkCount; i++)
            await stream.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
    }
}

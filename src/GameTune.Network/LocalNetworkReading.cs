namespace GameTune.Network;

/// <summary>Measurements of this machine's IPv4 loopback stack. Null means unavailable.</summary>
/// <param name="MedianLatencyMs">Median round-trip time of successful ICMP echo replies, in milliseconds.</param>
/// <param name="JitterMs">Mean absolute RTT difference between successive successful replies, in milliseconds.</param>
/// <param name="PacketLossPercent">Percentage of ICMP echo requests that timed out, from 0 to 100.</param>
/// <param name="ThroughputMiBPerSecond">TCP payload received per second over loopback, in MiB/s.</param>
public sealed record LocalNetworkReading(
    double? MedianLatencyMs,
    double? JitterMs,
    double? PacketLossPercent,
    double? ThroughputMiBPerSecond);

namespace GameTune.SystemTools;

public enum GatewayMeasurementStatus
{
    NotRequested,
    Unavailable,
    Completed
}

/// <summary>ICMP readings for the default IPv4 gateway. Null means unavailable, not zero.</summary>
/// <param name="Status">Whether an opted-in run completed, was unavailable, or was not requested.</param>
/// <param name="MedianLatencyMs">Median round-trip time of successful replies, in milliseconds.</param>
/// <param name="JitterMs">Mean absolute difference between successive successful replies, in milliseconds.</param>
/// <param name="PacketLossPercent">Percentage of attempts that timed out; does not measure internet connectivity.</param>
public sealed record GatewayReading(
    GatewayMeasurementStatus Status,
    double? MedianLatencyMs,
    double? JitterMs,
    double? PacketLossPercent);

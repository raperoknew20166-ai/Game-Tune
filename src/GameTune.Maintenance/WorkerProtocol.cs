using System.Buffers.Binary;

namespace GameTune.Maintenance;

internal static class WorkerProtocol
{
    internal const byte StartGate = 0xA7;
    internal const int ResultSize = 8;
    internal const string PipePrefix = @"\\.\pipe\GameTune.Maintenance.v1.";
    internal const string Version = "v1";
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    internal static string? Token(WindowsHealthOperation operation) => operation switch
    {
        WindowsHealthOperation.DismCheckHealth => "dism-check-health",
        WindowsHealthOperation.DismScanHealth => "dism-scan-health",
        WindowsHealthOperation.SfcVerifyOnly => "sfc-verify-only",
        _ => null,
    };

    internal static TimeSpan ResultTimeout(WindowsHealthOperation operation) =>
        operation == WindowsHealthOperation.DismCheckHealth ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(31);

    internal static WindowsHealthResult DecodeResult(ReadOnlySpan<byte> result)
    {
        if (result.Length != ResultSize)
            return new(WindowsHealthStatus.Failed);

        var status = BinaryPrimitives.ReadUInt32LittleEndian(result);
        var exitCode = BinaryPrimitives.ReadUInt32LittleEndian(result[4..]);
        return (status, exitCode) switch
        {
            (1, 0) => new(WindowsHealthStatus.Completed, 0),
            (1, _) => new(WindowsHealthStatus.NonZeroExit, exitCode),
            (2, 0) => new(WindowsHealthStatus.Unavailable),
            (3, 0) => new(WindowsHealthStatus.TimedOut),
            (4, 0) => new(WindowsHealthStatus.Failed),
            _ => new(WindowsHealthStatus.Failed),
        };
    }
}

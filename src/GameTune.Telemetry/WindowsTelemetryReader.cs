using System.Runtime.InteropServices;

namespace GameTune.Telemetry;

/// <summary>Reads local Windows telemetry without installing dependencies or changing system settings.</summary>
public sealed class WindowsTelemetryReader
{
    internal const int InsufficientBuffer = 122;
    internal const int MaxBufferBytes = 1024 * 1024;
    internal const int MaxFillAttempts = 3;

    private const uint RelationAll = 0xffff;

    internal delegate bool QueryTopology(byte[]? buffer, ref uint length, out int error);

    /// <summary>Queries active CPU topology on a worker thread on 64-bit Windows 10 or later.</summary>
    /// <remarks>Cancellation is checked around native calls; it cannot interrupt an in-progress Win32 call.</remarks>
    public Task<CpuTopologyReading> ReadCpuTopologyAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadWindowsTopology(cancellationToken), cancellationToken);

    private static CpuTopologyReading ReadWindowsTopology(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !Environment.Is64BitProcess)
            return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.UnsupportedPlatform);

        return ReadCpuTopology(QueryWindowsTopology, cancellationToken);
    }

    internal static CpuTopologyReading ReadCpuTopology(QueryTopology query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        uint length = 0;
        var success = query(null, ref length, out var error);
        cancellationToken.ThrowIfCancellationRequested();
        if (success)
            return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.InvalidData);
        if (error != InsufficientBuffer)
            return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.NativeCallFailed, error);

        for (var attempt = 0; attempt < MaxFillAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (length == 0)
                return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.InvalidData);
            if (length > MaxBufferBytes)
                return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.BufferLimitExceeded);

            var buffer = new byte[length];
            success = query(buffer, ref length, out error);
            cancellationToken.ThrowIfCancellationRequested();
            if (success)
            {
                var topology = length <= buffer.Length ? CpuTopologyParser.Parse(buffer.AsSpan(0, (int)length)) : null;
                cancellationToken.ThrowIfCancellationRequested();
                return topology is null
                    ? CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.InvalidData)
                    : CpuTopologyReading.Available(topology);
            }

            if (error != InsufficientBuffer)
                return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.NativeCallFailed, error);
            if (length <= buffer.Length)
                return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.InvalidData);
            if (length > MaxBufferBytes)
                return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.BufferLimitExceeded);
        }

        return CpuTopologyReading.Unavailable(CpuTopologyUnavailableReason.BufferSizeUnstable);
    }

    private static bool QueryWindowsTopology(byte[]? buffer, ref uint length, out int error)
    {
        var success = GetLogicalProcessorInformationEx(RelationAll, buffer, ref length);
        error = success ? 0 : Marshal.GetLastPInvokeError();
        return success;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(uint relationship, [Out] byte[]? buffer, ref uint returnedLength);
}

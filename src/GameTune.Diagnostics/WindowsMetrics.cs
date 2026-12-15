using System.Runtime.InteropServices;

namespace GameTune.Diagnostics;

internal static class WindowsMetrics
{
    internal static uint LogicalProcessorCount() => GetActiveProcessorCount(ushort.MaxValue);

    internal static MemoryReading? ReadMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) && status.TotalPhysical > 0 &&
            status.AvailablePhysical <= status.TotalPhysical
            ? new MemoryReading(status.TotalPhysical, status.AvailablePhysical)
            : null;
    }

    internal static async Task<double?> SampleCpuAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // GetSystemTimes is scoped to one processor group. Don't present that as system-wide.
        if (GetActiveProcessorGroupCount() != 1 ||
            !GetSystemTimes(out var idleStart, out var kernelStart, out var userStart))
        {
            return null;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
        if (!GetSystemTimes(out var idleEnd, out var kernelEnd, out var userEnd) ||
            idleEnd.Ticks < idleStart.Ticks || kernelEnd.Ticks < kernelStart.Ticks || userEnd.Ticks < userStart.Ticks)
        {
            return null;
        }

        var idle = idleEnd.Ticks - idleStart.Ticks;
        var kernel = kernelEnd.Ticks - kernelStart.Ticks;
        var total = kernel + (double)(userEnd.Ticks - userStart.Ticks);
        return total > 0 && idle <= kernel ? 100 * (1 - idle / total) : null;
    }

    internal readonly record struct MemoryReading(ulong Total, ulong Available)
    {
        internal double UsedPercent => 100 * ((Total - Available) / (double)Total);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length;
        internal uint MemoryLoad;
        internal ulong TotalPhysical;
        internal ulong AvailablePhysical;
        internal ulong TotalPageFile;
        internal ulong AvailablePageFile;
        internal ulong TotalVirtual;
        internal ulong AvailableVirtual;
        internal ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        internal uint Low;
        internal uint High;
        internal readonly ulong Ticks => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort GetActiveProcessorGroupCount();
}

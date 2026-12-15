using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Diagnostics;

internal sealed class ProbeJob : SafeHandleZeroOrMinusOneIsInvalid
{
    private const int BasicAccountingInformation = 1;
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    private ProbeJob() : base(ownsHandle: true) { }

    internal static ProbeJob Create()
    {
        var job = CreateJobObjectW(0, null);
        if (!job.IsInvalid)
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnJobClose } };
            if (SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
                return job;
        }

        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }

    internal void Attach(SafeProcessHandle process)
    {
        if (!AssignProcessToJobObject(this, process))
            throw new Win32Exception();
    }

    internal async Task StopAsync(CancellationToken ct)
    {
        if (!HasActiveProcesses())
            return;
        if (!TerminateJobObject(this, 1))
            throw new Win32Exception();

        // The root can exit before its descendants; wait for the entire job to drain.
        while (HasActiveProcesses())
            await Task.Delay(15, ct).ConfigureAwait(false);
    }

    private bool HasActiveProcesses()
    {
        if (!QueryInformationJobObject(this, BasicAccountingInformation, out var counts, Marshal.SizeOf<Accounting>(), 0))
            throw new Win32Exception();
        return counts.ActiveProcesses != 0;
    }

    protected override bool ReleaseHandle() => CloseHandle(handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        private long perProcessTime, perJobTime;
        internal uint Flags;
        private nuint minimumWorkingSet, maximumWorkingSet;
        private uint activeProcessLimit;
        private nuint affinity;
        private uint priorityClass, schedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        private ulong readOperations, writeOperations, otherOperations, readBytes, writeBytes, otherBytes;
        private nuint processMemory, jobMemory, peakProcessMemory, peakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        private long userTime, kernelTime, periodUserTime, periodKernelTime;
        private uint pageFaults, totalProcesses;
        internal uint ActiveProcesses;
        private uint terminatedProcesses;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ProbeJob CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(ProbeJob job, int kind, ref ExtendedLimits limits, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(ProbeJob job, SafeProcessHandle process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(ProbeJob job, uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(ProbeJob job, int kind, out Accounting counts, int size, nint returnedSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

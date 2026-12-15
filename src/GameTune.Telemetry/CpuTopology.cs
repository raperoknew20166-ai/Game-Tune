using System.Numerics;

namespace GameTune.Telemetry;

public enum CpuTopologyStatus { Available, Unavailable }

public enum CpuTopologyUnavailableReason
{
    UnsupportedPlatform,
    NativeCallFailed,
    InvalidData,
    BufferLimitExceeded,
    BufferSizeUnstable
}

public sealed class CpuTopologyReading
{
    private CpuTopologyReading(CpuTopology? topology, CpuTopologyUnavailableReason? reason, int? win32ErrorCode)
    {
        Topology = topology;
        UnavailableReason = reason;
        Win32ErrorCode = win32ErrorCode;
    }

    public CpuTopologyStatus Status => Topology is null ? CpuTopologyStatus.Unavailable : CpuTopologyStatus.Available;
    public CpuTopology? Topology { get; }
    public CpuTopologyUnavailableReason? UnavailableReason { get; }
    public int? Win32ErrorCode { get; }

    internal static CpuTopologyReading Available(CpuTopology topology) => new(topology, null, null);
    internal static CpuTopologyReading Unavailable(CpuTopologyUnavailableReason reason, int? win32ErrorCode = null) =>
        new(null, reason, win32ErrorCode);
}

/// <summary>Active CPU topology as reported by Windows, not process affinity or vendor core types.</summary>
public sealed class CpuTopology
{
    internal CpuTopology(int packageCount, int processorGroupCount, List<CpuCoreTopology> cores)
    {
        PackageCount = packageCount;
        ProcessorGroupCount = processorGroupCount;
        Cores = Array.AsReadOnly(cores.ToArray());
        LogicalProcessorCount = Cores.Sum(core => core.LogicalProcessorCount);
    }

    public int PackageCount { get; }
    public int ProcessorGroupCount { get; }
    public int PhysicalCoreCount => Cores.Count;
    public int LogicalProcessorCount { get; }
    public IReadOnlyList<CpuCoreTopology> Cores { get; }
}

/// <summary>One active physical core and its logical processors within a single Windows processor group.</summary>
/// <param name="ProcessorGroup">Windows processor group number.</param>
/// <param name="LogicalProcessorMask">Bit N represents logical processor N within this group.</param>
/// <param name="EfficiencyClass">Raw Windows class; higher values indicate greater performance and lower efficiency. Not a vendor label.</param>
public readonly record struct CpuCoreTopology(ushort ProcessorGroup, ulong LogicalProcessorMask, byte EfficiencyClass)
{
    public int LogicalProcessorCount => BitOperations.PopCount(LogicalProcessorMask);
    public bool HasSimultaneousMultithreading => LogicalProcessorCount > 1;
}

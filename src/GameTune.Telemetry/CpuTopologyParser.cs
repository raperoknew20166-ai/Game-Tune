using System.Buffers.Binary;
using System.Numerics;

namespace GameTune.Telemetry;

internal static class CpuTopologyParser
{
    private const uint RelationProcessorCore = 0;
    private const uint RelationProcessorPackage = 3;
    private const int HeaderSize = 8;
    // PROCESSOR_RELATIONSHIP starts after the 8-byte header, followed by 64-bit GROUP_AFFINITY entries.
    private const int EfficiencyClassOffset = HeaderSize + 1;
    private const int GroupCountOffset = HeaderSize + 22;
    private const int GroupMaskOffset = HeaderSize + 24;
    private const int GroupAffinitySize = 16;

    internal static CpuTopology? Parse(ReadOnlySpan<byte> records)
    {
        var cores = new List<CpuCoreTopology>();
        var coreMasks = new Dictionary<ushort, ulong>();
        var packageMasks = new Dictionary<ushort, List<ulong>>();
        var packageCount = 0;
        var packageLogicalCount = 0;

        while (!records.IsEmpty)
        {
            if (records.Length < HeaderSize)
                return null;

            var relationship = BinaryPrimitives.ReadUInt32LittleEndian(records);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(records[sizeof(uint)..]);
            if (size < HeaderSize || size > records.Length)
                return null;

            var record = records[..(int)size];
            records = records[(int)size..];
            if (relationship is not (RelationProcessorCore or RelationProcessorPackage))
                continue;

            if (record.Length < GroupMaskOffset)
                return null;

            var groupCount = BinaryPrimitives.ReadUInt16LittleEndian(record[GroupCountOffset..]);
            if (groupCount == 0 || GroupMaskOffset + groupCount * GroupAffinitySize > record.Length ||
                (relationship == RelationProcessorCore && groupCount != 1))
                return null;

            if (relationship == RelationProcessorPackage)
                packageCount++;

            for (var i = 0; i < groupCount; i++)
            {
                var affinity = record[(GroupMaskOffset + i * GroupAffinitySize)..];
                var mask = BinaryPrimitives.ReadUInt64LittleEndian(affinity);
                var group = BinaryPrimitives.ReadUInt16LittleEndian(affinity[sizeof(ulong)..]);
                if (mask == 0)
                    return null;

                if (relationship == RelationProcessorCore)
                {
                    var seen = coreMasks.GetValueOrDefault(group);
                    if ((seen & mask) != 0)
                        return null;

                    coreMasks[group] = seen | mask;
                    cores.Add(new CpuCoreTopology(group, mask, record[EfficiencyClassOffset]));
                }
                else
                {
                    if (!packageMasks.TryGetValue(group, out var masks))
                        packageMasks.Add(group, masks = []);
                    if (masks.Any(existing => (existing & mask) != 0))
                        return null;

                    masks.Add(mask);
                    packageLogicalCount += BitOperations.PopCount(mask);
                }
            }
        }

        // Disjoint package masks must cover every core whole and contain no extra logical processors.
        if (cores.Count == 0 || packageLogicalCount != cores.Sum(core => core.LogicalProcessorCount) ||
            cores.Any(core => !packageMasks.TryGetValue(core.ProcessorGroup, out var masks) ||
                !masks.Any(mask => (mask & core.LogicalProcessorMask) == core.LogicalProcessorMask)))
            return null;

        return new CpuTopology(packageCount, coreMasks.Count, cores);
    }
}

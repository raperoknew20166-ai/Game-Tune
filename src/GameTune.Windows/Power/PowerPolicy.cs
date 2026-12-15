using System.Runtime.InteropServices;

namespace GameTune.Windows.Power;

public enum PowerSetting { CpuMinimum, CpuMaximum, CpuEnergyPreference, CpuBoost, PcieLinkState, UsbSelectiveSuspend }
public sealed record SettingIndex(PowerSetting Setting, uint? Ac, uint? Dc);
public sealed record PowerPolicyReading(Guid ActiveScheme, string? ActiveName, int? SchemeCount, IReadOnlyList<SettingIndex> Settings);

public sealed partial class WindowsPowerProfile
{
    private static readonly Guid ProcessorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly (PowerSetting Setting, Guid Group, Guid Id, uint Maximum)[] PolicySettings =
    [
        (PowerSetting.CpuMinimum, ProcessorSubgroup, new("893dee8e-2bef-41e0-89c6-b55d0929964c"), 100),
        (PowerSetting.CpuMaximum, ProcessorSubgroup, new("bc5038f7-23e0-4960-96da-33abaf5935ec"), 100),
        (PowerSetting.CpuEnergyPreference, ProcessorSubgroup, new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), 100),
        (PowerSetting.CpuBoost, ProcessorSubgroup, new("be337238-0d82-4146-a960-4f3749d470c7"), 6),
        (PowerSetting.PcieLinkState, new("501a4d13-42af-4429-9fd1-a8218c268e20"), new("ee12f906-d277-404b-b6da-e5fa1a576df5"), 2),
        (PowerSetting.UsbSelectiveSuspend, new("2a737441-1930-4402-8d77-b2bebba308a3"), new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226"), 1),
    ];

    // These are saved policy indices; they are not proof that the hardware uses the requested policy.
    public PowerPolicyReading? ReadPolicy(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadActiveScheme() is not Guid scheme)
            return null;
        var name = ReadSchemeName(scheme);
        var count = CountSchemes(cancellationToken);
        var settings = new List<SettingIndex>(PolicySettings.Length);
        foreach (var (setting, group, id, maximum) in PolicySettings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint? ac = PowerReadACValueIndex(0, in scheme, in group, in id, out uint acIndex) == 0 && acIndex <= maximum ? acIndex : null;
            uint? dc = PowerReadDCValueIndex(0, in scheme, in group, in id, out uint dcIndex) == 0 && dcIndex <= maximum ? dcIndex : null;
            settings.Add(new(setting, ac, dc));
        }
        return ReadActiveScheme() == scheme ? new(scheme, name, count, settings.AsReadOnly()) : null;
    }

    private static int? CountSchemes(CancellationToken cancellationToken)
    {
        const uint noMoreItems = 259;
        for (uint index = 0; index < 512; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint size = 16;
            var result = PowerEnumerate(0, 0, 0, AccessScheme, index, out _, ref size);
            if (result == noMoreItems)
                return (int)index;
            if (result != ErrorSuccess || size != 16)
                return null;
        }
        return null;
    }

    private static unsafe string? ReadSchemeName(Guid scheme)
    {
        const uint capacity = 1024;
        var size = capacity;
        var buffer = stackalloc char[(int)(capacity / sizeof(char))];
        if (PowerReadFriendlyName(0, in scheme, 0, 0, buffer, ref size) != ErrorSuccess ||
            size < sizeof(char) || size > capacity || size % sizeof(char) != 0)
            return null;
        var value = new ReadOnlySpan<char>(buffer, (int)size / sizeof(char));
        var end = value.IndexOf('\0');
        return end > 0 ? new string(value[..end]) : null;
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadACValueIndex(nint root, in Guid scheme, in Guid group, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadDCValueIndex(nint root, in Guid scheme, in Guid group, in Guid setting, out uint value);

    [LibraryImport("powrprof.dll")]
    private static unsafe partial uint PowerReadFriendlyName(nint root, in Guid scheme, nint group, nint setting, char* buffer, ref uint size);
}

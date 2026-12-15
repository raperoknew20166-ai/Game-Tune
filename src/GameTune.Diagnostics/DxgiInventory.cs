using System.Runtime.InteropServices;

namespace GameTune.Diagnostics;

internal static class DxgiInventory
{
    private static readonly Guid Factory1Id = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint SoftwareAdapter = 2;
    private const uint MaxAdapters = 64;
    private const uint MiB = 1U << 20;
    private const uint GiB = 1U << 30;

    // Zero-based slots in the SDK's dxgi.h C vtables, including inherited methods.
    private const int EnumAdapters1Slot = 12;
    private const int GetDesc1Slot = 10;

    internal static HardwareRow[] Read(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return [];

        var capacities = new List<string>();
        if (CreateDXGIFactory1(in Factory1Id, out var factory) < 0 || factory == 0)
        {
            ct.ThrowIfCancellationRequested();
            return [];
        }

        try
        {
            var enumerate = GetMethod<EnumAdapters1>(factory, EnumAdapters1Slot);
            for (uint index = 0; index < MaxAdapters; index++)
            {
                ct.ThrowIfCancellationRequested();
                // DXGI_ERROR_NOT_FOUND marks the end. Any other failure stops enumeration too.
                if (enumerate(factory, index, out var adapter) < 0 || adapter == 0)
                    break;

                try
                {
                    ct.ThrowIfCancellationRequested();
                    var describe = GetMethod<GetDesc1>(adapter, GetDesc1Slot);
                    if (describe(adapter, out var description) >= 0 &&
                        (description.Flags & SoftwareAdapter) == 0 &&
                        description.DedicatedVideoMemory != 0 && description.DedicatedVideoMemory != nuint.MaxValue)
                    {
                        capacities.Add(FormatCapacity(description.DedicatedVideoMemory));
                    }
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }

        ct.ThrowIfCancellationRequested();
        return capacities.Count > 0 ? [new HardwareRow("vram", string.Join("; ", capacities))] : [];
    }

    private static string FormatCapacity(nuint bytes) => bytes switch
    {
        >= GiB => $"{bytes / (double)GiB:0.##} GiB",
        >= MiB => $"{bytes / (double)MiB:0.##} MiB",
        _ => $"{bytes} B"
    };

    private static T GetMethod<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    // x64 DXGI_ADAPTER_DESC1, including native padding. Adapter IDs, LUID and other fields are not read.
    [StructLayout(LayoutKind.Explicit, Size = 312)]
    private struct AdapterDesc1
    {
        [FieldOffset(272)] internal nuint DedicatedVideoMemory;
        [FieldOffset(304)] internal uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(nint factory, uint index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1(nint adapter, out AdapterDesc1 description);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);
}

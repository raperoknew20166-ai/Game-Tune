using System.Runtime.InteropServices;
using System.Text;

namespace GameTune.Monitor;

/// <summary>
/// Датчики видеокарты NVIDIA через NVML — официальную библиотеку NVIDIA (nvml.dll ставится вместе с драйвером).
/// Только чтение, без драйверов ядра от GameTune.
/// </summary>
public sealed class NvmlSensors : IDisposable
{
    private readonly IntPtr _device;
    private bool _disposed;

    private NvmlSensors(IntPtr device, string name)
    {
        _device = device;
        Name = name;
    }

    public string Name { get; }

    public static NvmlSensors? TryOpen()
    {
        try
        {
            if (nvmlInit_v2() != 0)
                return null;
            if (nvmlDeviceGetCount_v2(out var count) != 0 || count == 0 || nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0)
            {
                nvmlShutdown();
                return null;
            }
            var buffer = new byte[96];
            var name = nvmlDeviceGetName(device, buffer, (uint)buffer.Length) == 0
                ? Encoding.ASCII.GetString(buffer).TrimEnd('\0')
                : "NVIDIA GPU";
            return new NvmlSensors(device, name);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public void Read(IDictionary<MetricId, double?> values)
    {
        if (_disposed)
            return;
        values[MetricId.GpuTemp] = nvmlDeviceGetTemperature(_device, 0, out var temp) == 0 ? temp : null;
        values[MetricId.GpuClock] = nvmlDeviceGetClockInfo(_device, 0, out var core) == 0 ? core : null;
        values[MetricId.GpuMemClock] = nvmlDeviceGetClockInfo(_device, 2, out var memory) == 0 ? memory : null;
        values[MetricId.GpuLoad] = nvmlDeviceGetUtilizationRates(_device, out var load) == 0 ? load.Gpu : null;
        values[MetricId.GpuPower] = nvmlDeviceGetPowerUsage(_device, out var milliwatts) == 0 ? milliwatts / 1000.0 : null;
        // У видеокарт с пассивным режимом вентиляторы стоят на 0 % — это настоящее значение, а не ошибка.
        values[MetricId.GpuFan] = nvmlDeviceGetFanSpeed(_device, out var fan) == 0 ? fan : null;
        values[MetricId.VramUsed] = nvmlDeviceGetMemoryInfo(_device, out var vram) == 0 ? vram.Used / 1048576.0 : null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { nvmlShutdown(); } catch (DllNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public ulong Total; public ulong Free; public ulong Used; }

    private const string Library = "nvml.dll";
    [DllImport(Library)] private static extern int nvmlInit_v2();
    [DllImport(Library)] private static extern int nvmlShutdown();
    [DllImport(Library)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Library)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Library)] private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport(Library)] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport(Library)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint megahertz);
    [DllImport(Library)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
    [DllImport(Library)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Library)] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);
    [DllImport(Library)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo memory);
}

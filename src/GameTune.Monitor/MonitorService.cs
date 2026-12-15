using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GameTune.Monitor;

/// <summary>Опрос всех датчиков. Вызывать раз в секунду с одного потока.</summary>
public sealed class MonitorService : IDisposable
{
    private const string CpuTotal = @"\Processor Information(_Total)\% Processor Utility";
    private const string CpuCores = @"\Processor Information(*)\% Processor Utility";
    private const string CpuPerformance = @"\Processor Information(_Total)\% Processor Performance";
    private const string GpuEngines = @"\GPU Engine(*)\Utilization Percentage";
    private const string GpuMemory = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private const string DiskRead = @"\PhysicalDisk(_Total)\Disk Read Bytes/sec";
    private const string DiskWrite = @"\PhysicalDisk(_Total)\Disk Write Bytes/sec";
    private const string DiskIdle = @"\PhysicalDisk(_Total)\% Idle Time";
    private const string NetIn = @"\Network Interface(*)\Bytes Received/sec";
    private const string NetOut = @"\Network Interface(*)\Bytes Sent/sec";
    private const string Thermal = @"\Thermal Zone Information(*)\High Precision Temperature";

    private readonly PdhQuery? _pdh;
    private readonly NvmlSensors? _nvml;
    private readonly double? _baseMhz;
    private LiveFrameMonitor? _frames;
    private bool _disposed;

    public MonitorService()
    {
        try
        {
            _pdh = new PdhQuery();
            foreach (var path in new[] { CpuTotal, CpuCores, CpuPerformance, GpuEngines, GpuMemory, DiskRead, DiskWrite, DiskIdle, NetIn, NetOut, Thermal })
                _pdh.Add(path);
            _pdh.Collect(); // счётчикам скоростей нужен первый замер для сравнения
        }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException) { _pdh = null; }
        _nvml = NvmlSensors.TryOpen();
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        _baseMhz = cpu?.GetValue("~MHz") is int mhz && mhz > 0 ? mhz : null;
        CpuName = (cpu?.GetValue("ProcessorNameString") as string)?.Trim();
        GpuName = _nvml?.Name;
    }

    public string? CpuName { get; }
    public string? GpuName { get; }
    public bool HasNvidiaSensors => _nvml is not null;
    public bool FramesRunning => _frames?.Running == true;
    public string? FramesError => _frames?.Error;

    /// <summary>Включает или выключает PresentMon. Он работает, только пока нужны FPS-метрики.</summary>
    public bool SetFrameCapture(bool enabled)
    {
        if (!enabled)
        {
            _frames?.Stop();
            return false;
        }
        _frames ??= new LiveFrameMonitor();
        return _frames.Start();
    }

    public MonitorSnapshot Sample()
    {
        var values = new Dictionary<MetricId, double?>();
        foreach (var metric in MetricCatalog.All)
            values[metric.Id] = null;

        if (_pdh is { } pdh)
        {
            pdh.Collect();
            values[MetricId.CpuLoad] = Cap(pdh.Value(CpuTotal));
            var cores = pdh.Values(CpuCores).Where(c => !c.Instance.EndsWith("_Total", StringComparison.OrdinalIgnoreCase)).ToArray();
            values[MetricId.CpuMaxCore] = cores.Length > 0 ? Cap(cores.Max(c => c.Value)) : null;
            // Реальная частота, как в Диспетчере задач: базовая частота × «% производительности процессора».
            values[MetricId.CpuClock] = pdh.Value(CpuPerformance) is { } performance && _baseMhz is { } mhz ? mhz * performance / 100 / 1000 : null;
            // ACPI-зона материнской платы. Точная температура ядер Ryzen/Intel без драйвера ядра недоступна.
            var zones = pdh.Values(Thermal).Select(z => z.Value / 10 - 273.15).Where(t => t is > 5 and < 125).ToArray();
            values[MetricId.CpuTemp] = zones.Length > 0 ? zones.Max() : null;

            if (_nvml is null)
            {
                // Не NVIDIA: загрузка 3D-движков и видеопамять из счётчиков Windows (как в Диспетчере задач).
                var engines = pdh.Values(GpuEngines).Where(e => e.Instance.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)).ToArray();
                values[MetricId.GpuLoad] = engines.Length > 0 ? Cap(engines.Sum(e => e.Value)) : null;
                var memory = pdh.Values(GpuMemory).ToArray();
                values[MetricId.VramUsed] = memory.Length > 0 ? memory.Max(m => m.Value) / 1048576 : null;
            }

            values[MetricId.DiskRead] = pdh.Value(DiskRead) / 1048576;
            values[MetricId.DiskWrite] = pdh.Value(DiskWrite) / 1048576;
            values[MetricId.DiskActive] = pdh.Value(DiskIdle) is { } idle ? Cap(100 - idle) : null;
            var down = pdh.Values(NetIn);
            var up = pdh.Values(NetOut);
            values[MetricId.NetDown] = down.Count > 0 ? down.Sum(n => n.Value) * 8 / 1_000_000 : null;
            values[MetricId.NetUp] = up.Count > 0 ? up.Sum(n => n.Value) * 8 / 1_000_000 : null;
        }

        _nvml?.Read(values);

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            values[MetricId.RamUsed] = (status.TotalPhys - status.AvailPhys) / 1073741824.0;
            values[MetricId.RamLoad] = status.MemoryLoad;
        }

        values[MetricId.Clock] = DateTime.Now.TimeOfDay.TotalMinutes;

        string? target = null;
        if (_frames is { Running: true } frames)
        {
            var (stats, name) = frames.ForegroundStats();
            target = name;
            if (stats is not null)
            {
                values[MetricId.Fps] = stats.Fps;
                values[MetricId.FrameTime] = stats.FrameTimeMs;
                values[MetricId.Low1] = stats.Low1Fps;
            }
        }
        return new MonitorSnapshot(DateTime.Now, values, target);
    }

    private static double? Cap(double? value) => value is { } v ? Math.Clamp(v, 0, 100) : null;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _frames?.Dispose();
        _nvml?.Dispose();
        _pdh?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}

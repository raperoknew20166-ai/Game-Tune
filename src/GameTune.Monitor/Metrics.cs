using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTune.Monitor;

public enum DeviceGroup { Frames, Gpu, Cpu, Memory, Disk, Network, System }

public enum MetricId
{
    Fps, FrameTime, Low1,
    GpuLoad, GpuTemp, GpuClock, GpuMemClock, GpuPower, GpuFan, VramUsed,
    CpuLoad, CpuMaxCore, CpuClock, CpuTemp,
    RamUsed, RamLoad,
    DiskRead, DiskWrite, DiskActive,
    NetDown, NetUp,
    Clock,
}

public enum MetricUnit { Fps, Milliseconds, Percent, Celsius, Megahertz, Gigahertz, Watts, Megabytes, Gigabytes, MegabytesPerSecond, MegabitsPerSecond, Time }

/// <summary>Описание метрики. Порог (Warn/Danger) — для подсветки значения жёлтым/красным.</summary>
public sealed record MetricInfo(MetricId Id, DeviceGroup Group, MetricUnit Unit, bool OverlayByDefault, double? Warn = null, double? Danger = null);

public static class MetricCatalog
{
    public static readonly IReadOnlyList<MetricInfo> All =
    [
        new(MetricId.Fps, DeviceGroup.Frames, MetricUnit.Fps, true),
        new(MetricId.FrameTime, DeviceGroup.Frames, MetricUnit.Milliseconds, true),
        new(MetricId.Low1, DeviceGroup.Frames, MetricUnit.Fps, true),
        new(MetricId.GpuLoad, DeviceGroup.Gpu, MetricUnit.Percent, true),
        new(MetricId.GpuTemp, DeviceGroup.Gpu, MetricUnit.Celsius, true, 75, 85),
        new(MetricId.GpuClock, DeviceGroup.Gpu, MetricUnit.Megahertz, true),
        new(MetricId.GpuMemClock, DeviceGroup.Gpu, MetricUnit.Megahertz, false),
        new(MetricId.GpuPower, DeviceGroup.Gpu, MetricUnit.Watts, true),
        new(MetricId.GpuFan, DeviceGroup.Gpu, MetricUnit.Percent, false),
        new(MetricId.VramUsed, DeviceGroup.Gpu, MetricUnit.Megabytes, true),
        new(MetricId.CpuLoad, DeviceGroup.Cpu, MetricUnit.Percent, true),
        new(MetricId.CpuMaxCore, DeviceGroup.Cpu, MetricUnit.Percent, false, 90, 98),
        new(MetricId.CpuClock, DeviceGroup.Cpu, MetricUnit.Gigahertz, true),
        new(MetricId.CpuTemp, DeviceGroup.Cpu, MetricUnit.Celsius, false, 80, 90),
        new(MetricId.RamUsed, DeviceGroup.Memory, MetricUnit.Gigabytes, true),
        new(MetricId.RamLoad, DeviceGroup.Memory, MetricUnit.Percent, false, 85, 95),
        new(MetricId.DiskRead, DeviceGroup.Disk, MetricUnit.MegabytesPerSecond, false),
        new(MetricId.DiskWrite, DeviceGroup.Disk, MetricUnit.MegabytesPerSecond, false),
        new(MetricId.DiskActive, DeviceGroup.Disk, MetricUnit.Percent, false),
        new(MetricId.NetDown, DeviceGroup.Network, MetricUnit.MegabitsPerSecond, false),
        new(MetricId.NetUp, DeviceGroup.Network, MetricUnit.MegabitsPerSecond, false),
        new(MetricId.Clock, DeviceGroup.System, MetricUnit.Time, false),
    ];

    public static MetricInfo Info(MetricId id) => All.First(m => m.Id == id);

    public static bool NeedsFrames(IEnumerable<MetricId> ids) => ids.Any(id => Info(id).Group == DeviceGroup.Frames);
}

/// <summary>Снимок всех датчиков. null — значение недоступно на этом ПК (не 0).</summary>
public sealed record MonitorSnapshot(DateTime Time, IReadOnlyDictionary<MetricId, double?> Values, string? FrameTarget)
{
    public double? this[MetricId id] => Values.TryGetValue(id, out var value) ? value : null;
}

public enum OverlayCorner { TopLeft, TopRight, BottomLeft, BottomRight }

public sealed record MonitorSettings
{
    public bool OverlayEnabled { get; init; }
    public List<MetricId> OverlayMetrics { get; init; } = MetricCatalog.All.Where(m => m.OverlayByDefault).Select(m => m.Id).ToList();
    public OverlayCorner Corner { get; init; } = OverlayCorner.TopLeft;
    /// <summary>Размер шрифта оверлея в пунктах.</summary>
    public double FontSize { get; init; } = 14;
    public double Opacity { get; init; } = 0.9;
    public bool Background { get; init; } = true;
    /// <summary>true — каждое устройство в своей строке, false — всё в одну строку.</summary>
    public bool Vertical { get; init; } = true;
    public bool ShowDeviceNames { get; init; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static MonitorSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return Sanitize(JsonSerializer.Deserialize<MonitorSettings>(File.ReadAllText(path), Options) ?? new());
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return new MonitorSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
        File.Move(temp, path, overwrite: true);
    }

    public static MonitorSettings Sanitize(MonitorSettings settings) => settings with
    {
        OverlayMetrics = settings.OverlayMetrics.Where(Enum.IsDefined).Distinct().ToList(),
        FontSize = Math.Clamp(settings.FontSize, 9, 32),
        Opacity = Math.Clamp(settings.Opacity, 0.3, 1),
    };
}

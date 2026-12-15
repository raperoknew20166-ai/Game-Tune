using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using GameTune.Monitor;

namespace GameTune.App;

/// <summary>
/// Оверлей поверх игр: прозрачное окно «поверх всех», сквозь которое проходят клики. В игру ничего не внедряется,
/// поэтому античиты его не трогают. Видно в оконном и «полноэкранном без рамки» режимах; в эксклюзивном
/// полноэкранном режиме Windows не показывает чужие окна поверх игры.
/// </summary>
public sealed class OverlayWindow : Window
{
    private static readonly Brush Accent = Frozen("#FF663F");
    private static readonly Brush Unit = Frozen("#ACA9AE");
    private readonly Border _frame;
    private readonly StackPanel _rows;
    private MonitorSettings _settings = new();
    private IntPtr _handle;

    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "GameTune overlay";
        _rows = new StackPanel();
        _frame = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 6, 9, 6), Child = _rows };
        Content = _frame;
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(_handle, ExStyle).ToInt64();
            SetWindowLongPtr(_handle, ExStyle, new IntPtr(style | Transparent | ToolWindow | NoActivate | Layered));
        };
        SizeChanged += (_, _) => Place();
    }

    public void Configure(MonitorSettings settings)
    {
        _settings = settings;
        Opacity = settings.Opacity;
        _frame.Background = settings.Background ? Frozen("#C0101113") : Brushes.Transparent;
        Place();
    }

    public void Render(MonitorSnapshot snapshot, MonitorSettings settings, string? gpuName, string? cpuName, CultureInfo culture)
    {
        _settings = settings;
        _rows.Children.Clear();
        var size = settings.FontSize;
        var groups = settings.OverlayMetrics.Select(MetricCatalog.Info).GroupBy(m => m.Group).ToArray();
        TextBlock? line = null;
        foreach (var group in groups)
        {
            var available = group.Where(m => snapshot[m.Id] is not null).ToArray();
            if (available.Length == 0)
                continue;
            if (settings.Vertical || line is null)
            {
                line = NewLine(size);
                _rows.Children.Add(line);
            }
            else
            {
                line.Inlines.Add(new Run("   "));
            }
            var label = GroupLabel(group.Key, settings.ShowDeviceNames, gpuName, cpuName);
            if (label.Length > 0)
                line.Inlines.Add(new Run(label + "  ") { Foreground = Accent, FontWeight = FontWeights.Bold });
            var first = true;
            foreach (var metric in available)
            {
                if (!first)
                    line.Inlines.Add(new Run("  "));
                first = false;
                if (ShortLabel(metric.Id) is { } prefix)
                    line.Inlines.Add(new Run(prefix + " ") { Foreground = Unit, FontSize = size * 0.8 });
                var value = snapshot[metric.Id]!.Value;
                line.Inlines.Add(new Run(MonitorFormat.Value(metric, value, culture)) { Foreground = Frozen(MonitorFormat.Color(metric, value)), FontWeight = FontWeights.SemiBold });
                if (UnitText(metric.Unit) is { Length: > 0 } unit)
                    line.Inlines.Add(new Run(" " + unit) { Foreground = Unit, FontSize = size * 0.75 });
            }
        }
        Visibility = _rows.Children.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        Place();
    }

    private static TextBlock NewLine(double size) => new()
    {
        FontFamily = new FontFamily("Segoe UI"),
        FontSize = size,
        Foreground = Brushes.White,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.9, Color = Colors.Black },
    };

    private static string GroupLabel(DeviceGroup group, bool names, string? gpu, string? cpu) => group switch
    {
        DeviceGroup.Frames => "FPS",
        DeviceGroup.Gpu => names && gpu is not null ? gpu : "GPU",
        DeviceGroup.Cpu => names && cpu is not null ? cpu : "CPU",
        DeviceGroup.Memory => "RAM",
        DeviceGroup.Disk => "DISK",
        DeviceGroup.Network => "NET",
        _ => "",
    };

    private static string? ShortLabel(MetricId id) => id switch
    {
        MetricId.Low1 => "1%",
        MetricId.GpuMemClock => "MEM",
        MetricId.GpuFan => "FAN",
        MetricId.VramUsed => "VRAM",
        MetricId.CpuMaxCore => "MAX",
        MetricId.CpuTemp => "ACPI",
        MetricId.DiskRead => "R",
        MetricId.DiskWrite => "W",
        MetricId.NetDown => "↓",
        MetricId.NetUp => "↑",
        _ => null,
    };

    private static string UnitText(MetricUnit unit) => unit switch
    {
        MetricUnit.Milliseconds => "ms",
        MetricUnit.Percent => "%",
        MetricUnit.Celsius => "°C",
        MetricUnit.Megahertz => "MHz",
        MetricUnit.Gigahertz => "GHz",
        MetricUnit.Watts => "W",
        MetricUnit.Megabytes => "MB",
        MetricUnit.Gigabytes => "GB",
        MetricUnit.MegabytesPerSecond => "MB/s",
        MetricUnit.MegabitsPerSecond => "Mbit/s",
        _ => "",
    };

    /// <summary>Ставит окно в выбранный угол монитора, на котором сейчас активное окно (игра).</summary>
    private void Place()
    {
        if (_handle == IntPtr.Zero)
            return;
        var monitor = MonitorFromWindow(GetForegroundWindow(), 2 /* ближайший */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        var margin = (int)(12 * dpi.DpiScaleX);
        var r = info.Monitor;
        var x = _settings.Corner is OverlayCorner.TopLeft or OverlayCorner.BottomLeft ? r.Left + margin : r.Right - width - margin;
        var y = _settings.Corner is OverlayCorner.TopLeft or OverlayCorner.TopRight ? r.Top + margin : r.Bottom - height - margin;
        // Повторно поднимаем наверх: некоторые игры сами становятся «поверх всех».
        SetWindowPos(_handle, new IntPtr(-1), x, y, 0, 0, NoSize | NoActivateFlag | ShowWindowFlag);
    }

    private static SolidColorBrush Frozen(string color)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    private const int ExStyle = -20;
    private const long Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000, Layered = 0x80000;
    private const uint NoSize = 0x1, NoActivateFlag = 0x10, ShowWindowFlag = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
}

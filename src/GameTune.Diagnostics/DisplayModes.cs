using System.Runtime.InteropServices;

namespace GameTune.Diagnostics;

internal static class DisplayModes
{
    private const int CurrentSettings = -1;

    internal static HardwareRow[] Read(CancellationToken ct)
    {
        var modes = new List<string>();
        var completed = EnumDisplayMonitors(0, 0, ReadMonitor, 0);
        ct.ThrowIfCancellationRequested();
        return completed && modes.Count > 0 ? [new HardwareRow("display_modes", string.Join("; ", modes))] : [];

        int ReadMonitor(nint monitor, nint dc, nint bounds, nint data)
        {
            if (ct.IsCancellationRequested)
                return 0;

            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>() };
            if (GetMonitorInfoW(monitor, ref info) && !string.IsNullOrWhiteSpace(info.DeviceName) &&
                EnumDisplaySettingsW(info.DeviceName, CurrentSettings, ref mode) && mode.Width > 0 && mode.Height > 0)
            {
                // DEVMODE uses both 0 and 1 for the default refresh rate, not a measurement.
                var rate = mode.Frequency > 1 ? $" @ {mode.Frequency} Hz" : "";
                modes.Add($"{mode.Width} x {mode.Height}{rate}");
            }

            return 1;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        internal int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal Rect Monitor, Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string? DeviceName;
    }

    // DEVMODEW has a 220-byte layout; only the size and current display fields are used.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevMode
    {
        [FieldOffset(68)] internal ushort Size;
        [FieldOffset(172)] internal uint Width;
        [FieldOffset(176)] internal uint Height;
        [FieldOffset(184)] internal uint Frequency;
    }

    private delegate int MonitorVisitor(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorVisitor visitor, nint data);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DevMode mode);
}

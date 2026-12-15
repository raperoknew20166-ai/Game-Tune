using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using GameTune.Storage;

namespace GameTune.App;

internal static class WindowPlacement
{
    internal static bool Place(Window window, WindowLayout? saved, bool secondaryOnly)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var display = WindowLayoutPolicy.Select(Displays(), saved, secondaryOnly);
        if (hwnd == 0 || display is not { } screen)
            return false;

        const uint noZOrderOrActivation = 0x0004 | 0x0010;
        const uint noSize = 0x0001;
        // Position first so GetDpiForWindow refers to the target on a mixed-DPI desktop.
        if (!SetWindowPos(hwnd, 0, screen.Left + screen.Width / 8, screen.Top + screen.Height / 8,
                0, 0, noZOrderOrActivation | noSize))
            return false;
        var dpi = (int)GetDpiForWindow(hwnd);
        var bounds = WindowLayoutPolicy.Fit(screen, saved, dpi);
        var scale = (dpi > 0 ? dpi : 96) / 96d;
        window.MinWidth = Math.Min(680, screen.Width / scale);
        window.MinHeight = Math.Min(430, screen.Height / scale);
        return SetWindowPos(hwnd, 0, bounds.Left, bounds.Top, bounds.Width, bounds.Height, noZOrderOrActivation);
    }

    internal static WindowLayout? ReadNormal(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || window.WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var bounds))
            return null;
        var monitor = MonitorFromWindow(hwnd, 2);
        if (monitor == 0 || ReadMonitor(monitor) is not { } screen)
            return null;
        var saved = new WindowLayout(screen.Id, bounds.Left - screen.Left, bounds.Top - screen.Top,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, (int)GetDpiForWindow(hwnd));
        return saved.IsValid ? saved : null;
    }

    private static List<DisplayWorkArea> Displays()
    {
        var results = new List<DisplayWorkArea>();
        if (!EnumDisplayMonitors(0, 0, Read, 0)) results.Clear();
        return results;

        int Read(nint monitor, nint _, nint __, nint ___)
        {
            if (ReadMonitor(monitor) is { } area) results.Add(area);
            return 1;
        }
    }

    private static DisplayWorkArea? ReadMonitor(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(monitor, ref info) && info.Device is { Length: > 0 } device
            ? new DisplayWorkArea(device, info.Work.Left, info.Work.Top,
                info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top, (info.Flags & 1) != 0)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Area { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal int Size;
        internal Area Monitor, Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string? Device;
    }

    private delegate int MonitorVisitor(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorVisitor visitor, nint data);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int left, int top, int width, int height, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetWindowRect(nint window, out Area bounds);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(nint window);
}

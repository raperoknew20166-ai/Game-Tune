using System.Runtime.InteropServices;
using System.Security.Principal;

namespace GameTune.Tuning;

public static class SystemFacts
{
    public static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>Есть ли системная батарея (ноутбук). При неизвестном ответе считаем, что есть, — так безопаснее.</summary>
    public static bool HasBattery
    {
        get
        {
            if (!OperatingSystem.IsWindows() || !GetSystemPowerStatus(out var status))
                return true;
            return status.BatteryFlag switch
            {
                128 => false, // нет системной батареи
                255 => true,  // неизвестно
                _ => true,
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

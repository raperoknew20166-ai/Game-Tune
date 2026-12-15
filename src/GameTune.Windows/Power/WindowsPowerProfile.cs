using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GameTune.Windows.Power;

public sealed partial class WindowsPowerProfile : IPowerProfile
{
    private const uint ErrorSuccess = 0;
    private const uint AccessScheme = 16;

    public PowerSnapshot Read() => new(ReadActiveScheme(), IsBalancedAvailable(), ReadAcPower());

    public static bool SupportsTrialPlatform()
    {
        const uint productType = 0x80;
        const byte equal = 1, workstation = 1;
        if (RuntimeInformation.OSArchitecture != Architecture.X64 ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return false;

        var version = new OsVersionInfo { Size = (uint)Marshal.SizeOf<OsVersionInfo>(), ProductType = workstation };
        return VerifyVersionInfoW(ref version, productType, VerSetConditionMask(0, productType, equal));
    }

    public bool TrySetActive(Guid scheme)
    {
        if (!SupportsTrialPlatform() || (scheme != PowerSchemes.PowerSaver && scheme != PowerSchemes.Balanced))
        {
            return false;
        }

        return PowerSetActiveScheme(0, in scheme) == ErrorSuccess;
    }

    private static Guid? ReadActiveScheme()
    {
        var result = PowerGetActiveScheme(0, out var activeScheme);
        using (activeScheme)
        {
            if (result != ErrorSuccess || activeScheme.IsInvalid)
            {
                return null;
            }

            var scheme = Marshal.PtrToStructure<Guid>(activeScheme.DangerousGetHandle());
            return scheme == Guid.Empty ? null : scheme;
        }
    }

    private static bool IsBalancedAvailable()
    {
        var guidSize = (uint)Marshal.SizeOf<Guid>();
        for (uint index = 0; ; index++)
        {
            var bufferSize = guidSize;
            var result = PowerEnumerate(0, 0, 0, AccessScheme, index, out var scheme, ref bufferSize);
            if (result != ErrorSuccess || bufferSize != guidSize)
            {
                return false;
            }

            if (scheme == PowerSchemes.Balanced)
            {
                return true;
            }
        }
    }

    private static bool? ReadAcPower()
    {
        if (GetSystemPowerStatus(out var status) == 0)
        {
            return null;
        }

        return status.ACLineStatus switch
        {
            0 => false,
            1 => true,
            _ => null,
        };
    }

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(nint userRootPowerKey, out LocalGuidHandle activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerEnumerate(
        nint rootPowerKey, nint schemeGuid, nint subGroupOfPowerSettingsGuid, uint accessFlags, uint index,
        out Guid buffer, ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveScheme(nint userRootPowerKey, in Guid schemeGuid);

    [LibraryImport("kernel32.dll")]
    private static partial int GetSystemPowerStatus(out SystemPowerStatus systemPowerStatus);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VerifyVersionInfoW(ref OsVersionInfo version, uint mask, ulong conditions);

    [LibraryImport("kernel32.dll")]
    private static partial ulong VerSetConditionMask(ulong current, uint mask, byte condition);

    private sealed class LocalGuidHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => LocalFree(handle) == 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersionInfo
    {
        public uint Size, Major, Minor, Build, Platform;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? ServicePack;
        public ushort ServicePackMajor, ServicePackMinor, Suite;
        public byte ProductType, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}

using System.Runtime.InteropServices;

namespace GameTune.Gpu;

// NVIDIA nvapi.h, nvapi_lite_common.h, and NvApiDriverSettings.h:
// https://github.com/NVIDIA/nvapi
internal static class NvDrsAbi
{
    internal const int UnicodeStringLength = 2048;
    internal const int BinaryDataLength = 4096;
    internal const uint VSyncSettingId = 0x00A879CF; // VSYNCMODE_ID
    internal const uint DwordType = 0; // NVDRS_DWORD_TYPE
    internal const int SettingNotFound = -160; // NVAPI_SETTING_NOT_FOUND
}

// NVDRS_PROFILE_V1. The GPU support bitfields occupy one NvU32.
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct NvDrsProfile
{
    internal static uint Version1 => (uint)sizeof(NvDrsProfile) | (1u << 16);

    internal uint Version;
    internal fixed char Name[NvDrsAbi.UnicodeStringLength];
    internal uint GpuSupport;
    internal uint IsPredefined;
    internal uint ApplicationCount;
    internal uint SettingCount;
}

// The NVDRS_BINARY_SETTING member sets the full union size, even for a DWORD read.
[StructLayout(LayoutKind.Explicit, Size = sizeof(uint) + NvDrsAbi.BinaryDataLength)]
internal struct NvDrsSettingValue
{
    [FieldOffset(0)] internal uint Dword;
}

// NVDRS_SETTING_V1.
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal unsafe struct NvDrsSetting
{
    internal static uint Version1 => (uint)sizeof(NvDrsSetting) | (1u << 16);

    internal uint Version;
    internal fixed char Name[NvDrsAbi.UnicodeStringLength];
    internal uint Id;
    internal uint Type;
    internal uint Location;
    internal uint IsCurrentPredefined;
    internal uint IsPredefinedValid;
    internal NvDrsSettingValue Predefined;
    internal NvDrsSettingValue Current;
}

internal interface INvDrsApi
{
    int Initialize();
    int Unload();
    int CreateSession(out nint session);
    int DestroySession(nint session);
    int LoadSettings(nint session);
    int GetCurrentGlobalProfile(nint session, out nint profile);
    int GetProfileInfo(nint session, nint profile, ref NvDrsProfile info);
    int GetSetting(nint session, nint profile, uint id, ref NvDrsSetting setting);
}

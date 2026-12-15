namespace GameTune.Gpu;

/// <summary>A read of the active global profile, not a per-application or live GPU state.</summary>
public sealed record NvidiaDrsGlobalRead(
    NvidiaDrsGlobalProfile? Profile,
    NvidiaDrsVSyncSetting? VSync,
    NvidiaDrsIssue? ReadIssue,
    NvidiaDrsIssue? DestroySessionIssue = null,
    NvidiaDrsIssue? UnloadIssue = null)
{
    /// <summary>Whether profile metadata was read. The VSync setting may still be unavailable.</summary>
    public bool IsAvailable => Profile is not null;
}

public sealed record NvidiaDrsGlobalProfile(string Name, bool IsPredefined, uint SettingCount);

/// <summary>Raw NVIDIA DWORDs for VSYNCMODE_ID, with the reported source of the current value.</summary>
public sealed record NvidiaDrsVSyncSetting(
    uint CurrentValue,
    NvidiaDrsSettingLocation Location,
    bool IsCurrentPredefined,
    uint? PredefinedValue);

public enum NvidiaDrsSettingLocation
{
    CurrentProfile = 0,
    GlobalProfile = 1,
    BaseProfile = 2,
    DefaultProfile = 3
}

public sealed record NvidiaDrsIssue(
    string Operation, NvidiaDrsIssueKind Kind, int? NvApiStatus = null, int? Win32Error = null,
    int? TrustStatus = null);

public enum NvidiaDrsIssueKind
{
    UnsupportedPlatform,
    LibraryLoadFailed,
    SignatureVerificationFailed,
    UnexpectedLibraryPath,
    EntryPointMissing,
    NvApiFailure,
    SettingNotFound,
    InvalidNativeResponse
}

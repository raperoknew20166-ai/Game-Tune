using System.Runtime.InteropServices;

namespace GameTune.Gpu;

public static class NvidiaDrsReader
{
    private static readonly object DriverLock = new();

    /// <summary>
    /// Reads the active global profile and its NVIDIA VSync setting without saving anything.
    /// Run off the UI thread. Cancellation is checked between calls, not inside the driver.
    /// </summary>
    public static NvidiaDrsGlobalRead ReadGlobalProfile(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return new(null, null, new("Platform", NvidiaDrsIssueKind.UnsupportedPlatform));

        lock (DriverLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (api, issue) = NvDrsNative.TryOpen();
            using (api)
                return api is null ? new(null, null, issue) : Read(api, cancellationToken);
        }
    }

    internal static NvidiaDrsGlobalRead Read(INvDrsApi api, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = api.Initialize();
        if (status != 0)
            return new(null, null, NvFailure("NvAPI_Initialize", status));

        NvidiaDrsGlobalRead result;
        try
        {
            result = ReadSession(api, cancellationToken);
        }
        finally
        {
            status = api.Unload();
        }

        return status == 0 ? result : result with { UnloadIssue = NvFailure("NvAPI_Unload", status) };
    }

    private static NvidiaDrsGlobalRead ReadSession(INvDrsApi api, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = api.CreateSession(out var session);
        if (status != 0)
            return new(null, null, NvFailure("NvAPI_DRS_CreateSession", status));
        if (session == 0)
            return new(null, null, InvalidResponse("NvAPI_DRS_CreateSession"));

        NvidiaDrsGlobalRead result;
        try
        {
            result = ReadLoadedProfile(api, session, cancellationToken);
        }
        finally
        {
            status = api.DestroySession(session);
        }

        return status == 0 ? result : result with { DestroySessionIssue = NvFailure("NvAPI_DRS_DestroySession", status) };
    }

    private static unsafe NvidiaDrsGlobalRead ReadLoadedProfile(
        INvDrsApi api, nint session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = api.LoadSettings(session);
        if (status != 0)
            return new(null, null, NvFailure("NvAPI_DRS_LoadSettings", status));

        cancellationToken.ThrowIfCancellationRequested();
        status = api.GetCurrentGlobalProfile(session, out var profileHandle);
        if (status != 0)
            return new(null, null, NvFailure("NvAPI_DRS_GetCurrentGlobalProfile", status));
        if (profileHandle == 0)
            return new(null, null, InvalidResponse("NvAPI_DRS_GetCurrentGlobalProfile"));

        cancellationToken.ThrowIfCancellationRequested();
        var profile = new NvDrsProfile { Version = NvDrsProfile.Version1 };
        status = api.GetProfileInfo(session, profileHandle, ref profile);
        if (status != 0)
            return new(null, null, NvFailure("NvAPI_DRS_GetProfileInfo", status));

        var name = new ReadOnlySpan<char>(profile.Name, NvDrsAbi.UnicodeStringLength);
        var terminator = name.IndexOf('\0');
        if (terminator <= 0)
            return new(null, null, InvalidResponse("NvAPI_DRS_GetProfileInfo"));
        var reading = new NvidiaDrsGlobalProfile(new string(name[..terminator]), profile.IsPredefined != 0, profile.SettingCount);

        cancellationToken.ThrowIfCancellationRequested();
        var setting = new NvDrsSetting { Version = NvDrsSetting.Version1 };
        status = api.GetSetting(session, profileHandle, NvDrsAbi.VSyncSettingId, ref setting);
        cancellationToken.ThrowIfCancellationRequested();
        const string getSetting = "NvAPI_DRS_GetSetting";
        if (status != 0)
        {
            var issue = status == NvDrsAbi.SettingNotFound
                ? new(getSetting, NvidiaDrsIssueKind.SettingNotFound, status)
                : NvFailure(getSetting, status);
            return new(reading, null, issue);
        }

        if (setting.Id != NvDrsAbi.VSyncSettingId || setting.Type != NvDrsAbi.DwordType ||
            setting.Location > (uint)NvidiaDrsSettingLocation.DefaultProfile)
            return new(reading, null, InvalidResponse(getSetting));

        return new(reading, new(setting.Current.Dword, (NvidiaDrsSettingLocation)setting.Location,
            setting.IsCurrentPredefined != 0, setting.IsPredefinedValid != 0 ? setting.Predefined.Dword : null), null);
    }

    private static NvidiaDrsIssue NvFailure(string operation, int status) =>
        new(operation, NvidiaDrsIssueKind.NvApiFailure, status);

    private static NvidiaDrsIssue InvalidResponse(string operation) =>
        new(operation, NvidiaDrsIssueKind.InvalidNativeResponse);
}

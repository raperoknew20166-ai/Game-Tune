using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using GameTune.Gpu;

if (args is ["--native-read"])
    return ReadNative();
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: GameTune.Gpu.Tests [--native-read]");
    return 2;
}

VerifyAbi();
VerifySuccessfulRead();
VerifyFailures();
VerifyInvalidResponses();
VerifyCleanup();
VerifyCancellation();
Console.WriteLine("PASS [synthetic] NVAPI ABI, global profile and VSync reads, failures, cancellation, and cleanup.");
return 0;

static int ReadNative()
{
    var path = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
    var version = File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null;
    Console.WriteLine($"[native read-only] Windows {Environment.OSVersion.Version}; {RuntimeInformation.ProcessArchitecture}; {path}; DLL version {version ?? "unavailable"}.");
    var read = NvidiaDrsReader.ReadGlobalProfile();
    if (read.Profile is { } profile)
    {
        Console.WriteLine("NvAPI_Initialize, DRS_CreateSession, DRS_LoadSettings, DRS_GetCurrentGlobalProfile and DRS_GetProfileInfo: NVAPI_OK.");
        Console.WriteLine($"Global profile: {JsonSerializer.Serialize(profile.Name)}; predefined={profile.IsPredefined}; setting count={profile.SettingCount}.");
    }
    if (read.VSync is { } vsync)
    {
        var predefined = vsync.PredefinedValue is uint value ? $"0x{value:X8}" : "unavailable";
        Console.WriteLine($"VSYNCMODE_ID 0x{NvDrsAbi.VSyncSettingId:X8}: 0x{vsync.CurrentValue:X8}; location={vsync.Location}; current predefined={vsync.IsCurrentPredefined}; predefined value={predefined}.");
    }
    if (read.ReadIssue is { } readIssue)
        PrintIssue(readIssue);
    if (read.DestroySessionIssue is { } destroyIssue)
        PrintIssue(destroyIssue);
    if (read.UnloadIssue is { } unloadIssue)
        PrintIssue(unloadIssue);
    if (read.IsAvailable && read.DestroySessionIssue is null && read.UnloadIssue is null)
        Console.WriteLine("NvAPI_DRS_DestroySession and NvAPI_Unload: NVAPI_OK.");

    if (read is not { Profile: not null, VSync: not null, ReadIssue: null, DestroySessionIssue: null, UnloadIssue: null })
        return 1;

    var unsignedPath = typeof(Fixture).Assembly.Location;
    using var unsignedAssembly = File.OpenHandle(unsignedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    Require(DriverSignature.Verify(unsignedPath, unsignedAssembly) != 0, "The unsigned test assembly must not pass driver trust verification.");
    Console.WriteLine("PASS [native trust] The unsigned test assembly was rejected.");
    return 0;

    static void PrintIssue(NvidiaDrsIssue issue) => Console.WriteLine(
        $"{issue.Operation}: {issue.Kind}; NVAPI={issue.NvApiStatus?.ToString() ?? "n/a"}; Win32={issue.Win32Error?.ToString() ?? "n/a"}; trust={issue.TrustStatus?.ToString("X8") ?? "n/a"}.");
}

static unsafe void VerifyAbi()
{
    Require(sizeof(NvDrsProfile) == 4116 && NvDrsProfile.Version1 == 0x11014, "NVDRS_PROFILE_V1 size/version");
    Require(Marshal.OffsetOf<NvDrsProfile>(nameof(NvDrsProfile.Name)) == 4 &&
        Marshal.OffsetOf<NvDrsProfile>(nameof(NvDrsProfile.GpuSupport)) == 4100 &&
        Marshal.OffsetOf<NvDrsProfile>(nameof(NvDrsProfile.SettingCount)) == 4112, "NVDRS_PROFILE_V1 offsets");
    Require(sizeof(NvDrsSettingValue) == 4100, "NVDRS_SETTING union size");
    Require(sizeof(NvDrsSetting) == 12320 && NvDrsSetting.Version1 == 0x13020, "NVDRS_SETTING_V1 size/version");
    Require(Marshal.OffsetOf<NvDrsSetting>(nameof(NvDrsSetting.Id)) == 4100 &&
        Marshal.OffsetOf<NvDrsSetting>(nameof(NvDrsSetting.IsPredefinedValid)) == 4116 &&
        Marshal.OffsetOf<NvDrsSetting>(nameof(NvDrsSetting.Predefined)) == 4120 &&
        Marshal.OffsetOf<NvDrsSetting>(nameof(NvDrsSetting.Current)) == 8220, "NVDRS_SETTING_V1 offsets");
}

static void VerifySuccessfulRead()
{
    var api = new Fixture();
    var read = NvidiaDrsReader.Read(api);
    Require(read.IsAvailable && read.Profile == new NvidiaDrsGlobalProfile("Global \u03a9", true, 17), "Global profile payload");
    Require(read.VSync == new NvidiaDrsVSyncSetting(0, NvidiaDrsSettingLocation.BaseProfile, false, 0x60925292),
        "A zero current value and inherited origin must survive the read");
    Require(read.ReadIssue is null && read.DestroySessionIssue is null && read.UnloadIssue is null, "No issues on success");
    Require(api.Calls.SequenceEqual(Fixture.FullRead), "Successful lifecycle order");

    read = NvidiaDrsReader.Read(new Fixture { IsPredefinedValid = false, CurrentValue = 0xF0000000 });
    Require(read.VSync is { CurrentValue: 0xF0000000, PredefinedValue: null },
        "An unknown DWORD must be preserved and the invalid predefined field ignored");
}

static void VerifyFailures()
{
    var cases = new (string Stage, string Operation, int Status, string[] Cleanup)[]
    {
        ("Initialize", "NvAPI_Initialize", -6, []),
        ("CreateSession", "NvAPI_DRS_CreateSession", -3, ["Unload"]),
        ("LoadSettings", "NvAPI_DRS_LoadSettings", -175, ["DestroySession", "Unload"]),
        ("GetCurrentGlobalProfile", "NvAPI_DRS_GetCurrentGlobalProfile", -163, ["DestroySession", "Unload"]),
        ("GetProfileInfo", "NvAPI_DRS_GetProfileInfo", -9, ["DestroySession", "Unload"]),
        ("GetSetting", "NvAPI_DRS_GetSetting", -160, ["DestroySession", "Unload"]),
        ("GetSetting", "NvAPI_DRS_GetSetting", -175, ["DestroySession", "Unload"])
    };
    foreach (var (stage, operation, status, cleanup) in cases)
    {
        var api = new Fixture { FailureAt = stage, FailureCode = status };
        var read = NvidiaDrsReader.Read(api);
        var beforeFailure = Fixture.FullRead.Take(Array.IndexOf(Fixture.FullRead, stage) + 1);
        var issueKind = status == -160 ? NvidiaDrsIssueKind.SettingNotFound : NvidiaDrsIssueKind.NvApiFailure;
        Require(api.Calls.SequenceEqual(beforeFailure.Concat(cleanup)), $"Cleanup and short-circuit after {stage}");
        Require(read.ReadIssue == new NvidiaDrsIssue(operation, issueKind, status), $"Status from {stage}");
        Require(read.VSync is null && read.IsAvailable == (stage == "GetSetting"), $"Availability after {stage}");
    }
}

static void VerifyInvalidResponses()
{
    var api = new Fixture { SessionHandle = 0 };
    Require(NvidiaDrsReader.Read(api).ReadIssue is { Kind: NvidiaDrsIssueKind.InvalidNativeResponse }, "Null session handle");
    Require(api.Calls.SequenceEqual(["Initialize", "CreateSession", "Unload"]), "Do not destroy a null session");

    api = new Fixture { ProfileHandle = 0 };
    Require(NvidiaDrsReader.Read(api).ReadIssue is { Kind: NvidiaDrsIssueKind.InvalidNativeResponse }, "Null profile handle");
    Require(api.Calls.SequenceEqual(["Initialize", "CreateSession", "LoadSettings", "GetCurrentGlobalProfile", "DestroySession", "Unload"]),
        "Do not read a null profile");

    api = new Fixture { UnterminatedName = true };
    var read = NvidiaDrsReader.Read(api);
    Require(!read.IsAvailable && read.ReadIssue is { Kind: NvidiaDrsIssueKind.InvalidNativeResponse }, "Bounded UTF-16 profile read");

    foreach (var malformed in new[] { new Fixture { SettingType = 1 }, new Fixture { SettingLocation = 4 }, new Fixture { SettingId = 1 } })
    {
        read = NvidiaDrsReader.Read(malformed);
        Require(read.IsAvailable && read.VSync is null && read.ReadIssue is { Kind: NvidiaDrsIssueKind.InvalidNativeResponse },
            "Invalid setting fields must not be reported as a DWORD reading");
    }
}

static void VerifyCleanup()
{
    var api = new Fixture { FailureAt = "GetSetting", FailureCode = -160, DestroyStatus = -8, UnloadStatus = -1 };
    var read = NvidiaDrsReader.Read(api);
    Require(api.Calls.SequenceEqual(Fixture.FullRead), "Try unloading even if destroying the session fails");
    Require(read.ReadIssue is { NvApiStatus: -160 } && read.DestroySessionIssue is { NvApiStatus: -8 } &&
        read.UnloadIssue is { NvApiStatus: -1 }, "Cleanup errors must not overwrite the read issue or each other");

    api = new Fixture { DestroyStatus = -8 };
    read = NvidiaDrsReader.Read(api);
    Require(read.IsAvailable && read.VSync is not null && read.DestroySessionIssue is { NvApiStatus: -8 },
        "Cleanup failures must not erase a completed read");
}

static void VerifyCancellation()
{
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var api = new Fixture();
    ExpectCancellation(() => NvidiaDrsReader.Read(api, cancelled.Token), cancelled.Token);
    ExpectCancellation(() => NvidiaDrsReader.ReadGlobalProfile(cancelled.Token), cancelled.Token);
    Require(api.Calls.Count == 0, "Pre-cancellation must not initialize NVAPI");

    using var running = new CancellationTokenSource();
    api = new Fixture { OnCall = stage => { if (stage == "LoadSettings") running.Cancel(); } };
    ExpectCancellation(() => NvidiaDrsReader.Read(api, running.Token), running.Token);
    Require(api.Calls.SequenceEqual(["Initialize", "CreateSession", "LoadSettings", "DestroySession", "Unload"]),
        "Cancellation after load must still destroy the session and unload NVAPI");
}

static void ExpectCancellation(Action run, CancellationToken token)
{
    try { run(); }
    catch (OperationCanceledException ex) when (ex.CancellationToken == token) { return; }
    throw new InvalidOperationException("Expected the caller's cancellation token.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed class Fixture : INvDrsApi
{
    internal static readonly string[] FullRead = ["Initialize", "CreateSession", "LoadSettings", "GetCurrentGlobalProfile",
        "GetProfileInfo", "GetSetting", "DestroySession", "Unload"];

    internal List<string> Calls { get; } = [];
    internal string? FailureAt { get; init; }
    internal int FailureCode { get; init; }
    internal int DestroyStatus { get; init; }
    internal int UnloadStatus { get; init; }
    internal nint SessionHandle { get; init; } = 123;
    internal nint ProfileHandle { get; init; } = 456;
    internal bool UnterminatedName { get; init; }
    internal bool IsPredefinedValid { get; init; } = true;
    internal uint SettingId { get; init; } = 0x00A879CF;
    internal uint SettingType { get; init; }
    internal uint SettingLocation { get; init; } = 2;
    internal uint CurrentValue { get; init; }
    internal Action<string>? OnCall { get; init; }

    public int Initialize() => Observe(nameof(Initialize));
    public int Unload() => Observe(nameof(Unload), otherwise: UnloadStatus);

    public int CreateSession(out nint session)
    {
        session = SessionHandle;
        return Observe(nameof(CreateSession));
    }

    public int DestroySession(nint session) => Observe(nameof(DestroySession), session, DestroyStatus);
    public int LoadSettings(nint session) => Observe(nameof(LoadSettings), session);

    public int GetCurrentGlobalProfile(nint session, out nint profile)
    {
        profile = ProfileHandle;
        return Observe(nameof(GetCurrentGlobalProfile), session);
    }

    public unsafe int GetProfileInfo(nint session, nint profile, ref NvDrsProfile info)
    {
        if (profile != ProfileHandle || info.Version != 0x11014)
            throw new InvalidOperationException("Unexpected profile handle or input version.");
        fixed (char* buffer = info.Name)
        {
            var name = new Span<char>(buffer, NvDrsAbi.UnicodeStringLength);
            if (UnterminatedName)
                name.Fill('X');
            else
                "Global \u03a9\0ignored".AsSpan().CopyTo(name);
        }
        info.IsPredefined = 1;
        info.SettingCount = 17;
        return Observe(nameof(GetProfileInfo), session);
    }

    public int GetSetting(nint session, nint profile, uint id, ref NvDrsSetting setting)
    {
        if (profile != ProfileHandle || id != 0x00A879CF || setting.Version != 0x13020)
            throw new InvalidOperationException("Unexpected profile handle, setting ID, or input version.");
        setting.Id = SettingId;
        setting.Type = SettingType;
        setting.Location = SettingLocation;
        setting.IsPredefinedValid = IsPredefinedValid ? 1u : 0;
        setting.Predefined.Dword = 0x60925292;
        setting.Current.Dword = CurrentValue;
        return Observe(nameof(GetSetting), session);
    }

    private int Observe(string stage, nint? session = null, int otherwise = 0)
    {
        if (session.HasValue && session != SessionHandle)
            throw new InvalidOperationException("Unexpected DRS session handle.");
        Calls.Add(stage);
        OnCall?.Invoke(stage);
        return stage == FailureAt ? FailureCode : otherwise;
    }
}

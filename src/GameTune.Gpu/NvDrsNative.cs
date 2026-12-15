using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GameTune.Gpu;

internal sealed class NvDrsNative : INvDrsApi, IDisposable
{
    private const string QueryExport = "nvapi_QueryInterface";
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    private readonly LibraryHandle library;
    private readonly NoArgsFn initialize;
    private readonly NoArgsFn unload;
    private readonly CreateSessionFn createSession;
    private readonly SessionFn destroySession;
    private readonly SessionFn loadSettings;
    private readonly GetGlobalProfileFn getCurrentGlobalProfile;
    private readonly GetProfileInfoFn getProfileInfo;
    private readonly GetSettingFn getSetting;

    private NvDrsNative(LibraryHandle library, QueryInterfaceFn query)
    {
        this.library = library;
        // Only the read lifecycle is bound. IDs come from NVIDIA's nvapi_interface.h.
        initialize = Bind<NoArgsFn>(query, 0x0150E828, "NvAPI_Initialize");
        unload = Bind<NoArgsFn>(query, 0xD22BDD7E, "NvAPI_Unload");
        createSession = Bind<CreateSessionFn>(query, 0x0694D52E, "NvAPI_DRS_CreateSession");
        destroySession = Bind<SessionFn>(query, 0xDAD9CFF8, "NvAPI_DRS_DestroySession");
        loadSettings = Bind<SessionFn>(query, 0x375DBD6B, "NvAPI_DRS_LoadSettings");
        getCurrentGlobalProfile = Bind<GetGlobalProfileFn>(query, 0x617BFF9F, "NvAPI_DRS_GetCurrentGlobalProfile");
        getProfileInfo = Bind<GetProfileInfoFn>(query, 0x61CD6FD6, "NvAPI_DRS_GetProfileInfo");
        getSetting = Bind<GetSettingFn>(query, 0x73BF8338, "NvAPI_DRS_GetSetting");
    }

    internal static (NvDrsNative? Api, NvidiaDrsIssue? Issue) TryOpen()
    {
        var path = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
        SafeFileHandle file;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            int? error = (ex.HResult & 0xFFFF0000u) == 0x80070000u ? ex.HResult & 0xFFFF : null;
            return (null, new("OpenDriverFile", NvidiaDrsIssueKind.LibraryLoadFailed, Win32Error: error));
        }

        using (file)
        {
            var trustStatus = DriverSignature.Verify(path, file);
            if (trustStatus != 0)
                return (null, new("WinVerifyTrust", NvidiaDrsIssueKind.SignatureVerificationFailed, TrustStatus: trustStatus));
            return OpenVerifiedLibrary(path);
        }
    }

    private static (NvDrsNative? Api, NvidiaDrsIssue? Issue) OpenVerifiedLibrary(string path)
    {
        var library = LoadLibraryExW(path, 0, LoadLibrarySearchSystem32);
        var loadError = Marshal.GetLastPInvokeError();
        var handedOff = false;
        try
        {
            if (library.IsInvalid)
                return (null, new("LoadLibraryExW", NvidiaDrsIssueKind.LibraryLoadFailed, Win32Error: loadError));

            var loadedPath = new StringBuilder(1024);
            var length = GetModuleFileNameW(library, loadedPath, (uint)loadedPath.Capacity);
            if (length == 0 || length >= loadedPath.Capacity ||
                !string.Equals(path, loadedPath.ToString(), StringComparison.OrdinalIgnoreCase))
                return (null, new("GetModuleFileNameW", NvidiaDrsIssueKind.UnexpectedLibraryPath));

            var address = GetProcAddress(library, QueryExport);
            if (address == 0)
                return (null, new(QueryExport, NvidiaDrsIssueKind.EntryPointMissing, Win32Error: Marshal.GetLastPInvokeError()));

            var api = new NvDrsNative(library, Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(address));
            handedOff = true;
            return (api, null);
        }
        catch (EntryPointNotFoundException ex)
        {
            return (null, new(ex.Message, NvidiaDrsIssueKind.EntryPointMissing));
        }
        finally
        {
            if (!handedOff)
                library.Dispose();
        }
    }

    private static T Bind<T>(QueryInterfaceFn query, uint id, string name) where T : Delegate
    {
        var address = query(id);
        return address != 0 ? Marshal.GetDelegateForFunctionPointer<T>(address) : throw new EntryPointNotFoundException(name);
    }

    public int Initialize() => initialize();
    public int Unload() => unload();
    public int CreateSession(out nint session) => createSession(out session);
    public int DestroySession(nint session) => destroySession(session);
    public int LoadSettings(nint session) => loadSettings(session);
    public int GetCurrentGlobalProfile(nint session, out nint profile) => getCurrentGlobalProfile(session, out profile);
    public unsafe int GetProfileInfo(nint session, nint profile, ref NvDrsProfile info)
    {
        fixed (NvDrsProfile* buffer = &info)
            return getProfileInfo(session, profile, buffer);
    }

    public unsafe int GetSetting(nint session, nint profile, uint id, ref NvDrsSetting setting)
    {
        fixed (NvDrsSetting* buffer = &setting)
            return getSetting(session, profile, id, buffer);
    }

    public void Dispose() => library.Dispose();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint QueryInterfaceFn(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NoArgsFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CreateSessionFn(out nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SessionFn(nint session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetGlobalProfileFn(nint session, out nint profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate int GetProfileInfoFn(nint session, nint profile, NvDrsProfile* info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate int GetSettingFn(nint session, nint profile, uint id, NvDrsSetting* setting);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern LibraryHandle LoadLibraryExW(string path, nint file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(LibraryHandle module, StringBuilder path, uint capacity);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(LibraryHandle module, string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    private sealed class LibraryHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => FreeLibrary(handle);
    }
}

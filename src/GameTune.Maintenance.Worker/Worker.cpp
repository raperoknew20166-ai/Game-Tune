#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <array>
#include <limits>
#include <memory>
#include <string>
#include <string_view>

namespace {
    struct CloseHandleOnExit {
        void operator()(void* handle) const noexcept {
            if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle);
        }
    };
    using Handle = std::unique_ptr<void, CloseHandleOnExit>;

    enum class Status : DWORD { Exited = 1, Unavailable, TimedOut, Failed };
    struct Result { Status status; DWORD exitCode = 0; };
    static_assert(sizeof(Result) == 8);

    constexpr wchar_t workerSuffix[] = L"\\GameTune\\Maintenance\\GameTune.Maintenance.Worker.exe";
    constexpr wchar_t pipePrefix[] = L"\\\\.\\pipe\\GameTune.Maintenance.v1.";
    constexpr BYTE startGate = 0xA7;
    constexpr DWORD gateTimeout = 10'000;

    struct Operation {
        const wchar_t* file;
        const wchar_t* arguments;
        DWORD timeout;
    };

    constexpr Operation ParseOperation(std::wstring_view token) {
        if (token == L"dism-check-health") return {L"dism.exe", L"/Online /Cleanup-Image /CheckHealth", 120'000};
        if (token == L"dism-scan-health") return {L"dism.exe", L"/Online /Cleanup-Image /ScanHealth", 1'800'000};
        if (token == L"sfc-verify-only") return {L"sfc.exe", L"/verifyonly", 1'800'000};
        return {};
    }

    constexpr bool ValidId(std::wstring_view text) {
        if (text.size() != 32) return false;
        for (const auto c : text) if (!(c >= L'0' && c <= L'9') && !(c >= L'a' && c <= L'f')) return false;
        return true;
    }

    constexpr DWORD ParsePid(std::wstring_view text) {
        DWORD pid = 0;
        if (text.empty() || text.front() == L'0') return 0;
        for (const auto c : text) {
            if (c < L'0' || c > L'9') return 0;
            auto digit = static_cast<DWORD>(c - L'0');
            if (pid > (std::numeric_limits<DWORD>::max() - digit) / 10) return 0;
            pid = pid * 10 + digit;
        }
        return pid;
    }

    static_assert(ParseOperation(L"dism-check-health").timeout == 120'000);
    static_assert(std::wstring_view(ParseOperation(L"dism-scan-health").arguments) == L"/Online /Cleanup-Image /ScanHealth");
    static_assert(std::wstring_view(ParseOperation(L"sfc-verify-only").arguments) == L"/verifyonly");
    static_assert(!ParseOperation(L"dism-check-health /RestoreHealth").file);
    static_assert(!ParseOperation(L"dism-restore-health").file && !ParseOperation(L"sfc-scan-now").file);
    static_assert(!ValidId(L"..\\hack") && ValidId(L"0123456789abcdeffedcba9876543210"));
    static_assert(ParsePid(L"4294967295") == MAXDWORD && ParsePid(L"4294967296") == 0 && ParsePid(L"+123") == 0);

    bool IsElevatedAdministrator() {
        HANDLE raw = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &raw)) return false;
        Handle token(raw);
        TOKEN_ELEVATION elevation{};
        DWORD size = 0;
        if (!GetTokenInformation(token.get(), TokenElevation, &elevation, sizeof(elevation), &size) || !elevation.TokenIsElevated)
            return false;

        alignas(DWORD) BYTE sid[SECURITY_MAX_SID_SIZE];
        size = sizeof(sid);
        BOOL admin = FALSE;
        return CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, sid, &size) &&
            CheckTokenMembership(nullptr, sid, &admin) && admin;
    }

    bool EqualPath(const std::wstring& first, const std::wstring& second) {
        return CompareStringOrdinal(first.c_str(), -1, second.c_str(), -1, TRUE) == CSTR_EQUAL;
    }

    Handle PinFile(const std::wstring& path) {
        Handle file(CreateFileW(path.c_str(), FILE_READ_DATA | FILE_READ_ATTRIBUTES, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        if (file.get() == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(file.get(), &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))) return {};

        std::wstring canonical(32768, L'\0');
        const DWORD size = GetFinalPathNameByHandleW(file.get(), canonical.data(), static_cast<DWORD>(canonical.size()), 0);
        if (size == 0 || size >= canonical.size()) return {};
        canonical.resize(size);
        return EqualPath(canonical, L"\\\\?\\" + path) ? std::move(file) : Handle{};
    }

    bool IsInstalledImage() {
        PWSTR folder = nullptr;
        const auto hr = SHGetKnownFolderPath(FOLDERID_ProgramFilesX64, 0, nullptr, &folder);
        const std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> programFiles(folder, CoTaskMemFree);
        if (FAILED(hr) || !folder || !*folder) return false;
        const std::wstring expected = std::wstring(folder) + workerSuffix;
        std::wstring actual(32768, L'\0');
        const DWORD size = GetModuleFileNameW(nullptr, actual.data(), static_cast<DWORD>(actual.size()));
        if (size == 0 || size >= actual.size()) return false;
        actual.resize(size);
        return EqualPath(actual, expected) && PinFile(expected) != nullptr;
    }

    class PipeIo {
        HANDLE pipe;
        Handle event{CreateEventW(nullptr, TRUE, FALSE, nullptr)};
        OVERLAPPED overlapped{};
        bool pending = false;

    public:
        explicit PipeIo(HANDLE pipeHandle) : pipe(pipeHandle) { overlapped.hEvent = event.get(); }
        PipeIo(const PipeIo&) = delete;
        PipeIo& operator=(const PipeIo&) = delete;

        ~PipeIo() {
            if (!pending) return;
            CancelIoEx(pipe, &overlapped);
            if (WaitForSingleObject(event.get(), 2'000) != WAIT_OBJECT_0) ExitProcess(1);
        }

        bool Start(void* buffer, DWORD length, bool read) {
            if (!event) return false;
            const auto completed = read ? ReadFile(pipe, buffer, length, nullptr, &overlapped)
                : WriteFile(pipe, buffer, length, nullptr, &overlapped);
            if (!completed && GetLastError() != ERROR_IO_PENDING) return false;
            pending = !completed;
            return true;
        }

        bool IsPending() const { return pending && WaitForSingleObject(event.get(), 0) == WAIT_TIMEOUT; }
        HANDLE Event() const { return event.get(); }

        bool Finish(DWORD timeout, DWORD expected) {
            if (pending && WaitForSingleObject(event.get(), timeout) != WAIT_OBJECT_0) return false;
            pending = false;
            DWORD used = 0;
            return GetOverlappedResult(pipe, &overlapped, &used, FALSE) && used == expected;
        }
    };

    std::wstring SystemPath(UINT(WINAPI* getDirectory)(LPWSTR, UINT)) {
        std::wstring path(MAX_PATH, L'\0');
        const UINT size = getDirectory(path.data(), static_cast<UINT>(path.size()));
        if (size == 0 || size >= path.size()) return {};
        path.resize(size);
        return path;
    }

    std::wstring ChildEnvironment(const std::wstring& windows, const std::wstring& system) {
        // No caller profile, PATH, temp, runtime hooks, or inherited standard handles.
        std::wstring environment;
        for (auto entry : {L"PATH=" + system, L"SystemDrive=" + windows.substr(0, 2), L"SystemRoot=" + windows,
            L"TEMP=" + windows, L"TMP=" + windows, L"windir=" + windows}) {
            environment.append(entry);
            environment.push_back(L'\0');
        }
        return environment; // std::wstring supplies the second terminal NUL.
    }

    class Attributes {
        std::unique_ptr<BYTE[]> storage;
    public:
        LPPROC_THREAD_ATTRIBUTE_LIST list = nullptr;
        ~Attributes() { if (list) DeleteProcThreadAttributeList(list); }
        bool SetJob(HANDLE& job) {
            SIZE_T size = 0;
            InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
            if (size == 0) return false;
            storage = std::make_unique<BYTE[]>(size);
            const auto candidate = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.get());
            if (!InitializeProcThreadAttributeList(candidate, 1, 0, &size)) return false;
            list = candidate;
            return UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &job, sizeof(job), nullptr, nullptr) != FALSE;
        }
    };

    Result Execute(const Operation& operation, const PipeIo& cancellation) {
        const auto system = SystemPath(GetSystemDirectoryW);
        const auto windows = SystemPath(GetSystemWindowsDirectoryW);
        if (system.empty() || windows.size() < 3 || windows[1] != L':' || windows[2] != L'\\') return {Status::Unavailable};
        const std::wstring file = system + L"\\" + operation.file;
        auto image = PinFile(file);
        if (!image) return {Status::Unavailable};

        Handle job(CreateJobObjectW(nullptr, nullptr));
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!job || !SetInformationJobObject(job.get(), JobObjectExtendedLimitInformation, &limits, sizeof(limits)))
            return {Status::Failed};

        // Associate before the first instruction; even an interrupted worker cannot orphan a running tool.
        auto rawJob = job.get();
        Attributes attributes;
        if (!attributes.SetJob(rawJob)) return {Status::Failed};
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        startup.lpAttributeList = attributes.list;
        PROCESS_INFORMATION process{};
        auto commandLine = L"\"" + file + L"\" " + operation.arguments;
        auto environment = ChildEnvironment(windows, system);
        if (!cancellation.IsPending()) return {Status::Failed};
        if (!CreateProcessW(file.c_str(), commandLine.data(), nullptr, nullptr, FALSE, CREATE_SUSPENDED | CREATE_NO_WINDOW |
            CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT, environment.data(), system.c_str(), &startup.StartupInfo, &process))
            return {Status::Failed};

        Handle tool(process.hProcess), thread(process.hThread);
        if (!cancellation.IsPending() || ResumeThread(thread.get()) != 1)
            return {Status::Failed};
        const HANDLE events[] = {cancellation.Event(), tool.get()};
        switch (WaitForMultipleObjects(2, events, FALSE, operation.timeout)) {
        case WAIT_OBJECT_0 + 1: {
            DWORD exitCode = 0;
            if (!GetExitCodeProcess(tool.get(), &exitCode)) return {Status::Failed};
            return {Status::Exited, exitCode};
        }
        case WAIT_TIMEOUT:
            if (TerminateJobObject(job.get(), ERROR_TIMEOUT) && WaitForSingleObject(tool.get(), 5'000) == WAIT_OBJECT_0)
                return {Status::TimedOut};
            return {Status::Failed};
        default:
            return {Status::Failed};
        }
    }

    int Run() {
        if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return 1;
        int count = 0;
        const std::unique_ptr<LPWSTR, decltype(&LocalFree)> args(CommandLineToArgvW(GetCommandLineW(), &count), LocalFree);
        const auto argv = args.get();
        if (!argv || count != 5 || std::wstring_view(argv[1]) != L"v1") return 1;
        const auto operation = ParseOperation(argv[2]);
        const std::wstring_view id(argv[3]);
        const DWORD callerPid = ParsePid(argv[4]);
        if (!operation.file || !ValidId(id) || callerPid == 0 || !IsElevatedAdministrator() || !IsInstalledImage()) return 1;

        const auto pipeName = pipePrefix + std::wstring(id);
        // Never give the lower-privilege pipe server an impersonation-capable token.
        Handle pipe(CreateFileW(pipeName.c_str(), GENERIC_READ | FILE_WRITE_DATA, 0, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS, nullptr));
        ULONG actualServer = 0;
        if (pipe.get() == INVALID_HANDLE_VALUE || !GetNamedPipeServerProcessId(pipe.get(), &actualServer) || actualServer != callerPid)
            return 1;
        BYTE gate = 0;
        PipeIo permission(pipe.get());
        if (!permission.Start(&gate, sizeof(gate), true) || !permission.Finish(gateTimeout, sizeof(gate)) || gate != startGate)
            return 1;
        // An outstanding read detects app exit, disconnect, or any unexpected byte. The server is not inheritable.
        BYTE unexpected = 0;
        PipeIo cancellation(pipe.get());
        if (!cancellation.Start(&unexpected, sizeof(unexpected), true) || !cancellation.IsPending()) return 1;
        auto result = Execute(operation, cancellation);
        if (!cancellation.IsPending()) return 1;

        PipeIo reply(pipe.get());
        return reply.Start(&result, sizeof(result), false) && reply.Finish(gateTimeout, sizeof(result)) ? 0 : 1;
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, LPWSTR, int) {
    try { return Run(); }
    catch (...) { return 1; }
}

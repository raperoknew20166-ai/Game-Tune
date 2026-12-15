# Windows health worker: build and shipping gate

Only install the **native x64** `GameTune.Maintenance.Worker.exe` built from this project. It is an optional machine-wide component, not an app dependency, service, auto-start item, or companion executable for portable ZIPs. The managed App remains unelevated. Without a verified worker installation, its availability check returns false.

## Build and inspection

Use Visual Studio 2022 C++ desktop tools (MSVC v143 and Windows SDK), from an x64 Developer Command Prompt at the repository root:

```bat
msbuild src\GameTune.Maintenance.Worker\GameTune.Maintenance.Worker.vcxproj /p:Configuration=Release /p:Platform=x64
dumpbin /headers /dependents /loadconfig src\GameTune.Maintenance.Worker\bin\x64\Release\GameTune.Maintenance.Worker.exe
```

Check for x64, no CLR header, no `hostfxr`, `hostpolicy`, `mscoree`, or external CRT, and dependent load flag `0800` (System32 only). Current direct imports are `ADVAPI32.dll`, `ole32.dll`, `SHELL32.dll`, and `KERNEL32.dll`. The worker has an `asInvoker` manifest; the client requests elevation explicitly using `runas`, only on Windows x64 build 14393 or newer where the loader enforces that flag. Sign the release worker and machine installer with the release publisher identity; verify the signature and artifact provenance in the installer/update pipeline. The client verifies filesystem protection, not publisher identity.

## Install boundary

Install only through a trusted, signed machine installer/updater at the OS x64 Program Files known folder:

```
<ProgramFilesX64>\GameTune\Maintenance\GameTune.Maintenance.Worker.exe
```

Use a fixed local drive. All objects on that path must be real files/directories, not junctions, links, or other reparse points; the worker must have one hard link. Set the owner of `GameTune`, `Maintenance`, and the worker to `BUILTIN\Administrators` or `SYSTEM`. Only Administrators, SYSTEM, or TrustedInstaller may hold mutation rights; ordinary users need read/traverse/execute only. The client checks owners and ACLs of the complete path, including parent delete rights, on launch and pins objects through `ShellExecuteEx`. Do not stage any privileged install/update using a writable redirect or accept a caller-supplied worker path. Keep the worker out of the portable payload; do not replace it with a managed apphost, single-file .NET bundle, runtime loader, or script.

## Before enabling in a release

Verify on disposable Windows x64 VMs only, with approved servicing runs: all three operations; approval, refusal and late approval; standard-user administrator credentials at the UAC prompt; pipe peer rejection; app cancellation and exit; worker timeout and job cleanup; install path tampering and portable no-worker behavior; and that a non-English Windows build reports only the numeric exit, never a guessed health verdict. Check that the inbox tools operate with the restricted environment and that no worker or child process remains after cancellation. If Windows services are involved, cancelling the tool is not a guarantee about work already handed to the OS, nor is it rollback. Windows may write its own logs or scan metadata. Keep repair (`RestoreHealth`, `scannow`, offline paths, and custom sources) unavailable.

References: [DISM CheckHealth and ScanHealth](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/repair-a-windows-image?view=windows-11), [SFC VerifyOnly](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/sfc), [ShellExecuteEx process handle](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-shellexecuteinfow), [named pipe peer APIs](https://learn.microsoft.com/en-us/windows/win32/ipc/pipe-functions), [creation-time job assignment](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute), and [dependent DLL loading](https://learn.microsoft.com/en-us/cpp/build/reference/dependentloadflag?view=msvc-170).

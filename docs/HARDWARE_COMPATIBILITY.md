# Hardware compatibility

## 0.3.0-preview.1 probes

| Source | Requirements and limits |
| --- | --- |
| Windows power policy | Native `PowrProf` reports AC/DC values saved under the current scheme. Missing or out-of-range values are unavailable. A saved value does not indicate hardware enforcement. |
| Background process CPU/RAM | Windows access rights and the current session govern visibility. CPU is normalized to one logical processor, not the whole system; the working set may contain shared pages. |
| NVIDIA sensors | Requires the driver-supplied `nvidia-smi.exe` in the Windows system directory and supported driver fields. AMD/Intel-only machines and some NVIDIA installs may not provide this tool. No write, Hotspot, DRS or CPU temperature support is inferred. |
| Memory measurement | Requires at least 512 MiB of free physical RAM at start. Uses two 16-MiB buffers; copy and latency figures may reflect caches and are not a stability certificate. |

## 0.2.0 experimental Windows rule

| Condition | Result |
| --- | --- |
| Windows 11 x64, confirmed AC, standard Power Saver, existing Balanced plan, complete and eligible diagnostic scan | Candidate only. The operator must consent for each trial. |
| Active Balanced | No change needed for this rule. |
| Maximum Performance, OEM/custom plan, battery power, unknown data, relevant stability events, unresolved transaction or policy denial | Skip or stop. The tool leaves the current plan intact if it cannot complete the authorized experiment safely. |
| RTX 5070 dedicated VRAM | 11.66 GiB reported by the live DXGI inventory; no driver changes or usage claims. |
| Physical or VM activation and restoration | Native API wired and verified for reads. End-to-end writes tested on fake adapters; actual Windows activation and restoration remain unverified. |

| Status | Meaning |
| --- | --- |
| Real-tested | Named build, exact OS/driver and hardware, steps and actual observed result recorded |
| Documented | Documented platform/API capability, not a product test |
| Experimental | Candidate implementation with incomplete evidence and no optimization permission |
| Diagnostics only | Detection/reporting is the most the policy allows; this does not establish successful detection |
| Unsupported | Outside target or explicitly prohibited; do not present it as working |

## Platform matrix

| Platform | Status | Validation and limits |
| --- | --- | --- |
| Windows 11 x64 | One host real-tested (diagnostics only) | Windows 11 Pro x64 build 26300. Validate representative serviced releases separately; individual providers and policies may vary. |
| Windows 10 x64, eligible supported LTSC/Enterprise build | Experimental | Check exact edition, build and Microsoft lifecycle against .NET 10 and Windows support; separately verify UI, DLL exports, providers and privilege behavior. Not a Stage 1 requirement |
| Windows 10 editions/builds without current security servicing | Unsupported | No runtime pinning or weakening controls to keep them working |
| Windows Arm64 (including x64 emulation), x86, Server, Linux, macOS, WSL | Unsupported | This is an x64 Windows client target only; SDK/runtime support elsewhere is not GameTune support |
| VM, Remote Desktop | Diagnostics only | Good for build or failure-path checks; synthetic or virtual hardware is not representative vendor telemetry or performance evidence |

Microsoft defines [.NET 10 supported OS versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) and [Windows client servicing](https://learn.microsoft.com/en-us/windows/release-health/supported-versions-windows-client) separately. Recheck both when publishing. An exact minimum Windows build is not certified yet.

## Read coverage and limits

| Configuration | Stage 1 policy | Limits / evidence required |
| --- | --- | --- |
| Ryzen / X3D / Threadripper; Core / Core Ultra | Diagnostics only | Model/basic counts from Windows; hybrid efficiency classes need topology API evidence; no inference of 3D cache topology, temperatures, throttle, power limits or clock stability |
| GeForce / Radeon / Arc / integrated GPU / multi-GPU | Diagnostics only | WMI display-controller and driver data may be incomplete; base `AdapterRAM` is 32-bit, so not authoritative on modern cards. Use a verified wider API for VRAM (e.g. DXGI dedicated memory, distinct from budget/usage); do not invent a VRAM value |
| MSI / ASUS / Gigabyte / ASRock / OEM mainboards | Diagnostics only | Model and BIOS strings may be OEM placeholders; not reliable for UEFI settings, ReBAR, Above 4G, flashing, or guessing PSU model |
| DDR4 / DDR5, XMP / EXPO | Diagnostics only | Exposed capacity/module fields are firmware-dependent; no Stage 1 verified profile, timings, MCLK/UCLK/FCLK or applied voltage |
| HDD / SATA SSD / NVMe | Diagnostics only | Windows inventory/free-space from accessible providers; free space is a volume measurement. SMART and temperature depend on driver/controller/bridge and access, not inferred from presence or status text |
| Network / displays / USB / peripherals | Diagnostics only | Local inventory where exposed. No inference of link quality, real refresh/VRR/HDR for every display path, polling rate or mechanical health; no external traffic required |
| Laptops / battery / hybrid graphics | Diagnostics only | Explicitly distinguish OEM, AC and battery limits; no desktop tuning defaults and no actuator capability by inference |
| Unknown model, unsupported provider or denied read | Diagnostics only | Keep usable partial results; mark unavailable and do not elevate or suggest an unsupported rule |

Primary API references: [processor topology](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-getlogicalprocessorinformationex), [WMI video controller](https://learn.microsoft.com/en-us/windows/win32/cimwin32prov/win32-videocontroller), [DXGI adapter description](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ns-dxgi-dxgi_adapter_desc), [Windows WMI](https://learn.microsoft.com/en-us/windows/win32/wmisdk/wmi-start-page), [display paths](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-querydisplayconfig).

## Evidence ledger

The 0.1.0 x64 preview was tested on the owner's Windows 11 Pro build 26300 host. The app read Ryzen 7 9800X3D (8 cores/16 logical processors), NVIDIA GeForce RTX 5070 with driver 32.0.16.2140, integrated Radeon graphics, MSI MAG X870 TOMAHAWK WIFI rev. 1.0, BIOS 1.A71 and 2 × 16 GiB DDR5. CIM reported 6000 MT/s for both DIMMs. The reported current desktop modes are 1920 × 1080 at 280 Hz and 1080 × 1920 at 144 Hz. These observations describe current inventory/settings. EXPO, timings, voltage, FCLK, refresh capability limits and long-term stability remain unverified.

Source coverage includes CPU model/counts, GPU model/driver/device status, physical memory and DIMM configuration, board/BIOS strings, current display modes, OS version/build, fixed-volume space and local adapter counts, plus a bounded events scan. Physical drive health, monitor model/VRR, and peripheral models remain outside the verified coverage.

Next hands-on coverage: Intel hybrid + iGPU/discrete laptop, AMD non-X3D / DDR4, multi-GPU or dual-display system, NVMe/SATA/HDD, standard user with restricted provider access. Record date, test ID, build/hash, edition/build, CPU/GPU/driver, available/unavailable fields, steps and pass/fail. Keep simulated, VM and physical rows distinct.

The Stage 2 compatibility matrix is deliberately synthetic: both fixture operations require the exact fixture platform/build/adapter, confirmed stability, and no conflict. One rule also requires powered operation. Missing or unknown prerequisite data rejects apply. This matrix grants no operation access to any of the physical hardware listed above.

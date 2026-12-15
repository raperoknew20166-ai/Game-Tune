#Requires -Version 7.0
<#
.SYNOPSIS
Measures Stage 1 using an audit-enabled, explicitly hash-pinned Release EXE.
.DESCRIPTION
Run in an interactive Windows session with the desktop reserved for this audit.
The harness launches the EXE but does not drive its UI. Follow the SCAN NOW and
CLOSE NOW prompts in the terminal or the per-run *.prompts.jsonl file under
artifacts/audit. Only the final warm launch is scanned.
AuditBuildSha256 must come from a build known to support GAMETUNE_AUDIT_DATA_DIR
and the audit-state.txt marker protocol; do not supply a pre-audit build's hash.
Use -ValidateOnly to check the sampler without launching the app.
#>
[CmdletBinding(DefaultParameterSetName = 'Measure')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Measure')]
    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$AuditBuildSha256,
    [Parameter(Mandatory, ParameterSetName = 'Validate')][switch]$ValidateOnly,
    [string]$ReleaseExe = 'artifacts/win-x64-0.1.1/GameTune.exe',
    [ValidateRange(1, 10)][int]$WarmLaunches = 1,
    [ValidateRange(2, 120)][int]$IdleSeconds = 5,
    [ValidateRange(40, 500)][int]$SampleMs = 100,
    [ValidateRange(100, 2000)][int]$NetworkMs = 250,
    [ValidateRange(15, 300)][int]$TimeoutSeconds = 90,
    [switch]$SecondaryMonitor
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell 7 on Windows.' }

# A private, unnamed job owns only our suspended launch and its descendants.
if (!('GameTuneAudit.Sampler' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GameTuneAudit {
    public sealed class Sampler : IDisposable {
        [StructLayout(LayoutKind.Sequential)] struct Startup {
            public uint cb;
            public IntPtr Reserved, Desktop, Title;
            public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
            public ushort Show, Reserved2Size;
            public IntPtr Reserved2, StdIn, StdOut, StdErr;
        }
        [StructLayout(LayoutKind.Sequential)] struct ProcessInfo {
            public IntPtr Process, Thread;
            public uint Pid, Tid;
        }
        [StructLayout(LayoutKind.Sequential)] public struct Io {
            public ulong Reads, Writes, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        }
        [StructLayout(LayoutKind.Sequential)] struct BasicAccounting {
            public long User, Kernel, PeriodUser, PeriodKernel;
            public uint Faults, Total, Active, Terminated;
        }
        [StructLayout(LayoutKind.Sequential)] struct Accounting {
            public BasicAccounting Basic;
            public Io Io;
        }
        [StructLayout(LayoutKind.Sequential)] struct BasicLimits {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinWs, MaxWs;
            public uint Active;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
        }
        [StructLayout(LayoutKind.Sequential)] struct Limits {
            public BasicLimits Basic;
            public Io Io;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }
        [StructLayout(LayoutKind.Sequential)] struct Memory {
            public uint Size, Faults;
            public UIntPtr PeakWs, Ws, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile, Private;
        }
        public sealed class Sample {
            public long Tick { get; set; }
            public double? AppCpuMs { get; set; }
            public double TreeCpuMs { get; set; }
            public Io? AppIo { get; set; }
            public Io TreeIo { get; set; }
            public ulong? AppWs { get; set; }
            public ulong? AppPrivate { get; set; }
            public ulong? TreeWs { get; set; }
            public ulong? TreePrivate { get; set; }
            public int Active { get; set; }
            public uint Total { get; set; }
            public int?[] NetworkRows { get; set; }
            public uint[] NetworkStatus { get; set; }
        }
        [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32", SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job, int cls, ref Limits value, int size);
        [DllImport("kernel32", SetLastError=true)] static extern bool QueryInformationJobObject(IntPtr job, int cls, out Accounting value, int size, IntPtr returned);
        [DllImport("kernel32", SetLastError=true)] static extern bool QueryInformationJobObject(IntPtr job, int cls, IntPtr value, int size, IntPtr returned);
        [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool CreateProcess(string image, StringBuilder args, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref Startup startup, out ProcessInfo info);
        [DllImport("kernel32", SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32", SetLastError=true)] static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool member);
        [DllImport("kernel32", SetLastError=true)] static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32", SetLastError=true)] static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32", SetLastError=true)] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32", SetLastError=true)] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32", SetLastError=true)] static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32", SetLastError=true)] static extern bool GetProcessTimes(IntPtr process, out long create, out long exit, out long kernel, out long user);
        [DllImport("kernel32", SetLastError=true)] static extern bool GetProcessIoCounters(IntPtr process, out Io io);
        [DllImport("kernel32", EntryPoint="K32GetProcessMemoryInfo", SetLastError=true)] static extern bool GetMemory(IntPtr process, ref Memory mem, uint size);
        [DllImport("iphlpapi")] static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, bool sort, int family, int kind, uint reserved);
        [DllImport("iphlpapi")] static extern uint GetExtendedUdpTable(IntPtr table, ref uint size, bool sort, int family, int kind, uint reserved);

        IntPtr job, root;
        Thread waiter;
        long exitTick;
        public uint Pid { get; private set; }
        public long StartTick { get; private set; }
        public long ExitTick { get { return Interlocked.Read(ref exitTick); } }
        public uint ExitCode {
            get { uint code; Check(GetExitCodeProcess(root, out code), "GetExitCodeProcess"); return code; }
        }

        static void Check(bool ok, string api) {
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), api);
        }

        public Sampler() {
            job = CreateJobObject(IntPtr.Zero, null);
            Check(job != IntPtr.Zero, "CreateJobObject");
            try {
                var limits = new Limits();
                limits.Basic.Flags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE; no breakaway flags.
                Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()), "SetInformationJobObject");
            } catch { Dispose(); throw; }
        }

        public void Launch(string exe, string cwd, string data, string bundle, string temp, bool secondaryMonitor) {
            var vars = new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
                vars[(string)item.Key] = (string)item.Value;
            vars["GAMETUNE_AUDIT_DATA_DIR"] = data;
            vars["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = bundle;
            vars["TEMP"] = vars["TMP"] = temp;
            var block = new StringBuilder();
            foreach (var item in vars) block.Append(item.Key).Append('=').Append(item.Value).Append('\0');
            IntPtr env = Marshal.StringToHGlobalUni(block.Append('\0').ToString());
            try {
                var startup = new Startup { cb = (uint)Marshal.SizeOf<Startup>() };
                var command = new StringBuilder("\"" + exe + "\"");
                if (secondaryMonitor) command.Append(" --audit-secondary");
                ProcessInfo info;
                StartTick = Stopwatch.GetTimestamp();
                // CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT. Fail without running app code if assignment fails.
                Check(CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, false, 0x404, env, cwd, ref startup, out info), "CreateProcessW");
                root = info.Process;
                Pid = info.Pid;
                try {
                    Check(AssignProcessToJobObject(job, root), "AssignProcessToJobObject");
                    waiter = new Thread(() => {
                        if (WaitForSingleObject(root, uint.MaxValue) == 0)
                            Interlocked.Exchange(ref exitTick, Stopwatch.GetTimestamp());
                    }) { IsBackground = true, Name = "GameTune exit observer" };
                    waiter.Start();
                    Check(ResumeThread(info.Thread) != uint.MaxValue, "ResumeThread");
                } catch { TerminateProcess(root, 1); throw; }
                finally { CloseHandle(info.Thread); }
            } finally { Marshal.FreeHGlobal(env); }
        }

        uint[] Members() {
            for (int cap = 16; cap <= 4096; cap *= 2) {
                int size = 8 + cap * IntPtr.Size;
                IntPtr p = Marshal.AllocHGlobal(size);
                try {
                    if (QueryInformationJobObject(job, 3, p, size, IntPtr.Zero)) {
                        int count = Marshal.ReadInt32(p, 4);
                        if (count < 0 || count > cap) throw new InvalidOperationException("Invalid job PID count.");
                        var ids = new uint[count];
                        for (int i = 0; i < count; i++) ids[i] = (uint)Marshal.ReadIntPtr(p, 8 + i * IntPtr.Size).ToInt64();
                        return ids;
                    }
                    int error = Marshal.GetLastWin32Error();
                    if (error != 234) throw new Win32Exception(error, "JobObjectBasicProcessIdList");
                } finally { Marshal.FreeHGlobal(p); }
            }
            throw new InvalidOperationException("Job PID list exceeded the audit limit.");
        }

        static int? Endpoints(bool tcp, bool ipv6, HashSet<uint> owners, out uint status) {
            // MIB_{TCP,UDP}{6,}ROW_OWNER_PID consists of DWORD fields and byte address arrays.
            int stride = tcp ? (ipv6 ? 56 : 24) : (ipv6 ? 28 : 12);
            int family = ipv6 ? 23 : 2;
            uint size = 4096;
            status = 122; // ERROR_INSUFFICIENT_BUFFER if bounded retries are exhausted.
            for (int attempt = 0; attempt < 4 && size >= 4 && size <= 16 * 1024 * 1024; attempt++) {
                uint capacity = size;
                IntPtr p = Marshal.AllocHGlobal((int)capacity);
                try {
                    status = tcp ? GetExtendedTcpTable(p, ref size, false, family, 5, 0)
                                 : GetExtendedUdpTable(p, ref size, false, family, 1, 0);
                    if (status == 122) continue;
                    if (status != 0) return null;
                    int count = Marshal.ReadInt32(p);
                    if (count < 0 || count > (capacity - 4) / stride) { status = 13; return null; }
                    int matches = 0;
                    for (int i = 0; i < count; i++) {
                        uint pid = unchecked((uint)Marshal.ReadInt32(p, (i + 1) * stride));
                        if (owners.Contains(pid)) matches++;
                    }
                    return matches;
                } finally { Marshal.FreeHGlobal(p); }
            }
            return null;
        }

        public Sample Read(bool network) {
            var s = new Sample { Tick = Stopwatch.GetTimestamp() };
            Accounting counts;
            Check(QueryInformationJobObject(job, 8, out counts, Marshal.SizeOf<Accounting>(), IntPtr.Zero), "JobObjectBasicAndIoAccountingInformation");
            s.TreeCpuMs = (counts.Basic.User + counts.Basic.Kernel) / 10000.0;
            s.TreeIo = counts.Io;
            s.Total = counts.Basic.Total;
            if (root != IntPtr.Zero) {
                long created, exit, kernel, user;
                Io io;
                if (GetProcessTimes(root, out created, out exit, out kernel, out user)) s.AppCpuMs = (kernel + user) / 10000.0;
                if (GetProcessIoCounters(root, out io)) s.AppIo = io;
            }
            var ids = Members();
            s.Active = ids.Length;
            var owners = new HashSet<uint>();
            var handles = new List<IntPtr>();
            ulong ws = 0, priv = 0;
            bool complete = ids.Length == counts.Basic.Active;
            try {
                foreach (var pid in ids) {
                    IntPtr process = pid == Pid ? root : OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
                    if (process == IntPtr.Zero) { complete = false; continue; }
                    if (pid != Pid) handles.Add(process);
                    bool isMember;
                    if (!IsProcessInJob(process, job, out isMember) || !isMember) { complete = false; continue; }
                    owners.Add(pid);
                    var mem = new Memory { Size = (uint)Marshal.SizeOf<Memory>() };
                    if (!GetMemory(process, ref mem, mem.Size)) { complete = false; continue; }
                    ws += mem.Ws.ToUInt64(); priv += mem.Private.ToUInt64();
                    if (pid == Pid) { s.AppWs = mem.Ws.ToUInt64(); s.AppPrivate = mem.Private.ToUInt64(); }
                }
                if (complete) { s.TreeWs = ws; s.TreePrivate = priv; }
                if (network) {
                    s.NetworkRows = new int?[4];
                    s.NetworkStatus = new uint[4];
                    if (owners.Count != ids.Length || ids.Length != counts.Basic.Active) {
                        for (int i = 0; i < 4; i++) s.NetworkStatus[i] = uint.MaxValue; // Job membership changed.
                    } else {
                        s.NetworkRows[0] = Endpoints(true, false, owners, out s.NetworkStatus[0]);
                        s.NetworkRows[1] = Endpoints(true, true, owners, out s.NetworkStatus[1]);
                        s.NetworkRows[2] = Endpoints(false, false, owners, out s.NetworkStatus[2]);
                        s.NetworkRows[3] = Endpoints(false, true, owners, out s.NetworkStatus[3]);
                    }
                }
            } finally { foreach (var handle in handles) CloseHandle(handle); }
            return s;
        }

        public void Dispose() {
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            if (waiter != null && waiter.IsAlive) waiter.Join();
            if (root != IntPtr.Zero) { CloseHandle(root); root = IntPtr.Zero; }
        }
    }
}
'@
}

function Get-ElapsedMs([long]$Start, [long]$End) {
    if ($Start -gt 0 -and $End -ge $Start) { [math]::Round(1000.0 * ($End - $Start) / $frequency, 3) }
}

function Read-Markers($Run) {
    if (![IO.File]::Exists($markerPath)) { return }
    try {
        $f = [IO.File]::Open($markerPath, 'Open', 'Read', 'ReadWrite')
        try {
            if ($f.Length -gt 65536) { throw 'Audit marker file exceeded 64 KiB.' }
            $reader = [IO.StreamReader]::new($f)
            $body = $reader.ReadToEnd()
        } finally { $f.Dispose() }
    } catch [IO.IOException] { return }
    $lines = $body -split "`n"
    for ($i = $Run.MarkerLine; $i -lt $lines.Count - 1; $i++) {
        $line = $lines[$i].Trim()
        $Run.MarkerLine++
        if ($line -match '^([0-9]+) ([0-9]+) (rendered|ready|scan-start|scan-completed|scan-cancelled|scan-failed|closing)$' -and
            [uint32]$Matches[1] -eq $Run.Native.Pid) {
            $tick = [long]$Matches[2]
            if ($tick -lt $Run.Native.StartTick -or $tick -gt [Diagnostics.Stopwatch]::GetTimestamp()) { throw 'Invalid audit marker timestamp.' }
            if (!$Run.Markers.Contains($Matches[3])) { $Run.Markers[$Matches[3]] = $tick }
        }
    }
}

function Add-Sample($Run) {
    $network = [Diagnostics.Stopwatch]::GetTimestamp() -ge $Run.NextNetwork
    $sample = $Run.Native.Read($network)
    $Run.Samples.Add($sample)
    if ($network) { $Run.NextNetwork = $sample.Tick + $networkTicks }
    Read-Markers $Run
    $nextTick = $sample.Tick + $sampleTicks
    $delay = [int][math]::Ceiling(1000.0 * ($nextTick - [Diagnostics.Stopwatch]::GetTimestamp()) / $frequency)
    if ($delay -gt 0) { Start-Sleep -Milliseconds $delay }
}

function Wait-Audit($Run, [scriptblock]$Condition, [string]$Stage, [switch]$AfterExit) {
    $deadline = [Diagnostics.Stopwatch]::GetTimestamp() + $TimeoutSeconds * $frequency
    do {
        Add-Sample $Run
        if (& $Condition $Run) { return }
        if (!$AfterExit -and $Run.Native.ExitTick -ne 0) { throw "GameTune exited before $Stage." }
    } while ([Diagnostics.Stopwatch]::GetTimestamp() -lt $deadline)
    throw "Timed out waiting for $Stage."
}

function Get-Delta($First, $Last, [string[]]$Fields) {
    if ($null -eq $First -or $null -eq $Last) { return }
    $delta = [ordered]@{}
    foreach ($field in $Fields) {
        if ($Last.$field -lt $First.$field) { return }
        $delta[$field] = $Last.$field - $First.$field
    }
    $delta
}

function Get-MemoryStats($Samples, [string]$Field) {
    $values = @($Samples | ForEach-Object { if ($null -ne $_.$Field) { $_.$Field / 1MB } })
    if (!$values.Count) { return @{ samples = 0; meanMiB = $null; peakMiB = $null } }
    $stats = $values | Measure-Object -Average -Maximum
    @{ samples = $values.Count; meanMiB = [math]::Round($stats.Average, 2); peakMiB = [math]::Round($stats.Maximum, 2) }
}

function Get-Phase($Run, [long]$Start, [long]$End) {
    if ($Start -le 0 -or $End -lt $Start) { return }
    $samples = @($Run.Samples | Where-Object { $_.Tick -ge $Start -and $_.Tick -le $End })
    $before = $Run.Samples | Where-Object { $_.Tick -le $Start } | Select-Object -Last 1
    $after = $Run.Samples | Where-Object { $_.Tick -ge $End } | Select-Object -First 1
    if (!$before -and $Start -eq $Run.Native.StartTick) {
        $before = [GameTuneAudit.Sampler+Sample]::new()
        $before.Tick = $Start
        $before.AppCpuMs = 0
        $before.AppIo = [GameTuneAudit.Sampler+Io]::new()
    }
    $cpu = $io = $null
    if ($before -and $after -and $after.Tick -gt $before.Tick) {
        $wall = Get-ElapsedMs $before.Tick $after.Tick
        $appCpu = if ($null -ne $before.AppCpuMs -and $null -ne $after.AppCpuMs -and $after.AppCpuMs -ge $before.AppCpuMs) {
            $after.AppCpuMs - $before.AppCpuMs
        }
        $treeCpu = if ($after.TreeCpuMs -ge $before.TreeCpuMs) { $after.TreeCpuMs - $before.TreeCpuMs }
        $cpu = [ordered]@{
            windowMs = $wall; preRollMs = Get-ElapsedMs $before.Tick $Start; postRollMs = Get-ElapsedMs $End $after.Tick
            appCpuMs = $appCpu; treeCpuMs = $treeCpu
            appPctOfLogicalCpu = if ($null -ne $appCpu) { [math]::Round(100.0 * $appCpu / $wall, 3) }
            treePctOfLogicalCpu = if ($null -ne $treeCpu) { [math]::Round(100.0 * $treeCpu / $wall, 3) }
            appPctOfHost = if ($null -ne $appCpu) { [math]::Round(100.0 * $appCpu / ($wall * $logicalCpu), 4) }
            treePctOfHost = if ($null -ne $treeCpu) { [math]::Round(100.0 * $treeCpu / ($wall * $logicalCpu), 4) }
        }
        $io = [ordered]@{ app = Get-Delta $before.AppIo $after.AppIo $ioFields; tree = Get-Delta $before.TreeIo $after.TreeIo $ioFields }
    }
    $network = [ordered]@{}
    $polls = @($samples | Where-Object { $null -ne $_.NetworkRows })
    for ($i = 0; $i -lt $networkNames.Count; $i++) {
        $rows = @($polls | ForEach-Object { if ($null -ne $_.NetworkRows[$i]) { $_.NetworkRows[$i] } })
        $network[$networkNames[$i]] = @{
            attempted = $polls.Count; valid = $rows.Count
            pollsWithRows = if ($rows.Count) { @($rows | Where-Object { $_ -gt 0 }).Count }
            maxRows = if ($rows.Count) { ($rows | Measure-Object -Maximum).Maximum }
            unavailableCodes = @($polls | ForEach-Object { $_.NetworkStatus[$i] } | Where-Object { $_ -ne 0 } | Sort-Object -Unique)
        }
    }
    [ordered]@{
        wallMs = Get-ElapsedMs $Start $End; samples = $samples.Count; cpu = $cpu; processIo = $io; network = $network
        peakActiveProcesses = if ($samples.Count) { ($samples | Measure-Object -Property Active -Maximum).Maximum }
        appWorkingSet = Get-MemoryStats $samples 'AppWs'; appPrivate = Get-MemoryStats $samples 'AppPrivate'
        treeWorkingSet = Get-MemoryStats $samples 'TreeWs'; treePrivate = Get-MemoryStats $samples 'TreePrivate'
    }
}

function Get-IsolatedFiles {
    $files = [ordered]@{}
    foreach ($name in @('history.sqlite3', 'history.sqlite3-wal', 'history.sqlite3-shm', 'history.sqlite3-journal')) {
        $entry = [IO.FileInfo]::new((Join-Path $dataDir $name))
        $files[$name] = if ($entry.Exists) { $entry.Length }
    }
    $files
}

function Write-Prompt([int]$Launch, [string]$Action, [string]$Message) {
    $record = [ordered]@{ utc = [DateTime]::UtcNow.ToString('o'); launch = $Launch; action = $Action; message = $Message }
    [IO.File]::AppendAllText($promptLog, ($record | ConvertTo-Json -Compress) + "`n")
    Write-Host $Message
}

function Measure-Launch([int]$Index, [bool]$DoScan) {
    if (Get-Process -Name GameTune -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
        throw 'This GameTune release is already running. No audit EXE was launched.'
    }
    $kind = if ($Index -eq 0) { 'scoped-cold' } else { 'warm' }
    $run = @{
        Native = [GameTuneAudit.Sampler]::new(); Samples = [Collections.Generic.List[GameTuneAudit.Sampler+Sample]]::new()
        Markers = [ordered]@{}; MarkerLine = 0; NextNetwork = 0L
    }
    $result = [ordered]@{ launch = $Index + 1; kind = $kind; status = 'incomplete'; beforeFiles = $null; afterFiles = $null }
    $idleStart = $idleEnd = 0L
    $result.beforeFiles = Get-IsolatedFiles
    try {
        Write-Prompt ($Index + 1) 'launch' "Launch $($Index + 1)/$($WarmLaunches + 1) ($kind). Leave the window untouched until prompted."
        $run.Native.Launch($exe, [IO.Path]::GetDirectoryName($exe), $dataDir, $bundleDir, $tempDir, $SecondaryMonitor.IsPresent)
        Wait-Audit $run { param($r) $r.Markers.Contains('rendered') -and $r.Markers.Contains('ready') } 'first render and inventory readiness'
        Wait-Audit $run { param($r) $r.Samples[$r.Samples.Count - 1].Tick -ge $r.Markers['ready'] + $frequency } 'one-second idle settle'
        $idleStart = $run.Samples[$run.Samples.Count - 1].Tick
        Wait-Audit $run { param($r) $r.Samples[$r.Samples.Count - 1].Tick -ge $idleStart + $IdleSeconds * $frequency } 'idle sample window'
        $idleEnd = $run.Samples[$run.Samples.Count - 1].Tick
        if ($DoScan) {
            if ($run.Markers.Contains('scan-start')) { throw 'A scan started before the idle window finished.' }
            Write-Prompt ($Index + 1) 'scan-now' 'SCAN NOW: click the large action on the GameTune home page once. Do not close yet.'
            Wait-Audit $run { param($r) $r.Markers.Contains('scan-start') } 'manual scan start'
            Wait-Audit $run { param($r) $r.Markers.Contains('scan-completed') -or $r.Markers.Contains('scan-cancelled') -or $r.Markers.Contains('scan-failed') } 'manual scan end'
        }
        if ($run.Markers.Contains('scan-start') -and (!$DoScan -or $run.Markers['scan-start'] -lt $idleEnd)) {
            throw 'Unexpected scan overlapped the launch or idle measurements.'
        }
        Write-Prompt ($Index + 1) 'close-now' "CLOSE NOW: use the close control on GameTune launch $($Index + 1)."
        Wait-Audit $run { param($r) $r.Native.ExitTick -ne 0 } 'graceful process exit' -AfterExit
        $exit = $run.Native.ExitTick
        Wait-Audit $run { param($r) $r.Samples[$r.Samples.Count - 1].Tick -ge $exit + 3 * $frequency } 'three-second leftover observation' -AfterExit
        if (!$run.Markers.Contains('closing') -or $run.Native.ExitCode -ne 0) { throw 'No clean close was verified.' }
        if ($DoScan -and !$run.Markers.Contains('scan-completed')) { throw 'The manual scan did not complete successfully.' }
        $result.status = 'complete'
    } catch {
        $result.error = $_.Exception.Message
        Write-Warning $result.error
    } finally {
        try {
            $exit = $run.Native.ExitTick
            $result.exitCode = if ($exit) { $run.Native.ExitCode }
            $result.renderMs = Get-ElapsedMs $run.Native.StartTick $run.Markers['rendered']
            $result.readyMs = Get-ElapsedMs $run.Native.StartTick $run.Markers['ready']
            $result.closeMs = Get-ElapsedMs $run.Markers['closing'] $exit
            $post = @($run.Samples | Where-Object { $exit -gt 0 -and $_.Tick -ge $exit })
            $result.leftoverProcesses = if ($post.Count) { [ordered]@{
                firstCount = $post[0].Active; firstMsAfterExit = Get-ElapsedMs $exit $post[0].Tick
                peakCount = ($post | Measure-Object -Property Active -Maximum).Maximum
                finalCount = $post[-1].Active; finalMsAfterExit = Get-ElapsedMs $exit $post[-1].Tick
                waitCompleted = ($post[-1].Tick -ge $exit + 3 * $frequency)
            } }
            $result.cleanupNeeded = if ($run.Native.Pid) {
                try { $run.Native.Read($false).Active -gt 0 } catch { $null }
            }
        } finally { $run.Native.Dispose() }
    }
    $scanEnd = $run.Markers.Keys | Where-Object { $_ -in @('scan-completed', 'scan-cancelled', 'scan-failed') } | Select-Object -First 1
    $result.scanStatus = $scanEnd
    $result.markersMs = [ordered]@{}
    foreach ($name in $run.Markers.Keys) { $result.markersMs[$name] = Get-ElapsedMs $run.Native.StartTick $run.Markers[$name] }
    $result.treeProcessesStarted = if ($run.Samples.Count) { $run.Samples[$run.Samples.Count - 1].Total }
    $result.phases = [ordered]@{
        startup = Get-Phase $run $run.Native.StartTick $run.Markers['ready']
        idle = Get-Phase $run $idleStart $idleEnd
        scan = if ($scanEnd) { Get-Phase $run $run.Markers['scan-start'] $run.Markers[$scanEnd] }
        closing = Get-Phase $run $run.Markers['closing'] $exit
        postExit = if ($post.Count) { Get-Phase $run $exit $post[-1].Tick }
    }
    $result.afterFiles = Get-IsolatedFiles
    return $result
}

function New-PlainDirectory([string]$Path) {
    $dir = [IO.Directory]::CreateDirectory($Path)
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'An audit directory is a reparse point.' }
    $dir.FullName
}

function Assert-AuditDataDirectory([string]$Path) {
    # Match the application's audit-path checks before it could select the regular store.
    $root = [IO.Path]::GetPathRoot($Path)
    if ($root -notmatch '^[A-Za-z]:\\$' -or [IO.DriveInfo]::new($root).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'The audit data directory must be on a local fixed drive.'
    }
    for ($dir = [IO.DirectoryInfo]::new($Path); $null -ne $dir; $dir = $dir.Parent) {
        if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Every ancestor of the audit data directory must exist and be a real directory.'
        }
    }
}

$frequency = [Diagnostics.Stopwatch]::Frequency
$sampleTicks = [long][math]::Ceiling($frequency * $SampleMs / 1000.0)
$networkTicks = [long][math]::Ceiling($frequency * $NetworkMs / 1000.0)
$logicalCpu = [Environment]::ProcessorCount
$ioFields = @('Reads', 'Writes', 'OtherOps', 'ReadBytes', 'WriteBytes', 'OtherBytes')
$networkNames = @('tcp4', 'tcp6', 'udp4', 'udp6')
if ($ValidateOnly) {
    $native = [GameTuneAudit.Sampler]::new()
    try {
        $first = $native.Read($true)
        if ($first.Active -ne 0 -or $first.Total -ne 0 -or $first.TreeCpuMs -ne 0 -or
            $first.TreeIo.ReadBytes -ne 0 -or $first.NetworkRows.Count -ne 4 -or
            @($first.NetworkRows | Where-Object { $null -ne $_ -and $_ -ne 0 }).Count -ne 0) {
            throw 'Empty job self-check failed.'
        }
        $fixture = [GameTuneAudit.Sampler+Sample]::new()
        $fixture.Tick = $first.Tick + $frequency
        $fixture.TreeCpuMs = 250
        $fixture.TreeWs = 4MB
        $fixture.NetworkRows = [Nullable[int][]]@(0, 2, $null, 1)
        $fixture.NetworkStatus = [uint32[]]@(0, 0, 5, 0)
        $phase = Get-Phase @{ Native = $native; Samples = @($first, $fixture) } $first.Tick $fixture.Tick
        if ($phase.wallMs -ne 1000 -or $phase.cpu.treePctOfLogicalCpu -ne 25 -or $null -ne $phase.cpu.appCpuMs -or
            $phase.treeWorkingSet.peakMiB -ne 4 -or $phase.network.tcp6.maxRows -ne 2 -or $phase.network.tcp4.maxRows -ne 0 -or
            5 -notin $phase.network.udp4.unavailableCodes -or $null -ne $phase.processIo.app) {
            throw 'Synthetic phase-summary self-check failed.'
        }
        [ordered]@{ emptyJob = 'pass'; syntheticPhaseSummary = 'pass'; nativeNetworkStatus = $first.NetworkStatus } | ConvertTo-Json
    } finally { $native.Dispose() }
    return
}

if (![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    throw 'An interactive Windows desktop is required.'
}
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = New-PlainDirectory (Join-Path $repo 'artifacts')
$exe = [IO.Path]::GetFullPath($ReleaseExe, $repo)
$releaseDir = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($exe))
if ([IO.Path]::GetDirectoryName($releaseDir.FullName) -ne $artifacts -or $releaseDir.Name -notmatch '^win-x64(?:-[0-9][0-9a-z.-]*)?$' -or
    [IO.Path]::GetFileName($exe) -ne 'GameTune.exe') {
    throw 'ReleaseExe must be GameTune.exe directly inside artifacts/win-x64 or a versioned artifacts/win-x64-* release directory.'
}
$releaseFile = [IO.FileInfo]::new($exe)
if (!$releaseFile.Exists -or ($releaseDir.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ($releaseFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Release EXE is missing or uses a reparse point.' }
$audit = New-PlainDirectory (Join-Path $artifacts 'audit')
$id = [guid]::NewGuid().ToString('N')
$scratch = Join-Path $audit ".measure-$id"
$output = Join-Path $audit ("measurement-{0}-{1}.json" -f [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'), $id.Substring(0, 8))
$promptLog = [IO.Path]::ChangeExtension($output, '.prompts.jsonl')
$report = [ordered]@{
    formatVersion = 1; measuredUtc = [DateTime]::UtcNow.ToString('o'); executableSha256 = $AuditBuildSha256.ToLowerInvariant()
    releasePath = "artifacts/$($releaseDir.Name)/GameTune.exe"; osBuild = [Environment]::OSVersion.Version.ToString(); logicalCpu = $logicalCpu
    secondaryMonitor = $SecondaryMonitor.IsPresent
    sampleTargetMs = $SampleMs; endpointMinimumPollSpacingMs = $NetworkMs; idleTargetSeconds = $IdleSeconds; warmLaunchesRequested = $WarmLaunches
    scope = [ordered]@{
        cold = 'Fresh audit data, temp and single-file native bundle extraction directories. OS/file caches are not flushed; hashing can warm the executable.'
        warm = 'New app process with the same isolated directories; no reboot, OS cache control or system setting changes.'
        startup = 'Before CreateProcessW to WPF ContentRendered / auto-inventory ready audit markers. Render is not physical screen presentation.'
        cpu = 'App and private job CPU time; percentages are phase averages over the bracketing sample interval. Host denominator uses logical processors available to the harness.'
        ram = 'Sampled working set and private committed bytes. Tree sums can count shared pages more than once; incomplete tree memory samples are omitted.'
        io = 'Windows process/job transfer counters, not disk-only. Includes audit marker writes and may include file, pipe, device or network I/O. Work outside the job is not counted.'
        diskOnly = 'Unavailable: no disk ETW trace. Isolated SQLite file sizes are logical file-size evidence, not transferred bytes; null means absent.'
        network = 'PID-filtered IPv4/IPv6 TCP and UDP owner-table row counts, not packets or bytes. Misses transient/brokered activity; no addresses retained. Null max means unavailable or no poll. Codes are Win32 status, except 4294967295 means incomplete job membership.'
        close = 'Closing marker to dedicated waiter observing the root process exit. Leftovers are sampled before the private job is cleaned up.'
    }
    launches = [Collections.Generic.List[object]]::new()
}

$imageLock = $null
$ownedScratch = $false
try {
    # Keep the same on-disk image pinned through launch and relaunch; rebuilding must wait.
    $imageLock = [IO.File]::Open($exe, 'Open', 'Read', 'Read')
    if ((Get-FileHash -InputStream $imageLock -Algorithm SHA256).Hash -ne $AuditBuildSha256) { throw 'Release EXE does not match the trusted audit build hash.' }
    if (Test-Path -LiteralPath $scratch) { throw 'Unique audit scratch path already exists.' }
    $scratch = New-PlainDirectory $scratch
    $ownedScratch = $true
    $dataDir = New-PlainDirectory (Join-Path $scratch 'data')
    Assert-AuditDataDirectory $dataDir
    $bundleDir = New-PlainDirectory (Join-Path $scratch 'bundle')
    $tempDir = New-PlainDirectory (Join-Path $scratch 'tmp')
    $markerPath = Join-Path $dataDir 'audit-state.txt'
    Write-Host "Prompt log: $promptLog"
    for ($i = 0; $i -le $WarmLaunches; $i++) {
        $row = Measure-Launch $i ($i -eq $WarmLaunches)
        $report.launches.Add($row)
        $report | ConvertTo-Json -Depth 12 | Set-Content -Encoding utf8 -LiteralPath $output
        if ($row.status -ne 'complete') {
            Write-Prompt ($i + 1) 'stopped' 'Audit stopped after an incomplete launch.'
            throw "Audit stopped after an incomplete launch. Partial evidence: $output"
        }
    }
    Write-Prompt ($WarmLaunches + 1) 'complete' 'Both the final launch and leftover observation are complete. The desktop is free.'
    Write-Host "Audit results: $output"
} finally {
    if ($imageLock) { $imageLock.Dispose() }
    $candidate = [IO.Path]::GetFullPath($scratch)
    if ($ownedScratch -and [IO.Path]::GetDirectoryName($candidate) -eq $audit -and [IO.Path]::GetFileName($candidate) -eq ".measure-$id" -and
        (Test-Path -LiteralPath $candidate -PathType Container)) {
        $dir = Get-Item -LiteralPath $candidate -Force
        if (!($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Remove-Item -LiteralPath $candidate -Recurse -Force }
    }
}

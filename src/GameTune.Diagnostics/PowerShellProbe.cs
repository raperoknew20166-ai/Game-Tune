using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace GameTune.Diagnostics;

internal static class PowerShellProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    internal enum Kind { Cpu, Gpu, Disk, Platform, Events }

    internal static async Task<JsonDocument> ReadAsync(Kind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var output = await ProbeProcess.ReadAsync(CreateStartInfo(kind), Timeout, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 8 });
    }

    internal static ProcessStartInfo CreateStartInfo(Kind kind)
    {
        // Only fixed, assembly-owned commands and Windows inbox modules can run here.
        var source = Preamble + "\n" + (kind switch
        {
            Kind.Cpu => Cim + "\n" + Cpu,
            Kind.Gpu => Cim + "\n" + Gpu,
            Kind.Disk => Cim + "\n" + Disk,
            Kind.Platform => Cim + "\n" + Platform,
            Kind.Events => Events,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }) + "\n[Console]::Out.WriteLine((ConvertTo-Json -InputObject $data -Depth 3 -Compress))";

        var home = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        var start = new ProcessStartInfo(Path.Combine(home, "powershell.exe")) { WorkingDirectory = home };
        start.Environment["PSModulePath"] = Path.Combine(home, "Modules");
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(source)) })
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    private const string Preamble = """
        if ([Console]::ReadLine() -cne 'GO') { exit 1 }
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $WarningPreference = 'SilentlyContinue'
        $PSModuleAutoLoadingPreference = 'None'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        Import-Module -Name "$PSHOME\Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1"
        """;

    private const string Cim = """
        Import-Module -Name "$PSHOME\Modules\CimCmdlets\CimCmdlets.psd1"
        function Limit-Text([string] $value, [int] $length) {
            if ($value.Length -le $length) { return $value }
            return $null
        }
        """;

    private const string Cpu = """
        $data = @(Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 6 -Query 'SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor' |
            Select-Object -First 16 | ForEach-Object {
                @{ name = (Limit-Text $_.Name 128); cores = $_.NumberOfCores; threads = $_.NumberOfLogicalProcessors }
            })
        """;

    private const string Gpu = """
        $data = @(Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 6 -Query 'SELECT Name, DriverVersion, ConfigManagerErrorCode FROM Win32_VideoController' |
            Select-Object -First 16 | ForEach-Object {
                @{ name = (Limit-Text $_.Name 128); driver = (Limit-Text $_.DriverVersion 32); errorCode = $_.ConfigManagerErrorCode }
            })
        """;

    private const string Disk = """
        $systemVolume = [IO.Path]::GetPathRoot([Environment]::SystemDirectory).TrimEnd('\')
        $data = @(Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 6 -Query 'SELECT DeviceID, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3' |
            Select-Object -First 26 | ForEach-Object {
                if ($null -ne $_.Size -and $null -ne $_.FreeSpace) {
                    $isSystem = $null
                    if ($_.DeviceID -match '^[A-Za-z]:$') { $isSystem = $_.DeviceID -eq $systemVolume }
                    @{ system = $isSystem; size = $_.Size; free = $_.FreeSpace }
                }
            })
        """;

    private const string Platform = """
        $boards = @(try {
            Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 3 -Query 'SELECT Manufacturer, Product, Model, Version FROM Win32_BaseBoard' |
                Select-Object -First 4 | ForEach-Object {
                    @{ maker = (Limit-Text $_.Manufacturer 128); product = (Limit-Text $_.Product 128);
                       model = (Limit-Text $_.Model 128); version = (Limit-Text $_.Version 64) }
                }
        } catch {})
        $firmware = @(try {
            Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 3 -Query 'SELECT Manufacturer, SMBIOSBIOSVersion, SMBIOSMajorVersion, SMBIOSMinorVersion FROM Win32_BIOS' |
                Select-Object -First 4 | ForEach-Object {
                    @{ maker = (Limit-Text $_.Manufacturer 128); version = (Limit-Text $_.SMBIOSBIOSVersion 64);
                       smbiosMajor = $_.SMBIOSMajorVersion; smbiosMinor = $_.SMBIOSMinorVersion }
                }
        } catch {})
        $memory = @(try {
            Get-CimInstance -Namespace 'root\cimv2' -OperationTimeoutSec 3 -Query 'SELECT Capacity, Manufacturer, PartNumber, SMBIOSMemoryType, ConfiguredClockSpeed FROM Win32_PhysicalMemory' |
                Select-Object -First 64 | ForEach-Object {
                    @{ size = $_.Capacity; maker = (Limit-Text $_.Manufacturer 96); part = (Limit-Text $_.PartNumber 96);
                       type = $_.SMBIOSMemoryType; rate = $_.ConfiguredClockSpeed }
                }
        } catch {})
        $data = @{ board = $boards; bios = $firmware; memory = $memory }
        """;

    private const string Events = """
        $end = [DateTime]::UtcNow
        $format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"
        $culture = [Globalization.CultureInfo]::InvariantCulture
        $fromUtc = $end.AddDays(-7).ToString($format, $culture)
        $throughUtc = $end.ToString($format, $culture)
        function Count-Events([string] $provider, [string] $ids) {
            $xpath = "*[System[Provider[@Name='$provider'] and ($ids) and TimeCreated[@SystemTime >= '$fromUtc' and @SystemTime <= '$throughUtc']]]"
            try {
                $query = [System.Diagnostics.Eventing.Reader.EventLogQuery]::new('System', 'LogName', $xpath)
                $query.ReverseDirection = $true
                $reader = [System.Diagnostics.Eventing.Reader.EventLogReader]::new($query)
                try {
                    $count = 0
                    while ($count -lt 100) {
                        $record = $reader.ReadEvent()
                        if ($null -eq $record) { break }
                        $record.Dispose()
                        $count++
                    }
                    return $count
                } finally { $reader.Dispose() }
            } catch { return $null }
        }
        $data = @{
            unexpected_shutdowns  = (Count-Events 'Microsoft-Windows-Kernel-Power' 'EventID=41')
            hardware_error_events = (Count-Events 'Microsoft-Windows-WHEA-Logger' 'EventID=1 or EventID=17 or EventID=18 or EventID=19 or EventID=20')
            disk_error_events      = (Count-Events 'disk' 'EventID=7')
            disk_io_events         = (Count-Events 'disk' 'EventID=51 or EventID=153')
            display_reset_events   = (Count-Events 'Display' 'EventID=4101')
            memory_pressure_events = (Count-Events 'Microsoft-Windows-Resource-Exhaustion-Detector' 'EventID=2004')
        }
        """;
}

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameTune.Tuning;

namespace GameTune.Hardware;

public enum MemoryKind { Unknown, Ddr4, Ddr5 }

public sealed record MemoryModule(string Slot, string Bank, string Manufacturer, string PartNumber, double CapacityGb,
    int SpeedMts, int ConfiguredMts, MemoryKind Kind, int VoltageMv)
{
    /// <summary>Канал (A, B…) по подписи банка или слота. null — не удалось понять.</summary>
    public string? Channel => Inventory.ChannelOf(Bank, Slot);
    public MemoryRating? Rating => MemoryPartDecoder.Decode(PartNumber);
    /// <summary>Номинальная скорость профиля XMP/EXPO, если её удалось понять по маркировке, иначе из SPD.</summary>
    public int RatedMts => Rating?.Mts ?? SpeedMts;
}

public sealed record InstalledDriver(string DeviceClass, string Name, string Manufacturer, string Version, DateTime? Date);

public sealed record HardwareProfile(
    string BoardVendor, string BoardModel, string BiosVendor, string BiosVersion, DateTime? BiosDate,
    string CpuName, int Cores, int Threads,
    IReadOnlyList<MemoryModule> Memory, int MemorySlots,
    bool? BitLockerOn, bool? SecureBoot, bool? TpmReady,
    string? GpuName, double? GpuPowerLimitW, bool? ResizableBar,
    string? AmdChipsetVersion, string? IntelChipsetVersion,
    IReadOnlyList<InstalledDriver> Drivers)
{
    public BoardVendor Vendor => Inventory.VendorOf(BoardVendor);
    /// <summary>Модель без кода в скобках: «MAG X870 TOMAHAWK WIFI (MS-7E51)» → «MAG X870 TOMAHAWK WIFI».</summary>
    public string CleanBoardModel => Regex.Replace(BoardModel, @"\s*\((MS-[0-9A-Z]+|rev[^)]*)\)", "", RegexOptions.IgnoreCase).Trim();
    public MemoryKind MemoryKind => Memory.Select(m => m.Kind).FirstOrDefault(k => k != MemoryKind.Unknown);
}

public enum BoardVendor { Unknown, Msi, Asus, Gigabyte, Asrock, Other }

/// <summary>Сведения о плате, BIOS, процессоре, памяти и защите — одним запросом к WMI/CIM.</summary>
public static partial class Inventory
{
    public static async Task<HardwareProfile> ReadAsync(CancellationToken cancellationToken)
    {
        const string script = """
            function d($x){ if($x){ try { ([Management.ManagementDateTimeConverter]::ToDateTime($x)).ToString('yyyy-MM-dd') } catch { ([datetime]$x).ToString('yyyy-MM-dd') } } else { $null } }
            $b=Get-CimInstance Win32_BaseBoard; $bios=Get-CimInstance Win32_BIOS; $cpu=@(Get-CimInstance Win32_Processor)[0]
            $mem=@(Get-CimInstance Win32_PhysicalMemory | ForEach-Object { [pscustomobject]@{ slot=[string]$_.DeviceLocator; bank=[string]$_.BankLabel;
                mf=[string]$_.Manufacturer; pn=([string]$_.PartNumber).Trim(); cap=[double]$_.Capacity; sp=[int]$_.Speed; cs=[int]$_.ConfiguredClockSpeed;
                ty=[int]$_.SMBIOSMemoryType; mv=[int]$_.ConfiguredVoltage } })
            $slots=(@(Get-CimInstance Win32_PhysicalMemoryArray) | Measure-Object -Property MemoryDevices -Sum).Sum
            $bl=$null; try { $v=Get-CimInstance -Namespace root/CIMV2/Security/MicrosoftVolumeEncryption -ClassName Win32_EncryptableVolume -Filter "DriveLetter='$($env:SystemDrive)'" -ErrorAction Stop; if($v){ $bl=([int]$v.ProtectionStatus -eq 1) } } catch {}
            $sb=$null; try { $sb=[bool](Confirm-SecureBootUEFI -ErrorAction Stop) } catch {}
            $tpm=$null; try { $t=Get-Tpm -ErrorAction Stop; $tpm=[bool]($t.TpmPresent -and $t.TpmReady) } catch {}
            function app($name){ foreach($k in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'){
                $a=Get-ItemProperty $k -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like $name } | Select-Object -First 1; if($a){ return [string]$a.DisplayVersion } }; $null }
            $drv=@(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass='NET' OR DeviceClass='MEDIA' OR DeviceClass='BLUETOOTH' OR DeviceClass='SYSTEM'" |
                Where-Object { $_.DeviceName -and $_.DriverVersion -and $_.Manufacturer -notlike 'Microsoft*' -and $_.Manufacturer -ne '(Standard system devices)' } |
                ForEach-Object { [pscustomobject]@{ c=[string]$_.DeviceClass; n=[string]$_.DeviceName; m=[string]$_.Manufacturer; v=[string]$_.DriverVersion; d=(d $_.DriverDate) } })
            [pscustomobject]@{ bm=[string]$b.Manufacturer; bp=[string]$b.Product; bv=[string]$bios.Manufacturer; bver=[string]$bios.SMBIOSBIOSVersion; bd=(d $bios.ReleaseDate);
              cpu=([string]$cpu.Name).Trim(); cores=[int]$cpu.NumberOfCores; threads=[int]$cpu.NumberOfLogicalProcessors; mem=$mem; slots=[int]$slots;
              bl=$bl; sb=$sb; tpm=$tpm; amd=(app 'AMD Chipset Software*'); intel=(app 'Intel(R) Chipset Device Software*'); drv=$drv } | ConvertTo-Json -Compress -Depth 4
            """;
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Output.Trim().Length == 0)
            throw new InvalidOperationException(result.Error.Trim().Split('\n').FirstOrDefault() ?? "Hardware inventory failed.");
        var profile = Parse(result.Output.Trim());
        var gpu = NvidiaFacts.Read();
        return profile with { GpuName = gpu?.Name, GpuPowerLimitW = gpu?.PowerLimitW, ResizableBar = gpu?.ResizableBar };
    }

    public static HardwareProfile Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var r = document.RootElement;
        var memory = Array(r, "mem").Select(m => new MemoryModule(
            Str(m, "slot"), Str(m, "bank"), Str(m, "mf").Trim(), Str(m, "pn").Trim(),
            Num(m, "cap") / 1073741824.0, (int)Num(m, "sp"), (int)Num(m, "cs"),
            (int)Num(m, "ty") switch { 26 => MemoryKind.Ddr4, 34 => MemoryKind.Ddr5, _ => MemoryKind.Unknown },
            (int)Num(m, "mv"))).ToArray();
        var drivers = Array(r, "drv").Select(d => new InstalledDriver(Str(d, "c"), Str(d, "n"), Str(d, "m"), Str(d, "v"),
            DateTime.TryParse(Str(d, "d"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null)).ToArray();
        return new HardwareProfile(
            Str(r, "bm").Trim(), Str(r, "bp").Trim(), Str(r, "bv").Trim(), Str(r, "bver").Trim(),
            DateTime.TryParse(Str(r, "bd"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var biosDate) ? biosDate : null,
            Str(r, "cpu"), (int)Num(r, "cores"), (int)Num(r, "threads"),
            memory, (int)Num(r, "slots"),
            Bool(r, "bl"), Bool(r, "sb"), Bool(r, "tpm"),
            null, null, null,
            NullIfEmpty(Str(r, "amd")), NullIfEmpty(Str(r, "intel")),
            drivers);
    }

    public static BoardVendor VendorOf(string manufacturer) => manufacturer.ToUpperInvariant() switch
    {
        var m when m.Contains("MICRO-STAR") || m.StartsWith("MSI") => BoardVendor.Msi,
        var m when m.Contains("ASUSTEK") || m.StartsWith("ASUS") => BoardVendor.Asus,
        var m when m.Contains("GIGABYTE") => BoardVendor.Gigabyte,
        var m when m.Contains("ASROCK") => BoardVendor.Asrock,
        "" => BoardVendor.Unknown,
        _ => BoardVendor.Other,
    };

    /// <summary>«P0 CHANNEL A» / «Controller0-ChannelB-DIMM1» / «DIMM_A2» → «A» / «B» / «A».</summary>
    public static string? ChannelOf(string bank, string slot)
    {
        foreach (var text in new[] { bank, slot })
            if (ChannelWord().Match(text) is { Success: true } m)
                return m.Groups[1].Value.ToUpperInvariant();
        return SlotLetter().Match(slot) is { Success: true } s ? s.Groups[1].Value.ToUpperInvariant() : null;
    }

    [GeneratedRegex(@"CHANNEL\s*([A-H])\b", RegexOptions.IgnoreCase)] private static partial Regex ChannelWord();
    [GeneratedRegex(@"DIMM[\s_-]*([A-H])\d", RegexOptions.IgnoreCase)] private static partial Regex SlotLetter();

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().ToArray(),
            JsonValueKind.Object => [v],
            _ => [],
        } : [];

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    private static string? NullIfEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Видеокарта NVIDIA через NVML: штатный лимит мощности и включён ли Resizable BAR (по размеру окна BAR1).</summary>
public static class NvidiaFacts
{
    public sealed record Facts(string Name, double? PowerLimitW, bool? ResizableBar);

    public static Facts? Read()
    {
        try
        {
            if (nvmlInit_v2() != 0)
                return null;
            try
            {
                if (nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0)
                    return null;
                var buffer = new byte[96];
                var name = nvmlDeviceGetName(device, buffer, (uint)buffer.Length) == 0 ? System.Text.Encoding.ASCII.GetString(buffer).TrimEnd('\0') : "NVIDIA GPU";
                double? power = nvmlDeviceGetPowerManagementDefaultLimit(device, out var mw) == 0 ? mw / 1000.0 : null;
                // Без Resizable BAR окно BAR1 — 256 МБ; с ним — почти весь объём видеопамяти.
                bool? rebar = nvmlDeviceGetBAR1MemoryInfo(device, out var bar) == 0 ? bar.Total > 300UL * 1024 * 1024 : null;
                return new Facts(name, power, rebar);
            }
            finally
            {
                nvmlShutdown();
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bar1 { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlShutdown();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetBAR1MemoryInfo(IntPtr device, out Bar1 bar1);
}

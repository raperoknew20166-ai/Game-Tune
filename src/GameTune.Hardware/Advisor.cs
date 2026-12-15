using System.Globalization;
using System.Text.RegularExpressions;

namespace GameTune.Hardware;

public enum AdviceLevel { Critical, Warning, Recommended, Optional, Info, Ok }
public enum AdviceArea { Bios, Memory, Power }

/// <summary>Совет: ключ текста (Adv.{Key}.Title / .Text в Strings.json), уровень и подстановки для текста.</summary>
public sealed record HardwareAdvice(string Key, AdviceArea Area, AdviceLevel Level, IReadOnlyList<string> Args, string? Link = null);

public enum Platform { Unknown, Am5, Am4, Intel12To14, IntelCoreUltra, IntelOther }

/// <summary>Советы по BIOS, памяти и питанию для конкретного железа. Чистая логика без Windows — покрыта тестами.</summary>
public static partial class Advisor
{
    public static Platform PlatformOf(HardwareProfile p)
    {
        var cpu = p.CpuName;
        if (cpu.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
        {
            if (p.MemoryKind == MemoryKind.Ddr5 || RyzenAm5().IsMatch(cpu))
                return Platform.Am5;
            return Platform.Am4;
        }
        if (IntelRaptor().IsMatch(cpu))
            return Platform.Intel12To14;
        if (cpu.Contains("Core(TM) Ultra", StringComparison.OrdinalIgnoreCase) || cpu.Contains("Core Ultra", StringComparison.OrdinalIgnoreCase))
            return Platform.IntelCoreUltra;
        return cpu.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? Platform.IntelOther : Platform.Unknown;
    }

    public static bool IsX3D(string cpu) => cpu.Contains("X3D", StringComparison.OrdinalIgnoreCase);
    public static bool IsDualCcdX3D(string cpu) => DualX3D().IsMatch(cpu);
    public static bool IsIntel13Or14(string cpu) => Intel1314().IsMatch(cpu);

    public static IReadOnlyList<HardwareAdvice> Evaluate(HardwareProfile p, BiosCheck? bios)
    {
        var list = new List<HardwareAdvice>();
        var platform = PlatformOf(p);
        var vendor = p.Vendor;
        var vendorMenu = vendor switch
        {
            BoardVendor.Msi => "msi",
            BoardVendor.Asus => "asus",
            BoardVendor.Gigabyte => "gigabyte",
            BoardVendor.Asrock => "asrock",
            _ => "other",
        };

        // ───── BIOS ─────
        if (bios is { Latest: { } latest, UpToDate: false })
            list.Add(new("BiosUpdate", AdviceArea.Bios, AdviceLevel.Recommended,
                [p.BiosVersion, latest.Version, Date(latest.Released), bios.NewerCount.ToString(CultureInfo.InvariantCulture)], bios.SupportPage));
        else if (bios is { UpToDate: true, Latest: { } current })
            list.Add(new("BiosLatest", AdviceArea.Bios, AdviceLevel.Ok, [p.BiosVersion, Date(current.Released)]));
        else if (p.BiosDate is { } date && (DateTime.Today - date).TotalDays > 300)
            list.Add(new("BiosOld", AdviceArea.Bios, AdviceLevel.Recommended, [p.BiosVersion, Date(date)], VendorSupport.SupportPage(vendor, p.CleanBoardModel)));
        else if (bios is null)
            list.Add(new("BiosCheckSite", AdviceArea.Bios, AdviceLevel.Info, [p.BiosVersion, Date(p.BiosDate)], VendorSupport.SupportPage(vendor, p.CleanBoardModel)));

        if (p.BitLockerOn == true)
            list.Add(new("BitLocker", AdviceArea.Bios, AdviceLevel.Warning, []));

        if (IsIntel13Or14(p.CpuName))
            list.Add(new("IntelVmin", AdviceArea.Bios, AdviceLevel.Critical, [], "https://community.intel.com/t5/Processors/Intel-Core-13th-and-14th-Gen-Vmin-Shift-Instabilty-Update-New/m-p/1686948"));
        if (platform == Platform.Am5)
            list.Add(new("Am5Agesa", AdviceArea.Bios, AdviceLevel.Info, []));

        if (p.ResizableBar == false)
            list.Add(new("RebarOff", AdviceArea.Bios, AdviceLevel.Recommended, [vendorMenu]));
        else if (p.ResizableBar == true)
            list.Add(new("RebarOn", AdviceArea.Bios, AdviceLevel.Ok, []));

        if (p.SecureBoot == false)
            list.Add(new("SecureBootOff", AdviceArea.Bios, AdviceLevel.Optional, []));
        if (p.TpmReady == false)
            list.Add(new("TpmOff", AdviceArea.Bios, AdviceLevel.Optional, [platform is Platform.Am5 or Platform.Am4 ? "fTPM" : "PTT"]));

        if (IsDualCcdX3D(p.CpuName))
            list.Add(new("X3dDual", AdviceArea.Bios, AdviceLevel.Recommended, []));
        if (IsX3D(p.CpuName))
            list.Add(new("X3dTuning", AdviceArea.Bios, AdviceLevel.Optional, []));
        else if (platform == Platform.Am5)
            list.Add(new("PboCurve", AdviceArea.Bios, AdviceLevel.Optional, []));

        if (platform is Platform.Am5 or Platform.Am4 && p.AmdChipsetVersion is null)
            list.Add(new("AmdChipsetMissing", AdviceArea.Bios, AdviceLevel.Recommended, [], "https://www.amd.com/en/support/download/drivers.html"));

        // ───── Память ─────
        var modules = p.Memory.Where(m => m.CapacityGb > 0).ToArray();
        if (modules.Length > 0)
        {
            var profileName = platform is Platform.Am5 or Platform.Am4 ? "EXPO" : "XMP";
            if (p.MemoryKind == MemoryKind.Ddr4 && profileName == "EXPO")
                profileName = "XMP / DOCP";
            var configured = modules.Min(m => m.ConfiguredMts);
            var rated = modules.Min(m => m.RatedMts);
            if (rated > 0 && configured > 0 && configured + 200 < rated)
                list.Add(new("MemProfileOff", AdviceArea.Memory, AdviceLevel.Recommended,
                    [configured.ToString(CultureInfo.InvariantCulture), rated.ToString(CultureInfo.InvariantCulture), profileName, vendorMenu]));
            else if (rated > 0 && configured >= rated - 200 && modules.Any(m => m.Rating is not null))
                list.Add(new("MemProfileOn", AdviceArea.Memory, AdviceLevel.Ok, [configured.ToString(CultureInfo.InvariantCulture), profileName]));
            else if (configured > 0 && modules.All(m => m.Rating is null) &&
                     (p.MemoryKind == MemoryKind.Ddr5 && configured <= 5600 || p.MemoryKind == MemoryKind.Ddr4 && configured <= 2666))
                list.Add(new("MemProfileUnknown", AdviceArea.Memory, AdviceLevel.Optional, [configured.ToString(CultureInfo.InvariantCulture), profileName]));

            var channels = modules.Select(m => m.Channel).ToArray();
            if (modules.Length >= 2 && channels.All(c => c is not null) && channels.Distinct().Count() == 1)
                list.Add(new("MemSingleChannel", AdviceArea.Memory, AdviceLevel.Critical, [channels[0]!]));
            else if (modules.Length == 1)
                list.Add(new("MemOneStick", AdviceArea.Memory, AdviceLevel.Warning, []));

            if (modules.Select(m => m.PartNumber).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                list.Add(new("MemMixed", AdviceArea.Memory, AdviceLevel.Warning, []));

            if (modules.Length == 4 && p.MemoryKind == MemoryKind.Ddr5)
                list.Add(new("MemFourDdr5", AdviceArea.Memory, AdviceLevel.Warning, [configured.ToString(CultureInfo.InvariantCulture)]));

            switch (platform)
            {
                case Platform.Am5:
                    list.Add(new("MemAm5Sweet", AdviceArea.Memory, AdviceLevel.Info, []));
                    if (configured > 6400)
                        list.Add(new("MemAm5Above", AdviceArea.Memory, AdviceLevel.Info, [configured.ToString(CultureInfo.InvariantCulture)]));
                    list.Add(new("MemContextRestore", AdviceArea.Memory, AdviceLevel.Optional, [vendorMenu]));
                    break;
                case Platform.Am4 when p.MemoryKind == MemoryKind.Ddr4:
                    list.Add(new("MemAm4Sweet", AdviceArea.Memory, AdviceLevel.Info, []));
                    break;
                case Platform.Intel12To14 or Platform.IntelCoreUltra when p.MemoryKind == MemoryKind.Ddr5:
                    list.Add(new("MemIntelDdr5", AdviceArea.Memory, AdviceLevel.Info, []));
                    break;
            }
            list.Add(new("MemTuning", AdviceArea.Memory, AdviceLevel.Optional, []));
        }

        // ───── Питание ─────
        var cpuWatts = CpuPackageWatts(p.CpuName);
        if (p.GpuPowerLimitW is { } gpuWatts && cpuWatts is { } cpu)
        {
            var psu = RecommendedPsu(gpuWatts, cpu);
            list.Add(new("Psu", AdviceArea.Power, AdviceLevel.Info,
                [Math.Round(gpuWatts).ToString(CultureInfo.InvariantCulture), cpu.ToString(CultureInfo.InvariantCulture), psu.ToString(CultureInfo.InvariantCulture)]));
        }
        if (p.GpuName is { } gpu && Rtx4050HighPower().IsMatch(gpu))
            list.Add(new("Connector12V", AdviceArea.Power, AdviceLevel.Warning, []));
        if (platform is Platform.Am5 or Platform.Am4)
            list.Add(new("PowerPlanAmd", AdviceArea.Power, AdviceLevel.Info, []));
        if (IsIntel13Or14(p.CpuName))
            list.Add(new("PowerIntelDefaults", AdviceArea.Power, AdviceLevel.Warning, []));
        list.Add(new("CStates", AdviceArea.Power, AdviceLevel.Info, []));

        return list;
    }

    /// <summary>
    /// Запас по блоку питания: видеокарта + процессор + 100 Вт на плату, память, диски и вентиляторы, плюс 25 % на пики.
    /// Округляем вверх до 50 Вт. Для RTX 5070 (250 Вт) и 9800X3D (162 Вт) получается 650 Вт — как советует NVIDIA.
    /// </summary>
    public static int RecommendedPsu(double gpuWatts, int cpuWatts)
    {
        var raw = (gpuWatts + cpuWatts + 100) * 1.25;
        return (int)(Math.Ceiling(raw / 50) * 50);
    }

    /// <summary>Пиковая мощность процессора (PPT у AMD, PL2 у Intel) для популярных моделей. null — неизвестно.</summary>
    public static int? CpuPackageWatts(string cpu)
    {
        var c = cpu.ToUpperInvariant();
        if (c.Contains("RYZEN"))
        {
            // PPT = 1,35 × TDP: 170 Вт → 230, 120 Вт → 162, 105 Вт → 142, 65 Вт → 88.
            if (c.Contains("X3D")) return 162;
            if (Regex.IsMatch(c, @"\b(7950X|9950X|7900X)\b")) return 230;
            if (Regex.IsMatch(c, @"\b9900X\b")) return 162;
            if (Regex.IsMatch(c, @"\b(7700X|7600X|5950X|5900X|5800X)\b")) return 142;
            return 88; // 9700X, 9600X, 7600, 7700, 8700G и другие 65-ваттные
        }
        if (Regex.IsMatch(c, @"I[79]-1[34]\d{3}K")) return 253;
        if (Regex.IsMatch(c, @"I5-1[34]\d{3}K")) return 181;
        if (Regex.IsMatch(c, @"I[79]-1[234]\d{3}")) return 219;
        if (Regex.IsMatch(c, @"I[35]-1[234]\d{3}")) return 148;
        if (c.Contains("ULTRA 9")) return 250;
        if (c.Contains("ULTRA 7")) return 250;
        if (c.Contains("ULTRA 5")) return 159;
        return null;
    }

    private static string Date(DateTime? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?";

    [GeneratedRegex(@"Ryzen\s+\d\s+[789]\d{3}", RegexOptions.IgnoreCase)] private static partial Regex RyzenAm5();
    [GeneratedRegex(@"i[3579]-1[234]\d{3}", RegexOptions.IgnoreCase)] private static partial Regex IntelRaptor();
    [GeneratedRegex(@"i[579]-1[34]\d{3}", RegexOptions.IgnoreCase)] private static partial Regex Intel1314();
    [GeneratedRegex(@"\b(79[05]0|99[05]0)X3D\b", RegexOptions.IgnoreCase)] private static partial Regex DualX3D();
    [GeneratedRegex(@"RTX\s*(40[789]0|50[789]0)", RegexOptions.IgnoreCase)] private static partial Regex Rtx4050HighPower();
}

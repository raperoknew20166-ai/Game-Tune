using System.Globalization;
using System.Text.RegularExpressions;

namespace GameTune.Hardware;

/// <summary>Скорость и CAS-латентность, записанные в маркировке модуля (это профиль XMP/EXPO, а не JEDEC).</summary>
public sealed record MemoryRating(int Mts, int? Cl, string Brand);

/// <summary>
/// Расшифровка маркировки популярных комплектов. Windows сообщает только текущую частоту и базовую JEDEC,
/// а частоту профиля XMP/EXPO производитель пишет прямо в номере детали.
/// </summary>
public static partial class MemoryPartDecoder
{
    public static MemoryRating? Decode(string part)
    {
        var p = part.Trim().ToUpperInvariant();
        if (p.Length < 6)
            return null;
        Match m;
        // Kingston FURY: KF560C30BBE-16 (DDR5-6000 CL30), KF432C16BB/8 (DDR4-3200 CL16)
        if ((m = Kingston().Match(p)).Success)
            return new(Hundreds(m.Groups[1].Value), Int(m.Groups[2].Value), "Kingston FURY");
        // Kingston ValueRAM: KVR56U46BS8-16 (JEDEC DDR5-5600 CL46)
        if ((m = KingstonValue().Match(p)).Success)
            return new(Hundreds(m.Groups[1].Value), Int(m.Groups[2].Value), "Kingston");
        // G.Skill: F5-6000J3038F16G, F4-3600C16-16GTZNC
        if ((m = Gskill().Match(p)).Success)
            return new(Int(m.Groups[1].Value)!.Value, Int(m.Groups[2].Value), "G.Skill");
        // Corsair: CMK32GX5M2B6000C30, CMK16GX4M2B3200C16
        if ((m = Corsair().Match(p)).Success)
            return new(Int(m.Groups[1].Value)!.Value, Int(m.Groups[2].Value), "Corsair");
        // TeamGroup: FF3D532G6000HC30DC01, CTCED532G6000HC38ADC01
        if ((m = Team().Match(p)).Success)
            return new(Int(m.Groups[1].Value)!.Value, Int(m.Groups[2].Value), "TeamGroup");
        // ADATA XPG: AX5U6000C3016G-DCLARBK, AX4U360016G18I-...
        if ((m = Adata().Match(p)).Success)
            return new(Int(m.Groups[1].Value)!.Value, m.Groups[2].Success ? Int(m.Groups[2].Value) : null, "ADATA");
        // Crucial: CP16G60C36U5B (Pro 6000 CL36), CT16G56C46U5 (JEDEC 5600), BL16G32C16U4B (Ballistix 3200)
        if ((m = Crucial().Match(p)).Success)
            return new(Hundreds(m.Groups[1].Value), Int(m.Groups[2].Value), "Crucial");
        // Patriot Viper: PVV532G600C36K (6000 CL36), PVS416G320C6K (3200 CL16 → "C6"?) — берём только 3-значную скорость
        if ((m = Patriot().Match(p)).Success)
            return new(Int(m.Groups[1].Value)!.Value * 10, Int(m.Groups[2].Value), "Patriot");
        return null;
    }

    private static int Hundreds(string twoDigits) => int.Parse(twoDigits, CultureInfo.InvariantCulture) * 100;
    private static int? Int(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    [GeneratedRegex(@"^KF[45](\d{2})C(\d{2})")] private static partial Regex Kingston();
    [GeneratedRegex(@"^KVR(\d{2})[US](\d{2})")] private static partial Regex KingstonValue();
    [GeneratedRegex(@"^F[45]-(\d{4})[A-Z]?C?(\d{2})")] private static partial Regex Gskill();
    [GeneratedRegex(@"^CM[A-Z0-9]*X[45]M\d[A-Z]?(\d{4})C(\d{2})")] private static partial Regex Corsair();
    [GeneratedRegex(@"\d{2}G(\d{4})HC(\d{2})")] private static partial Regex Team();
    [GeneratedRegex(@"^AX[45]U(\d{4})(?:C(\d{2}))?")] private static partial Regex Adata();
    [GeneratedRegex(@"^(?:CP|CT|BL)\d+G(\d{2})C(\d{2})")] private static partial Regex Crucial();
    [GeneratedRegex(@"^PV[A-Z]?[45]\d+G(\d{3})C(\d{2})")] private static partial Regex Patriot();
}

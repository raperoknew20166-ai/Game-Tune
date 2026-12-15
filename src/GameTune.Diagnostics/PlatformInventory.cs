using System.Text.Json;
using static GameTune.Diagnostics.ProbeJson;

namespace GameTune.Diagnostics;

internal static class PlatformInventory
{
    private const ulong GiB = 1UL << 30;

    internal static HardwareRow[] Parse(JsonElement platform)
    {
        var rows = new List<HardwareRow>(3);
        var boards = Entries(Property(platform, "board"), 4).Select(row =>
        {
            var model = DeviceText(row, "product") ?? DeviceText(row, "model");
            var revision = DeviceText(row, "version", 64);
            return model is null ? null : Join(DeviceText(row, "maker"), model, revision is null ? null : $"(rev {revision})");
        });
        Add("board", boards);

        var firmware = Entries(Property(platform, "bios"), 4).ToArray();
        Add("bios", firmware.Select(row => DeviceText(row, "version", 64) is { } version
            ? Join(DeviceText(row, "maker"), version) : null));

        // SMBIOS 3.1+ explicitly defines the configured field in MT/s, despite its WMI name.
        var reportsTransfers = firmware.Length > 0 && firmware.All(row =>
            Int(row, "smbiosMajor") is >= 3 and < 255 and var major &&
            Int(row, "smbiosMinor") is >= 0 and < 255 and var minor && (major > 3 || minor >= 1));
        var modules = new List<(ulong Bytes, string? Type, int? Rate, string? Model)>();
        foreach (var row in Entries(Property(platform, "memory"), 64))
        {
            if (UInt64(row, "size") is not ulong bytes || bytes is 0 or ulong.MaxValue)
                continue;

            var typeCode = Int(row, "type");
            if (typeCode == 0x1F) // Logical non-volatile device; not installed physical RAM.
                continue;

            var model = Join(DeviceText(row, "maker", 96), DeviceText(row, "part", 96, allowPartNumberSlash: true));
            var rate = reportsTransfers && Int(row, "rate") is > 0 and < ushort.MaxValue and var configured
                ? configured : (int?)null;
            modules.Add((bytes, MemoryType(typeCode), rate, model.Length == 0 ? null : model));
        }

        var groups = modules.GroupBy(module => module)
            .OrderByDescending(group => group.Key.Bytes)
            .ThenBy(group => group.Key.Type, StringComparer.Ordinal)
            .ThenByDescending(group => group.Key.Rate)
            .ThenBy(group => group.Key.Model, StringComparer.Ordinal)
            .Select(group =>
            {
                var (bytes, type, rate, model) = group.Key;
                var capacity = $"{group.Count()} x {bytes / (double)GiB:0.##} GiB";
                return Join(capacity, type, rate.HasValue ? $"@ {rate} MT/s" : null, model is null ? null : $"({model})");
            });
        Add("ram_modules", groups);
        return rows.ToArray();

        void Add(string key, IEnumerable<string?> values)
        {
            var value = string.Join("; ", values.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase));
            if (value.Length != 0)
                rows.Add(new HardwareRow(key, value));
        }
    }

    private static string Join(params string?[] parts) => string.Join(' ', parts.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase));

    // Memory type values are from SMBIOS Type 17, not the legacy WMI MemoryType enumeration.
    private static string? MemoryType(int? type) => type switch
    {
        0x0F => "SDRAM",
        0x12 => "DDR",
        0x13 => "DDR2",
        0x14 => "DDR2 FB-DIMM",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => null
    };
}

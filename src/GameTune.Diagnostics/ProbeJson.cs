using System.Globalization;
using System.Text.Json;

namespace GameTune.Diagnostics;

internal static class ProbeJson
{
    private static readonly HashSet<string> PlaceholderText = new(StringComparer.OrdinalIgnoreCase)
    {
        "To Be Filled By O.E.M.", "To Be Filled By OEM", "Default string", "Not Specified", "Not Available",
        "Unknown", "Unknown Processor", "Unknown Device", "Unknown Adapter", "None", "N/A", "OEM",
        "Not Applicable", "Unspecified", "System Manufacturer", "System Product Name", "System Version",
        "Base Board Manufacturer", "Base Board Product Name", "Base Board Version"
    };

    internal static JsonElement Property(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    internal static IEnumerable<JsonElement> Entries(JsonElement array, int max) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Take(max) : [];

    internal static int? Int(JsonElement row, string key)
    {
        var value = Property(row, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    internal static ulong? UInt64(JsonElement row, string key)
    {
        var value = Property(row, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var number) ? number : null;
    }

    internal static string? DeviceText(JsonElement row, string key, int maxLength = 128, bool allowPartNumberSlash = false)
    {
        var value = Property(row, key);
        if (value.ValueKind != JsonValueKind.String)
            return null;

        string? raw;
        try { raw = value.GetString(); }
        catch (InvalidOperationException) { return null; } // Invalid UTF-8 or an unpaired JSON surrogate.
        var text = raw?.Trim();
        if (text is not { Length: > 0 } || text.Length > maxLength || PlaceholderText.Contains(text) ||
            !text.Any(char.IsLetterOrDigit) || raw!.Any(ch => char.IsControl(ch) ||
                char.GetUnicodeCategory(ch) == UnicodeCategory.Format || ch is '\\' or '@'))
            return null;

        if (text.Contains('/'))
        {
            var parts = text.Split('/');
            if (!allowPartNumberSlash || parts.Length != 2 || parts.Any(part => part.Length == 0 ||
                !part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
                return null;
        }

        return text;
    }
}

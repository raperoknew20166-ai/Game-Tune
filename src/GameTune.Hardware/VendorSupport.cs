using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTune.Hardware;

public sealed record VendorFile(string Category, string Title, string Version, DateTime? Released, Uri Url, long SizeBytes, string? Sha256, string? Os, string? Notes);

public enum DriverStatus { UpToDate, UpdateAvailable, Unknown, NotInstalled }

public sealed record BoardDriverCheck(VendorFile File, string? InstalledVersion, DriverStatus Status);

public sealed record BiosCheck(string Current, DateTime? CurrentDate, VendorFile? Latest, int NewerCount, bool? UpToDate, string SupportPage);

/// <summary>
/// Официальный сайт производителя платы. У MSI есть открытый JSON с BIOS и драйверами для каждой модели;
/// у ASUS, Gigabyte и ASRock такого нет — для них GameTune открывает страницу поддержки именно этой модели.
/// </summary>
public static partial class VendorSupport
{
    private const string MsiApi = "https://www.msi.com/api/v1/product/support/panel";

    public static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) GameTune/0.4");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>«MAG X870 TOMAHAWK WIFI» → «MAG-X870-TOMAHAWK-WIFI» (так модель называется в адресах msi.com).</summary>
    public static string MsiSlug(string model) =>
        Regex.Replace(Regex.Replace(model.Trim(), @"\s*\(.*?\)", ""), @"[\s/]+", "-");

    public static string SupportPage(BoardVendor vendor, string model)
    {
        var clean = Regex.Replace(model.Trim(), @"\s*\(.*?\)", "");
        var query = Uri.EscapeDataString(clean);
        return vendor switch
        {
            BoardVendor.Msi => $"https://www.msi.com/Motherboard/{MsiSlug(clean)}/support",
            BoardVendor.Asus => $"https://www.asus.com/searchresult?searchType=support&searchKey={query}",
            BoardVendor.Gigabyte => $"https://www.gigabyte.com/Search?kw={query}",
            BoardVendor.Asrock => $"https://www.asrock.com/support/index.asp?cat=BIOS&Model={query}",
            _ => $"https://www.bing.com/search?q={query}+BIOS+support",
        };
    }

    public static async Task<IReadOnlyList<VendorFile>> MsiFilesAsync(HttpClient client, string model, string type, CancellationToken cancellationToken)
    {
        var url = $"{MsiApi}?product={Uri.EscapeDataString(MsiSlug(model))}&type={type}";
        var json = await client.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        return ParseMsi(json);
    }

    /// <summary>Разбор ответа MSI: result.downloads — словарь «категория → список файлов».</summary>
    public static IReadOnlyList<VendorFile> ParseMsi(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object)
            return [];
        var files = new List<VendorFile>();
        foreach (var category in downloads.EnumerateObject())
        {
            if (category.Value.ValueKind != JsonValueKind.Array || category.Name is "type_title" or "os")
                continue;
            foreach (var item in category.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var link = Text(item, "download_url");
                if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out var uri) || !IsMsiHost(uri))
                    continue;
                var released = DateTime.TryParse(Text(item, "download_release"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateTime?)null;
                var sha = Text(item, "download_sha256") is { } raw && ShaPattern().Match(raw) is { Success: true } m ? m.Value.ToUpperInvariant() : null;
                var title = Text(item, "download_title") is { Length: > 0 } t ? t : category.Name;
                files.Add(new VendorFile(category.Name, title, Text(item, "download_version") ?? "", released, uri,
                    item.TryGetProperty("download_size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : 0,
                    sha, Text(item, "os"), Strip(Text(item, "download_description"))));
            }
        }
        return files;
    }

    public static bool IsMsiHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && (uri.Host.Equals("msi.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".msi.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Сравнение BIOS. Windows показывает версию MSI как «1.A3» или «A.93», а сайт — «7E51v1A3».
    /// Сравниваем по хвосту версии, а если формат незнаком — по дате выпуска.
    /// </summary>
    public static BiosCheck CompareBios(HardwareProfile profile, IReadOnlyList<VendorFile> bios)
    {
        var page = SupportPage(profile.Vendor, profile.CleanBoardModel);
        var ordered = bios.Where(b => b.Released is not null).OrderByDescending(b => b.Released).ThenByDescending(b => b.Version, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0)
            return new BiosCheck(profile.BiosVersion, profile.BiosDate, null, 0, null, page);
        var current = Normalize(profile.BiosVersion);
        var index = Array.FindIndex(ordered, b => Normalize(VersionTail(b.Version)) == current || Normalize(b.Version).EndsWith(current, StringComparison.Ordinal) && current.Length >= 3);
        int newer;
        if (index >= 0)
            newer = index;
        else if (profile.BiosDate is { } date)
            newer = ordered.Count(b => b.Released > date.AddDays(3)); // BIOS собирают за пару дней до публикации
        else
            return new BiosCheck(profile.BiosVersion, profile.BiosDate, ordered[0], 0, null, page);
        return new BiosCheck(profile.BiosVersion, profile.BiosDate, ordered[0], newer, newer == 0, page);
    }

    /// <summary>«7E51v1A94» → «1A94».</summary>
    private static string VersionTail(string version)
    {
        var v = version.IndexOf('v', StringComparison.OrdinalIgnoreCase);
        return v >= 0 && v < version.Length - 1 ? version[(v + 1)..] : version;
    }

    private static string Normalize(string version) => new(version.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>Драйверы платы с сайта против установленных. Сравниваем, только когда понятно, что с чем.</summary>
    public static IReadOnlyList<BoardDriverCheck> CompareDrivers(HardwareProfile profile, IReadOnlyList<VendorFile> drivers, int? windowsBuild = null)
    {
        var windows11 = (windowsBuild ?? Environment.OSVersion.Version.Build) >= 22000;
        // Для каждой категории и названия берём самую свежую запись под нашу Windows.
        var latest = drivers
            .Where(d => d.Os is null || d.Os.Contains(windows11 ? "Win11" : "Win10", StringComparison.OrdinalIgnoreCase))
            .GroupBy(d => d.Category + "|" + d.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(d => d.Released).First())
            .ToArray();
        return latest.Select(file =>
        {
            var installed = InstalledFor(profile, file);
            var status = installed switch
            {
                null when Kind(file) is not null => DriverStatus.NotInstalled,
                null => DriverStatus.Unknown,
                _ when TryVersion(file.Version, out var vendor) && TryVersion(installed, out var local) =>
                    vendor > local ? DriverStatus.UpdateAvailable : DriverStatus.UpToDate,
                _ => DriverStatus.Unknown,
            };
            return new BoardDriverCheck(file, installed, status);
        }).OrderBy(c => c.Status switch { DriverStatus.UpdateAvailable => 0, DriverStatus.NotInstalled => 1, DriverStatus.Unknown => 2, _ => 3 })
          .ThenBy(c => c.File.Category).ToArray();
    }

    private static string? Kind(VendorFile file)
    {
        var text = (file.Category + " " + file.Title).ToUpperInvariant();
        if (text.Contains("CHIPSET")) return "chipset";
        if (text.Contains("AUDIO")) return "audio";
        if (text.Contains("BLUETOOTH")) return "bluetooth";
        if (text.Contains("WIFI") || text.Contains("WI-FI") || text.Contains("WLAN") || text.Contains("WIRELESS")) return "wifi";
        if (text.Contains("LAN")) return "lan";
        return null;
    }

    private static string? InstalledFor(HardwareProfile profile, VendorFile file)
    {
        var title = file.Title.ToUpperInvariant();
        bool From(InstalledDriver d) => title.Contains("REALTEK") ? d.Manufacturer.Contains("Realtek", StringComparison.OrdinalIgnoreCase)
            : title.Contains("INTEL") ? d.Manufacturer.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            : title.Contains("MEDIATEK") ? d.Manufacturer.Contains("MediaTek", StringComparison.OrdinalIgnoreCase)
            : title.Contains("QUALCOMM") ? d.Manufacturer.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)
            : true;
        static bool Wireless(InstalledDriver d) => Regex.IsMatch(d.Name, "Wi-?Fi|Wireless|802\\.11|WLAN", RegexOptions.IgnoreCase);
        return Kind(file) switch
        {
            "chipset" when title.Contains("AMD") => profile.AmdChipsetVersion,
            "chipset" when title.Contains("INTEL") => profile.IntelChipsetVersion,
            "chipset" => profile.AmdChipsetVersion ?? profile.IntelChipsetVersion,
            "audio" => profile.Drivers.FirstOrDefault(d => d.DeviceClass.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) && From(d))?.Version,
            "lan" => profile.Drivers.FirstOrDefault(d => d.DeviceClass.Equals("NET", StringComparison.OrdinalIgnoreCase) && !Wireless(d) && From(d))?.Version,
            "wifi" => profile.Drivers.FirstOrDefault(d => d.DeviceClass.Equals("NET", StringComparison.OrdinalIgnoreCase) && Wireless(d) && From(d))?.Version,
            "bluetooth" => profile.Drivers.FirstOrDefault(d => d.DeviceClass.Equals("BLUETOOTH", StringComparison.OrdinalIgnoreCase) && From(d))?.Version,
            _ => null,
        };
    }

    /// <summary>Версии вида 8.03.25.247 или 6.0.9733.1. «V9733» или «25.10.36» против «31.0.24033.1003» не сравниваем.</summary>
    private static bool TryVersion(string text, out Version version)
    {
        version = new Version();
        var match = Regex.Match(text, @"\d+(\.\d+){1,3}");
        return match.Success && match.Value.Split('.').Length >= 3 && Version.TryParse(match.Value, out version!);
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    private static string? Strip(string? html) =>
        html is null ? null : WebUtilityDecode(Regex.Replace(Regex.Replace(html, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase), "<[^>]+>", "")).Trim();

    private static string WebUtilityDecode(string text) => System.Net.WebUtility.HtmlDecode(text);

    [GeneratedRegex("[0-9A-Fa-f]{64}")] private static partial Regex ShaPattern();
}

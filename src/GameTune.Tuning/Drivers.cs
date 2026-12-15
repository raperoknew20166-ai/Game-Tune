using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTune.Tuning;

public enum GpuVendor { Nvidia, Amd, Intel, Other }

public sealed record GpuInfo(string Name, GpuVendor Vendor, string RawDriverVersion, string PnpId)
{
    /// <summary>Версия в привычном виде: 576.80 для NVIDIA, иначе как в Windows.</summary>
    public string DisplayVersion => Vendor == GpuVendor.Nvidia ? NvidiaDrivers.ToNvidiaVersion(RawDriverVersion) ?? RawDriverVersion : RawDriverVersion;
}

public sealed record SystemGpus(IReadOnlyList<GpuInfo> Gpus, bool IsNotebook, int WindowsBuild);

public sealed record NvidiaDriverOffer(string Name, string Version, string ReleaseDate, Uri DownloadUrl, string SizeText, string? DetailsUrl);

public sealed record WuDriver(string Id, string Title, string DriverClass, string Manufacturer, string Model, string Date, long SizeBytes);

public sealed record WuInstallResult(string Id, string Title, bool Success, int ResultCode);

public static class GpuDetector
{
    private static readonly int[] NotebookChassis = [8, 9, 10, 11, 12, 14, 18, 21, 30, 31, 32];

    public static async Task<SystemGpus> DetectAsync(CancellationToken cancellationToken)
    {
        const string script = "$g=@(Get-CimInstance Win32_VideoController | ForEach-Object { [pscustomobject]@{ n=[string]$_.Name; v=[string]$_.DriverVersion; " +
                              "p=[string]$_.PNPDeviceID; c=[string]$_.AdapterCompatibility } });" +
                              "$ch=@((Get-CimInstance Win32_SystemEnclosure).ChassisTypes | ForEach-Object { [int]$_ });" +
                              "[pscustomobject]@{ g=$g; ch=$ch; b=[int][Environment]::OSVersion.Version.Build } | ConvertTo-Json -Compress -Depth 4";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromSeconds(45), cancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Output.Trim().Length == 0)
            return new SystemGpus([], false, Environment.OSVersion.Version.Build);
        return Parse(result.Output.Trim());
    }

    public static SystemGpus Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var gpus = new List<GpuInfo>();
        if (root.TryGetProperty("g", out var list))
        {
            foreach (var item in list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Repeat(list, 1))
            {
                var name = item.GetProperty("n").GetString() ?? "";
                var company = item.GetProperty("c").GetString() ?? "";
                var pnp = item.GetProperty("p").GetString() ?? "";
                // Виртуальные и базовые адаптеры (Microsoft Basic Display, Parsec, RDP) нам не нужны.
                if (pnp.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase))
                    continue;
                gpus.Add(new GpuInfo(name, VendorOf(name, company, pnp), item.GetProperty("v").GetString() ?? "", pnp));
            }
        }
        var chassis = root.TryGetProperty("ch", out var types) && types.ValueKind == JsonValueKind.Array
            ? types.EnumerateArray().Select(t => t.GetInt32()).ToArray() : [];
        var build = root.TryGetProperty("b", out var b) ? b.GetInt32() : 0;
        return new SystemGpus(gpus, chassis.Any(NotebookChassis.Contains), build);
    }

    private static GpuVendor VendorOf(string name, string company, string pnp)
    {
        if (pnp.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Nvidia;
        if (pnp.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) || company.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Amd;
        if (pnp.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) || company.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return GpuVendor.Intel;
        return GpuVendor.Other;
    }
}

/// <summary>
/// Последний драйвер Game Ready с официального сервиса NVIDIA (тот же, что использует сайт nvidia.com).
/// Таблица «видеокарта → номер семейства» — из открытого проекта ZenitH-AT/nvidia-data (общественное достояние).
/// </summary>
public static partial class NvidiaDrivers
{
    private const string LookupUrl = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php";
    private const string FreshGpuData = "https://raw.githubusercontent.com/ZenitH-AT/nvidia-data/main/gpu-data.json";
    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Embedded = new(LoadEmbedded);

    public static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GameTune/0.4 (+https://github.com)");
        return client;
    }

    /// <summary>«NVIDIA GeForce RTX 5070 (OEM)» → «GeForce RTX 5070», как в таблице NVIDIA.</summary>
    public static string CleanName(string name)
    {
        var text = name.Trim();
        if (text.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase))
            text = text[7..];
        text = Suffix().Replace(text, "");
        return text.Replace("Super", "SUPER").Trim();
    }

    [GeneratedRegex(@"\s+(\([A-Z]+\)|[0-9]+GB|COLLECTORS EDITION|with Max-Q Design)$", RegexOptions.IgnoreCase)]
    private static partial Regex Suffix();

    /// <summary>Версия Windows «32.0.15.7680» → версия NVIDIA «576.80».</summary>
    public static string? ToNvidiaVersion(string windowsVersion)
    {
        var digits = new string(windowsVersion.Where(char.IsDigit).ToArray());
        return digits.Length < 5 ? null : digits[^5..].Insert(3, ".");
    }

    public static bool IsNewer(string latest, string installed) =>
        decimal.TryParse(latest, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) &&
        decimal.TryParse(installed, NumberStyles.Number, CultureInfo.InvariantCulture, out var b) && a > b;

    public static string? ProductFamilyId(string gpuName, bool notebook, IReadOnlyDictionary<string, Dictionary<string, string>>? data = null)
    {
        var table = data ?? Embedded.Value;
        var clean = CleanName(gpuName);
        var kind = notebook ? "notebook" : "desktop";
        return table.TryGetValue(kind, out var group) && group.TryGetValue(clean, out var id) ? id : null;
    }

    public static async Task<string?> ProductFamilyIdOnlineAsync(HttpClient client, string gpuName, bool notebook, CancellationToken cancellationToken)
    {
        if (ProductFamilyId(gpuName, notebook) is { } known)
            return known;
        // Новая видеокарта, которой нет во встроенной таблице: берём свежую таблицу из того же открытого проекта.
        try
        {
            var json = await client.GetStringAsync(FreshGpuData, cancellationToken).ConfigureAwait(false);
            var fresh = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
            return fresh is null ? null : ProductFamilyId(gpuName, notebook, fresh);
        }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
    }

    public static async Task<NvidiaDriverOffer?> LatestGameReadyAsync(HttpClient client, string productFamilyId, int windowsBuild, CancellationToken cancellationToken)
    {
        var os = windowsBuild >= 22000 ? "135" : "57"; // Windows 11 или Windows 10 x64
        var url = $"{LookupUrl}?func=DriverManualLookup&pfid={Uri.EscapeDataString(productFamilyId)}&osID={os}&dch=1&upCRD=0&numberOfResults=1";
        var json = await client.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        return ParseLookup(json);
    }

    public static NvidiaDriverOffer? ParseLookup(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (Text(root, "Success") != "1" || !root.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            return null;
        var info = ids[0].GetProperty("downloadInfo");
        var download = Text(info, "DownloadURL");
        var version = Text(info, "Version");
        if (download is null || version is null || !Uri.TryCreate(download, UriKind.Absolute, out var uri) || !IsNvidiaHost(uri))
            return null;
        return new NvidiaDriverOffer(Text(info, "Name") ?? "GeForce Game Ready Driver", version, Text(info, "ReleaseDateTime") ?? "",
            uri, Text(info, "DownloadURLFileSize") ?? "", Text(info, "DetailsURL"));
    }

    /// <summary>Скачиваем только по https и только с серверов NVIDIA.</summary>
    public static bool IsNvidiaHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && (uri.Host.Equals("nvidia.com", StringComparison.OrdinalIgnoreCase) ||
                                              uri.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase));

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => Uri.UnescapeDataString(value.GetString() ?? ""),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        } : null;

    private static Dictionary<string, Dictionary<string, string>> LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GameTune.Tuning.nvidia-gpus.json")
            ?? throw new InvalidOperationException("Missing NVIDIA GPU table.");
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream) ?? [];
    }

    /// <summary>
    /// Устанавливает пакет драйвера. Тихо: -s -noreboot -noeula (стандартный набор компонентов NVIDIA).
    /// Без тихого режима открывается обычный установщик NVIDIA, где можно выбрать компоненты.
    /// </summary>
    public static async Task<int> InstallAsync(string package, bool silent, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(package, silent ? ["-s", "-noreboot", "-noeula"] : [], TimeSpan.FromMinutes(40), cancellationToken)
            .ConfigureAwait(false);
        return result.ExitCode;
    }

    /// <summary>Папка, куда установщик NVIDIA распаковывает себя (C:\NVIDIA\DisplayDriver\версия).</summary>
    public static string ExtractionFolder(string version) =>
        Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\", "NVIDIA", "DisplayDriver", version);
}

public static class DriverDownloads
{
    /// <summary>Папка загрузок GameTune. Всё, что здесь лежит, удаляется после установки.</summary>
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameTune", "Downloads");

    public static async Task<string> DownloadAsync(HttpClient client, Uri url, IProgress<(long Done, long? Total)> progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folder);
        var target = Path.Combine(Folder, Path.GetFileName(url.LocalPath));
        var partial = target + ".part";
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                var lastReport = DateTime.MinValue;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(250))
                    {
                        progress.Report((done, total));
                        lastReport = DateTime.UtcNow;
                    }
                }
                progress.Report((done, total));
                if (total is { } expected && done != expected)
                    throw new IOException("The download was cut off.");
            }
            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    /// <summary>Подпись Authenticode действительна и выдана указанной компании.</summary>
    public static async Task<bool> IsSignedByAsync(string file, string organization, CancellationToken cancellationToken)
    {
        var script = "$s=Get-AuthenticodeSignature -LiteralPath " + ProcessRunner.Quote(file) +
                     ";[string]$s.Status + '|' + [string]$s.SignerCertificate.Subject";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        var parts = result.Output.Trim().Split('|', 2);
        return result.Ok && parts.Length == 2 && parts[0] == "Valid" &&
               parts[1].Contains("O=" + organization, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Удаляет всё скачанное GameTune. Возвращает число освобождённых байт.</summary>
    public static long ClearFolder()
    {
        if (!Directory.Exists(Folder))
            return 0;
        long freed = 0;
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var size = new FileInfo(file).Length;
            if (TryDelete(file))
                freed += size;
        }
        return freed;
    }

    public static long DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder) || !Cleaner.SafeRoot(folder))
            return 0;
        long size = 0;
        try
        {
            size = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => f.Length);
            Directory.Delete(folder, recursive: true);
            return size;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>Драйверы из Windows Update (подписаны Microsoft). Работа идёт через штатный агент обновлений Windows.</summary>
public static class WindowsUpdateDrivers
{
    private const string Criteria = "IsInstalled=0 and Type='Driver' and IsHidden=0";

    public static async Task<IReadOnlyList<WuDriver>> SearchAsync(CancellationToken cancellationToken)
    {
        var script = "$s=New-Object -ComObject Microsoft.Update.Session;$s.ClientApplicationID='GameTune';$q=$s.CreateUpdateSearcher();$q.Online=$true;" +
                     "$r=$q.Search(\"" + Criteria + "\");" +
                     "@($r.Updates | ForEach-Object { [pscustomobject]@{ id=$_.Identity.UpdateID; t=[string]$_.Title; c=[string]$_.DriverClass; " +
                     "m=[string]$_.DriverManufacturer; d=[string]$_.DriverModel; v=$(if($_.DriverVerDate){$_.DriverVerDate.ToString('yyyy-MM-dd')}else{''}); " +
                     "z=[int64]$_.MaxDownloadSize } }) | ConvertTo-Json -Compress";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
            throw new InvalidOperationException(RestorePoints.FirstLine(result.Error) ?? "Windows Update search failed.");
        return ParseSearch(result.Output.Trim());
    }

    public static IReadOnlyList<WuDriver> ParseSearch(string json)
    {
        if (json.Length == 0)
            return [];
        using var document = JsonDocument.Parse(json.StartsWith('[') ? json : "[" + json + "]");
        return document.RootElement.EnumerateArray().Select(e => new WuDriver(
            e.GetProperty("id").GetString() ?? "", e.GetProperty("t").GetString() ?? "", e.GetProperty("c").GetString() ?? "",
            e.GetProperty("m").GetString() ?? "", e.GetProperty("d").GetString() ?? "", e.GetProperty("v").GetString() ?? "",
            e.GetProperty("z").GetInt64())).Where(d => d.Id.Length > 0).ToArray();
    }

    /// <summary>Скачивает и ставит выбранные драйверы. onStep получает «download», «install» или «done:id:код».</summary>
    public static async Task<(IReadOnlyList<WuInstallResult> Results, bool RebootRequired)> InstallAsync(
        IReadOnlyCollection<WuDriver> drivers, Action<string> onStep, CancellationToken cancellationToken)
    {
        if (drivers.Count == 0)
            return ([], false);
        var ids = string.Join(",", drivers.Select(d => ProcessRunner.Quote(d.Id)));
        var script = "$ids=@(" + ids + ");$s=New-Object -ComObject Microsoft.Update.Session;$s.ClientApplicationID='GameTune';$q=$s.CreateUpdateSearcher();$q.Online=$true;" +
                     "$r=$q.Search(\"" + Criteria + "\");$c=New-Object -ComObject Microsoft.Update.UpdateColl;" +
                     "foreach($u in $r.Updates){ if($ids -contains $u.Identity.UpdateID){ if(-not $u.EulaAccepted){$u.AcceptEula()}; [void]$c.Add($u) } };" +
                     "if($c.Count -eq 0){ 'none'; return };'step:download';$d=$s.CreateUpdateDownloader();$d.Updates=$c;[void]$d.Download();" +
                     "'step:install';$i=$s.CreateUpdateInstaller();$i.Updates=$c;$res=$i.Install();" +
                     "for($k=0;$k -lt $c.Count;$k++){ 'done:' + $c.Item($k).Identity.UpdateID + ':' + [int]$res.GetUpdateResult($k).ResultCode };" +
                     "'reboot:' + [string]$res.RebootRequired";
        var codes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var reboot = false;
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromHours(1), cancellationToken, line =>
        {
            if (line.StartsWith("step:", StringComparison.Ordinal))
                onStep(line[5..]);
            else if (line.StartsWith("done:", StringComparison.Ordinal) && line.Split(':') is [_, var id, var code])
                codes[id] = int.Parse(code, CultureInfo.InvariantCulture);
            else if (line.StartsWith("reboot:", StringComparison.Ordinal))
                reboot = line.EndsWith("True", StringComparison.OrdinalIgnoreCase);
        }).ConfigureAwait(false);
        if (!result.Ok && codes.Count == 0)
            throw new InvalidOperationException(RestorePoints.FirstLine(result.Error) ?? "Windows Update install failed.");
        // Коды агента: 2 — успешно, 3 — успешно с ошибками, 4 — сбой, 5 — прервано.
        var results = drivers.Select(d => codes.TryGetValue(d.Id, out var code)
            ? new WuInstallResult(d.Id, d.Title, code is 2 or 3, code)
            : new WuInstallResult(d.Id, d.Title, false, -1)).ToArray();
        return (results, reboot);
    }
}

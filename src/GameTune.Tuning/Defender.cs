using System.Globalization;
using System.Text.Json;

namespace GameTune.Tuning;

public enum ScanKind { Quick = 1, Full = 2 }

public sealed record DefenderStatus(
    bool ServiceEnabled, bool AntivirusEnabled, bool RealTimeProtection, string RunningMode,
    DateTime? SignaturesUpdated, DateTime? LastQuickScan, DateTime? LastFullScan)
{
    /// <summary>Defender работает как основной антивирус (а не в пассивном режиме рядом с чужим).</summary>
    public bool IsPrimary => ServiceEnabled && AntivirusEnabled && RunningMode.StartsWith("Normal", StringComparison.OrdinalIgnoreCase);
}

public sealed record ThreatInfo(string Name, int Severity, bool Active, IReadOnlyList<string> Resources);

public sealed record ScanResult(ScanKind Kind, bool Completed, bool ThreatsFound, IReadOnlyList<ThreatInfo> Threats, string? Error);

/// <summary>Проверка на вирусы штатным Microsoft Defender: MpCmdRun для сканирования и модуль Defender для статуса.</summary>
public static class Defender
{
    public static string? CommandLineTool()
    {
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Microsoft\Windows Defender\Platform");
        try
        {
            if (Directory.Exists(platform))
            {
                var latest = Directory.GetDirectories(platform)
                    .Select(d => (Path: Path.Combine(d, "MpCmdRun.exe"), Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : null))
                    .Where(x => x.Version is not null && File.Exists(x.Path))
                    .OrderByDescending(x => x.Version)
                    .FirstOrDefault();
                if (latest.Path is not null)
                    return latest.Path;
            }
        }
        catch (UnauthorizedAccessException) { }
        var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
        return File.Exists(classic) ? classic : null;
    }

    public static async Task<DefenderStatus?> GetStatusAsync(CancellationToken cancellationToken)
    {
        const string script = "$s=Get-MpComputerStatus;function d($x){ if($x -and $x.Year -gt 2000){ $x.ToUniversalTime().ToString('o') } else { $null } };" +
                              "[pscustomobject]@{ svc=[bool]$s.AMServiceEnabled; av=[bool]$s.AntivirusEnabled; rt=[bool]$s.RealTimeProtectionEnabled;" +
                              "mode=[string]$s.AMRunningMode; sig=(d $s.AntivirusSignatureLastUpdated); quick=(d $s.QuickScanEndTime); full=(d $s.FullScanEndTime) } | ConvertTo-Json -Compress";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromSeconds(45), cancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Output.Trim().Length == 0)
            return null;
        using var json = JsonDocument.Parse(result.Output.Trim());
        var root = json.RootElement;
        return new DefenderStatus(root.GetProperty("svc").GetBoolean(), root.GetProperty("av").GetBoolean(), root.GetProperty("rt").GetBoolean(),
            root.GetProperty("mode").GetString() ?? "", Date(root, "sig"), Date(root, "quick"), Date(root, "full"));
    }

    private static DateTime? Date(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? DateTime.Parse(value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime()
            : null;

    /// <summary>Обновляет антивирусные базы. Без интернета вернёт false — проверка всё равно пойдёт по текущим базам.</summary>
    public static async Task<bool> UpdateSignaturesAsync(CancellationToken cancellationToken)
    {
        if (CommandLineTool() is not { } tool)
            return false;
        var result = await ProcessRunner.RunAsync(tool, ["-SignatureUpdate"], TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        return result.Ok;
    }

    public static async Task<ScanResult> ScanAsync(ScanKind kind, CancellationToken cancellationToken)
    {
        if (CommandLineTool() is not { } tool)
            return new ScanResult(kind, false, false, [], "no-defender");
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(tool, ["-Scan", "-ScanType", ((int)kind).ToString(CultureInfo.InvariantCulture)],
                kind == ScanKind.Quick ? TimeSpan.FromMinutes(45) : TimeSpan.FromHours(8), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // MpCmdRun убит, но сам скан идёт внутри службы Defender — останавливаем и его.
            await ProcessRunner.RunAsync(tool, ["-Scan", "-Cancel"], TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        // 0 — угроз нет, 2 — найдены угрозы (обычно уже обезврежены). Остальное — ошибка запуска.
        if (result.ExitCode is not (0 or 2))
            return new ScanResult(kind, false, false, [], RestorePoints.FirstLine(result.Output + result.Error) ?? $"exit {result.ExitCode}");
        var threats = await GetThreatsAsync(cancellationToken).ConfigureAwait(false);
        return new ScanResult(kind, true, result.ExitCode == 2 || threats.Any(t => t.Active), threats, null);
    }

    /// <summary>Угрозы, которые Defender сейчас помнит: и активные, и уже помещённые в карантин.</summary>
    public static async Task<IReadOnlyList<ThreatInfo>> GetThreatsAsync(CancellationToken cancellationToken)
    {
        const string script = "$active=@(Get-MpThreatDetection | Where-Object { $_.ActionSuccess -eq $false } | ForEach-Object { $_.ThreatID });" +
                              "@(Get-MpThreat | ForEach-Object { [pscustomobject]@{ n=$_.ThreatName; s=[int]$_.SeverityID; " +
                              "a=($active -contains $_.ThreatID -or [bool]$_.IsActive); r=@($_.Resources | Select-Object -First 5) } }) | ConvertTo-Json -Compress -Depth 3";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var text = result.Output.Trim();
        if (!result.Ok || text.Length == 0)
            return [];
        using var json = JsonDocument.Parse(text.StartsWith('[') ? text : "[" + text + "]");
        return json.RootElement.EnumerateArray().Select(e => new ThreatInfo(
            e.GetProperty("n").GetString() ?? "?",
            e.GetProperty("s").GetInt32(),
            e.GetProperty("a").GetBoolean(),
            e.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                : [])).ToArray();
    }

    /// <summary>Удаляет все активные угрозы средствами Defender (то же, что «Удалить» в Центре безопасности).</summary>
    public static async Task<bool> RemoveActiveThreatsAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.PowerShellAsync("try { Remove-MpThreat } catch { }; 'ok'", TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        return result.Ok;
    }

    /// <summary>Открывает «Безопасность Windows» на странице защиты от вирусов.</summary>
    public static void OpenSecurityCenter() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("windowsdefender://threat") { UseShellExecute = true });
}

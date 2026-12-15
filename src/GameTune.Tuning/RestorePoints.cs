using System.Globalization;
using System.Text.Json;

namespace GameTune.Tuning;

public sealed record RestorePointInfo(uint Sequence, string Description, DateTime Created);

/// <summary>Точки восстановления Windows (защита системы). Восстановление делает сам Windows через rstrui.exe.</summary>
public static class RestorePoints
{
    /// <summary>
    /// Создаёт точку восстановления. Windows позволяет одну точку в сутки, поэтому на время создания лимит снимается
    /// и потом возвращается к прежнему значению. Если защита системы выключена, она включается для системного диска.
    /// </summary>
    public static async Task CreateAsync(string description, CancellationToken cancellationToken)
    {
        var script = """
            $key='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
            $old=(Get-ItemProperty -Path $key -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
            try { Enable-ComputerRestore -Drive ($env:SystemDrive + '\') } catch { }
            Set-ItemProperty -Path $key -Name SystemRestorePointCreationFrequency -Value 0 -Type DWord
            try { Checkpoint-Computer -Description __NAME__ -RestorePointType MODIFY_SETTINGS }
            finally {
              if ($null -eq $old) { Remove-ItemProperty -Path $key -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue }
              else { Set-ItemProperty -Path $key -Name SystemRestorePointCreationFrequency -Value $old -Type DWord }
            }
            'ok'
            """.Replace("__NAME__", ProcessRunner.Quote(description));
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        if (!result.Ok || !result.Output.Contains("ok", StringComparison.Ordinal))
            throw new InvalidOperationException(FirstLine(result.Error) ?? "Checkpoint-Computer failed.");
    }

    public static async Task<IReadOnlyList<RestorePointInfo>> ListAsync(CancellationToken cancellationToken)
    {
        const string script = "@(Get-ComputerRestorePoint | ForEach-Object { [pscustomobject]@{ s=$_.SequenceNumber; d=$_.Description; " +
                              "t=([Management.ManagementDateTimeConverter]::ToDateTime($_.CreationTime)).ToString('o') } }) | ConvertTo-Json -Compress";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var text = result.Output.Trim();
        if (!result.Ok || text.Length == 0)
            return [];
        using var json = JsonDocument.Parse(text.StartsWith('[') ? text : "[" + text + "]");
        return json.RootElement.EnumerateArray()
            .Select(e => new RestorePointInfo(e.GetProperty("s").GetUInt32(), e.GetProperty("d").GetString() ?? "",
                DateTime.Parse(e.GetProperty("t").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)))
            .OrderByDescending(p => p.Created)
            .ToArray();
    }

    /// <summary>Открывает мастер восстановления системы Windows.</summary>
    public static void OpenSystemRestore() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ProcessRunner.SystemTool("rstrui.exe")) { UseShellExecute = true });

    internal static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
}

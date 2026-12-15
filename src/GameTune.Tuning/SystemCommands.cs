using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTune.Tuning;

/// <summary>Системные действия, которые нельзя выразить записью в реестр.</summary>
public interface ISystemCommands
{
    /// <summary>Путь задачи → включена ли она. Отсутствующих задач в ответе нет.</summary>
    Task<IReadOnlyDictionary<string, bool>> GetTaskStatesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken);
    Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken);
    Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken);
    Task<Guid> DuplicatePowerSchemeAsync(Guid source, CancellationToken cancellationToken);
    Task SetActivePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken);
    Task DeletePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken);
    Task SetHibernationAsync(bool enabled, CancellationToken cancellationToken);
    Task StopServiceAsync(string name, CancellationToken cancellationToken);
    Task RestartExplorerAsync(CancellationToken cancellationToken);
}

public sealed partial class WindowsSystemCommands : ISystemCommands
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyDictionary<string, bool>> GetTaskStatesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
            return new Dictionary<string, bool>();
        var list = string.Join(",", paths.Select(ProcessRunner.Quote));
        var script = "$r=@{};foreach($p in @(" + list + ")){$i=$p.LastIndexOf('\\');" +
                     "$t=Get-ScheduledTask -TaskPath $p.Substring(0,$i+1) -TaskName $p.Substring($i+1) -ErrorAction SilentlyContinue;" +
                     "if($t){$r[$p]=($t.State -ne 'Disabled')}};$r|ConvertTo-Json -Compress";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        var text = result.Output.Trim();
        if (!result.Ok || text.Length == 0)
            return new Dictionary<string, bool>();
        return JsonSerializer.Deserialize<Dictionary<string, bool>>(text) ?? new Dictionary<string, bool>();
    }

    public async Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(ProcessRunner.SystemTool("schtasks.exe"),
            ["/Change", "/TN", path, enabled ? "/Enable" : "/Disable"], Short, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
            throw new InvalidOperationException($"schtasks {path}: {result.Error.Trim()}");
    }

    public async Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken)
    {
        var result = await PowerCfgAsync(["/getactivescheme"], cancellationToken).ConfigureAwait(false);
        return FirstGuid(result.Output);
    }

    public async Task<Guid> DuplicatePowerSchemeAsync(Guid source, CancellationToken cancellationToken)
    {
        var result = await PowerCfgAsync(["-duplicatescheme", source.ToString()], cancellationToken).ConfigureAwait(false);
        return result.Ok && FirstGuid(result.Output) is { } created
            ? created
            : throw new InvalidOperationException("powercfg could not copy the power plan: " + result.Output.Trim());
    }

    public async Task SetActivePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken) =>
        Ensure(await PowerCfgAsync(["/setactive", scheme.ToString()], cancellationToken).ConfigureAwait(false), "setactive");

    public async Task DeletePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken) =>
        Ensure(await PowerCfgAsync(["/delete", scheme.ToString()], cancellationToken).ConfigureAwait(false), "delete");

    public async Task SetHibernationAsync(bool enabled, CancellationToken cancellationToken) =>
        Ensure(await PowerCfgAsync(["/hibernate", enabled ? "on" : "off"], cancellationToken).ConfigureAwait(false), "hibernate");

    public async Task StopServiceAsync(string name, CancellationToken cancellationToken) =>
        // Ошибка «служба не запущена» нормальна, поэтому результат не проверяем.
        await ProcessRunner.RunAsync(ProcessRunner.SystemTool("sc.exe"), ["stop", name], Short, cancellationToken).ConfigureAwait(false);

    public async Task RestartExplorerAsync(CancellationToken cancellationToken)
    {
        await ProcessRunner.RunAsync(ProcessRunner.SystemTool("taskkill.exe"), ["/F", "/IM", "explorer.exe"], Short, cancellationToken)
            .ConfigureAwait(false);
        // Windows сама перезапускает оболочку (AutoRestartShell) от имени пользователя. Запускать explorer.exe из
        // нашего процесса с правами администратора нельзя: оболочка тоже стала бы «админской». Ждём до 10 секунд.
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (System.Diagnostics.Process.GetProcessesByName("explorer").Length > 0)
                return;
        }
        // Запасной путь, если автоперезапуск выключен: через планировщик задач оболочка стартует без повышения прав.
        await ProcessRunner.RunAsync(ProcessRunner.SystemTool("schtasks.exe"),
            ["/Create", "/F", "/TN", "GameTune-RestartExplorer", "/SC", "ONCE", "/ST", "00:00", "/RL", "LIMITED",
             "/TR", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")],
            Short, cancellationToken).ConfigureAwait(false);
        await ProcessRunner.RunAsync(ProcessRunner.SystemTool("schtasks.exe"), ["/Run", "/TN", "GameTune-RestartExplorer"], Short, cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.RunAsync(ProcessRunner.SystemTool("schtasks.exe"), ["/Delete", "/F", "/TN", "GameTune-RestartExplorer"], Short, cancellationToken)
            .ConfigureAwait(false);
    }

    private static Task<ProcessResult> PowerCfgAsync(string[] arguments, CancellationToken cancellationToken) =>
        ProcessRunner.RunAsync(ProcessRunner.SystemTool("powercfg.exe"), arguments, Short, cancellationToken);

    private static void Ensure(ProcessResult result, string what)
    {
        if (!result.Ok)
            throw new InvalidOperationException($"powercfg {what}: {(result.Error + result.Output).Trim()}");
    }

    private static Guid? FirstGuid(string text) =>
        GuidPattern().Match(text) is { Success: true } match ? Guid.Parse(match.Value) : null;

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}

using System.Text.RegularExpressions;

namespace GameTune.Tuning;

/// <summary>Что известно о ПК для выбора твиков.</summary>
public sealed record TuningEnvironment(bool HasBattery, string? CpuName)
{
    /// <summary>
    /// У двухкристальных X3D (7900X3D, 7950X3D, 9900X3D, 9950X3D) драйвер AMD распределяет игры между кристаллами
    /// через парковку ядер, а схема «Максимальная производительность» её отключает. Для них план не меняем.
    /// </summary>
    public bool IsDualCcdX3D => CpuName is { } name && Regex.IsMatch(name, @"\b(79[05]0|99[05]0)X3D\b", RegexOptions.IgnoreCase);
}

public sealed record TweakResult(string Id, bool Success, string? Error, bool RebootRequired, bool ExplorerRestarted);

public sealed class TweakEngine
{
    public static readonly Guid UltimatePerformance = Guid.Parse("e9a42b02-d5df-448d-aa00-03f14749eb61");
    private static readonly RegistryPath PowerKey = new(Hive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power");

    private readonly IRegistryStore _registry;
    private readonly ISystemCommands _commands;
    private readonly TweakJournal _journal;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TweakEngine(IReadOnlyList<TweakDefinition> catalog, IRegistryStore registry, ISystemCommands commands,
        string journalPath, TuningEnvironment environment)
    {
        Catalog = catalog;
        _registry = registry;
        _commands = commands;
        _journal = new TweakJournal(journalPath);
        Environment = environment;
    }

    public IReadOnlyList<TweakDefinition> Catalog { get; }
    public TuningEnvironment Environment { get; }
    public bool HasJournal => _journal.Ids.Count > 0;

    public TweakDefinition Find(string id) =>
        Catalog.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException("Unknown tweak: " + id);

    public async Task<IReadOnlyList<TweakStatus>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var tasks = await _commands.GetTaskStatesAsync(Catalog.SelectMany(t => t.Tasks).Distinct().ToArray(), cancellationToken)
            .ConfigureAwait(false);
        Guid? activeScheme = Catalog.Any(t => t.Action == "ultimate-power")
            ? await SafeActiveSchemeAsync(cancellationToken).ConfigureAwait(false)
            : null;
        return Catalog.Select(t => StatusOf(t, tasks, activeScheme)).ToArray();
    }

    private async Task<Guid?> SafeActiveSchemeAsync(CancellationToken cancellationToken)
    {
        try { return await _commands.GetActivePowerSchemeAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception) { return null; }
    }

    private TweakStatus StatusOf(TweakDefinition tweak, IReadOnlyDictionary<string, bool> tasks, Guid? activeScheme)
    {
        var journaled = _journal.Get(tweak.Id) is not null;
        if (tweak.DesktopOnly && Environment.HasBattery)
            return new(tweak, TweakState.NotApplied, journaled, journaled, "laptop");
        if (tweak.Action == "ultimate-power" && Environment.IsDualCcdX3D && !journaled)
            return new(tweak, TweakState.NotApplied, false, false, "x3d");

        var parts = new List<bool>();
        foreach (var change in Expand(tweak))
        {
            try
            {
                var current = _registry.Read(RegistryPath.Parse(change.Path), change.Name);
                parts.Add(change.Delete ? current is null : current is not null && current.SameAs(RegistryValue.FromText(change.Type, change.Value!)));
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                parts.Add(false);
            }
        }
        foreach (var task in tweak.Tasks)
            if (tasks.TryGetValue(task, out var enabled))
                parts.Add(!enabled);

        switch (tweak.Action)
        {
            case "ultimate-power":
                var created = _journal.Get(tweak.Id)?.Action.GetValueOrDefault("created");
                parts.Add(created is not null && activeScheme?.ToString() == created);
                break;
            case "hibernate-off":
                parts.Add(_registry.Read(PowerKey, "HibernateEnabled") is { } value && value.SameAs(new RegistryValue("DWord", "0")));
                break;
        }

        if (parts.Count == 0)
            return new(tweak, TweakState.Unknown, journaled, false, "missing");
        var state = parts.All(x => x) ? TweakState.Applied : parts.Any(x => x) ? TweakState.Partial : TweakState.NotApplied;
        return new(tweak, state, journaled, true, null);
    }

    /// <summary>Записи реестра твика, включая тип запуска служб. Отсутствующие в системе службы пропускаются.</summary>
    private IEnumerable<RegistryChange> Expand(TweakDefinition tweak)
    {
        foreach (var change in tweak.Registry)
            yield return change;
        foreach (var service in tweak.Services)
        {
            var key = ServiceStart.KeyOf(service.Name);
            if (!_registry.KeyExists(key))
                continue;
            var (start, delayed) = ServiceStart.ToRegistry(service.Start);
            yield return new RegistryChange { Path = key.ToString(), Name = "Start", Type = "DWord", Value = start.ToString() };
            if (delayed is { } value)
                yield return new RegistryChange { Path = key.ToString(), Name = "DelayedAutostart", Type = "DWord", Value = value.ToString() };
        }
    }

    public async Task<TweakResult> ApplyAsync(string id, bool restartExplorer, CancellationToken cancellationToken)
    {
        var tweak = Find(id);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (tweak.DesktopOnly && Environment.HasBattery)
                return new(id, false, "laptop", false, false);
            if (tweak.Action == "ultimate-power" && Environment.IsDualCcdX3D)
                return new(id, false, "x3d", false, false);

            var changes = Expand(tweak).ToArray();
            var entry = _journal.Get(id) ?? new JournalEntry { AppliedAt = DateTimeOffset.Now };

            // 1. Запоминаем исходное состояние и пишем журнал, пока система ещё не тронута.
            foreach (var change in changes)
            {
                if (entry.Registry.Any(r => SameTarget(r.Path, r.Name, change)))
                    continue;
                var key = RegistryPath.Parse(change.Path);
                entry.Registry.Add(new RegistryOriginal(key.ToString(), change.Name, _registry.Read(key, change.Name), FirstMissingKey(key)?.ToString()));
            }
            if (tweak.Tasks.Count > 0)
            {
                var states = await _commands.GetTaskStatesAsync(tweak.Tasks, cancellationToken).ConfigureAwait(false);
                foreach (var (path, enabled) in states)
                    if (!entry.Tasks.Any(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)))
                        entry.Tasks.Add(new TaskOriginal(path, enabled));
            }
            if (tweak.Action == "ultimate-power" && !entry.Action.ContainsKey("previous"))
            {
                var active = await _commands.GetActivePowerSchemeAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Active power plan is unknown.");
                entry.Action["previous"] = active.ToString();
            }
            if (tweak.Action == "hibernate-off" && !entry.Action.ContainsKey("wasEnabled"))
                entry.Action["wasEnabled"] = (_registry.Read(PowerKey, "HibernateEnabled")?.SameAs(new RegistryValue("DWord", "0")) != true).ToString();
            _journal.Put(id, entry);

            // 2. Меняем систему. При любой ошибке откатываем этот твик по журналу.
            try
            {
                foreach (var change in changes)
                {
                    var key = RegistryPath.Parse(change.Path);
                    if (change.Delete)
                        _registry.DeleteValue(key, change.Name);
                    else
                        _registry.Write(key, change.Name, RegistryValue.FromText(change.Type, change.Value!));
                }
                foreach (var task in entry.Tasks.Where(t => tweak.Tasks.Contains(t.Path, StringComparer.OrdinalIgnoreCase)))
                    await _commands.SetTaskEnabledAsync(task.Path, false, cancellationToken).ConfigureAwait(false);
                foreach (var service in tweak.Services.Where(s => s.Start.Equals("Disabled", StringComparison.OrdinalIgnoreCase)))
                    await _commands.StopServiceAsync(service.Name, cancellationToken).ConfigureAwait(false);

                if (tweak.Action == "ultimate-power")
                {
                    var created = entry.Action.TryGetValue("created", out var known) ? Guid.Parse(known)
                        : await _commands.DuplicatePowerSchemeAsync(UltimatePerformance, cancellationToken).ConfigureAwait(false);
                    entry.Action["created"] = created.ToString();
                    _journal.Put(id, entry);
                    await _commands.SetActivePowerSchemeAsync(created, cancellationToken).ConfigureAwait(false);
                }
                if (tweak.Action == "hibernate-off")
                    await _commands.SetHibernationAsync(false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await RevertCoreAsync(tweak, CancellationToken.None).ConfigureAwait(false);
                return new(id, false, error.Message, false, false);
            }

            var restarted = false;
            if (tweak.RestartExplorer && restartExplorer)
            {
                await _commands.RestartExplorerAsync(cancellationToken).ConfigureAwait(false);
                restarted = true;
            }
            return new(id, true, null, tweak.Reboot, restarted);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TweakResult> RevertAsync(string id, bool restartExplorer, CancellationToken cancellationToken)
    {
        var tweak = Find(id);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_journal.Get(id) is null)
                return new(id, false, "not-journaled", false, false);
            var error = await RevertCoreAsync(tweak, cancellationToken).ConfigureAwait(false);
            var restarted = false;
            if (error is null && tweak.RestartExplorer && restartExplorer)
            {
                await _commands.RestartExplorerAsync(cancellationToken).ConfigureAwait(false);
                restarted = true;
            }
            return new(id, error is null, error, error is null && tweak.Reboot, restarted);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Возвращает систему к значениям из журнала. Возвращает текст ошибки или null.</summary>
    private async Task<string?> RevertCoreAsync(TweakDefinition tweak, CancellationToken cancellationToken)
    {
        if (_journal.Get(tweak.Id) is not { } entry)
            return null;
        var errors = new List<string>();

        if (tweak.Action == "ultimate-power")
        {
            try
            {
                if (entry.Action.TryGetValue("previous", out var previous))
                    await _commands.SetActivePowerSchemeAsync(Guid.Parse(previous), cancellationToken).ConfigureAwait(false);
                if (entry.Action.TryGetValue("created", out var created))
                    await _commands.DeletePowerSchemeAsync(Guid.Parse(created), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException) { errors.Add(error.Message); }
        }
        if (tweak.Action == "hibernate-off" && entry.Action.GetValueOrDefault("wasEnabled") == bool.TrueString)
        {
            try { await _commands.SetHibernationAsync(true, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException) { errors.Add(error.Message); }
        }

        foreach (var original in entry.Registry)
        {
            try
            {
                var key = RegistryPath.Parse(original.Path);
                if (original.Original is null)
                    _registry.DeleteValue(key, original.Name);
                else
                    _registry.Write(key, original.Name, original.Original);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                errors.Add($"{original.Path}\\{original.Name}: {error.Message}");
            }
        }
        // Ключи, которых до твика не было, удаляем снизу вверх и только пустые: в них мог написать другой твик.
        foreach (var original in entry.Registry.Where(r => r.CreatedKey is not null).OrderByDescending(r => r.Path.Length))
        {
            try
            {
                var top = RegistryPath.Parse(original.CreatedKey!).ToString();
                for (RegistryPath? current = RegistryPath.Parse(original.Path); current is { } path; current = path.Parent)
                {
                    if (!_registry.DeleteKeyIfEmpty(path))
                    {
                        // Раздел создали мы, но в нём лежат значения другого твика — передаём ему обязанность удалить раздел.
                        _journal.Adopt(tweak.Id, top);
                        break;
                    }
                    if (string.Equals(path.ToString(), top, StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException) { errors.Add(error.Message); }
        }
        foreach (var task in entry.Tasks)
        {
            try { await _commands.SetTaskEnabledAsync(task.Path, task.Enabled, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException) { errors.Add(error.Message); }
        }

        if (errors.Count == 0)
            _journal.Remove(tweak.Id);
        return errors.Count == 0 ? null : string.Join("; ", errors);
    }

    /// <summary>Самый верхний из ключей пути, которого ещё нет. Его удалим при откате.</summary>
    private RegistryPath? FirstMissingKey(RegistryPath key)
    {
        RegistryPath? missing = null;
        for (RegistryPath? current = key; current is { } path; current = path.Parent)
        {
            if (_registry.KeyExists(path))
                break;
            missing = path;
        }
        return missing;
    }

    private static bool SameTarget(string path, string name, RegistryChange change) =>
        string.Equals(RegistryPath.Parse(path).ToString(), RegistryPath.Parse(change.Path).ToString(), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(name, change.Name, StringComparison.OrdinalIgnoreCase);
}

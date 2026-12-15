using System.Globalization;
using System.Windows.Input;
using GameTune.Tuning;

namespace GameTune.App;

public sealed record TweakRow(string Id, string Name, string Description, bool IsOn, bool CanToggle, string Badges, string State, string StateColor);
public sealed record TweakGroup(string Title, IReadOnlyList<TweakRow> Rows);
public sealed record CleanupRow(string Id, string Name, string Hint, string Size, bool Selected, bool Enabled);
public sealed record StartupRow(string Key, string Name, string Publisher, string Command, bool IsOn);
public sealed record StageRow(string Name, string Detail, string Color);

/// <summary>Твики, защита, очистка, автозагрузка и «одна кнопка».</summary>
public sealed partial class MainViewModel
{
    private const string Green = "#59D293", Orange = "#FF663F", Yellow = "#E6B26A", Red = "#FF8582", Grey = "#ACA9AE", White = "#F4F2EF";
    private TweakEngine? _tweakEngine;
    private IReadOnlyList<TweakStatus> _tweakStatus = [];
    private Task? _tuningTask;
    private CancellationTokenSource? _tuningCancellation;
    private string? _tuningBusy;          // ключ строки, что сейчас делается
    private string? _tweakNotice;
    private bool _rebootPending;
    private (string Id, bool On)? _pendingTweak;     // переключатель сразу показывает новое состояние, пока идёт применение
    private (string Key, bool On)? _pendingStartup;

    private DefenderStatus? _defender;
    private bool _defenderLoaded;
    private ScanResult? _virusResult;
    private string? _virusNotice;

    private IReadOnlyList<CleanupEstimate> _cleanupEstimates = [];
    private readonly HashSet<string> _cleanupSelected = Cleaner.Categories.Where(c => c.DefaultOn).Select(c => c.Id).ToHashSet();
    private IReadOnlyList<CleanupResult> _cleanupResults = [];

    private IReadOnlyList<StartupItem> _startupItems = [];
    private string? _startupNotice;

    private IReadOnlyList<RestorePointInfo> _restorePoints = [];
    private string? _restoreNotice;

    // «Одна кнопка»
    private bool _boostConsent;
    private bool _boostRestore = true, _boostScan = true, _boostTweaks = true, _boostClean = true;
    private readonly Dictionary<string, (string State, string Detail)> _boostStages = [];
    private string _boostTitle = "BoostReady";
    private IReadOnlyList<DisplayRow> _boostSummary = [];

    public ICommand ToggleTweakCommand { get; private set; } = null!;
    public ICommand ApplyRecommendedCommand { get; private set; } = null!;
    public ICommand RevertAllTweaksCommand { get; private set; } = null!;
    public ICommand RefreshTweaksCommand { get; private set; } = null!;
    public ICommand CreateRestorePointCommand { get; private set; } = null!;
    public ICommand OpenSystemRestoreCommand { get; private set; } = null!;
    public ICommand QuickScanCommand { get; private set; } = null!;
    public ICommand FullScanCommand { get; private set; } = null!;
    public ICommand RemoveThreatsCommand { get; private set; } = null!;
    public ICommand OpenSecurityCommand { get; private set; } = null!;
    public ICommand CancelTuningCommand { get; private set; } = null!;
    public ICommand EstimateCleanupCommand { get; private set; } = null!;
    public ICommand CleanCommand { get; private set; } = null!;
    public ICommand ToggleCleanupCommand { get; private set; } = null!;
    public ICommand RefreshStartupCommand { get; private set; } = null!;
    public ICommand ToggleStartupCommand { get; private set; } = null!;
    public ICommand StartBoostCommand { get; private set; } = null!;
    public ICommand ToggleBoostOptionCommand { get; private set; } = null!;

    private void InitializeTuningCommands()
    {
        bool Free(object? _) => CanBeginDiagnostic && _audit is null;
        ToggleTweakCommand = new Relay(p => Run("Tweaks", ct => ToggleTweakAsync((string)p!, ct)), p => Free(p) && p is string);
        ApplyRecommendedCommand = new Relay(_ => Run("Tweaks", ApplyRecommendedAsync), Free);
        RevertAllTweaksCommand = new Relay(_ => Run("Tweaks", RevertAllAsync), p => Free(p) && _tweakStatus.Any(s => s.Journaled));
        RefreshTweaksCommand = new Relay(_ => Run("Tweaks", LoadTweaksAsync), Free);
        CreateRestorePointCommand = new Relay(_ => Run("RestoreCreating", CreateRestorePointAsync), Free);
        OpenSystemRestoreCommand = new Relay(_ => Safe(RestorePoints.OpenSystemRestore), _ => _audit is null);
        QuickScanCommand = new Relay(_ => Run("VirusScanning", ct => VirusScanAsync(ScanKind.Quick, ct)), Free);
        FullScanCommand = new Relay(_ => Run("VirusScanning", ct => VirusScanAsync(ScanKind.Full, ct)), Free);
        RemoveThreatsCommand = new Relay(_ => Run("VirusRemoving", RemoveThreatsAsync), p => Free(p) && _virusResult?.Threats.Any(t => t.Active) == true);
        OpenSecurityCommand = new Relay(_ => Safe(Defender.OpenSecurityCenter), _ => _audit is null);
        CancelTuningCommand = new Relay(_ => _tuningCancellation?.Cancel(), _ => CanCancelTuning && _tuningCancellation is { IsCancellationRequested: false });
        EstimateCleanupCommand = new Relay(_ => Run("CleanupEstimating", EstimateCleanupAsync), Free);
        CleanCommand = new Relay(_ => Run("CleanupRunning", CleanSelectedAsync), p => Free(p) && _cleanupSelected.Count > 0);
        ToggleCleanupCommand = new Relay(p =>
        {
            if (p is string id && !_cleanupSelected.Remove(id))
                _cleanupSelected.Add(id);
            Refresh();
        }, _ => _tuningBusy is null);
        RefreshStartupCommand = new Relay(_ => Run("StartupLoading", LoadStartupAsync), Free);
        ToggleStartupCommand = new Relay(p => Run("StartupLoading", ct => ToggleStartupAsync((string)p!, ct)), p => Free(p) && p is string);
        StartBoostCommand = new Relay(_ => Run("BoostRunning", BoostAsync), p => Free(p) && _boostConsent);
        ToggleBoostOptionCommand = new Relay(p =>
        {
            switch (p as string)
            {
                case "restore": _boostRestore = !_boostRestore; break;
                case "scan": _boostScan = !_boostScan; break;
                case "tweaks": _boostTweaks = !_boostTweaks; break;
                case "clean": _boostClean = !_boostClean; break;
            }
            Refresh();
        }, _ => _tuningBusy is null);
    }

    private bool TuningBusy => _tuningBusy is not null;
    public bool IsTuningBusy => TuningBusy;
    public string TuningBusyText => _tuningBusy is null ? string.Empty : L[_tuningBusy] + (_busyDetail is { } detail ? " " + detail : "");
    public bool IsElevated { get; } = SystemFacts.IsElevated;
    public bool NeedsElevation => !IsElevated && _audit is null;
    public bool RebootPending => _rebootPending;

    private TweakEngine Tweaks => _tweakEngine ??= new TweakEngine(TweakCatalog.Load(), new WindowsRegistryStore(), new WindowsSystemCommands(),
        System.IO.Path.Combine(_store.DirectoryPath, "tweaks-journal.json"), new TuningEnvironment(SystemFacts.HasBattery, ReadCpuName()));

    private static string? ReadCpuName()
    {
        try
        {
            return new WindowsRegistryStore().Read(new RegistryPath(Hive.LocalMachine, @"HARDWARE\DESCRIPTION\System\CentralProcessor\0"),
                "ProcessorNameString")?.Text.Trim();
        }
        catch (Exception) { return null; }
    }

    /// <summary>Запуск системной операции: одна за раз, с отменой и перехватом ошибок.</summary>
    private void Run(string busyKey, Func<CancellationToken, Task> work)
    {
        if (TuningBusy || _closing)
            return;
        _tuningTask = RunCore(busyKey, work);
    }

    private async Task RunCore(string busyKey, Func<CancellationToken, Task> work)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _tuningCancellation = cancellation;
        _tuningBusy = busyKey;
        Refresh();
        try { await work(cancellation.Token); }
        catch (OperationCanceledException) { _tweakNotice = _virusNotice = _closing ? null : L["TuningCancelled"]; }
        catch (Exception error) { _tweakNotice = L.Format("TuningError", error.Message); }
        finally
        {
            _tuningBusy = null;
            _busyDetail = null;
            _noCancel = false;
            _tuningCancellation = null;
            Refresh();
        }
    }

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception error) { _tweakNotice = L.Format("TuningError", error.Message); Refresh(); }
    }

    // ───────────── Твики ─────────────

    public string TweakNotice => _tweakNotice ?? string.Empty;
    public bool HasTweakNotice => !string.IsNullOrEmpty(_tweakNotice);
    public string TweakSummary
    {
        get
        {
            if (_tweakStatus.Count == 0)
                return L["TweaksLoading"];
            var applied = _tweakStatus.Count(s => s.State == TweakState.Applied);
            var recommended = _tweakStatus.Count(s => s.Definition.Recommended && s.Available && s.State != TweakState.Applied);
            return L.Format("TweaksSummary", applied, _tweakStatus.Count, recommended);
        }
    }

    public IReadOnlyList<TweakGroup> TweakGroups => _tweakStatus
        .GroupBy(s => s.Definition.Category)
        .OrderBy(g => g.Key)
        .Select(g => new TweakGroup(L["Cat." + g.Key], g.Select(TweakRowOf).ToArray()))
        .ToArray();

    private TweakRow TweakRowOf(TweakStatus status)
    {
        var language = LanguageCode;
        var d = status.Definition;
        var badges = new List<string>();
        if (d.Recommended) badges.Add(L["BadgeRecommended"]);
        if (d.Reboot) badges.Add(L["BadgeReboot"]);
        if (d.Risk != TweakRisk.Low) badges.Add(L["BadgeRisk" + d.Risk]);
        var (state, color) = status switch
        {
            { Available: false, Note: "laptop" } => (L["TweakLaptop"], Grey),
            { Available: false, Note: "x3d" } => (L["TweakX3D"], Yellow),
            { Available: false } => (L["TweakMissing"], Grey),
            { State: TweakState.Applied, Journaled: true } => (L["TweakOnByUs"], Green),
            { State: TweakState.Applied } => (L["TweakOnAlready"], Green),
            { State: TweakState.Partial } => (L["TweakPartial"], Yellow),
            _ => (L["TweakOff"], Grey),
        };
        var isOn = _pendingTweak is { } pending && pending.Id == d.Id
            ? pending.On
            : status.State == TweakState.Applied || (status.State == TweakState.Partial && status.Journaled);
        // Включить можно всегда, если твик доступен. Выключить — только то, что включал GameTune (знаем исходные значения).
        var canToggle = status.Available && (!isOn || status.Journaled);
        return new TweakRow(d.Id, d.Name.Get(language), d.Description.Get(language), isOn, canToggle && !TuningBusy, string.Join(" · ", badges), state, color);
    }

    private string LanguageCode => L.Culture.TwoLetterISOLanguageName switch { "ru" => "ru", "uk" => "uk", _ => "en" };

    private async Task LoadTweaksAsync(CancellationToken cancellationToken)
    {
        _tweakStatus = await Task.Run(() => Tweaks.GetStatusAsync(cancellationToken), cancellationToken);
    }

    private async Task ToggleTweakAsync(string id, CancellationToken cancellationToken)
    {
        var status = _tweakStatus.FirstOrDefault(s => s.Definition.Id == id);
        var turnOff = status is { Journaled: true } && status.State != TweakState.NotApplied;
        _pendingTweak = (id, !turnOff);
        Refresh();
        TweakResult result;
        try
        {
            result = await Task.Run(() => turnOff
                ? Tweaks.RevertAsync(id, true, cancellationToken)
                : Tweaks.ApplyAsync(id, true, cancellationToken), cancellationToken);
        }
        finally
        {
            _pendingTweak = null;
        }
        _tweakNotice = result.Success
            ? L.Format(turnOff ? "TweakReverted" : "TweakApplied", Tweaks.Find(id).Name.Get(LanguageCode))
            : L.Format("TweakFailed", Tweaks.Find(id).Name.Get(LanguageCode), ErrorText(result.Error));
        _rebootPending |= result.RebootRequired;
        await LoadTweaksAsync(cancellationToken);
    }

    private string ErrorText(string? error) => error switch
    {
        "laptop" => L["TweakLaptop"],
        "x3d" => L["TweakX3D"],
        "not-journaled" => L["TweakNotJournaled"],
        null => "?",
        _ => error,
    };

    private async Task<(int Applied, int Failed)> ApplyRecommendedCoreAsync(CancellationToken cancellationToken)
    {
        await LoadTweaksAsync(cancellationToken);
        var pending = _tweakStatus.Where(s => s.Definition.Recommended && s.Available && s.State != TweakState.Applied).ToArray();
        int applied = 0, failed = 0;
        var explorer = false;
        foreach (var status in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Task.Run(() => Tweaks.ApplyAsync(status.Definition.Id, false, cancellationToken), cancellationToken);
            if (result.Success) applied++; else failed++;
            _rebootPending |= result.RebootRequired;
            explorer |= result.Success && status.Definition.RestartExplorer;
        }
        if (explorer)
            await new WindowsSystemCommands().RestartExplorerAsync(cancellationToken);
        await LoadTweaksAsync(cancellationToken);
        return (applied, failed);
    }

    private async Task ApplyRecommendedAsync(CancellationToken cancellationToken)
    {
        var (applied, failed) = await ApplyRecommendedCoreAsync(cancellationToken);
        _tweakNotice = L.Format("TweaksAppliedMany", applied) + (failed > 0 ? " " + L.Format("TweaksFailedMany", failed) : "");
    }

    private async Task RevertAllAsync(CancellationToken cancellationToken)
    {
        int reverted = 0, failed = 0;
        var explorer = false;
        await LoadTweaksAsync(cancellationToken);
        foreach (var status in _tweakStatus.Where(s => s.Journaled).ToArray())
        {
            var result = await Task.Run(() => Tweaks.RevertAsync(status.Definition.Id, false, cancellationToken), cancellationToken);
            if (result.Success) reverted++; else failed++;
            _rebootPending |= result.RebootRequired;
            explorer |= result.Success && status.Definition.RestartExplorer;
        }
        if (explorer)
            await new WindowsSystemCommands().RestartExplorerAsync(cancellationToken);
        await LoadTweaksAsync(cancellationToken);
        _tweakNotice = L.Format("TweaksRevertedMany", reverted) + (failed > 0 ? " " + L.Format("TweaksFailedMany", failed) : "");
    }

    // ───────────── Точки восстановления ─────────────

    public string RestoreNotice => _restoreNotice ?? string.Empty;
    public IReadOnlyList<DisplayRow> RestorePointRows => _restorePoints.Take(6)
        .Select(p => new DisplayRow(p.Description, p.Created.ToString("g", L.Culture))).ToArray();

    private async Task CreateRestorePointAsync(CancellationToken cancellationToken)
    {
        await RestorePoints.CreateAsync("GameTune " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), cancellationToken);
        _restoreNotice = L["RestoreCreated"];
        _restorePoints = await RestorePoints.ListAsync(cancellationToken);
    }

    private async Task LoadRestorePointsAsync(CancellationToken cancellationToken) =>
        _restorePoints = await RestorePoints.ListAsync(cancellationToken);

    // ───────────── Защита ─────────────

    public string DefenderState
    {
        get
        {
            if (!_defenderLoaded)
                return L["DefenderLoading"];
            if (_defender is null)
                return L["DefenderUnknown"];
            if (!_defender.IsPrimary)
                return L["DefenderPassive"];
            return _defender.RealTimeProtection ? L["DefenderOn"] : L["DefenderRealtimeOff"];
        }
    }

    public string DefenderStateColor => _defender switch
    {
        null => Grey,
        { IsPrimary: false } => Yellow,
        { RealTimeProtection: false } => Red,
        _ => Green,
    };

    public IReadOnlyList<DisplayRow> DefenderRows
    {
        get
        {
            if (_defender is not { } d)
                return [];
            string When(DateTime? value) => value is { } date ? date.ToString("g", L.Culture) : L["Never"];
            return
            [
                new(L["DefenderSignatures"], When(d.SignaturesUpdated)),
                new(L["DefenderLastQuick"], When(d.LastQuickScan)),
                new(L["DefenderLastFull"], When(d.LastFullScan)),
            ];
        }
    }

    public string VirusSummary => _virusNotice ?? _virusResult switch
    {
        null => string.Empty,
        { Error: "no-defender" } => L["DefenderMissing"],
        { Error: { } error } => L.Format("TuningError", error),
        { ThreatsFound: false } => L[_virusResult.Kind == ScanKind.Full ? "VirusCleanFull" : "VirusCleanQuick"],
        _ => L.Format("VirusFound", _virusResult.Threats.Count(t => t.Active), _virusResult.Threats.Count),
    };

    public IReadOnlyList<DisplayRow> ThreatRows => _virusResult?.Threats.Select(t => new DisplayRow(t.Name,
        (t.Active ? L["ThreatActive"] : L["ThreatHandled"]) + (t.Resources.Count > 0 ? " · " + t.Resources[0] : ""),
        t.Active ? Red : Grey)).ToArray() ?? [];

    private async Task LoadDefenderAsync(CancellationToken cancellationToken)
    {
        _defender = await Defender.GetStatusAsync(cancellationToken);
        _defenderLoaded = true;
    }

    private async Task<ScanResult?> VirusScanCoreAsync(ScanKind kind, CancellationToken cancellationToken)
    {
        _virusNotice = null;
        _virusResult = null;
        if (!_defenderLoaded)
            await LoadDefenderAsync(cancellationToken);
        if (_defender is { IsPrimary: false })
        {
            _virusNotice = L["DefenderPassive"];
            return null;
        }
        _tuningBusy = "VirusUpdating";
        Refresh();
        await Defender.UpdateSignaturesAsync(cancellationToken);
        _tuningBusy = kind == ScanKind.Full ? "VirusScanningFull" : "VirusScanning";
        Refresh();
        _virusResult = await Defender.ScanAsync(kind, cancellationToken);
        await LoadDefenderAsync(cancellationToken);
        return _virusResult;
    }

    private Task VirusScanAsync(ScanKind kind, CancellationToken cancellationToken) => VirusScanCoreAsync(kind, cancellationToken);

    private async Task RemoveThreatsAsync(CancellationToken cancellationToken)
    {
        await Defender.RemoveActiveThreatsAsync(cancellationToken);
        _virusResult = _virusResult! with { Threats = await Defender.GetThreatsAsync(cancellationToken) };
        _virusNotice = _virusResult.Threats.Any(t => t.Active) ? L["VirusRemoveFailed"] : L["VirusRemoved"];
    }

    // ───────────── Очистка ─────────────

    public IReadOnlyList<CleanupRow> CleanupRows => Cleaner.Categories.Select(c =>
    {
        var estimate = _cleanupEstimates.FirstOrDefault(e => e.Id == c.Id);
        var done = _cleanupResults.FirstOrDefault(r => r.Id == c.Id);
        var size = done is not null ? L.Format("CleanupFreed", Bytes(done.FreedBytes))
            : estimate is not null ? Bytes(estimate.Bytes) : "—";
        return new CleanupRow(c.Id, L["Clean." + c.Id], L["Clean." + c.Id + ".Hint"], size, _cleanupSelected.Contains(c.Id), !TuningBusy);
    }).ToArray();

    public string CleanupSummary
    {
        get
        {
            if (_cleanupResults.Count > 0)
                return L.Format("CleanupDone", Bytes(_cleanupResults.Sum(r => r.FreedBytes)), _cleanupResults.Sum(r => r.SkippedFiles));
            if (_cleanupEstimates.Count > 0)
                return L.Format("CleanupFound", Bytes(_cleanupEstimates.Where(e => _cleanupSelected.Contains(e.Id)).Sum(e => e.Bytes)));
            return L["CleanupIntro"];
        }
    }

    private async Task EstimateCleanupAsync(CancellationToken cancellationToken)
    {
        _cleanupResults = [];
        _cleanupEstimates = await Cleaner.EstimateAsync(cancellationToken);
    }

    private async Task<long> CleanCoreAsync(IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        var results = new List<CleanupResult>();
        foreach (var id in ids.ToArray())
        {
            results.Add(await Cleaner.CleanAsync(id, cancellationToken));
            _cleanupResults = results.ToArray();
            Refresh();
        }
        _cleanupEstimates = await Cleaner.EstimateAsync(cancellationToken);
        return results.Sum(r => r.FreedBytes);
    }

    private Task CleanSelectedAsync(CancellationToken cancellationToken) => CleanCoreAsync(_cleanupSelected, cancellationToken);

    public string Bytes(long bytes)
    {
        string[] units = [L["UnitB"], L["UnitKB"], L["UnitMB"], L["UnitGB"]];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString(unit == 0 ? "0" : "0.0", L.Culture) + " " + units[unit];
    }

    // ───────────── Автозагрузка ─────────────

    public string StartupSummary => _startupNotice ?? (_startupItems.Count == 0
        ? L["StartupIntro"]
        : L.Format("StartupCount", _startupItems.Count(i => i.Enabled), _startupItems.Count));

    public IReadOnlyList<StartupRow> StartupRows => _startupItems.Select(i => new StartupRow(i.Key, i.Name,
        i.Publisher ?? i.Description ?? L["UnknownPublisher"], i.Command,
        _pendingStartup is { } pending && pending.Key == i.Key ? pending.On : i.Enabled)).ToArray();

    private async Task LoadStartupAsync(CancellationToken cancellationToken) =>
        _startupItems = await Task.Run(StartupManager.List, cancellationToken);

    private async Task ToggleStartupAsync(string key, CancellationToken cancellationToken)
    {
        var item = _startupItems.FirstOrDefault(i => i.Key == key);
        if (item is null)
            return;
        _pendingStartup = (key, !item.Enabled);
        Refresh();
        try { await Task.Run(() => StartupManager.SetEnabled(item, !item.Enabled), cancellationToken); }
        finally { _pendingStartup = null; }
        _startupNotice = L.Format(item.Enabled ? "StartupDisabled" : "StartupEnabled", item.Name);
        await LoadStartupAsync(cancellationToken);
    }

    // ───────────── Одна кнопка ─────────────

    private static readonly string[] BoostOrder = ["restore", "scan", "tweaks", "clean"];

    public string BoostTitle => L[_boostTitle];
    public bool BoostAwaitingStart => _boostConsent && !TuningBusy;
    public bool BoostRestore => _boostRestore;
    public bool BoostScan => _boostScan;
    public bool BoostTweaks => _boostTweaks;
    public bool BoostClean => _boostClean;
    public bool HasBoostSummary => _boostSummary.Count > 0;
    public IReadOnlyList<DisplayRow> BoostSummary => _boostSummary;

    public string BoostTweakList
    {
        get
        {
            var names = _tweakStatus.Where(s => s.Definition.Recommended && s.Available && s.State != TweakState.Applied)
                .Select(s => s.Definition.Name.Get(LanguageCode)).ToArray();
            return names.Length == 0 ? L["BoostNothingToTweak"] : string.Join(", ", names);
        }
    }

    public IReadOnlyList<StageRow> BoostStages => BoostOrder.Select(key =>
    {
        var name = L["BoostStep_" + key];
        if (!_boostStages.TryGetValue(key, out var stage))
            return new StageRow(name, IsBoostOn(key) ? L["Waiting"] : L["Skipped"], Grey);
        return new StageRow(name, stage.Detail, stage.State switch
        {
            "active" => Orange,
            "done" => Green,
            "warn" => Yellow,
            "failed" => Red,
            _ => Grey,
        });
    }).ToArray();

    private bool IsBoostOn(string key) => key switch
    {
        "restore" => _boostRestore,
        "scan" => _boostScan,
        "tweaks" => _boostTweaks,
        _ => _boostClean,
    };

    /// <summary>Главная кнопка: показывает, что будет сделано, и ждёт «Начать».</summary>
    private void OpenBoost()
    {
        if (TuningBusy)
        {
            Navigate(PageId.Boost);
            return;
        }
        _boostConsent = true;
        _boostStages.Clear();
        _boostSummary = [];
        _boostTitle = "BoostReady";
        Navigate(PageId.Boost);
        Refresh();
        if (_tweakStatus.Count == 0 && _audit is null)
            Run("TweaksLoading", LoadTweaksAsync);
    }

    private void Stage(string key, string state, string detail)
    {
        _boostStages[key] = (state, detail);
        Refresh();
    }

    private async Task BoostAsync(CancellationToken cancellationToken)
    {
        _boostConsent = false;
        _boostStages.Clear();
        _boostSummary = [];
        _boostTitle = "BoostRunning";
        var summary = new List<DisplayRow>();
        foreach (var key in BoostOrder.Where(k => !IsBoostOn(k)))
            Stage(key, "skipped", L["Skipped"]);

        if (_boostRestore)
        {
            Stage("restore", "active", L["Active"]);
            try
            {
                await RestorePoints.CreateAsync("GameTune " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), cancellationToken);
                Stage("restore", "done", L["RestoreCreated"]);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Откат твиков всё равно возможен по журналу GameTune — продолжаем, но честно предупреждаем.
                Stage("restore", "warn", L.Format("RestoreFailed", error.Message));
            }
        }

        if (_boostScan)
        {
            Stage("scan", "active", L["VirusScanning"]);
            var result = await VirusScanCoreAsync(ScanKind.Quick, cancellationToken);
            _tuningBusy = "BoostRunning";
            if (result is null)
                Stage("scan", "warn", _virusNotice ?? L["DefenderUnknown"]);
            else if (result.Error is not null)
                Stage("scan", "failed", VirusSummary);
            else
                Stage("scan", result.Threats.Any(t => t.Active) ? "failed" : "done", VirusSummary);
            summary.Add(new(L["BoostStep_scan"], VirusSummary, result is { Completed: true, ThreatsFound: false } ? Green : Yellow));
        }

        if (_boostTweaks)
        {
            Stage("tweaks", "active", L["Active"]);
            var (applied, failed) = await ApplyRecommendedCoreAsync(cancellationToken);
            var text = L.Format("TweaksAppliedMany", applied) + (failed > 0 ? " " + L.Format("TweaksFailedMany", failed) : "");
            Stage("tweaks", failed > 0 ? "warn" : "done", text);
            summary.Add(new(L["BoostStep_tweaks"], text, failed > 0 ? Yellow : Green));
        }

        if (_boostClean)
        {
            Stage("clean", "active", L["Active"]);
            var freed = await CleanCoreAsync(Cleaner.Categories.Where(c => c.DefaultOn).Select(c => c.Id), cancellationToken);
            Stage("clean", "done", L.Format("CleanupFreed", Bytes(freed)));
            summary.Add(new(L["BoostStep_clean"], L.Format("CleanupFreed", Bytes(freed)), Green));
        }

        if (_rebootPending)
            summary.Add(new(L["RebootTitle"], L["RebootText"], Yellow));
        _boostSummary = summary;
        _boostTitle = "BoostDone";
    }

    /// <summary>Подгрузка данных при первом открытии страницы.</summary>
    private void OnPageOpened(PageId page)
    {
        if (_audit is not null || TuningBusy)
            return;
        switch (page)
        {
            case PageId.Tweaks when _tweakStatus.Count == 0:
                Run("TweaksLoading", LoadTweaksAsync);
                break;
            case PageId.Protection when !_defenderLoaded:
                Run("DefenderLoading", LoadDefenderAsync);
                break;
            case PageId.Cleanup when _cleanupEstimates.Count == 0:
                Run("CleanupEstimating", EstimateCleanupAsync);
                break;
            case PageId.Startup when _startupItems.Count == 0:
                Run("StartupLoading", LoadStartupAsync);
                break;
            case PageId.Hardware when _hw is null || _hwError is not null:
                Run("HwLoading", LoadHardwareAsync);
                break;
            case PageId.Drivers when !_driversChecked:
                Run("DriversChecking", CheckDriversAsync);
                break;
            case PageId.Recovery when _restorePoints.Count == 0:
                Run("RestoreLoading", async ct => { await LoadRestorePointsAsync(ct); await LoadTweaksAsync(ct); });
                break;
        }
    }

    public bool IsRecovery => CurrentPage == PageId.Recovery;
    public bool HasJournaledTweaks => _tweakStatus.Any(s => s.Journaled);
}

using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.IO;
using GameTune.Diagnostics;
using GameTune.Maintenance;
using GameTune.Optimization;
using GameTune.Recovery;
using GameTune.Storage;

namespace GameTune.App;

public enum PageId { Home, Diagnostics, Tools, WindowsTools, History, Recovery, About, Run, Settings, Support, Optimization, Tweaks, Protection, Cleanup, Startup, Boost, Drivers, Monitor, Hardware }

public sealed record NavItem(PageId Id, Geometry Icon, string Name);
public sealed class Choice(string id, string name) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id { get; } = id;
    public string Name { get; private set; } = name;

    internal void Rename(string name)
    {
        if (Name == name)
            return;
        Name = name;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
    }
}
public sealed record DisplayRow(string Name, string Detail, string Color = "#F4F2EF", string? Source = null);

public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly string BuildVersion = typeof(MainViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";
    private static readonly (PageId Page, string Icon)[] Menu =
    [
        (PageId.Home, "HomeIcon"), (PageId.Tweaks, "BoltIcon"), (PageId.Protection, "ShieldIcon"), (PageId.Cleanup, "BroomIcon"),
        (PageId.Monitor, "PulseIcon"), (PageId.Startup, "PowerIcon"), (PageId.Drivers, "DriverIcon"), (PageId.Hardware, "ChipIcon"), (PageId.Diagnostics, "ScanIcon"), (PageId.Tools, "ToolsIcon"),
        (PageId.WindowsTools, "WindowsIcon"),
        (PageId.History, "TimeIcon"), (PageId.Recovery, "UndoIcon"), (PageId.About, "InfoIcon"),
    ];
    private static readonly string[] ScanStages = ["inventory", "events", "summary"];
    private static readonly string[] ExtraMetrics =
        ["board", "bios", "ram_modules", "display_modes", "temperature", "vram", "memory_tuning", "display_advanced", "storage_health"];
    private static readonly HashSet<string> EventFindings =
        ["unexpected_shutdowns", "hardware_error_events", "disk_error_events", "disk_io_events", "display_reset_events", "memory_pressure_events"];
    private readonly Func<string, Geometry> _icon;
    private readonly WindowsDiagnostics _diagnostics = new();
    private readonly LocalStore _store;
    private readonly Action<string>? _audit;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _settingWrites = new(1);
    private CancellationTokenSource? _scan;
    private Task? _initializeTask;
    private Task? _scanTask;
    private Task? _sampleTask;
    private Task? _settingsTask;
    private DiagnosticReport? _report;
    private ScanStep? _step;
    private IReadOnlyList<ScanRun> _history = [];
    private LoadSample? _sample;
    private AppSettings _settings = new();
    private string _status = "ready";
    private string _draftLanguage = "system";
    private string? _notice;
    private bool _initializing = true;
    private bool _loadedSettings;
    private bool _sampling;
    private bool _details;
    private bool _hasRunPage;
    private bool _inventoryOnly;
    private bool _collecting;
    private bool _closing;
    private bool _disposed;

    public MainViewModel(Func<string, Geometry> icon, LocalStore? store = null, Action<string>? audit = null)
    {
        _icon = icon;
        _store = store ?? new LocalStore();
        _audit = audit;
        _recovery = new PowerRecovery(_power, Path.Combine(_store.DirectoryPath, "power-recovery"));
        _optimization = new OptimizationWorkflow(_power, _recovery, _benchmark.MeasureAsync);
        Languages = [new("system", L["SystemLanguage"]), new("uk", "Українська"), new("en", "English"), new("ru", "Русский")];
        RebuildNavigation();
        NavigateCommand = new Relay(value => { if (value is PageId page) Navigate(page); }, _ => !_closing);
        RunCommand = new Relay(_ => _scanTask = ScanAsync(), _ => CanBeginDiagnostic);
        CancelCommand = new Relay(_ => CancelScan(), _ => _collecting && _scan is { IsCancellationRequested: false });
        DetailsCommand = new Relay(_ => { _details = !_details; Refresh(); });
        SampleCommand = new Relay(_ => _sampleTask = SampleAsync(), _ => !_closing && !_sampling && !ExtraWork);
        ApplyLanguageCommand = new Relay(_ => CommitLanguage(), _ => !_closing && LanguageChoice != CommittedLanguage);
        // Главная кнопка: точка восстановления → проверка Defender → рекомендуемые твики → очистка.
        OptimizeCommand = new Relay(_ => OpenBoost(), _ => !_closing && !_initializing);
        DeepAnalysisCommand = new Relay(_ => _optimizationTask = OptimizeAsync(), _ => CanBeginDiagnostic && !_sampling);
        InitializeTuningCommands();
        InitializeDriverCommands();
        InitializeHardwareCommands();
        Monitor = new MonitorViewModel(L, Path.Combine(_store.DirectoryPath, "monitor-settings.json"), _audit is not null);
        ConfirmOptimizationCommand = new Relay(_ => SetConsent(true), _ => IsAwaitingConsent);
        DeclineOptimizationCommand = new Relay(_ => SetConsent(false), _ => IsAwaitingConsent);
        CancelOptimizationCommand = new Relay(_ => _optimizationCancellation?.Cancel(),
            _ => _optimizationCancellation is { IsCancellationRequested: false });
        RestorePowerCommand = new Relay(_ => _restoreTask = RestorePowerAsync(), _ => CanRestorePower);
        BenchmarkCommand = new Relay(_ => _benchmarkTask = MeasureBenchmarkAsync(), _ => CanUseMeasurementTools);
        NetworkCommand = new Relay(_ => _networkTask = MeasureNetworkAsync(), _ => CanUseMeasurementTools);
        InspectSystemCommand = new Relay(_ => _inspectionTask = InspectSystemAsync(), _ => CanUseMeasurementTools);
        WindowsSettingsCommand = new Relay(OpenWindowsSetting, p => _audit is null && CanBeginDiagnostic && p is WindowsPageTarget);
        GatewayCommand = new Relay(_ => _gatewayTask = MeasureGatewayAsync(), _ => _audit is null && CanUseMeasurementTools);
        HealthAvailabilityCommand = new Relay(_ => _maintenanceTask = CheckHealthAvailabilityAsync(), _ => CanUseMeasurementTools);
        SelectHealthCommand = new Relay(SelectHealthOperation, p => _audit is null && CanUseMeasurementTools &&
            _healthAvailable == true && p is WindowsHealthOperation);
        RunHealthCommand = new Relay(_ => _maintenanceTask = RunHealthAsync(), _ => _audit is null && CanUseMeasurementTools &&
            _healthAvailable == true && _pendingHealth is not null);
        CancelHealthCommand = new Relay(_ => SelectHealthOperation(null), _ => _pendingHealth is not null);
        SelectFrameTargetCommand = new Relay(_ => SelectFrameTarget(), _ => _audit is null && CanUseMeasurementTools);
        CaptureFramesCommand = new Relay(_ => _frameTask = CaptureFramesAsync(), _ => _audit is null && CanUseMeasurementTools && HasFrameTarget);
        CancelFrameCaptureCommand = new Relay(_ => _frameCancellation?.Cancel(), _ => _frameCancellation is { IsCancellationRequested: false });
        ResetFramesCommand = new Relay(_ => ResetFrameReadings(), _ => !FrameCaptureRunning);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public Localization L { get; } = new();
    /// <summary>Мониторинг датчиков и оверлей поверх игр.</summary>
    public MonitorViewModel Monitor { get; }
    public PageId CurrentPage { get; private set; }
    public IReadOnlyList<NavItem> Navigation { get; private set; } = [];
    public NavItem? SelectedNavigation
    {
        get => Navigation.FirstOrDefault(item => item.Id == CurrentPage);
        set { if (value is not null) Navigate(value.Id); }
    }

    public IReadOnlyList<Choice> Languages { get; }
    public string LanguageChoice
    {
        get => _draftLanguage;
        set
        {
            if (_closing || value is not ("system" or "ru" or "uk" or "en") || value == LanguageChoice)
                return;

            _draftLanguage = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageChoice)));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    private string CommittedLanguage => _settings.Language ?? "system";
    public bool Animations
    {
        get => _settings.Animations;
        set
        {
            if (_closing || value == Animations)
                return;

            _settings = _settings with { Animations = value };
            Refresh();
            _settingsTask = SaveSettingsAsync(_settings);
        }
    }
    public bool UseMotion => Animations && SystemParameters.ClientAreaAnimation;

    public ICommand NavigateCommand { get; }
    public ICommand RunCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DetailsCommand { get; }
    public ICommand SampleCommand { get; }
    public ICommand ApplyLanguageCommand { get; }

    public bool IsRunning => _scan is not null;
    public bool IsCollecting => _collecting;
    public bool CanRetry => !IsRunning && _hasRunPage;
    public bool HasReport => _report is not null;
    public bool ShowPulse => _collecting && _scan is { IsCancellationRequested: false } && UseMotion && Progress < 1;
    public bool IsSettings => CurrentPage == PageId.Settings;
    public bool ShowDetailsToggle => CurrentPage == PageId.Diagnostics && HasReport;
    public bool HasPanelAction => PanelAction is not null;
    public ICommand? PanelAction => CurrentPage switch
    {
        PageId.Diagnostics => RunCommand,
        PageId.Tools => SampleCommand,
        _ => null,
    };
    public string PanelActionLabel => L[CurrentPage == PageId.Tools ? "Measure" : "ScanAgain"];
    public string PanelTitle => L[CurrentPage.ToString()];
    public string PanelText => L[CurrentPage + "Text"];
    public string Cpu => HardwareValue("cpu");
    public string Gpu => HardwareValue("gpu");
    public string Ram => HardwareValue("ram");
    public string CpuLabel => CompactHardware(Cpu);
    public string GpuLabel => CompactHardware(Gpu);
    public string RamLabel => _report?.Hardware.FirstOrDefault(row => row.Key == "ram_modules")?.Value is { } modules
        ? string.Join("; ", modules.Split("; ").Select(CompactHardware)) : Ram.Split(';', 2)[0];
    public string Footer => L[_closing ? "Closing" : _notice ?? (_initializing ? "Initializing" : _collecting ? _status : "LocalMode")];
    public string RunTitle => L[_status];
    public double Progress => _step is { Total: > 0 } step ? Math.Clamp((double)step.Completed / step.Total, 0, 1) : 0;
    public string ProgressLabel => Progress.ToString("P0", L.Culture);
    public string RunSummary => _status == "completed" && _report is not null
        ? L["RunSummary"]
        : L[_status == "failed" ? "RunFailed" : _status == "cancelled" ? "RunCancelled" : "StageCount"];
    public bool HasRunStats => _status == "completed" && _report is not null;
    public IReadOnlyList<DisplayRow> RunStats => HasRunStats && _report is { } report
        ? [
            new(L["StatsChecks"], report.ComponentsChecked.ToString("N0", L.Culture)),
            new(L["StatsFindings"], report.Findings.Count.ToString("N0", L.Culture)),
            new(L["StatsChanges"], _tweakStatus.Count(t => t.Journaled).ToString("N0", L.Culture))
        ]
        : [];
    public sealed record SupportRow(string Name, string Detail, string? Url, string? Copy, string NoticeKey, string Button, string? Qr)
    {
        public bool HasCopy => Copy is not null;
        public bool HasQr => Qr is not null;
    }
    public IReadOnlyList<SupportRow> SupportRows =>
        SupportLinks.Configured.Select(m => new SupportRow(L[m.NameKey], L[m.DetailKey],
            SupportLinks.IsSafeUrl(m.Url) ? m.Url : null, m.Copy.Length > 0 ? m.Copy : null, m.NoticeKey, L[m.ButtonKey],
            m.Qr.Length > 0 ? "pack://application:,,,/Assets/" + m.Qr : null)).ToArray();
    // Одна кнопка: при необходимости копирует адрес получателя, затем открывает страницу оплаты.
    public ICommand SupportGoCommand => _supportGo ??= new Relay(p =>
    {
        if (p is not SupportRow row) return;
        if (row.Copy is { } text)
        {
            try
            {
                System.Windows.Clipboard.SetText(text);
                _notice = row.NoticeKey;
            }
            catch (System.Runtime.InteropServices.ExternalException) { _notice = "SupportCopyFailed"; }
            Refresh();
        }
        if (row.Url is { } url)
            Safe(() => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }));
    }, p => p is SupportRow && _audit is null);
    private ICommand? _supportGo;
    public bool HasSupportMethods => SupportLinks.Configured.Any();
    public string SupportIntro => L[HasSupportMethods ? "SupportTextReady" : "SupportText"];

    public IReadOnlyList<DisplayRow> Steps => ScanStages.Select((key, index) =>
    {
        if (index < (_step?.Completed ?? 0))
            return new DisplayRow(L[key], L["Done"], "#59D293");
        if (_collecting && index == (_step?.Completed ?? 0))
            return new DisplayRow(L[key], L["Active"], "#FF663F");
        return new DisplayRow(L[key], L[_collecting ? "Waiting" : "Skipped"], "#ACA9AE");
    }).ToArray();

    public IReadOnlyList<DisplayRow> PanelRows => CurrentPage switch
    {
        PageId.Diagnostics => DiagnosticRows(),
        PageId.Tools => ToolRows(),
        PageId.History => HistoryRows(),
        PageId.Recovery => RecoveryRows(),
        PageId.About => [new(L["Build"], $"{BuildVersion} · Windows x64 · .NET 10"),
            new(L["Privacy"], L["PrivacyText"])],
        _ => [],
    };

    public Task InitializeAsync(AppSettings? settings = null) => _initializeTask ??= InitializeCoreAsync(settings);

    private async Task InitializeCoreAsync(AppSettings? preloaded)
    {
        try
        {
            try
            {
                var settings = preloaded ?? await Task.Run(_store.LoadSettings, _lifetime.Token);
                if (_disposed)
                    return;
                _settings = settings.Language is null or "en" or "ru" or "uk" ? settings : settings with { Language = null };
                _loadedSettings = true;
                _draftLanguage = CommittedLanguage;
                ApplyLanguage();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _notice = "StoreError";
            }
            await RefreshHistoryAsync();
            await RefreshRecoveryAsync();
            var report = await _diagnostics.InventoryAsync(_lifetime.Token);
            if (!_closing)
            {
                _report = report;
                _inventoryOnly = true;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _notice = "DiagnosticError"; }
        finally
        {
            _initializing = false;
            Refresh();
            if (!_closing)
                _audit?.Invoke("ready");
        }
    }

    private async Task ScanAsync()
    {
        if (!CanBeginDiagnostic)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scan = cancellation;
        _step = null;
        _report = null;
        _inventoryOnly = false;
        _notice = null;
        _status = "Scanning";
        _collecting = true;
        _audit?.Invoke("scan-start");
        if (!_hasRunPage)
        {
            _hasRunPage = true;
            RebuildNavigation();
        }
        Navigate(PageId.Run);
        Refresh();
        var started = DateTimeOffset.Now;
        try
        {
            var progress = new Progress<ScanStep>(step =>
            {
                if (_closing || _scan != cancellation || cancellation.IsCancellationRequested)
                    return;
                _step = step;
                Refresh();
            });
            _report = await _diagnostics.ScanAsync(progress, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _step = new ScanStep(ScanStages.Length, ScanStages.Length, "summary");
            _status = "completed";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { _report = null; _status = "cancelled"; }
        catch (Exception) { _status = "failed"; }
        finally
        {
            _collecting = false;
            Refresh();
        }

        try
        {
            if (!_closing || _status == "completed")
            {
                var run = new ScanRun(started, _report?.ComponentsChecked ?? 0, _report?.Findings.Count ?? 0, _status);
                await Task.Run(() => _store.AddRun(run));
                if (!_closing)
                    await RefreshHistoryAsync();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _notice = "StoreError"; }
        finally
        {
            _scan = null;
            Refresh();
            _audit?.Invoke("scan-" + _status);
        }
    }

    private void CancelScan()
    {
        _status = "Cancelling";
        _scan?.Cancel();
        Refresh();
    }

    private async Task SampleAsync()
    {
        if (_closing || _sampling)
            return;
        _sampling = true;
        Refresh();
        try { _sample = await WindowsDiagnostics.SampleAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _notice = "DiagnosticError"; }
        finally { _sampling = false; Refresh(); }
    }

    private async Task RefreshHistoryAsync()
    {
        try
        {
            (_history, _optimizationHistory) = await Task.Run(
                () => (_store.ReadRuns(), _store.ReadOptimizationRuns()), _lifetime.Token);
        }
        catch (Exception error) when (error is not OperationCanceledException) { _notice = "StoreError"; }
        Refresh();
    }

    private async Task SaveSettingsAsync(AppSettings settings)
    {
        await _settingWrites.WaitAsync();
        try { await Task.Run(() => _store.SaveSettings(settings)); }
        catch (Exception) { _notice = "StoreError"; Refresh(); }
        finally { _settingWrites.Release(); }
    }

    internal async Task SaveWindowLayoutAsync(WindowLayout layout)
    {
        if (!_loadedSettings || !layout.IsValid || _settings.Window == layout)
            return;
        _settings = _settings with { Window = layout };
        await SaveSettingsAsync(_settings);
    }

    private DisplayRow[] DiagnosticRows()
    {
        if (_report is null)
            return [new(L[_initializing || IsRunning ? "Initializing" : "NoReport"], L["ReadOnly"])];

        var rows = _report.Findings.Select(finding => new DisplayRow(
            L.Contains(finding.Key) ? L[finding.Key] : L["Finding"],
            FindingDetail(finding), finding.Level switch
            {
                FindingLevel.Error => "#FF8582",
                FindingLevel.Warning => "#E6B26A",
                _ => "#F4F2EF",
            })).ToList();
        if (_inventoryOnly)
            rows.Insert(0, new(L["InventoryOnly"], L["InventoryOnlyHint"]));
        else if (rows.Count == 0)
            rows.Add(new(L["NoFindings"], L["FindingsScope"]));

        rows.AddRange(_report.Hardware.Where(row => _details || row.Key is "cpu" or "gpu" or "ram" or "os")
            .Select(row => new DisplayRow(L.Contains(row.Key) ? L[row.Key] : row.Key, LocalizeValue(row.Value))));
        if (_details)
        {
            var present = _report.Hardware.Select(row => row.Key).ToHashSet();
            rows.AddRange(ExtraMetrics.Where(key => !present.Contains(key))
                .Select(key => new DisplayRow(L[key], L["Unavailable"])));
        }
        return rows.ToArray();
    }

    private string FindingDetail(Finding finding)
    {
        if (EventFindings.Contains(finding.Key) && finding.Arguments is [int count])
        {
            var total = count == 100 ? "100+" : count.ToString("N0", L.Culture);
            var detail = L.Format("EventDetail", total);
            return finding.Key == "unexpected_shutdowns" ? $"{detail} {L["ShutdownHint"]}" : detail;
        }

        if (finding.Key == "low_disk_space" && finding.Arguments is [bool system, double free, double capacity])
            return L.Format(system ? "SystemSpaceDetail" : "SpaceDetail", free, capacity);

        var key = "Detail." + finding.Key;
        return L.Contains(key) ? L.Format(key, finding.Arguments.ToArray()) : finding.Detail;
    }

    private string HardwareValue(string key) => LocalizeValue(_report?.Hardware.FirstOrDefault(row => row.Key == key)?.Value);
    private string LocalizeValue(string? value) => string.IsNullOrWhiteSpace(value) ? L["Unavailable"] : value;
    private static string CompactHardware(string name) => name.Split("; ", 2, StringSplitOptions.None)[0]
        .Split(" (", 2, StringSplitOptions.None)[0];
    private string FormatSample(double? percent) => percent is double number
        ? (number / 100).ToString("P1", L.Culture)
        : L[_sampling ? "Active" : "Unavailable"];

    private void Navigate(PageId page)
    {
        if (_closing || page == CurrentPage)
            return;

        CurrentPage = page;
        Refresh();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentPage)));
        Monitor.SetPageVisible(page == PageId.Monitor);
        OnPageOpened(page);
    }

    private void ApplyLanguage()
    {
        L.SetLanguage(_settings.Language);
        Languages[0].Rename(L["SystemLanguage"]);
        RebuildNavigation();
        Refresh();
    }

    private void CommitLanguage()
    {
        _settings = _settings with { Language = _draftLanguage == "system" ? null : _draftLanguage };
        ApplyLanguage();
        _settingsTask = SaveSettingsAsync(_settings);
    }

    private void RebuildNavigation()
    {
        var navigation = Menu.Select(item => new NavItem(item.Page, _icon(item.Icon), L[item.Page.ToString()])).ToList();
        if (_hasRunPage)
            navigation.Insert(1, new NavItem(PageId.Run, _icon("Gauge"), L["Run"]));
        if (_optimizationOpened)
            navigation.Insert(1, new NavItem(PageId.Optimization, _icon("Gauge"), L["Optimization"]));
        Navigation = navigation;
    }

    private void Refresh()
    {
        if (_disposed)
            return;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        CommandManager.InvalidateRequerySuggested();
    }

    public Task PrepareToCloseAsync()
    {
        _closing = true;
        _lifetime.Cancel();
        Refresh();
        return Task.WhenAll(_initializeTask ?? Task.CompletedTask, _scanTask ?? Task.CompletedTask,
            _sampleTask ?? Task.CompletedTask, _settingsTask ?? Task.CompletedTask,
            _optimizationTask ?? Task.CompletedTask, _restoreTask ?? Task.CompletedTask,
            _benchmarkTask ?? Task.CompletedTask, _networkTask ?? Task.CompletedTask, _inspectionTask ?? Task.CompletedTask,
            _gatewayTask ?? Task.CompletedTask, _maintenanceTask ?? Task.CompletedTask, _frameTask ?? Task.CompletedTask,
            _tuningTask ?? Task.CompletedTask);
    }

    public void Dispose()
    {
        _disposed = true;
        Monitor.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class Relay(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
        public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
        public void Execute(object? parameter) => execute(parameter);
    }
}

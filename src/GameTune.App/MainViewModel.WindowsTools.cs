using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using GameTune.Maintenance;
using GameTune.SystemTools;

namespace GameTune.App;

public enum WindowsPageTarget { Startup, GameMode, Graphics, GameBar, WindowsUpdate }

public sealed partial class MainViewModel
{
    private readonly GatewayBenchmark _gatewayBenchmark = new();
    private readonly WindowsHealthExecutor _health = new();
    private GatewayReading? _gateway;
    private bool _gatewayRunning;
    private bool _healthRunning;
    private Task? _gatewayTask, _maintenanceTask;
    private bool? _healthAvailable;
    private WindowsHealthOperation? _pendingHealth;
    private WindowsHealthResult? _healthResult;
    private bool _windowsPageError;

    public ICommand WindowsSettingsCommand { get; }
    public ICommand GatewayCommand { get; }
    public ICommand HealthAvailabilityCommand { get; }
    public ICommand SelectHealthCommand { get; }
    public ICommand RunHealthCommand { get; }
    public ICommand CancelHealthCommand { get; }

    public bool CanChooseHealth => _healthAvailable == true;
    public bool HasPendingHealth => _pendingHealth is not null;
    public string WindowsPageNotice => _windowsPageError ? L["WindowsPageUnavailable"] : string.Empty;
    public string HealthStatus => _healthRunning ? L["Active"] : _healthResult is { } result
        ? result.NativeExitCode is uint code ? L.Format("HealthExit", L["HealthStatus." + result.Status], $"0x{code:X8}") : L["HealthStatus." + result.Status]
        : _healthAvailable switch { true => L["HealthReady"], false => L["HealthNotInstalled"], _ => L["NotMeasured"] };
    public string HealthConsent => _pendingHealth is { } action ? L.Format("HealthConfirm", L["HealthAction." + action]) : string.Empty;

    private void OpenWindowsSetting(object? target)
    {
        if (_audit is not null || !CanBeginDiagnostic) return;
        var uri = target switch
        {
            WindowsPageTarget.Startup => "ms-settings:startupapps",
            WindowsPageTarget.GameMode => "ms-settings:gaming-gamemode",
            WindowsPageTarget.Graphics => "ms-settings:display-advancedgraphics",
            WindowsPageTarget.GameBar => "ms-settings:gaming-gamebar",
            WindowsPageTarget.WindowsUpdate => "ms-settings:windowsupdate",
            _ => null,
        };
        if (uri is null) return;
        try { using var launched = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); _windowsPageError = false; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        { _windowsPageError = true; }
        Refresh();
    }

    private async Task MeasureGatewayAsync()
    {
        if (_audit is not null || !CanUseMeasurementTools) return;
        _gatewayRunning = true;
        _gateway = null;
        Refresh();
        try { _gateway = await Task.Run(() => _gatewayBenchmark.MeasureAsync(true, _lifetime.Token), _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { _gateway = new(GatewayMeasurementStatus.Unavailable, null, null, null); }
        finally { _gatewayRunning = false; Refresh(); }
    }

    private IEnumerable<DisplayRow> GatewayRows()
    {
        if (_gateway is not { Status: GatewayMeasurementStatus.Completed } measured)
        {
            yield return new(L["GatewayTool"], L[_gatewayRunning ? "Active" : "Unavailable"]);
            yield break;
        }
        yield return new(L["GatewayTool"], L["GatewayLocalOnly"]);
        yield return new(L["NetworkLatency"], FormatNumber(measured.MedianLatencyMs, "ValueMs"));
        yield return new(L["NetworkJitter"], FormatNumber(measured.JitterMs, "ValueMs"));
        yield return new(L["NetworkLoss"], FormatNumber(measured.PacketLossPercent, "ValuePercent"));
    }

    private async Task CheckHealthAvailabilityAsync()
    {
        if (!CanUseMeasurementTools) return;
        _healthRunning = true;
        _pendingHealth = null;
        _healthResult = null;
        Refresh();
        try { _healthAvailable = await _health.IsAvailableAsync(_lifetime.Token); }
        finally { _healthRunning = false; Refresh(); }
    }

    private void SelectHealthOperation(object? operation)
    {
        if (operation is null) _pendingHealth = null;
        else if (_audit is null && CanUseMeasurementTools && _healthAvailable == true && operation is WindowsHealthOperation typed &&
                 typed is WindowsHealthOperation.DismCheckHealth or WindowsHealthOperation.DismScanHealth or WindowsHealthOperation.SfcVerifyOnly)
            _pendingHealth = typed;
        Refresh();
    }

    private async Task RunHealthAsync()
    {
        if (_audit is not null || !CanUseMeasurementTools || _healthAvailable != true || _pendingHealth is not { } operation) return;
        _pendingHealth = null;
        _healthResult = null;
        _healthRunning = true;
        Refresh();
        try { _healthResult = await _health.ExecuteAsync(operation, _lifetime.Token); }
        finally { _healthRunning = false; Refresh(); }
    }
}

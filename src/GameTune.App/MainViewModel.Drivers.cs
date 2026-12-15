using System.Diagnostics;
using System.Net.Http;
using System.Windows.Input;
using GameTune.Hardware;
using GameTune.Tuning;

namespace GameTune.App;

public sealed record WuDriverRow(string Id, string Title, string Detail, bool Selected, bool Enabled);

/// <summary>Драйверы: видеодрайвер с сайта производителя и остальные драйверы из Windows Update.</summary>
public sealed partial class MainViewModel
{
    private const string AmdDrivers = "https://www.amd.com/en/support/download/drivers.html";
    private const string IntelDrivers = "https://www.intel.com/content/www/us/en/support/detect.html";

    private SystemGpus? _gpus;
    private NvidiaDriverOffer? _nvOffer;
    private string? _nvError;
    private IReadOnlyList<WuDriver> _wuDrivers = [];
    private readonly HashSet<string> _wuSelected = new(StringComparer.OrdinalIgnoreCase);
    private string? _wuError;
    private bool _driversChecked;
    private bool _nvSilent = true;
    private string? _driverNotice;
    private string? _busyDetail;
    private bool _noCancel;

    public ICommand CheckDriversCommand { get; private set; } = null!;
    public ICommand InstallGpuDriverCommand { get; private set; } = null!;
    public ICommand InstallWuDriversCommand { get; private set; } = null!;
    public ICommand ToggleWuDriverCommand { get; private set; } = null!;
    public ICommand ToggleNvSilentCommand { get; private set; } = null!;
    public ICommand OpenDriverPageCommand { get; private set; } = null!;

    private void InitializeDriverCommands()
    {
        bool Free(object? _) => CanBeginDiagnostic && _audit is null;
        CheckDriversCommand = new Relay(_ => Run("DriversChecking", CheckDriversAsync), Free);
        InstallGpuDriverCommand = new Relay(_ => Run("DriverDownloading", InstallGpuDriverAsync), p => Free(p) && GpuUpdateAvailable);
        InstallWuDriversCommand = new Relay(_ => Run("WuInstalling", InstallWuDriversAsync), p => Free(p) && _wuSelected.Count > 0);
        ToggleWuDriverCommand = new Relay(p =>
        {
            if (p is string id && !_wuSelected.Remove(id))
                _wuSelected.Add(id);
            Refresh();
        }, _ => !TuningBusy);
        ToggleNvSilentCommand = new Relay(_ => { _nvSilent = !_nvSilent; Refresh(); }, _ => !TuningBusy);
        OpenDriverPageCommand = new Relay(_ => Safe(() =>
        {
            var url = PrimaryGpu?.Vendor switch
            {
                GpuVendor.Nvidia => _nvOffer?.DetailsUrl ?? "https://www.nvidia.com/drivers",
                GpuVendor.Amd => AmdDrivers,
                _ => IntelDrivers,
            };
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }), _ => _audit is null && PrimaryGpu is not null);
    }

    private bool CanCancelTuning => !_noCancel;

    /// <summary>Главная видеокарта: дискретная NVIDIA/AMD важнее встроенной.</summary>
    private GpuInfo? PrimaryGpu => _gpus?.Gpus.OrderBy(g => g.Vendor switch
    {
        GpuVendor.Nvidia => 0,
        GpuVendor.Amd when !g.Name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) => 1,
        GpuVendor.Amd => 2,
        GpuVendor.Intel => 3,
        _ => 4,
    }).FirstOrDefault();

    public bool GpuUpdateAvailable => PrimaryGpu is { Vendor: GpuVendor.Nvidia } gpu && _nvOffer is { } offer &&
                                      NvidiaDrivers.IsNewer(offer.Version, gpu.DisplayVersion);

    public bool DriversChecked => _driversChecked;
    public bool NvSilent => _nvSilent;
    public bool IsNvidia => PrimaryGpu?.Vendor == GpuVendor.Nvidia;
    public bool IsOtherGpuVendor => PrimaryGpu is { Vendor: not GpuVendor.Nvidia };
    public string DriverNotice => _driverNotice ?? string.Empty;
    public bool HasDriverNotice => !string.IsNullOrEmpty(_driverNotice);
    public string GpuName => PrimaryGpu?.Name ?? (_driversChecked ? L["GpuUnknown"] : L["DriversNotChecked"]);

    public IReadOnlyList<DisplayRow> GpuRows
    {
        get
        {
            if (PrimaryGpu is not { } gpu)
                return [];
            var rows = new List<DisplayRow> { new(L["DriverInstalled"], gpu.DisplayVersion) };
            if (gpu.Vendor == GpuVendor.Nvidia)
            {
                if (_nvOffer is { } offer)
                    rows.Add(new(L["DriverLatest"], $"{offer.Version} · {offer.ReleaseDate} · {offer.SizeText}",
                        GpuUpdateAvailable ? Orange : Green));
                else if (_nvError is not null)
                    rows.Add(new(L["DriverLatest"], _nvError, Yellow));
                if (_nvOffer is not null)
                    rows.Add(new(L["DriverStatus"], GpuUpdateAvailable ? L["DriverUpdateAvailable"] : L["DriverUpToDate"],
                        GpuUpdateAvailable ? Orange : Green));
            }
            else
            {
                rows.Add(new(L["DriverStatus"], L[gpu.Vendor == GpuVendor.Amd ? "DriverAmdHint" : "DriverIntelHint"], Grey));
            }
            return rows;
        }
    }

    public string WuSummary => _wuError is not null
        ? L.Format("TuningError", _wuError)
        : !_driversChecked ? L["DriversNotChecked"]
        : _wuDrivers.Count == 0 ? L["WuNone"] : L.Format("WuFound", _wuDrivers.Count);

    public IReadOnlyList<WuDriverRow> WuRows => _wuDrivers.Select(d => new WuDriverRow(d.Id, d.Title,
        string.Join(" · ", new[] { ClassName(d.DriverClass), d.Date, d.SizeBytes > 0 ? Bytes(d.SizeBytes) : "" }.Where(x => x.Length > 0)),
        _wuSelected.Contains(d.Id), !TuningBusy)).ToArray();

    private string ClassName(string driverClass) =>
        L.Contains("DrvClass." + driverClass) ? L["DrvClass." + driverClass] : driverClass;

    private async Task CheckDriversAsync(CancellationToken cancellationToken)
    {
        _driverNotice = null;
        _nvError = _wuError = null;
        _nvOffer = null;
        _gpus = await GpuDetector.DetectAsync(cancellationToken);

        if (PrimaryGpu is { Vendor: GpuVendor.Nvidia } gpu)
        {
            _tuningBusy = "DriversCheckingNvidia";
            Refresh();
            try
            {
                using var client = NvidiaDrivers.CreateClient();
                var family = await NvidiaDrivers.ProductFamilyIdOnlineAsync(client, gpu.Name, _gpus.IsNotebook, cancellationToken);
                if (family is null)
                    _nvError = L["DriverGpuNotInTable"];
                else
                    _nvOffer = await NvidiaDrivers.LatestGameReadyAsync(client, family, _gpus.WindowsBuild, cancellationToken)
                               ?? throw new InvalidOperationException(L["DriverNoAnswer"]);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException { CancellationToken.IsCancellationRequested: false }
                                              or InvalidOperationException or System.Text.Json.JsonException)
            {
                _nvError = L.Format("DriverOffline", error.Message);
            }
        }

        _tuningBusy = "DriversCheckingWu";
        Refresh();
        try
        {
            _wuDrivers = await WindowsUpdateDrivers.SearchAsync(cancellationToken);
            _wuSelected.Clear();
            // Видеодрайвер из Windows Update обычно старее, чем на сайте производителя, поэтому по умолчанию не выбираем его.
            foreach (var driver in _wuDrivers.Where(d => !d.DriverClass.Equals("Display", StringComparison.OrdinalIgnoreCase)))
                _wuSelected.Add(driver.Id);
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException)
        {
            _wuError = error.Message;
            _wuDrivers = [];
        }
        // Драйверы платы — с сайта её производителя.
        _tuningBusy = "HwCheckingSite";
        Refresh();
        try
        {
            _hw ??= await Inventory.ReadAsync(cancellationToken);
            await LoadVendorAsync(cancellationToken);
        }
        catch (InvalidOperationException error)
        {
            _hwSiteError = error.Message;
        }
        _driversChecked = true;
    }

    private async Task InstallGpuDriverAsync(CancellationToken cancellationToken)
    {
        if (PrimaryGpu is not { } gpu || _nvOffer is not { } offer)
            return;
        _driverNotice = null;
        await CreateRestorePointQuietAsync(cancellationToken);

        // 1. Скачиваем с серверов NVIDIA с прогрессом.
        _tuningBusy = "DriverDownloading";
        var progress = new Progress<(long Done, long? Total)>(p =>
        {
            _busyDetail = p.Total is long total && total > 0
                ? $"{((double)p.Done / total).ToString("P0", L.Culture)} · {Bytes(p.Done)} / {Bytes(total)}"
                : Bytes(p.Done);
            Refresh();
        });
        using var client = NvidiaDrivers.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var extraction = NvidiaDrivers.ExtractionFolder(offer.Version);
        var extractionExisted = System.IO.Directory.Exists(extraction);
        var package = await DriverDownloads.DownloadAsync(client, offer.DownloadUrl, progress, cancellationToken);
        _busyDetail = null;

        try
        {
            // 2. Проверяем цифровую подпись: файл должен быть подписан NVIDIA Corporation.
            _tuningBusy = "DriverVerifying";
            Refresh();
            if (!await DriverDownloads.IsSignedByAsync(package, "NVIDIA Corporation", cancellationToken))
            {
                _driverNotice = L["DriverBadSignature"];
                return;
            }

            // 3. Устанавливаем. Отменять посреди установки драйвера нельзя — это может оставить систему без видеодрайвера.
            _tuningBusy = _nvSilent ? "DriverInstallingSilent" : "DriverInstallingWizard";
            _noCancel = true;
            Refresh();
            var code = await NvidiaDrivers.InstallAsync(package, _nvSilent, CancellationToken.None);
            _noCancel = false;

            _gpus = await GpuDetector.DetectAsync(cancellationToken);
            var installed = PrimaryGpu?.DisplayVersion;
            _driverNotice = installed == offer.Version
                ? L.Format("DriverInstalledOk", offer.Version)
                : L.Format("DriverInstallUnclear", code, installed ?? "?");
            _rebootPending = true;
        }
        finally
        {
            _noCancel = false;
            // 4. Убираем за собой: скачанный пакет и распакованную установщиком папку.
            var freed = DriverDownloads.ClearFolder();
            if (!extractionExisted)
                freed += DriverDownloads.DeleteFolder(extraction);
            if (freed > 0)
                _driverNotice = (_driverNotice is null ? "" : _driverNotice + " ") + L.Format("DriverFilesRemoved", Bytes(freed));
        }
    }

    private async Task InstallWuDriversAsync(CancellationToken cancellationToken)
    {
        var chosen = _wuDrivers.Where(d => _wuSelected.Contains(d.Id)).ToArray();
        if (chosen.Length == 0)
            return;
        _driverNotice = null;
        await CreateRestorePointQuietAsync(cancellationToken);

        _tuningBusy = "WuDownloading";
        Refresh();
        var steps = new Progress<string>(step =>
        {
            if (step == "install")
            {
                _tuningBusy = "WuInstalling";
                _noCancel = true; // установку драйверов Windows прерывать нельзя
            }
            Refresh();
        });
        IReadOnlyList<WuInstallResult> results;
        bool reboot;
        try
        {
            (results, reboot) = await WindowsUpdateDrivers.InstallAsync(chosen, ((IProgress<string>)steps).Report, cancellationToken);
        }
        finally
        {
            _noCancel = false;
        }
        var ok = results.Count(r => r.Success);
        _rebootPending |= reboot;

        // Скачанные файлы Windows Update больше не нужны — чистим их кэш.
        _tuningBusy = "CleanupRunning";
        Refresh();
        var freed = (await Cleaner.CleanAsync("update-cache", cancellationToken)).FreedBytes;
        _driverNotice = L.Format("WuInstalledMany", ok, results.Count) +
                        (freed > 0 ? " " + L.Format("DriverFilesRemoved", Bytes(freed)) : "") +
                        (reboot ? " " + L["RebootText"] : "");

        _tuningBusy = "DriversCheckingWu";
        Refresh();
        _wuDrivers = await WindowsUpdateDrivers.SearchAsync(cancellationToken);
        _wuSelected.IntersectWith(_wuDrivers.Select(d => d.Id));
    }

    /// <summary>Точка восстановления перед драйверами. Если не получилась — продолжаем и сообщаем.</summary>
    private async Task CreateRestorePointQuietAsync(CancellationToken cancellationToken)
    {
        _tuningBusy = "RestoreCreating";
        Refresh();
        try
        {
            await RestorePoints.CreateAsync("GameTune drivers " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _driverNotice = L.Format("RestoreFailed", error.Message);
        }
    }
}

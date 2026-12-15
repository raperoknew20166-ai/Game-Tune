using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Windows.Input;
using GameTune.Hardware;

namespace GameTune.App;

public sealed record AdviceCard(string Title, string Text, string LevelText, string Color, string? Link);
public sealed record AdviceGroup(string Title, IReadOnlyList<AdviceCard> Cards);
public sealed record UsbRow(string Root, string Label, string Hint);
public sealed record BoardDriverRow(string Url, string Title, string Site, string Installed, string StatusText, string Color, bool CanInstall);

/// <summary>Страница «BIOS и память» и драйверы платы с сайта производителя.</summary>
public sealed partial class MainViewModel
{
    private HardwareProfile? _hw;
    private BiosCheck? _biosCheck;
    private IReadOnlyList<VendorFile> _vendorBios = [];
    private IReadOnlyList<BoardDriverCheck> _boardDrivers = [];
    private bool _boardDriversChecked;
    private string? _hwError;
    private string? _hwSiteError;
    private string? _hwNotice;
    private string? _biosFile;
    private IReadOnlyList<UsbDrive> _usb = [];

    public ICommand HwRefreshCommand { get; private set; } = null!;
    public ICommand BiosDownloadCommand { get; private set; } = null!;
    public ICommand BiosCopyCommand { get; private set; } = null!;
    public ICommand BitLockerSuspendCommand { get; private set; } = null!;
    public ICommand OpenSupportPageCommand { get; private set; } = null!;
    public ICommand OpenBiosFolderCommand { get; private set; } = null!;
    public ICommand OpenLinkCommand { get; private set; } = null!;
    public ICommand BoardDriverInstallCommand { get; private set; } = null!;

    private void InitializeHardwareCommands()
    {
        bool Free(object? _) => CanBeginDiagnostic && _audit is null;
        HwRefreshCommand = new Relay(_ => Run("HwLoading", LoadHardwareAsync), Free);
        BiosDownloadCommand = new Relay(_ => Run("HwBiosDownloading", DownloadBiosAsync), p => Free(p) && _biosCheck?.Latest is not null && _hw?.Vendor == BoardVendor.Msi);
        BiosCopyCommand = new Relay(p => Run("HwLoading", ct => CopyBiosAsync((string)p!, ct)), p => Free(p) && _biosFile is not null && p is string);
        BitLockerSuspendCommand = new Relay(_ => Run("HwLoading", SuspendBitLockerAsync), p => Free(p) && _hw?.BitLockerOn == true);
        OpenSupportPageCommand = new Relay(_ => Open(_biosCheck?.SupportPage ?? (_hw is { } hw ? VendorSupport.SupportPage(hw.Vendor, hw.CleanBoardModel) : null)),
            _ => _hw is not null && _audit is null);
        OpenBiosFolderCommand = new Relay(_ => Open(_biosFile is { } file ? Path.GetDirectoryName(file) : FirmwareFiles.BiosFolder), _ => _biosFile is not null);
        OpenLinkCommand = new Relay(p => Open(p as string), p => p is string && _audit is null);
        BoardDriverInstallCommand = new Relay(p => Run("BoardDriverDownloading", ct => InstallBoardDriverAsync((string)p!, ct)), p => Free(p) && p is string);
    }

    private static string VendorName(HardwareProfile hw) => hw.Vendor switch
    {
        BoardVendor.Msi => "MSI",
        BoardVendor.Asus => "ASUS",
        BoardVendor.Gigabyte => "GIGABYTE",
        BoardVendor.Asrock => "ASRock",
        _ => hw.BoardVendor,
    };

    private void Open(string? target)
    {
        if (string.IsNullOrEmpty(target))
            return;
        Safe(() => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }));
    }

    // ───────────── Загрузка ─────────────

    private async Task LoadHardwareAsync(CancellationToken cancellationToken)
    {
        _hwError = _hwSiteError = null;
        try
        {
            _hw = await Inventory.ReadAsync(cancellationToken);
        }
        catch (InvalidOperationException error)
        {
            _hwError = error.Message;
            return;
        }
        _usb = FirmwareFiles.RemovableDrives();
        await LoadVendorAsync(cancellationToken);
    }

    /// <summary>BIOS и драйверы платы с сайта производителя (сейчас — MSI, у остальных нет открытого API).</summary>
    private async Task LoadVendorAsync(CancellationToken cancellationToken)
    {
        if (_hw is not { Vendor: BoardVendor.Msi } hw)
        {
            _biosCheck = null;
            _boardDrivers = [];
            _boardDriversChecked = true;
            return;
        }
        _tuningBusy = "HwCheckingSite";
        Refresh();
        try
        {
            using var client = VendorSupport.CreateClient();
            _vendorBios = await VendorSupport.MsiFilesAsync(client, hw.CleanBoardModel, "bios", cancellationToken);
            _biosCheck = VendorSupport.CompareBios(hw, _vendorBios);
            var drivers = await VendorSupport.MsiFilesAsync(client, hw.CleanBoardModel, "driver", cancellationToken);
            _boardDrivers = VendorSupport.CompareDrivers(hw, drivers);
            _boardDriversChecked = true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException { CancellationToken.IsCancellationRequested: false }
                                          or System.Text.Json.JsonException)
        {
            _hwSiteError = L.Format("DriverOffline", error.Message);
        }
    }

    // ───────────── Сводка ─────────────

    public bool HwLoaded => _hw is not null;
    public string HwError => _hwError ?? _hwSiteError ?? string.Empty;
    public bool HasHwError => !string.IsNullOrEmpty(HwError);
    public string HwNotice => _hwNotice ?? string.Empty;
    public bool HasHwNotice => !string.IsNullOrEmpty(_hwNotice);

    private string OnOff(bool? value) => value switch { true => L["HwOn"], false => L["HwOff"], _ => L["HwUnknown"] };

    public IReadOnlyList<DisplayRow> HwRows
    {
        get
        {
            if (_hw is not { } hw)
                return [];
            var rows = new List<DisplayRow>
            {
                new(L["HwBoard"], $"{hw.BoardVendor} {hw.BoardModel}".Trim()),
                new(L["HwBios"], $"{hw.BiosVersion} · {hw.BiosDate:yyyy-MM-dd}"),
            };
            if (_biosCheck is { Latest: { } latest } check)
                rows.Add(new(L["HwBiosLatest"], check.UpToDate == true
                    ? L.Format("HwLatestOk", latest.Version)
                    : L.Format("HwLatestNew", latest.Version, latest.Released?.ToString("yyyy-MM-dd") ?? "?", check.NewerCount),
                    check.UpToDate == true ? Green : Orange));
            else if (hw.Vendor != BoardVendor.Msi)
                rows.Add(new(L["HwBiosLatest"], L.Format("HwNoApi", VendorName(hw)), Grey));
            rows.Add(new(L["HwCpu"], $"{hw.CpuName} · {hw.Cores}/{hw.Threads}"));
            if (hw.GpuName is { } gpu)
                rows.Add(new(L["HwGpu"], hw.GpuPowerLimitW is { } w ? $"{gpu} · {w:0} W" : gpu));
            rows.Add(new(L["HwRebar"], OnOff(hw.ResizableBar), hw.ResizableBar == false ? Orange : White));
            rows.Add(new(L["HwBitLocker"], OnOff(hw.BitLockerOn), hw.BitLockerOn == true ? Yellow : White));
            rows.Add(new(L["HwSecureBoot"], OnOff(hw.SecureBoot)));
            rows.Add(new(L["HwTpm"], OnOff(hw.TpmReady)));
            return rows;
        }
    }

    public string MemorySummary => _hw is { } hw
        ? L.Format("HwSlots", hw.Memory.Count, hw.MemorySlots > 0 ? hw.MemorySlots : hw.Memory.Count)
        : string.Empty;

    public IReadOnlyList<DisplayRow> MemoryRows => _hw?.Memory.Select(m =>
    {
        var kind = m.Kind switch { MemoryKind.Ddr5 => "DDR5", MemoryKind.Ddr4 => "DDR4", _ => "" };
        var title = string.Format(L.Culture, L["HwModule"], m.Manufacturer, m.PartNumber, m.CapacityGb, kind);
        var rated = m.Rating is { } r ? r.Cl is { } cl ? $"{r.Mts} CL{cl}" : r.Mts.ToString(CultureInfo.InvariantCulture) : m.SpeedMts.ToString(CultureInfo.InvariantCulture);
        var slot = m.Channel is { } ch ? $"{m.Slot} · {L.Format("HwChannel", ch)}" : m.Slot;
        var slow = m.ConfiguredMts + 200 < m.RatedMts;
        return new DisplayRow(title, $"{slot} · {L.Format("HwModuleSpeed", m.ConfiguredMts, rated)}", slow ? Orange : White);
    }).ToArray() ?? [];

    public IReadOnlyList<AdviceGroup> AdviceGroups
    {
        get
        {
            if (_hw is not { } hw)
                return [];
            var advice = Advisor.Evaluate(hw, _biosCheck);
            return advice.GroupBy(a => a.Area).OrderBy(g => g.Key).Select(g => new AdviceGroup(
                L[g.Key switch { AdviceArea.Bios => "HwAdviceBios", AdviceArea.Memory => "HwAdviceMemory", _ => "HwAdvicePower" }],
                g.OrderBy(a => a.Level).Select(Card).ToArray())).ToArray();
        }
    }

    private AdviceCard Card(HardwareAdvice advice)
    {
        // Аргументы-производители (msi, asus…) превращаются в путь по меню BIOS именно этой платы.
        var args = advice.Args.Select(a => L.Contains($"Menu.{advice.Key}.{a}") ? L[$"Menu.{advice.Key}.{a}"] : (object)a).ToArray();
        var title = string.Format(L.Culture, L[$"Adv.{advice.Key}.Title"], args);
        var text = string.Format(L.Culture, L[$"Adv.{advice.Key}.Text"], args);
        var color = advice.Level switch
        {
            AdviceLevel.Critical => Red,
            AdviceLevel.Warning => Yellow,
            AdviceLevel.Recommended => Orange,
            AdviceLevel.Ok => Green,
            _ => Grey,
        };
        return new AdviceCard(title, text, L["Level." + advice.Level], color, advice.Link);
    }

    // ───────────── Обновление BIOS ─────────────

    public bool HasBiosDownload => _hw?.Vendor == BoardVendor.Msi && _biosCheck?.Latest is not null;
    public string BiosDownloadText => _biosCheck?.Latest is { } latest ? L.Format("HwDownloadBios", latest.Version) : string.Empty;
    public bool BiosReady => _biosFile is not null;
    public bool NeedsBitLockerSuspend => _hw?.BitLockerOn == true;

    public IReadOnlyList<UsbRow> UsbRows => _usb.Select(u => new UsbRow(u.Root, L.Format("HwCopyTo", string.IsNullOrEmpty(u.Label) ? "USB" : u.Label, u.Root.TrimEnd('\\'), u.Format),
        u.Format.Equals("FAT32", StringComparison.OrdinalIgnoreCase) ? "" : L.Format("HwNotFat32", u.Format))).ToArray();
    public bool NoUsb => _biosFile is not null && _usb.Count == 0;

    public IReadOnlyList<string> FlashSteps
    {
        get
        {
            if (_hw is not { } hw)
                return [];
            var steps = new List<string>();
            if (hw.BitLockerOn == true)
                steps.Add(L["Flash.Pre.1"]);
            steps.AddRange(new[] { "Flash.Pre.2", "Flash.Pre.3", "Flash.Pre.4" }.Select(k => L[k]));
            steps.AddRange((hw.Vendor switch
            {
                BoardVendor.Msi => new[] { "Flash.Msi.1", "Flash.Msi.2", "Flash.Msi.3" },
                BoardVendor.Asus => ["Flash.Asus.1", "Flash.Asus.2"],
                BoardVendor.Gigabyte => ["Flash.Gigabyte.1", "Flash.Gigabyte.2"],
                BoardVendor.Asrock => ["Flash.Asrock.1"],
                _ => ["Flash.Other.1"],
            }).Select(k => L[k]));
            steps.Add(L["Flash.Post.1"]);
            if (Advisor.PlatformOf(hw) == Platform.Am5)
                steps.Add(L["Flash.Post.Am5"]);
            steps.Add(L["Flash.Post.2"]);
            steps.Add(L["Flash.Post.3"]);
            return steps.Select((s, i) => $"{i + 1}. {s}").ToArray();
        }
    }

    private async Task DownloadBiosAsync(CancellationToken cancellationToken)
    {
        if (_biosCheck?.Latest is not { } latest)
            return;
        _hwNotice = null;
        using var client = VendorSupport.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var progress = new Progress<(long Done, long? Total)>(p =>
        {
            _busyDetail = p.Total is long total && total > 0
                ? $"{((double)p.Done / total).ToString("P0", L.Culture)} · {Bytes(p.Done)} / {Bytes(total)}"
                : Bytes(p.Done);
            Refresh();
        });
        string zip;
        try
        {
            zip = await FirmwareFiles.DownloadVerifiedAsync(client, latest, FirmwareFiles.BiosFolder, progress, cancellationToken);
        }
        catch (InvalidDataException)
        {
            _hwNotice = L["HwBiosBadSum"];
            return;
        }
        _busyDetail = null;
        _biosFile = await Task.Run(() => FirmwareFiles.ExtractBios(zip), cancellationToken);
        _usb = FirmwareFiles.RemovableDrives();
        _hwNotice = L.Format("HwBiosReady", _biosFile);
    }

    private async Task CopyBiosAsync(string root, CancellationToken cancellationToken)
    {
        var drive = _usb.FirstOrDefault(u => u.Root == root);
        if (drive is null || _biosFile is null || _hw is null)
            return;
        var copied = await Task.Run(() => FirmwareFiles.CopyToUsb(_biosFile, drive, _hw.Vendor), cancellationToken);
        _hwNotice = L.Format("HwCopied", string.Join(", ", copied));
    }

    private async Task SuspendBitLockerAsync(CancellationToken cancellationToken)
    {
        await FirmwareFiles.SuspendBitLockerAsync(3, cancellationToken);
        _hwNotice = L["HwBitLockerSuspended"];
    }

    // ───────────── Драйверы платы (страница «Драйверы») ─────────────

    public bool HasBoardDrivers => _boardDrivers.Count > 0;
    public string BoardDriversTitle => _hw is { } hw ? L.Format("BoardDrivers", VendorName(hw)) : L.Format("BoardDrivers", "?");
    public string BoardDriversNote => _hw is { Vendor: not BoardVendor.Msi } hw && _boardDriversChecked
        ? L.Format("BoardDriversNoApi", VendorName(hw), VendorSupport.SupportPage(hw.Vendor, hw.CleanBoardModel))
        : _hwSiteError ?? string.Empty;
    public bool HasBoardDriversNote => !string.IsNullOrEmpty(BoardDriversNote);

    public IReadOnlyList<BoardDriverRow> BoardDriverRows => _boardDrivers.Select(c => new BoardDriverRow(
        c.File.Url.ToString(),
        c.File.Title,
        L.Format("BoardDriverSite", c.File.Version, c.File.Released?.ToString("yyyy-MM-dd") ?? "?", c.File.SizeBytes > 0 ? Bytes(c.File.SizeBytes) : "?"),
        c.InstalledVersion is { } v ? L.Format("BoardDriverInstalled", v) : "",
        L["Drv." + c.Status],
        c.Status switch { DriverStatus.UpdateAvailable => Orange, DriverStatus.NotInstalled => Yellow, DriverStatus.UpToDate => Green, _ => Grey },
        c.Status != DriverStatus.UpToDate)).ToArray();

    private async Task InstallBoardDriverAsync(string url, CancellationToken cancellationToken)
    {
        var check = _boardDrivers.FirstOrDefault(c => c.File.Url.ToString() == url);
        if (check is null)
            return;
        _driverNotice = null;
        await CreateRestorePointQuietAsync(cancellationToken);
        _tuningBusy = "BoardDriverDownloading";
        using var client = VendorSupport.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var progress = new Progress<(long Done, long? Total)>(p =>
        {
            _busyDetail = p.Total is long total && total > 0
                ? $"{((double)p.Done / total).ToString("P0", L.Culture)} · {Bytes(p.Done)} / {Bytes(total)}"
                : Bytes(p.Done);
            Refresh();
        });
        var zip = await FirmwareFiles.DownloadVerifiedAsync(client, check.File, Tuning.DriverDownloads.Folder, progress, cancellationToken);
        _busyDetail = null;
        _tuningBusy = "BoardDriverRunning";
        _noCancel = true; // установщик драйвера прерывать нельзя
        Refresh();
        try
        {
            var (code, signed, _) = await FirmwareFiles.InstallDriverPackageAsync(zip, CancellationToken.None);
            _driverNotice = signed && code is { } exit ? L.Format("BoardDriverDone", exit) : L["BoardDriverNoInstaller"];
            _rebootPending = true;
        }
        finally
        {
            _noCancel = false;
        }
        // Перечитываем, что теперь установлено.
        _hw = await Inventory.ReadAsync(cancellationToken);
        await LoadVendorAsync(cancellationToken);
    }
}

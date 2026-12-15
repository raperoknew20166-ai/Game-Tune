using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GameTune.Monitor;

namespace GameTune.App;

/// <summary>Плитка одной метрики: значение, график за минуту и переключатель «в оверлее».</summary>
public sealed class MetricTile(MetricInfo info) : INotifyPropertyChanged
{
    private const int History = 60;
    private readonly Queue<double> _history = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    public MetricId Id => info.Id;
    public MetricInfo Info => info;
    public string Name { get; private set; } = "";
    public string Unit { get; private set; } = "";
    public string Value { get; private set; } = "—";
    public string Color { get; private set; } = "#F4F2EF";
    public bool Available { get; private set; }
    public bool InOverlay { get; private set; }
    public string Hint { get; private set; } = "";
    public PointCollection Points { get; private set; } = new();

    internal void SetText(string name, string unit, string hint)
    {
        Name = name;
        Unit = unit;
        Hint = hint;
        Changed(nameof(Name), nameof(Unit), nameof(Hint));
    }

    internal void SetOverlay(bool on)
    {
        InOverlay = on;
        Changed(nameof(InOverlay));
    }

    internal void Update(double? value, CultureInfo culture)
    {
        Available = value is not null;
        Value = value is { } v ? MonitorFormat.Value(info, v, culture) : "—";
        Color = MonitorFormat.Color(info, value);
        if (value is { } sample && info.Unit != MetricUnit.Time)
        {
            _history.Enqueue(sample);
            while (_history.Count > History)
                _history.Dequeue();
            var max = Math.Max(_history.Max(), info.Unit == MetricUnit.Percent ? 100 : 1e-9);
            var points = new PointCollection(_history.Count);
            var i = History - _history.Count;
            foreach (var item in _history)
                points.Add(new Point(i++ * 2, 28 - item / max * 26));
            points.Freeze();
            Points = points;
        }
        Changed(nameof(Available), nameof(Value), nameof(Color), nameof(Points));
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class MetricGroupView(DeviceGroup group, ObservableCollection<MetricTile> tiles) : INotifyPropertyChanged
{
    public DeviceGroup Group => group;
    public ObservableCollection<MetricTile> Tiles => tiles;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Title { get; private set; } = "";
    internal void SetTitle(string title)
    {
        Title = title;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
    }
}

public sealed record OptionItem(string Label, string Parameter, bool Selected);

public static class MonitorFormat
{
    public static string Value(MetricInfo info, double value, CultureInfo culture) => info.Unit switch
    {
        MetricUnit.Time => DateTime.Now.ToString("HH:mm", culture),
        MetricUnit.Gigahertz => value.ToString("0.00", culture),
        MetricUnit.Milliseconds or MetricUnit.Gigabytes or MetricUnit.MegabytesPerSecond or MetricUnit.MegabitsPerSecond => value.ToString("0.0", culture),
        _ => value.ToString("0", culture),
    };

    public static string Color(MetricInfo info, double? value) => value switch
    {
        { } v when info.Danger is { } danger && v >= danger => "#FF8582",
        { } v when info.Warn is { } warn && v >= warn => "#E6B26A",
        _ => "#F4F2EF",
    };
}

public sealed class MonitorViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly string _settingsPath;
    private readonly bool _audit;
    private readonly DispatcherTimer _timer;
    private MonitorService? _service;
    private OverlayWindow? _overlay;
    private MonitorSettings _settings;
    private bool _pageVisible;
    private bool _sampling;
    private string? _target;
    private bool _disposed;

    public MonitorViewModel(Localization localization, string settingsPath, bool audit)
    {
        L = localization;
        _settingsPath = settingsPath;
        _audit = audit;
        _settings = audit ? new MonitorSettings() : MonitorSettings.Load(settingsPath);
        Groups = new ObservableCollection<MetricGroupView>(MetricCatalog.All.GroupBy(m => m.Group)
            .Select(g => new MetricGroupView(g.Key, new ObservableCollection<MetricTile>(g.Select(m => new MetricTile(m))))));
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await TickAsync();
        ToggleOverlayCommand = new Command(_ => ToggleOverlay());
        ToggleMetricCommand = new Command(p => { if (p is MetricId id) ToggleMetric(id); });
        SetCornerCommand = new Command(p => { if (Enum.TryParse<OverlayCorner>(p as string, out var corner)) Apply(_settings with { Corner = corner }); });
        SetSizeCommand = new Command(p => { if (double.TryParse(p as string, CultureInfo.InvariantCulture, out var size)) Apply(_settings with { FontSize = size }); });
        SetOpacityCommand = new Command(p => { if (double.TryParse(p as string, CultureInfo.InvariantCulture, out var opacity)) Apply(_settings with { Opacity = opacity }); });
        ToggleBackgroundCommand = new Command(_ => Apply(_settings with { Background = !_settings.Background }));
        ToggleVerticalCommand = new Command(_ => Apply(_settings with { Vertical = !_settings.Vertical }));
        ToggleDeviceNamesCommand = new Command(_ => Apply(_settings with { ShowDeviceNames = !_settings.ShowDeviceNames }));
        L.PropertyChanged += (_, _) => Relabel();
        Relabel();
        // Оверлей из прошлого запуска показываем, когда главное окно уже открыто.
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(UpdateRunning, DispatcherPriority.ApplicationIdle);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public Localization L { get; }
    public ObservableCollection<MetricGroupView> Groups { get; }
    public ICommand ToggleOverlayCommand { get; }
    public ICommand ToggleMetricCommand { get; }
    public ICommand SetCornerCommand { get; }
    public ICommand SetSizeCommand { get; }
    public ICommand SetOpacityCommand { get; }
    public ICommand ToggleBackgroundCommand { get; }
    public ICommand ToggleVerticalCommand { get; }
    public ICommand ToggleDeviceNamesCommand { get; }

    public bool OverlayEnabled => _settings.OverlayEnabled;
    public bool OverlayBackground => _settings.Background;
    public bool OverlayVertical => _settings.Vertical;
    public bool OverlayDeviceNames => _settings.ShowDeviceNames;

    public IReadOnlyList<OptionItem> CornerOptions =>
    [
        new(L["CornerTopLeft"], nameof(OverlayCorner.TopLeft), _settings.Corner == OverlayCorner.TopLeft),
        new(L["CornerTopRight"], nameof(OverlayCorner.TopRight), _settings.Corner == OverlayCorner.TopRight),
        new(L["CornerBottomLeft"], nameof(OverlayCorner.BottomLeft), _settings.Corner == OverlayCorner.BottomLeft),
        new(L["CornerBottomRight"], nameof(OverlayCorner.BottomRight), _settings.Corner == OverlayCorner.BottomRight),
    ];

    public IReadOnlyList<OptionItem> SizeOptions => new[] { ("S", 12.0), ("M", 14.0), ("L", 18.0), ("XL", 24.0) }
        .Select(s => new OptionItem(s.Item1, s.Item2.ToString(CultureInfo.InvariantCulture), Math.Abs(_settings.FontSize - s.Item2) < 0.1)).ToArray();

    public IReadOnlyList<OptionItem> OpacityOptions => new[] { 0.5, 0.7, 0.9, 1.0 }
        .Select(o => new OptionItem(o.ToString("P0", L.Culture), o.ToString(CultureInfo.InvariantCulture), Math.Abs(_settings.Opacity - o) < 0.01)).ToArray();

    public string FrameStatus
    {
        get
        {
            if (_service is null)
                return L["MonStarting"];
            if (!MetricCatalog.NeedsFrames(ActiveFrameMetrics()))
                return L["FramesOff"];
            if (!_service.FramesRunning)
                return L.Format("FramesError", _service.FramesError switch { "missing" => L["FramesMissing"], "hash" => L["FramesHash"], { } e => e, _ => "?" });
            return _target is null ? L["FramesWaiting"] : L.Format("FramesTarget", _target);
        }
    }

    /// <summary>Сообщает, открыта ли страница мониторинга. Датчики работают, только пока страница открыта или включён оверлей.</summary>
    public void SetPageVisible(bool visible)
    {
        _pageVisible = visible;
        UpdateRunning();
    }

    public void ToggleOverlay()
    {
        if (_audit)
            return;
        Apply(_settings with { OverlayEnabled = !_settings.OverlayEnabled });
    }

    private void ToggleMetric(MetricId id)
    {
        var list = _settings.OverlayMetrics.ToList();
        if (!list.Remove(id))
            list.Add(id);
        // Порядок как в каталоге, чтобы оверлей не «прыгал».
        Apply(_settings with { OverlayMetrics = MetricCatalog.All.Select(m => m.Id).Where(list.Contains).ToList() });
    }

    private void Apply(MonitorSettings settings)
    {
        _settings = MonitorSettings.Sanitize(settings);
        if (!_audit)
        {
            try { _settings.Save(_settingsPath); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
        }
        foreach (var tile in Groups.SelectMany(g => g.Tiles))
            tile.SetOverlay(_settings.OverlayMetrics.Contains(tile.Id));
        UpdateRunning();
        _overlay?.Configure(_settings);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private IEnumerable<MetricId> ActiveFrameMetrics() => _pageVisible
        ? MetricCatalog.All.Select(m => m.Id)
        : _settings.OverlayEnabled ? _settings.OverlayMetrics : [];

    private void UpdateRunning()
    {
        if (_disposed || _audit)
            return;
        var needed = _pageVisible || _settings.OverlayEnabled;
        if (needed)
        {
            _service ??= new MonitorService();
            _service.SetFrameCapture(MetricCatalog.NeedsFrames(ActiveFrameMetrics()));
            Relabel();
            if (!_timer.IsEnabled)
                _timer.Start();
        }
        else
        {
            _timer.Stop();
            _service?.Dispose();
            _service = null;
        }

        if (_settings.OverlayEnabled)
        {
            if (_overlay is null)
            {
                _overlay = new OverlayWindow();
                _overlay.Configure(_settings);
                _overlay.Show();
            }
        }
        else if (_overlay is not null)
        {
            _overlay.Close();
            _overlay = null;
        }
    }

    private async Task TickAsync()
    {
        if (_sampling || _service is not { } service)
            return;
        _sampling = true;
        try
        {
            var snapshot = await Task.Run(service.Sample);
            if (_disposed || _service != service)
                return;
            _target = snapshot.FrameTarget;
            foreach (var tile in Groups.SelectMany(g => g.Tiles))
                tile.Update(snapshot[tile.Id], L.Culture);
            _overlay?.Render(snapshot, _settings, DeviceNames.Short(service.GpuName), DeviceNames.Short(service.CpuName), L.Culture);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FrameStatus)));
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { _sampling = false; }
    }

    private void Relabel()
    {
        foreach (var group in Groups)
        {
            var device = group.Group switch
            {
                DeviceGroup.Gpu => _service?.GpuName,
                DeviceGroup.Cpu => _service?.CpuName,
                _ => null,
            };
            group.SetTitle(device is null ? L["Group." + group.Group] : L["Group." + group.Group] + " · " + device);
            foreach (var tile in group.Tiles)
            {
                var hintKey = "MetricHint." + tile.Id;
                tile.SetText(L["Metric." + tile.Id], L["Unit." + tile.Info.Unit], L.Contains(hintKey) ? L[hintKey] : "");
                tile.SetOverlay(_settings.OverlayMetrics.Contains(tile.Id));
            }
        }
        _overlay?.Configure(_settings);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        _overlay?.Close();
        _service?.Dispose();
    }

    private sealed class Command(Action<object?> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute(parameter);
    }
}

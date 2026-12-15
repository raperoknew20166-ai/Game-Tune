using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GameTune.Storage;

namespace GameTune.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly string? _auditDirectory;
    private readonly AppSettings? _initialSettings;
    private readonly bool _auditHeadless;
    private WindowLayout? _lastNormalLayout;
    private bool _placed;
    private bool _closeRequested;
    private bool _canClose;

    public MainWindow(LocalStore store, string? auditDirectory, AppSettings? settings, IReadOnlyCollection<string> args)
    {
        InitializeComponent();
        _auditDirectory = auditDirectory;
        _initialSettings = settings;
        _viewModel = new MainViewModel(key => (Geometry)FindResource(key), store, _auditDirectory is null ? null : Audit);
        var auditSecondary = _auditDirectory is not null && args.Contains("--audit-secondary");
        var auditPrimary = _auditDirectory is not null && args.Contains("--audit-primary-noactivate");
        var auditMissing = _auditDirectory is not null && args.Contains("--audit-missing-display");
        _auditHeadless = _auditDirectory is not null && args.Contains("--audit-headless");
        var capture1080 = _auditDirectory is not null && args.Contains("--capture-1080");
        if (capture1080 && !auditSecondary && !auditPrimary && !auditMissing && !_auditHeadless)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0;
            Top = 0;
            Topmost = true;
            SourceInitialized += (_, _) =>
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Width = 1920 / dpi.DpiScaleX;
                Height = 1080 / dpi.DpiScaleY;
            };
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Opacity = 0;
            if (_auditDirectory is not null)
            {
                ShowActivated = false;
                ShowInTaskbar = !_auditHeadless;
            }
            var saved = auditMissing ? new WindowLayout(@"\\.\DISPLAY9999999", 0, 0, 1100, 720, 96) :
                auditPrimary || auditSecondary ? null : settings?.Window;
            Loaded += (_, _) => PlaceWindow(saved, auditSecondary);
            LocationChanged += (_, _) => RememberPlacement();
            SizeChanged += (_, _) => RememberPlacement();
        }
        DataContext = _viewModel;
        if (_auditDirectory is not null)
            ContentRendered += (_, _) => Audit("rendered");
        Loaded += OnLoaded;
        if (_auditDirectory is null)
        {
            SourceInitialized += (_, _) => RegisterOverlayHotkey();
            SourceInitialized += (_, _) => CreateTray();
        }
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel.L.PropertyChanged -= OnLocaleChanged;
            _viewModel.Dispose();
        };
        _viewModel.PropertyChanged += OnViewModelChanged;
        Motion.Enabled = _viewModel.UseMotion && _auditDirectory is null;
        Motion.PageShown();
        _viewModel.L.PropertyChanged += OnLocaleChanged;
        UpdateLanguage();
    }

    // ───── Трей: при сворачивании окно прячется в область уведомлений ─────
    private TrayIcon? _tray;
    private WindowState _restoreState = WindowState.Normal;
    private bool _trayHintShown;

    private void CreateTray()
    {
        _tray = new TrayIcon("GameTune");
        _tray.Open += (_, _) => RestoreFromTray();
        _tray.MenuItems = TrayMenu;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Hide();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    _tray?.ShowBalloon("GameTune", _viewModel.L["TrayHint"]);
                }
            }
            else
            {
                _restoreState = WindowState;
            }
        };
        Closed += (_, _) => _tray?.Dispose();
    }

    private IEnumerable<object> TrayMenu()
    {
        var L = _viewModel.L;
        var open = new System.Windows.Controls.MenuItem { Header = L["TrayOpen"], FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => RestoreFromTray();
        yield return open;
        var optimize = new System.Windows.Controls.MenuItem { Header = L["TrayOptimize"] };
        optimize.Click += (_, _) =>
        {
            RestoreFromTray();
            if (_viewModel.OptimizeCommand.CanExecute(null))
                _viewModel.OptimizeCommand.Execute(null);
        };
        yield return optimize;
        var overlay = new System.Windows.Controls.MenuItem { Header = L["TrayOverlay"], IsCheckable = true, IsChecked = _viewModel.Monitor.OverlayEnabled, InputGestureText = "Ctrl+Shift+F10" };
        overlay.Click += (_, _) => _viewModel.Monitor.ToggleOverlay();
        yield return overlay;
        var support = new System.Windows.Controls.MenuItem { Header = L["Support"] };
        support.Click += (_, _) =>
        {
            RestoreFromTray();
            _viewModel.NavigateCommand.Execute(PageId.Support);
        };
        yield return support;
        yield return new System.Windows.Controls.Separator();
        var exit = new System.Windows.Controls.MenuItem { Header = L["TrayExit"] };
        exit.Click += (_, _) =>
        {
            RestoreFromTray();
            Close();
        };
        yield return exit;
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _restoreState;
        Activate();
        Focus();
    }

    // Ctrl+Shift+F10 — показать или скрыть оверлей, даже когда открыта игра.
    private const int OverlayHotkeyId = 0x4754;
    private System.Windows.Interop.HwndSource? _hotkeySource;

    private void RegisterOverlayHotkey()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        _hotkeySource = System.Windows.Interop.HwndSource.FromHwnd(handle);
        _hotkeySource?.AddHook(HotkeyHook);
        RegisterHotKey(handle, OverlayHotkeyId, 0x0002 | 0x0004 | 0x4000 /* Ctrl + Shift, без автоповтора */, 0x79 /* F10 */);
        Closed += (_, _) =>
        {
            UnregisterHotKey(handle, OverlayHotkeyId);
            _hotkeySource?.RemoveHook(HotkeyHook);
        };
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0024 /* WM_GETMINMAXINFO */)
        {
            FitMaximizedToWorkArea(hwnd, lParam);
            return IntPtr.Zero;
        }
        if (message == 0x0312 && wParam.ToInt32() == OverlayHotkeyId)
        {
            _viewModel.Monitor.ToggleOverlay();
            handled = true;
        }
        return IntPtr.Zero;
    }

    // Окно без системной рамки при разворачивании занимает весь монитор, и панель задач
    // закрывает его нижнюю строку (вместе с кнопкой «Поддержать автора»). Ограничиваем
    // развёрнутое окно рабочей областью монитора — как у обычных окон Windows.
    private static void FitMaximizedToWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return;
        var limits = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition = new NativePoint { X = info.Work.Left - info.Monitor.Left, Y = info.Work.Top - info.Monitor.Top };
        limits.MaxSize = new NativePoint { X = info.Work.Right - info.Work.Left, Y = info.Work.Bottom - info.Work.Top };
        System.Runtime.InteropServices.Marshal.StructureToPtr(limits, lParam, false);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo { public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        Loaded -= OnLoaded;
        if (!_closeRequested && (_placed || Opacity != 0))
            await _viewModel.InitializeAsync(_initialSettings);
    }

    private void PlaceWindow(WindowLayout? saved, bool secondaryOnly)
    {
        var placed = false;
        try { placed = WindowPlacement.Place(this, saved, secondaryOnly); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        { Trace.TraceWarning("GameTune window position: {0}", error.GetType().Name); }

        if (!placed && secondaryOnly)
        {
            Audit("audit-secondary-unavailable");
            Dispatcher.InvokeAsync(Close, DispatcherPriority.Send);
            return;
        }

        _placed = true;
        RememberPlacement();
        if (!_auditHeadless && saved is { Maximized: true, IsValid: true } && placed &&
            string.Equals(_lastNormalLayout?.Display, saved.Display, StringComparison.OrdinalIgnoreCase))
            WindowState = WindowState.Maximized;
        Opacity = _auditHeadless ? 0 : 1;
        if (_lastNormalLayout is { } current)
            Audit(FormattableString.Invariant($"placement-{current.Display[4..]}-{current.Dpi}-x{current.X}-y{current.Y}-w{current.Width}-h{current.Height}"));
        else
            Audit("placement-default");
    }

    private void RememberPlacement()
    {
        if (_placed && !_closeRequested && WindowPlacement.ReadNormal(this) is { } current)
            _lastNormalLayout = current;
    }

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_canClose)
            return;

        args.Cancel = true;
        if (_closeRequested)
            return;

        RememberPlacement();
        _closeRequested = true;
        Audit("closing");
        try
        {
            await _viewModel.PrepareToCloseAsync();
            if (_auditDirectory is null && _lastNormalLayout is { } layout)
                await _viewModel.SaveWindowLayoutAsync(layout with { Maximized = WindowState == WindowState.Maximized });
        }
        catch (Exception error)
        {
            Trace.TraceWarning("GameTune shutdown: {0}", error.GetType().Name);
        }
        finally
        {
            _canClose = true;
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Normal);
        }
    }

    internal static string? GetAuditDirectory(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            return null;
        try
        {
            var path = Path.GetFullPath(candidate);
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
                return null;
            for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
                if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return null;
            return path;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Audit(string stage)
    {
        if (_auditDirectory is not null)
            WriteAudit(_auditDirectory, stage);
        if (_auditHeadless && stage == "ready")
            Dispatcher.InvokeAsync(Close, DispatcherPriority.ContextIdle);
    }

    internal static void WriteAudit(string directory, string stage)
    {
        try
        {
            var marker = Path.Combine(directory, "audit-state.txt");
            if (File.Exists(marker) && File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint))
                return;
            File.AppendAllText(marker, FormattableString.Invariant($"{Environment.ProcessId} {Stopwatch.GetTimestamp()} {stage}\n"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("GameTune audit marker: {0}", error.GetType().Name);
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        Motion.Enabled = _viewModel.UseMotion && _auditDirectory is null;
        if (args.PropertyName != nameof(MainViewModel.CurrentPage))
            return;
        Motion.PageTransition(Screen);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs args) => UpdateLanguage();
    private void UpdateLanguage() => Language = XmlLanguage.GetLanguage(_viewModel.L.Culture.Name);
    private void CloseClick(object sender, RoutedEventArgs args) => Close();
    private void MinimizeClick(object sender, RoutedEventArgs args) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClick(object sender, RoutedEventArgs args)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }
}

public sealed class ArcConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double fraction || fraction <= 0)
            return Geometry.Empty;

        const double center = 87;
        const double radius = 77.5;
        if (fraction >= 1)
            return new EllipseGeometry(new Point(center, center), radius, radius);

        var radians = 2 * Math.PI * fraction;
        var end = new Point(center + radius * Math.Sin(radians), center - radius * Math.Cos(radians));
        var figure = new PathFigure
        {
            StartPoint = new Point(center, center - radius),
            IsFilled = false,
        };
        figure.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, fraction > .5, SweepDirection.Clockwise, true));
        return new PathGeometry([figure]);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BelowThresholdConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double size && parameter is string threshold &&
        double.TryParse(threshold, CultureInfo.InvariantCulture, out var limit) && size < limit;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

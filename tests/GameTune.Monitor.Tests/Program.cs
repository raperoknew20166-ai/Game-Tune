using System.Globalization;
using GameTune.Monitor;

// Проверки логики мониторинга без датчиков: разбор вывода PresentMon, расчёт FPS и 1% low, настройки, имена устройств.
var checks = new (string Name, Action Check)[]
{
    ("PresentMon header is found by column names", HeaderByName),
    ("FPS, frame time and 1% low are computed from frame times", Stats),
    ("Busiest swap chain wins (game over Steam/Discord overlay)", BusiestChain),
    ("Broken lines and absurd frame times are ignored", BadLines),
    ("Old frames leave the 10 s window", WindowSlides),
    ("Settings survive save/load and are clamped", SettingsRoundTrip),
    ("Device names are shortened for the overlay", Names),
    ("Every metric belongs to the catalog once", Catalog),
};
var failures = 0;
foreach (var (name, check) in checks)
{
    try { check(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{checks.Length - failures}/{checks.Length} checks passed (no sensors touched).");
return failures == 0 ? 0 : 1;


static string Row(string app, int pid, string chain, double time, double ms) =>
    string.Create(CultureInfo.InvariantCulture, $"{app},{pid},{chain},DXGI,0,0,0,{time},0.1,{ms}");

static void HeaderByName()
{
    var tracker = new FrameTracker();
    // Столбцы в другом порядке — всё равно читается по именам.
    tracker.Accept("ProcessID,Application,msBetweenPresents,TimeInSeconds,SwapChainAddress");
    tracker.Accept("42,game.exe,10,1.0,0xA");
    Expect(true, tracker.Stats(42) is not null, "parsed by names");
    Expect("game.exe", tracker.NameOf(42), "name");
}

static void Stats()
{
    var tracker = new FrameTracker();
    tracker.Accept(Csv.Header);
    var t = 0.0;
    // 990 кадров по 10 мс (100 FPS) и 10 фризов по 50 мс.
    for (var i = 0; i < 1000; i++)
    {
        var ms = i % 100 == 50 ? 50.0 : 10.0;
        t += ms / 1000;
        tracker.Accept(Row("game.exe", 7, "0x1", t, ms));
    }
    var stats = tracker.Stats(7)!;
    Expect(true, Math.Abs(stats.Fps - 100) < 6, $"fps {stats.Fps}");
    Expect(true, stats.Low1Fps is { } low && Math.Abs(low - 20) < 0.5, $"1% low {stats.Low1Fps}");
    Expect(null, FrameTracker.Compute([(1, 10)])!.Low1Fps, "too few frames for 1% low");
}

static void BusiestChain()
{
    var tracker = new FrameTracker();
    tracker.Accept(Csv.Header);
    for (var i = 1; i <= 120; i++)
        tracker.Accept(Row("game.exe", 9, "0xGAME", i / 120.0, 1000 / 120.0));
    for (var i = 1; i <= 30; i++)
        tracker.Accept(Row("game.exe", 9, "0xOVERLAY", i / 30.0, 1000 / 30.0));
    Expect(true, Math.Abs(tracker.Stats(9)!.Fps - 120) < 1, "game chain");
}

static void BadLines()
{
    var tracker = new FrameTracker();
    tracker.Accept("garbage before header");
    tracker.Accept(Csv.Header);
    tracker.Accept("game.exe,notanumber,0x1,DXGI,0,0,0,1,0,10");
    tracker.Accept(Row("game.exe", 5, "0x1", 1, -3));
    tracker.Accept(Row("game.exe", 5, "0x1", 1, 99999));
    tracker.Accept("short,line");
    Expect(null, tracker.Stats(5), "nothing counted");
}

static void WindowSlides()
{
    var tracker = new FrameTracker();
    tracker.Accept(Csv.Header);
    for (var i = 0; i < 100; i++)
        tracker.Accept(Row("a.exe", 3, "0x1", i * 0.01, 50)); // медленные кадры в начале
    for (var i = 0; i < 2000; i++)
        tracker.Accept(Row("a.exe", 3, "0x1", 20 + i * 0.005, 5));
    var stats = tracker.Stats(3)!;
    Expect(true, Math.Abs(stats.Fps - 200) < 1, "only recent frames");
    Expect(true, stats.Low1Fps is { } low && low > 150, "old slow frames forgotten");
}

static void SettingsRoundTrip()
{
    var path = Path.Combine(Path.GetTempPath(), "gt-monitor-" + Guid.NewGuid().ToString("N"), "monitor.json");
    try
    {
        var settings = new MonitorSettings { OverlayEnabled = true, Corner = OverlayCorner.BottomRight, FontSize = 100, Opacity = 0, OverlayMetrics = [MetricId.Fps, MetricId.GpuTemp, MetricId.Fps] };
        MonitorSettings.Sanitize(settings).Save(path);
        var loaded = MonitorSettings.Load(path);
        Expect(true, loaded.OverlayEnabled, "enabled");
        Expect(OverlayCorner.BottomRight, loaded.Corner, "corner");
        Expect(32.0, loaded.FontSize, "font clamped");
        Expect(0.3, loaded.Opacity, "opacity clamped");
        Expect(2, loaded.OverlayMetrics.Count, "duplicates removed");
        File.WriteAllText(path, "{ broken json");
        Expect(false, MonitorSettings.Load(path).OverlayEnabled, "broken file → defaults");
    }
    finally
    {
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }
}

static void Names()
{
    Expect("RTX 5070", DeviceNames.Short("NVIDIA GeForce RTX 5070"), "gpu");
    Expect("Ryzen 7 9800X3D", DeviceNames.Short("AMD Ryzen 7 9800X3D 8-Core Processor"), "amd cpu");
    Expect("i7-13700K", DeviceNames.Short("Intel(R) Core(TM) i7-13700K"), "intel cpu");
    Expect(null, DeviceNames.Short("  "), "empty");
}

static void Catalog()
{
    Expect(Enum.GetValues<MetricId>().Length, MetricCatalog.All.Select(m => m.Id).Distinct().Count(), "each metric once");
}

static void Expect<T>(T expected, T actual, string what)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
}

static class Csv { public const string Header = "Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,msInPresentAPI,msBetweenPresents"; }

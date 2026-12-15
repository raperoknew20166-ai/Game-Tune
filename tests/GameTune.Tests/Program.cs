using System.Text.Json;
using GameTune.Diagnostics;
using GameTune.Storage;
using static TestSupport;

if (args is ["--probe-fixture", var mode, var directory])
    return ProcessChecks.RunFixture(mode, directory);

if (args is not ([] or ["--unit"] or ["--live"]))
{
    Console.Error.WriteLine("Usage: GameTune.Tests [--unit | --live]");
    return 2;
}

(string Name, Func<Task> Run)[] unit =
{
    ("Settings round trip", SettingsAsync),
    ("Settings recover from malformed and oversized data", SettingsRecoveryAsync),
    ("Settings reject invalid language without losing the last save", SettingsValidationAsync),
    ("Window layout saves and corrupt fields do not erase language", WindowLayoutPersistenceAsync),
    ("Missing saved monitor falls back to primary; restricted audit does not", DisplayFallbackAsync),
    ("Window bounds fit negative coordinates and changing DPI", WindowFitAsync),
    ("SQLite history persists and sorts", HistoryAsync),
    ("Optimization summaries coexist with previous diagnostic history", OptimizationHistoryAsync),
    ("SQLite retains the newest runs and rejects invalid summaries", HistoryRetentionAsync),
    ("SQLite reports corruption without overwriting history", HistoryCorruptionAsync),
    ("Localization messages have three nonempty translations", LocalizationAsync),
    ("Startup inventory skips events and shares the scan collectors", DiagnosticChecks.InventoryAsync),
    ("Provider errors remain local to the affected checks", DiagnosticChecks.FailuresAsync),
    ("Malformed records preserve valid siblings without guessing", DiagnosticChecks.MixedRecordsAsync),
    ("Unknown hardware and denied events are not counted as healthy", DiagnosticChecks.UnavailableAsync),
    ("Scan cancellation preserves its token and stage ordering", DiagnosticChecks.CancellationAsync),
    ("Production probe uses an inbox path and one fixed UTC event window", ProcessChecks.StartInfoAsync),
    ("Probe pipes enforce byte bounds and reject nonzero exits", ProcessChecks.OutputAsync),
    ("Probe timeout reaps its helper", ProcessChecks.TimeoutAsync),
    ("Inventory cancellation reaps the helper and its child", ProcessChecks.CancelTreeAsync),
    ("Cancelling during events reaps the probe without finishing the scan", ProcessChecks.CancelEventsAsync),
    ("Closing a probe also reaps descendants after the root exits", ProcessChecks.ExitedRootAsync),
};
(string Name, Func<Task> Run)[] live =
{
    ("CPU and memory samples stay in range", SampleAsync),
    ("Inbox PowerShell, Windows inventory and read-only event checks", LiveScanAsync),
};
var tests = args switch { ["--unit"] => unit, ["--live"] => live, _ => [.. unit, .. live] };

var failures = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {error}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} checks passed.");
return failures == 0 ? 0 : 1;

static Task SettingsAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        Assert(store.LoadSettings() == new AppSettings(), "Missing settings should use defaults.");
        var expected = new AppSettings("uk", false);
        store.SaveSettings(expected);
        Assert(new LocalStore(directory).LoadSettings() == expected, "Settings did not survive a new store instance.");
        store.SaveSettings(new AppSettings("ru", true));
        Assert(store.LoadSettings() == new AppSettings("ru", true), "Replacing settings did not persist the latest values.");
        Assert(!File.Exists(Path.Combine(directory, "settings.json.tmp")), "A completed settings save left its staging file.");
    });
    return Task.CompletedTask;
}

static Task WindowLayoutPersistenceAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var saved = new AppSettings("uk", false, new(@"\\.\DISPLAY2", 22, 68, 1000, 700, 120, true));
        store.SaveSettings(saved);
        Assert(new LocalStore(directory).LoadSettings() == saved, "The saved window was not restored.");
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            """{"language":"ru","animations":false,"window":{"display":"invalid","width":999999999,"height":1,"dpi":0}}""");
        Assert(store.LoadSettings() == new AppSettings("ru", false), "An invalid window corrupted unrelated preferences.");
    });
    return Task.CompletedTask;
}

static Task DisplayFallbackAsync()
{
    var main = new DisplayWorkArea(@"\\.\DISPLAY1", 0, 0, 1920, 1030, true);
    var side = new DisplayWorkArea(@"\\.\DISPLAY2", -1080, 0, 1080, 1880, false);
    var saved = new WindowLayout(side.Id, 70, 44, 990, 730, 96);
    Assert(WindowLayoutPolicy.Select([main, side], saved) == side, "Saved monitor was ignored.");
    Assert(WindowLayoutPolicy.Select([main], saved) == main, "Unplugged monitor did not fall back to primary.");
    Assert(WindowLayoutPolicy.Select([main], saved, secondaryOnly: true) is null, "A restricted audit reached primary.");
    Assert(WindowLayoutPolicy.Select([main, side], null, secondaryOnly: true) == side, "Available secondary was ignored.");
    return Task.CompletedTask;
}

static Task WindowFitAsync()
{
    var side = new DisplayWorkArea(@"\\.\DISPLAY2", -1080, -200, 1080, 1600, false);
    var saved = new WindowLayout(side.Id, -100, 1500, 1200, 720, 96);
    Assert(WindowLayoutPolicy.Fit(side, saved, 144) == new WindowPixelBounds(-1080, 320, 1080, 1080),
        "Rescaled bounds lie outside a portrait monitor.");
    var tiny = side with { Width = 640, Height = 400 };
    Assert(WindowLayoutPolicy.Fit(tiny, saved, 144) == new WindowPixelBounds(-1080, -200, 640, 400),
        "Minimum size prevented fitting the window into a tiny work area.");
    return Task.CompletedTask;
}

static Task SettingsRecoveryAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var path = Path.Combine(directory, "settings.json");
        foreach (var synthetic in new[] { "{", "null", """{"language":"uk","animations":false}""" + new string(' ', 4096) })
        {
            File.WriteAllText(path, synthetic);
            Assert(store.LoadSettings() == new AppSettings(), "Invalid settings should fall back to defaults.");
            Assert(File.ReadAllText(path) == synthetic, "Reading invalid settings should not replace them.");
        }
        File.WriteAllText(path, """{"language":"../fixture","animations":false}""");
        Assert(store.LoadSettings() == new AppSettings(null, false), "An invalid language erased an independent setting.");
    });
    return Task.CompletedTask;
}

static Task SettingsValidationAsync()
{
    WithTemporaryStore((store, _) =>
    {
        var expected = new AppSettings("en", false);
        store.SaveSettings(expected);
        Throws<ArgumentException>(() => store.SaveSettings(new AppSettings("../fixture", true)));
        Assert(store.LoadSettings() == expected, "Invalid input changed the previous settings.");
    });
    return Task.CompletedTask;
}

static Task HistoryAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var instant = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var older = new ScanRun(instant, 2, 0, "completed");
        var newer = new ScanRun(instant.AddMinutes(2), 0, 0, "cancelled");
        var tie = new ScanRun(newer.Timestamp.ToOffset(TimeSpan.FromHours(2)), 0, 0, "failed");
        Assert(store.ReadRuns().Count == 0 && !File.Exists(Path.Combine(directory, "history.sqlite3")),
            "Reading missing history should not create a database.");
        store.AddRun(newer);
        store.AddRun(older);
        store.AddRun(tie);
        var saved = new LocalStore(directory).ReadRuns();
        Assert(saved.SequenceEqual(new[] { tie, newer, older }) && saved.All(run => run.Timestamp.Offset == TimeSpan.Zero),
            "Scan history should round-trip in UTC, newest timestamp then most recent insert.");
    });
    return Task.CompletedTask;
}

static Task HistoryRetentionAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var run = new ScanRun(DateTimeOffset.UnixEpoch, 1, 0, "completed");
        for (var offset = 0; offset < 502; offset++)
            store.AddRun(run with { Timestamp = run.Timestamp.AddSeconds(offset) });
        store.AddRun(run with { Timestamp = run.Timestamp.AddSeconds(-1) });
        Throws<ArgumentOutOfRangeException>(() => store.AddRun(run with { ComponentsChecked = -1 }));
        Throws<ArgumentOutOfRangeException>(() => store.AddRun(run with { Findings = -1 }));
        Throws<ArgumentException>(() => store.AddRun(run with { Status = "synthetic-invalid" }));
        var saved = new LocalStore(directory).ReadRuns();
        Assert(saved.Select(entry => entry.Timestamp).SequenceEqual(
            Enumerable.Range(2, 500).Reverse().Select(offset => run.Timestamp.AddSeconds(offset))),
            "Retention should preserve the newest 500 valid runs, even with out-of-order inserts.");
    });
    return Task.CompletedTask;
}

static Task OptimizationHistoryAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var path = Path.Combine(directory, "history.sqlite3");
        Assert(store.ReadOptimizationRuns().Count == 0 && !File.Exists(path), "Reading history created a database.");
        var scan = new ScanRun(DateTimeOffset.UnixEpoch, 7, 0, "completed");
        store.AddRun(scan);
        Assert(store.ReadOptimizationRuns().Count == 0, "An older diagnostic database should have no optimization entries.");
        var trial = new OptimizationRun(DateTimeOffset.UnixEpoch.AddMinutes(1), "OptFinished", "Ready", "restored", 2300, 2400);
        store.AddOptimizationRun(trial);
        Throws<ArgumentException>(() => store.AddOptimizationRun(trial with { Outcome = "../not-a-status" }));
        var reopened = new LocalStore(directory);
        Assert(reopened.ReadRuns().SequenceEqual(new[] { scan }), "The optimization table changed diagnostic history.");
        Assert(reopened.ReadOptimizationRuns().SequenceEqual(new[] { trial }), "The optimization result did not persist.");
    });
    return Task.CompletedTask;
}

static Task HistoryCorruptionAsync()
{
    WithTemporaryStore((store, directory) =>
    {
        var path = Path.Combine(directory, "history.sqlite3");
        const string fixture = "synthetic, not a SQLite database";
        File.WriteAllText(path, fixture);
        Throws<IOException>(() => store.ReadRuns());
        Throws<IOException>(() => store.AddRun(new ScanRun(DateTimeOffset.UnixEpoch, 1, 0, "completed")));
        Assert(File.ReadAllText(path) == fixture, "Storage overwrote a corrupt database.");
    });
    return Task.CompletedTask;
}

static Task LocalizationAsync()
{
    using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Strings.json"));
    var messages = JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream);
    Assert(messages is { Count: > 0 }, "Expected a language dictionary.");
    foreach (var (key, translations) in messages!)
        Assert(translations.Length == 3 && translations.All(value => !string.IsNullOrWhiteSpace(value)), $"Invalid translation for {key}.");
    return Task.CompletedTask;
}

static async Task SampleAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var sample = await WindowsDiagnostics.SampleAsync(timeout.Token);
    Assert(sample.CpuPercent is null or (>= 0 and <= 100), "The CPU sample returned an invalid percentage.");
    Assert(sample.MemoryPercent is null or (>= 0 and <= 100), "The memory sample returned an invalid percentage.");
    Console.WriteLine($"  CPU sample available: {sample.CpuPercent.HasValue}; memory sample available: {sample.MemoryPercent.HasValue}.");
}

static async Task LiveScanAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    var steps = new StepLog();
    var diagnostics = new WindowsDiagnostics();
    var startup = await diagnostics.InventoryAsync(timeout.Token);
    var report = await diagnostics.ScanAsync(steps, timeout.Token);
    Assert(startup.Hardware.Any(row => row.Key == "os") && report.Hardware.Any(row => row.Key == "os"), "No Windows information was found.");
    Assert(startup.ComponentsChecked is > 0 and <= 6 && report.ComponentsChecked is > 0 and <= 7, "Invalid check counts.");
    Assert(steps.Steps.SequenceEqual(CompletedSteps), "Scan did not finish its stages in order.");
    Console.WriteLine($"  Sources reported {report.ComponentsChecked} checked components and {report.Findings.Count} findings.");
    Console.WriteLine($"  Inventory keys: {string.Join(", ", report.Hardware.Select(row => row.Key))}.");
    Console.WriteLine($"  Event coverage: {(report.Findings.Any(finding => finding.Key == "events_unavailable") ? "unavailable" :
        report.Findings.Any(finding => finding.Key == "events_partial") ? "partial" : "all categories")}.");
}

static void WithTemporaryStore(Action<LocalStore, string> action)
{
    var directory = Directory.CreateTempSubdirectory("GameTune.Tests-");
    try { action(new LocalStore(directory.FullName), directory.FullName); }
    finally { directory.Delete(recursive: true); }
}

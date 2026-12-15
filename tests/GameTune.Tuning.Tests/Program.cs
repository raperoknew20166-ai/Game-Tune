using System.Text;
using GameTune.Tuning;

// Все проверки работают на фейковом реестре и фейковых системных командах во временной папке.
// Настоящий реестр, службы, задачи и планы питания не трогаются.
var checks = new (string Name, Func<Task> Check)[]
{
    ("Catalog loads, ids are unique, every tweak has three languages", CatalogLoads),
    ("Registry values compare by meaning", ValuesCompare),
    ("Apply then revert returns every value exactly", ApplyRevert),
    ("Re-applying keeps the very first original values", ReapplyKeepsOriginal),
    ("Revert removes only keys the tweak created and only when empty", CreatedKeys),
    ("A failure in the middle rolls the tweak back", FailureRollsBack),
    ("Services: missing ones are skipped, existing start type is restored", Services),
    ("Scheduled tasks are disabled and restored to their old state", Tasks),
    ("Ultimate plan: previous plan comes back, created copy is deleted", UltimatePower),
    ("Ultimate plan is blocked on laptops and dual-CCD X3D CPUs", PowerGuards),
    ("Journal survives an app restart", JournalPersists),
    ("Not journaled tweaks are never 'reverted' blindly", NotJournaled),
    ("Startup command lines resolve to the executable", StartupCommands),
    ("NVIDIA: names, versions and GPU table", NvidiaNames),
    ("NVIDIA: lookup answer is parsed and only nvidia.com downloads pass", NvidiaLookup),
    ("GPU detection skips virtual adapters and spots laptops", GpuDetection),
    ("Windows Update driver list parses one or many results", WindowsUpdateParse),
};

var failures = 0;
foreach (var (name, check) in checks)
{
    try { await check(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{checks.Length - failures}/{checks.Length} checks passed (fake registry, no system changes).");
return failures == 0 ? 0 : 1;

static Task CatalogLoads()
{
    var catalog = TweakCatalog.Load();
    Expect(true, catalog.Count >= 25, "catalog size");
    Expect(true, catalog.Count(t => t.Recommended) >= 10, "recommended count");
    Expect(true, catalog.All(t => t.Name.All(s => s.Length > 0) && t.Description.All(s => s.Length > 20)), "texts");
    Expect("Игровой режим Windows", catalog.First(t => t.Id == "game-mode").Name.Get("ru"), "ru text");
    // Плохой каталог отвергается
    ExpectThrows(() => TweakCatalog.Parse(Json("""[{"id":"x","name":["a","b","c"],"description":["a","b","c"]}]""")));
    ExpectThrows(() => TweakCatalog.Parse(Json("""[{"id":"x","name":["a","b","c"],"description":["a","b","c"],"registry":[{"path":"HKLM","name":"a","value":"1"}]}]""")));
    return Task.CompletedTask;
}

static Task ValuesCompare()
{
    Expect(true, new RegistryValue("DWord", "0xFFFFFFFF").SameAs(new RegistryValue("DWord", "4294967295")), "hex");
    Expect(true, new RegistryValue("Binary", "90 12 03").SameAs(new RegistryValue("Binary", "901203")), "binary");
    Expect(false, new RegistryValue("String", "0").SameAs(new RegistryValue("DWord", "0")), "kinds");
    Expect(-1, (int)RegistryValue.FromText("DWord", "0xFFFFFFFF").ToObject(), "dword object");
    return Task.CompletedTask;
}

static async Task ApplyRevert()
{
    using var fixture = new Fixture(Tweak("t", R(@"HKCU\Soft\A", "x", "1"), R(@"HKCU\Soft\A", "y", "5"), R(@"HKCU\Soft\A", "gone", null)));
    fixture.Registry.Write(Path(@"HKCU\Soft\A"), "y", new RegistryValue("DWord", "3"));
    fixture.Registry.Write(Path(@"HKCU\Soft\A"), "gone", new RegistryValue("String", "keep me"));
    var engine = fixture.Engine();

    Expect(TweakState.NotApplied, (await engine.GetStatusAsync(default)).Single().State, "before");
    var applied = await engine.ApplyAsync("t", false, default);
    Expect(true, applied.Success, "apply");
    Expect(TweakState.Applied, (await engine.GetStatusAsync(default)).Single().State, "after");
    Expect("1", fixture.Registry.Read(Path(@"HKCU\Soft\A"), "x")?.Text, "x set");
    Expect(null, fixture.Registry.Read(Path(@"HKCU\Soft\A"), "gone"), "deleted");

    Expect(true, (await engine.RevertAsync("t", false, default)).Success, "revert");
    Expect(null, fixture.Registry.Read(Path(@"HKCU\Soft\A"), "x"), "x removed again");
    Expect("3", fixture.Registry.Read(Path(@"HKCU\Soft\A"), "y")?.Text, "y restored");
    Expect("keep me", fixture.Registry.Read(Path(@"HKCU\Soft\A"), "gone")?.Text, "deleted value restored");
    Expect(false, engine.HasJournal, "journal cleared");
}

static async Task ReapplyKeepsOriginal()
{
    using var fixture = new Fixture(Tweak("t", R(@"HKLM\Soft\B", "v", "1")));
    fixture.Registry.Write(Path(@"HKLM\Soft\B"), "v", new RegistryValue("DWord", "7"));
    var engine = fixture.Engine();
    await engine.ApplyAsync("t", false, default);
    await engine.ApplyAsync("t", false, default);
    await engine.RevertAsync("t", false, default);
    Expect("7", fixture.Registry.Read(Path(@"HKLM\Soft\B"), "v")?.Text, "first original");
}

static async Task CreatedKeys()
{
    using var fixture = new Fixture(
        Tweak("a", R(@"HKLM\Policies\New\Deep", "a", "1")),
        Tweak("b", R(@"HKLM\Policies\New", "b", "1")));
    fixture.Registry.CreateKey(Path(@"HKLM\Policies"));
    var engine = fixture.Engine();
    await engine.ApplyAsync("a", false, default);
    await engine.ApplyAsync("b", false, default);
    await engine.RevertAsync("a", false, default);
    Expect(false, fixture.Registry.KeyExists(Path(@"HKLM\Policies\New\Deep")), "deep key removed");
    Expect("1", fixture.Registry.Read(Path(@"HKLM\Policies\New"), "b")?.Text, "other tweak value kept");
    await engine.RevertAsync("b", false, default);
    Expect(false, fixture.Registry.KeyExists(Path(@"HKLM\Policies\New")), "created key removed at the end");
    Expect(true, fixture.Registry.KeyExists(Path(@"HKLM\Policies")), "pre-existing key kept");
}

static async Task FailureRollsBack()
{
    using var fixture = new Fixture(Tweak("t", R(@"HKCU\S", "first", "1"), R(@"HKCU\S", "boom", "1")));
    fixture.Registry.Write(Path(@"HKCU\S"), "first", new RegistryValue("DWord", "9"));
    fixture.Registry.FailOn = "boom";
    var engine = fixture.Engine();
    var result = await engine.ApplyAsync("t", false, default);
    Expect(false, result.Success, "reports failure");
    Expect("9", fixture.Registry.Read(Path(@"HKCU\S"), "first")?.Text, "first restored");
    Expect(false, engine.HasJournal, "journal cleared after rollback");
}

static async Task Services()
{
    var tweak = Tweak("svc") with { Services = [new ServiceChange { Name = "DiagTrack", Start = "Disabled" }, new ServiceChange { Name = "Missing", Start = "Disabled" }] };
    using var fixture = new Fixture(tweak);
    fixture.Registry.Write(ServiceStart.KeyOf("DiagTrack"), "Start", new RegistryValue("DWord", "2"));
    var engine = fixture.Engine();
    Expect(true, (await engine.ApplyAsync("svc", false, default)).Success, "apply");
    Expect("4", fixture.Registry.Read(ServiceStart.KeyOf("DiagTrack"), "Start")?.Text, "disabled");
    Expect(false, fixture.Registry.KeyExists(ServiceStart.KeyOf("Missing")), "missing service not created");
    Expect(true, fixture.Commands.Stopped.Contains("DiagTrack"), "service stopped");
    await engine.RevertAsync("svc", false, default);
    Expect("2", fixture.Registry.Read(ServiceStart.KeyOf("DiagTrack"), "Start")?.Text, "automatic again");
}

static async Task Tasks()
{
    var tweak = Tweak("tasks") with { Tasks = [@"\A\On", @"\A\Off", @"\A\Absent"] };
    using var fixture = new Fixture(tweak);
    fixture.Commands.TaskStates[@"\A\On"] = true;
    fixture.Commands.TaskStates[@"\A\Off"] = false;
    var engine = fixture.Engine();
    await engine.ApplyAsync("tasks", false, default);
    Expect(false, fixture.Commands.TaskStates[@"\A\On"], "disabled");
    Expect(TweakState.Applied, (await engine.GetStatusAsync(default)).Single().State, "applied");
    await engine.RevertAsync("tasks", false, default);
    Expect(true, fixture.Commands.TaskStates[@"\A\On"], "enabled again");
    Expect(false, fixture.Commands.TaskStates[@"\A\Off"], "stays disabled as before");
}

static async Task UltimatePower()
{
    var tweak = Tweak("power") with { Action = "ultimate-power", DesktopOnly = true };
    using var fixture = new Fixture(tweak);
    var original = fixture.Commands.Active;
    var engine = fixture.Engine();
    Expect(true, (await engine.ApplyAsync("power", false, default)).Success, "apply");
    var created = fixture.Commands.Active;
    Expect(true, created != original && fixture.Commands.Schemes.Contains(created), "new plan active");
    Expect(TweakState.Applied, (await engine.GetStatusAsync(default)).Single().State, "applied");
    await engine.RevertAsync("power", false, default);
    Expect(original, fixture.Commands.Active, "old plan back");
    Expect(false, fixture.Commands.Schemes.Contains(created), "copy deleted");
}

static async Task PowerGuards()
{
    var tweak = Tweak("power") with { Action = "ultimate-power", DesktopOnly = true };
    using var laptop = new Fixture(tweak);
    var status = (await laptop.Engine(new TuningEnvironment(true, "Intel Core i7")).GetStatusAsync(default)).Single();
    Expect(false, status.Available, "laptop unavailable");
    Expect(false, (await laptop.Engine(new TuningEnvironment(true, null)).ApplyAsync("power", false, default)).Success, "laptop apply refused");

    using var x3d = new Fixture(tweak);
    Expect(false, (await x3d.Engine(new TuningEnvironment(false, "AMD Ryzen 9 7950X3D 16-Core Processor")).ApplyAsync("power", false, default)).Success, "7950X3D refused");
    Expect(true, (await x3d.Engine(new TuningEnvironment(false, "AMD Ryzen 7 9800X3D 8-Core Processor")).ApplyAsync("power", false, default)).Success, "9800X3D allowed");
}

static async Task JournalPersists()
{
    using var fixture = new Fixture(Tweak("t", R(@"HKCU\P", "v", "1")));
    fixture.Registry.Write(Path(@"HKCU\P"), "v", new RegistryValue("DWord", "4"));
    await fixture.Engine().ApplyAsync("t", false, default);
    var restarted = fixture.Engine();
    Expect(true, restarted.HasJournal, "journal reloaded");
    Expect(true, (await restarted.RevertAsync("t", false, default)).Success, "revert after restart");
    Expect("4", fixture.Registry.Read(Path(@"HKCU\P"), "v")?.Text, "restored");
}

static async Task NotJournaled()
{
    using var fixture = new Fixture(Tweak("t", R(@"HKCU\N", "v", "1")));
    fixture.Registry.Write(Path(@"HKCU\N"), "v", new RegistryValue("DWord", "1"));
    var engine = fixture.Engine();
    var status = (await engine.GetStatusAsync(default)).Single();
    Expect(TweakState.Applied, status.State, "already set by the system");
    Expect(false, status.Journaled, "not journaled");
    Expect(false, (await engine.RevertAsync("t", false, default)).Success, "revert refused");
    Expect("1", fixture.Registry.Read(Path(@"HKCU\N"), "v")?.Text, "untouched");
}

static Task StartupCommands()
{
    Expect(@"C:\Program Files\Steam\steam.exe", StartupManagerProbe.Exe("\"C:\\Program Files\\Steam\\steam.exe\" -silent"), "quoted");
    Expect(@"C:\Tools\app.exe", StartupManagerProbe.Exe(@"C:\Tools\app.exe /tray"), "plain");
    return Task.CompletedTask;
}

static Task NvidiaNames()
{
    Expect("GeForce RTX 5070", NvidiaDrivers.CleanName("NVIDIA GeForce RTX 5070"), "plain");
    Expect("GeForce RTX 2070 SUPER", NvidiaDrivers.CleanName("NVIDIA GeForce RTX 2070 Super"), "super");
    Expect("GeForce GTX 1060", NvidiaDrivers.CleanName("NVIDIA GeForce GTX 1060 6GB"), "memory suffix");
    Expect("GeForce RTX 4060 Laptop GPU", NvidiaDrivers.CleanName("NVIDIA GeForce RTX 4060 Laptop GPU"), "laptop kept");
    Expect("576.80", NvidiaDrivers.ToNvidiaVersion("32.0.15.7680"), "version");
    Expect("621.47", NvidiaDrivers.ToNvidiaVersion("32.0.16.2147"), "version 2");
    Expect(true, NvidiaDrivers.IsNewer("621.47", "576.80"), "newer");
    Expect(false, NvidiaDrivers.IsNewer("576.80", "576.80"), "same");
    Expect("1070", NvidiaDrivers.ProductFamilyId("NVIDIA GeForce RTX 5070", false), "rtx 5070 desktop");
    Expect(null, NvidiaDrivers.ProductFamilyId("NVIDIA GeForce RTX 5070", true), "no laptop 5070");
    return Task.CompletedTask;
}

static Task NvidiaLookup()
{
    // Формат взят из настоящего ответа сервиса NVIDIA (декабрь 2026), значения сокращены.
    const string answer = """{"Success":"1","IDS":[{"downloadInfo":{"Success":"1","Name":"GeForce%20Game%20Ready%20Driver","Version":"621.47", "IsCRD":"0","IsWHQL":"1","ReleaseDateTime":"Tue Dec 01, 2026", "DownloadURL":"https://uk.download.nvidia.com/Windows/621.47/621.47-desktop-win10-win11-64bit-international-dch-whql.exe", "DownloadURLFileSize":"1.04 GB","DetailsURL":"https://www.nvidia.com/en-gb/drivers/details/289077/"}}]}""";
    var offer = NvidiaDrivers.ParseLookup(answer)!;
    Expect("GeForce Game Ready Driver", offer.Name, "name decoded");
    Expect("621.47", offer.Version, "version");
    Expect("1.04 GB", offer.SizeText, "size");
    Expect(null, NvidiaDrivers.ParseLookup(answer.Replace("uk.download.nvidia.com", "evil.example.com")), "foreign host refused");
    Expect(null, NvidiaDrivers.ParseLookup(answer.Replace("https://uk.download", "http://uk.download")), "plain http refused");
    Expect(null, NvidiaDrivers.ParseLookup("""{"Success":"0","IDS":[]}"""), "no driver");
    Expect(true, NvidiaDrivers.IsNvidiaHost(new Uri("https://us.download.nvidia.com/x.exe")), "nvidia host");
    Expect(false, NvidiaDrivers.IsNvidiaHost(new Uri("https://nvidia.com.evil.net/x.exe")), "look-alike host");
    return Task.CompletedTask;
}

static Task GpuDetection()
{
    const string json = """{"g":[{"n":"NVIDIA GeForce RTX 5070","v":"32.0.15.7680","p":"PCI\\VEN_10DE&DEV_2F04","c":"NVIDIA"}, {"n":"Microsoft Basic Display Adapter","v":"10.0","p":"PCI\\VEN_1414","c":"Microsoft"}, {"n":"Parsec Virtual Display Adapter","v":"0.45","p":"ROOT\\DISPLAY\\0000","c":"Parsec"}, {"n":"AMD Radeon(TM) Graphics","v":"31.0.24033.1003","p":"PCI\\VEN_1002&DEV_13C0","c":"Advanced Micro Devices, Inc."}],"ch":[3],"b":26100}""";
    var system = GpuDetector.Parse(json);
    Expect(2, system.Gpus.Count, "virtual adapters skipped");
    Expect(GpuVendor.Nvidia, system.Gpus[0].Vendor, "nvidia");
    Expect("576.80", system.Gpus[0].DisplayVersion, "display version");
    Expect(GpuVendor.Amd, system.Gpus[1].Vendor, "amd igpu");
    Expect(false, system.IsNotebook, "desktop chassis");
    Expect(true, GpuDetector.Parse("""{"g":{"n":"NVIDIA GeForce RTX 4060 Laptop GPU","v":"1","p":"PCI\\VEN_10DE","c":"NVIDIA"},"ch":[10],"b":22631}""").IsNotebook, "laptop + single object");
    return Task.CompletedTask;
}

static Task WindowsUpdateParse()
{
    var one = WindowsUpdateDrivers.ParseSearch("""{"id":"a1","t":"Realtek - Net - 10.1","c":"Net","m":"Realtek","d":"Realtek 2.5GbE","v":"2026-10-02","z":1048576}""");
    Expect(1, one.Count, "single object");
    Expect("Net", one[0].DriverClass, "class");
    Expect(0, WindowsUpdateDrivers.ParseSearch("").Count, "empty");
    Expect(2, WindowsUpdateDrivers.ParseSearch("""[{"id":"a","t":"x","c":"","m":"","d":"","v":"","z":0},{"id":"b","t":"y","c":"","m":"","d":"","v":"","z":0}]""").Count, "array");
    return Task.CompletedTask;
}

static RegistryChange R(string path, string name, string? value) => value is null
    ? new RegistryChange { Path = path, Name = name, Delete = true }
    : new RegistryChange { Path = path, Name = name, Type = "DWord", Value = value };

static TweakDefinition Tweak(string id, params RegistryChange[] registry) => new()
{
    Id = id,
    Name = ["n", "n", "n"],
    Description = ["d", "d", "d"],
    Registry = registry,
};

static RegistryPath Path(string path) => RegistryPath.Parse(path);
static Stream Json(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

static void Expect<T>(T expected, T actual, string what = "")
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
}

static void ExpectThrows(Action action)
{
    try { action(); }
    catch (Exception) { return; }
    throw new InvalidOperationException("Expected an exception.");
}

sealed class Fixture : IDisposable
{
    private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gametune-tuning-" + Guid.NewGuid().ToString("N"));
    private readonly IReadOnlyList<TweakDefinition> _catalog;
    public Fixture(params TweakDefinition[] catalog) => _catalog = catalog;
    public FakeRegistry Registry { get; } = new();
    public FakeCommands Commands { get; } = new();
    public TweakEngine Engine(TuningEnvironment? environment = null) =>
        new(_catalog, Registry, Commands, System.IO.Path.Combine(_directory, "journal.json"), environment ?? new TuningEnvironment(false, "Test CPU"));
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}

sealed class FakeRegistry : IRegistryStore
{
    private readonly Dictionary<string, Dictionary<string, RegistryValue>> _keys = new(StringComparer.OrdinalIgnoreCase);
    public string? FailOn { get; set; }

    public void CreateKey(RegistryPath key)
    {
        for (RegistryPath? current = key; current is { } path; current = path.Parent)
            if (!_keys.ContainsKey(path.ToString()))
                _keys[path.ToString()] = new(StringComparer.OrdinalIgnoreCase);
    }

    public bool KeyExists(RegistryPath key) => _keys.ContainsKey(key.ToString());
    public RegistryValue? Read(RegistryPath key, string name) =>
        _keys.TryGetValue(key.ToString(), out var values) && values.TryGetValue(name, out var value) ? value : null;

    public void Write(RegistryPath key, string name, RegistryValue value)
    {
        if (name == FailOn)
            throw new UnauthorizedAccessException("simulated failure");
        CreateKey(key);
        _keys[key.ToString()][name] = value;
    }

    public void DeleteValue(RegistryPath key, string name)
    {
        if (_keys.TryGetValue(key.ToString(), out var values))
            values.Remove(name);
    }

    public bool DeleteKeyIfEmpty(RegistryPath key)
    {
        var name = key.ToString();
        if (!_keys.TryGetValue(name, out var values))
            return true;
        if (values.Count > 0 || _keys.Keys.Any(k => k.StartsWith(name + "\\", StringComparison.OrdinalIgnoreCase)))
            return false;
        _keys.Remove(name);
        return true;
    }
}

sealed class FakeCommands : ISystemCommands
{
    public Dictionary<string, bool> TaskStates { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<Guid> Schemes { get; } = [Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e")];
    public Guid Active { get; private set; } = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
    public List<string> Stopped { get; } = [];

    public Task<IReadOnlyDictionary<string, bool>> GetTaskStatesAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, bool>>(paths.Where(TaskStates.ContainsKey).ToDictionary(p => p, p => TaskStates[p]));
    public Task SetTaskEnabledAsync(string path, bool enabled, CancellationToken cancellationToken) { TaskStates[path] = enabled; return Task.CompletedTask; }
    public Task<Guid?> GetActivePowerSchemeAsync(CancellationToken cancellationToken) => Task.FromResult<Guid?>(Active);
    public Task<Guid> DuplicatePowerSchemeAsync(Guid source, CancellationToken cancellationToken) { var g = Guid.NewGuid(); Schemes.Add(g); return Task.FromResult(g); }
    public Task SetActivePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken)
    {
        if (!Schemes.Contains(scheme)) throw new InvalidOperationException("no such plan");
        Active = scheme;
        return Task.CompletedTask;
    }
    public Task DeletePowerSchemeAsync(Guid scheme, CancellationToken cancellationToken)
    {
        if (scheme == Active) throw new InvalidOperationException("cannot delete the active plan");
        Schemes.Remove(scheme);
        return Task.CompletedTask;
    }
    public Task SetHibernationAsync(bool enabled, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopServiceAsync(string name, CancellationToken cancellationToken) { Stopped.Add(name); return Task.CompletedTask; }
    public Task RestartExplorerAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

static class StartupManagerProbe
{
    public static string? Exe(string command) => typeof(StartupManager)
        .GetMethod("ExecutableOf", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .Invoke(null, [command]) as string;
}

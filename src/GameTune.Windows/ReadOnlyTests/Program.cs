using System.Diagnostics;
using System.Text.RegularExpressions;
using GameTune.Windows.Gpu;
using GameTune.Windows.Power;
using GameTune.Windows.Workload;

if (args is not ([] or ["--live"])) return 2;

var parsed = NvidiaSensorReader.Parse("bad driver header\n31.5, 16, 2101, [Not Supported], N/A, 12227, NVIDIA Test Card\r\n");
Require(parsed is { Status: NvidiaReadStatus.Ready, Adapters.Count: 1 }, "Parser did not recover the valid CSV row.");
Require(parsed.Adapters[0] is { TemperatureCelsius: 31.5, UtilizationPercent: 16, GraphicsClockMhz: 2101,
    PowerWatts: null, UsedMiB: null, TotalMiB: 12227 }, "Optional values, invariant decimals or units parsed incorrectly.");
Require(NvidiaSensorReader.Parse("30, 133, 99999, -1, 0, 0, Unsupported row").Adapters[0] is
    { UtilizationPercent: null, GraphicsClockMhz: null, PowerWatts: null, UsedMiB: 0, TotalMiB: null },
    "Out-of-range values were accepted or a known zero was lost.");
Require(NvidiaSensorReader.Parse("NVIDIA-SMI has failed").Status == NvidiaReadStatus.QueryFailed, "Invalid CSV was accepted.");
Require(ProcessWorkload.CalculateCpu(0, TimeSpan.FromSeconds(2).Ticks, TimeSpan.FromSeconds(1)) == 200 &&
    ProcessWorkload.CalculateCpu(null, 1, TimeSpan.FromSeconds(1)) is null &&
    ProcessWorkload.CalculateCpu(10, 1, TimeSpan.FromSeconds(1)) is null &&
    ProcessWorkload.CalculateCpu(0, 1, TimeSpan.Zero) is null, "CPU deltas were not normalized or invalid values escaped.");
Console.WriteLine("4/4 Nvidia CSV and workload calculation checks passed.");
if (args is []) return 0;

var powerSaver = Guid.Parse("a1841308-3541-4fab-bc81-f71556f20b4a");
var balanced = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
Require(PowerSchemes.PowerSaver == powerSaver && PowerSchemes.Balanced == balanced,
    "Built-in scheme identifiers do not match the documented GUIDs.");

var profile = new WindowsPowerProfile();
var snapshot = profile.Read();
var activeScheme = ReadPowerCfgGuids("/getactivescheme").Single();
var availableSchemes = ReadPowerCfgGuids("/list");
Require(availableSchemes.Length > 0, "The read-only plan list did not return any GUIDs.");
Require(snapshot.ActiveScheme == activeScheme, "Active scheme differs from the read-only PowerCfg result.");
Require(snapshot.BalancedAvailable == availableSchemes.Contains(balanced),
    "Exact Balanced availability differs from the read-only PowerCfg list.");

var powerSource = snapshot.OnAcPower switch { true => "AC", false => "DC", null => "Unknown" };
Console.WriteLine($"Read-only checks passed. Active: {snapshot.ActiveScheme}; " +
    $"Balanced available: {snapshot.BalancedAvailable}; power source: {powerSource}; " +
    $"Windows client trial platform: {WindowsPowerProfile.SupportsTrialPlatform()}.");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
var policy = profile.ReadPolicy(deadline.Token);
Require(policy is not null && policy.SchemeCount == availableSchemes.Length && policy.ActiveScheme == activeScheme,
    "Power policy snapshot differs from the read-only PowerCfg result.");
Console.WriteLine($"Saved policy: {policy!.ActiveName}; schemes={policy.SchemeCount}; " +
    string.Join(" · ", policy.Settings.Select(s => $"{s.Setting}:{s.Ac}/{s.Dc}")));
var gpu = await new NvidiaSensorReader().ReadAsync(deadline.Token);
Console.WriteLine($"Native driver query: {gpu.Status}; adapters={gpu.Adapters.Count}.");
foreach (var card in gpu.Adapters)
    Console.WriteLine(FormattableString.Invariant($"{card.Name}; {card.TemperatureCelsius:F1} C; load {card.UtilizationPercent:F0}%; {card.GraphicsClockMhz:F0} MHz; {card.PowerWatts:F1} W; {card.UsedMiB:F0}/{card.TotalMiB:F0} MiB."));
var workload = await new ProcessWorkload().MeasureAsync(deadline.Token);
Require(workload.Observed > 0 && workload.Processes.Count is > 0 and <= 8, "No bounded workload sample was obtained.");
Console.WriteLine($"Workload sample: processes with working set={workload.Observed}; unavailable={workload.Unavailable}; rows={workload.Processes.Count}.");
return 0;

static Guid[] ReadPowerCfgGuids(string option)
{
    // Only documented read-only PowerCfg operations are permitted in this harness.
    if (option is not ("/getactivescheme" or "/list"))
    {
        throw new ArgumentOutOfRangeException(nameof(option));
    }

    var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"))
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
    };
    startInfo.ArgumentList.Add(option);
    using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("PowerCfg did not start.");
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Require(process.ExitCode == 0, $"PowerCfg {option} failed with exit code {process.ExitCode}.");

    return output.Split('\n')
        .Select(line => Regex.Match(line, "[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}"))
        .Where(match => match.Success)
        .Select(match => Guid.Parse(match.Value))
        .ToArray();
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

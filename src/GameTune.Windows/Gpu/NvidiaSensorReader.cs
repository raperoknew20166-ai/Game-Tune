using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace GameTune.Windows.Gpu;

public enum NvidiaReadStatus { Ready, ToolUnavailable, QueryFailed, Timeout }

public sealed record NvidiaSensorSample(string Name, double? TemperatureCelsius, double? UtilizationPercent,
    double? GraphicsClockMhz, double? PowerWatts, double? UsedMiB, double? TotalMiB);

public sealed record NvidiaSensorReading(NvidiaReadStatus Status, IReadOnlyList<NvidiaSensorSample> Adapters);

public sealed class NvidiaSensorReader
{
    private const string Query = "--query-gpu=temperature.gpu,utilization.gpu,clocks.current.graphics,power.draw,memory.used,memory.total,name";

    public async Task<NvidiaSensorReading> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Only invoke the OEM utility when installed by the driver in the protected Windows directory.
        var system = Environment.SystemDirectory;
        var path = Path.Combine(system, "nvidia-smi.exe");
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return new(NvidiaReadStatus.ToolUnavailable, []);
            var info = new ProcessStartInfo(path)
            {
                WorkingDirectory = system, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var windows = Directory.GetParent(system)!.FullName;
            info.Environment.Clear();
            info.Environment["SystemRoot"] = windows;
            info.Environment["WINDIR"] = windows;
            info.Environment["PATH"] = system;
            // NVML on Windows needs the native Program Files location. Resolve it through Windows,
            // rather than letting the caller redirect it with an inherited environment variable.
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (Path.IsPathFullyQualified(programFiles))
                info.Environment["ProgramW6432"] = programFiles;
            info.ArgumentList.Add(Query);
            info.ArgumentList.Add("--format=csv,noheader,nounits");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var child = Process.Start(info);
            if (child is null)
                return new(NvidiaReadStatus.QueryFailed, []);
            try
            {
                var stdout = ReadBoundedAsync(child.StandardOutput, 12_288, deadline.Token);
                var stderr = ReadBoundedAsync(child.StandardError, 4_096, deadline.Token);
                var exited = child.WaitForExitAsync(deadline.Token);
                await Task.WhenAll(stdout, stderr, exited).ConfigureAwait(false);
                return child.ExitCode == 0 ? Parse(await stdout.ConfigureAwait(false)) : new(NvidiaReadStatus.QueryFailed, []);
            }
            finally
            {
                if (!child.HasExited)
                {
                    try { child.Kill(); }
                    catch (InvalidOperationException) { }
                    await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(NvidiaReadStatus.Timeout, []); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return new(ex is TimeoutException ? NvidiaReadStatus.Timeout : NvidiaReadStatus.QueryFailed, []);
        }
    }

    internal static NvidiaSensorReading Parse(string input)
    {
        var adapters = new List<NvidiaSensorSample>();
        foreach (var line in input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(',', 7, StringSplitOptions.TrimEntries);
            if (fields.Length != 7 || fields.Take(6).Any(v => !(v == "N/A" || v.StartsWith('[') || TryNumber(v, out _))))
                continue;
            var name = fields[6].Trim('"');
            if (name.Length is 0 or > 160 || name.Any(char.IsControl))
                continue;
            adapters.Add(new(name, Value(fields[0], -40, 150), Value(fields[1], 0, 100), Value(fields[2], 0, 10_000),
                Value(fields[3], 0, 5_000), Value(fields[4], 0, 1_048_576), Value(fields[5], 1, 1_048_576)));
            if (adapters.Count == 16)
                break;
        }
        return new(adapters.Count > 0 ? NvidiaReadStatus.Ready : NvidiaReadStatus.QueryFailed, adapters.AsReadOnly());
    }

    private static double? Value(string input, double min, double max) =>
        TryNumber(input, out double value) && double.IsFinite(value) && value >= min && value <= max ? value : null;

    private static bool TryNumber(string input, out double value) => double.TryParse(input,
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximum, CancellationToken ct)
    {
        var chars = new char[maximum + 1];
        var length = 0;
        while (length < chars.Length)
        {
            var read = await reader.ReadAsync(chars.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
                return new string(chars, 0, length);
            length += read;
        }
        throw new IOException("A GPU query exceeded its output limit.");
    }
}

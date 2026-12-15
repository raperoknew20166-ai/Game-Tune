using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using GameTune.Diagnostics;
using static TestSupport;
using Kind = GameTune.Diagnostics.PowerShellProbe.Kind;

internal static class ProcessChecks
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(12);

    internal static Task StartInfoAsync()
    {
        var home = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        foreach (var kind in Enum.GetValues<Kind>())
        {
            var start = PowerShellProbe.CreateStartInfo(kind);
            Assert(start.FileName == Path.Combine(home, "powershell.exe") && start.WorkingDirectory == home &&
                start.Environment["PSModulePath"] == Path.Combine(home, "Modules"), "A non-inbox path was selected.");
            Assert(start.ArgumentList.Take(4).SequenceEqual(new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand" }) &&
                start.ArgumentList.Count == 5, "PowerShell startup options changed.");
            var script = Encoding.Unicode.GetString(Convert.FromBase64String(start.ArgumentList[4]));
            Assert(script.StartsWith("if ([Console]::ReadLine() -cne 'GO')", StringComparison.Ordinal) &&
                script.Contains("$PSModuleAutoLoadingPreference = 'None'") &&
                !script.Contains("-ComputerName") && !script.Contains("-CimSession"), "Probe can run before containment or use a nonlocal provider.");
            if (kind == Kind.Events)
                Assert(script.Split("[DateTime]::UtcNow", StringSplitOptions.None).Length == 2 &&
                    script.Contains("$end.AddDays(-7)") &&
                    script.Contains("@SystemTime >= '$fromUtc' and @SystemTime <= '$throughUtc'") &&
                    script.Contains("($ids)") && script.Contains("$count -lt 100") && script.Contains("catch { return $null }"),
                    "Event collection lost its common bounds, cap, or unavailable signal.");
        }
        return Task.CompletedTask;
    }

    internal static Task OutputAsync() => InTempAsync(async directory =>
    {
        await ThrowsAsync<Win32Exception>(() => ProbeProcess.ReadAsync(
            new ProcessStartInfo(Path.Combine(directory, "synthetic-missing.exe")), TestDeadline, CancellationToken.None));
        var bytes = await ReadAsync("limit", directory, TestDeadline);
        Assert(bytes.Length == ProbeProcess.MaxOutputBytes && bytes.Span[0] == (byte)'[', "Exact-bound output was lost or mixed with stderr.");
        using var document = JsonDocument.Parse(bytes);
        Assert(document.RootElement.ValueKind == JsonValueKind.Array, "The fixture's stdout did not survive.");
        var exit = await ThrowsAsync<IOException>(() => ReadAsync("nonzero", directory, TestDeadline));
        Assert(exit.Message == "Collector did not complete successfully.", "A nonzero exit was accepted or leaked its stderr.");
        var output = await ThrowsAsync<IOException>(() => ReadAsync("stdout-over", directory, TestDeadline));
        Assert(output.Message == "Collector output exceeded its limit.", "Oversized stdout did not fail before the timeout.");
        AssertExited(ReadPid(directory, "stdout-over"), "Oversized stdout helper");
        var error = await ThrowsAsync<IOException>(() => ReadAsync("stderr-over", directory, TestDeadline));
        Assert(error.Message == "Collector error output exceeded its limit.", "Oversized stderr did not fail before the timeout.");
        AssertExited(ReadPid(directory, "stderr-over"), "Oversized stderr helper");
    });

    internal static Task TimeoutAsync() => InTempAsync(async directory =>
    {
        await ThrowsAsync<TimeoutException>(() => ReadAsync("hang", directory, TimeSpan.FromSeconds(3)));
        AssertExited(ReadPid(directory, "hang"), "Timed-out helper");
    });

    internal static Task CancelTreeAsync() => InTempAsync(async directory =>
    {
        using var source = new CancellationTokenSource();
        var diagnostics = new WindowsDiagnostics(DiagnosticChecks.Synthetic(async (kind, ct) =>
        {
            if (kind != Kind.Gpu)
                return await DiagnosticChecks.Data(kind);
            return JsonDocument.Parse(await ReadAsync("tree", directory, TestDeadline, ct));
        }));
        var run = diagnostics.InventoryAsync(source.Token);
        try
        {
            await WaitForPidAsync(directory, "child", run);
            using var root = Process.GetProcessById(ReadPid(directory, "tree"));
            using var child = Process.GetProcessById(ReadPid(directory, "child"));
            _ = root.SafeHandle;
            _ = child.SafeHandle;
            source.Cancel();
            var cancellation = await ThrowsAsync<OperationCanceledException>(() => run);
            Assert(cancellation.CancellationToken == source.Token && root.HasExited && child.HasExited,
                "Inventory cancellation returned before cleaning up the process tree.");
        }
        finally
        {
            source.Cancel();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    });

    internal static Task CancelEventsAsync() => InTempAsync(async directory =>
    {
        using var source = new CancellationTokenSource();
        var progress = new StepLog();
        var diagnostics = new WindowsDiagnostics(DiagnosticChecks.Synthetic(async (kind, ct) =>
        {
            if (kind != Kind.Events)
                return await DiagnosticChecks.Data(kind);
            return JsonDocument.Parse(await ReadAsync("hang", directory, TestDeadline, ct));
        }));
        var run = diagnostics.ScanAsync(progress, source.Token);
        try
        {
            await WaitForPidAsync(directory, "hang", run);
            source.Cancel();
            var cancellation = await ThrowsAsync<OperationCanceledException>(() => run);
            Assert(cancellation.CancellationToken == source.Token && progress.Steps.SequenceEqual(CompletedSteps.Take(2)),
                "Cancellation during events reported scan completion or lost the caller's token.");
            AssertExited(ReadPid(directory, "hang"), "Cancelled event helper");
        }
        finally
        {
            source.Cancel();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    });

    internal static Task ExitedRootAsync() => InTempAsync(async directory =>
    {
        var bytes = await ReadAsync("root-exits", directory, TestDeadline);
        Assert(Encoding.UTF8.GetString(bytes.Span) == "[]", "The root's output was lost.");
        AssertExited(ReadPid(directory, "child"), "Child of an already-exited helper");
    });

    private static Task<ReadOnlyMemory<byte>> ReadAsync(string mode, string directory, TimeSpan deadline, CancellationToken ct = default) =>
        ProbeProcess.ReadAsync(FixtureStart(mode, directory), deadline, ct);

    private static ProcessStartInfo FixtureStart(string mode, string directory)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test executable path.");
        var start = new ProcessStartInfo(executable);
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(ProcessChecks).Assembly.Location);
        start.ArgumentList.Add("--probe-fixture");
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(directory);
        return start;
    }

    // Test process only. It performs no real collection and writes only synthetic data in its temp directory.
    internal static int RunFixture(string mode, string directory)
    {
        var path = Path.GetFullPath(directory);
        if (!string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(path).StartsWith("GameTune.Tests-", StringComparison.Ordinal) || !Directory.Exists(path))
            return 2;
        if (mode != "child" && Console.ReadLine() != "GO")
            return 2;

        switch (mode)
        {
            case "limit":
                Console.Error.Write(new string('e', ProbeProcess.MaxErrorBytes));
                Console.Write("[]" + new string(' ', ProbeProcess.MaxOutputBytes - 2));
                return 0;
            case "nonzero":
                Console.Error.Write("synthetic-private-provider-error");
                Console.Write("[]");
                return 7;
            case "stdout-over":
            case "stderr-over":
                PublishPid(path, mode);
                if (mode == "stdout-over")
                    Console.Out.Write(new string('x', ProbeProcess.MaxOutputBytes + 1));
                else
                    Console.Error.Write(new string('e', ProbeProcess.MaxErrorBytes + 1));
                break;
            case "root-exits":
            case "tree":
                PublishPid(path, mode);
                var start = FixtureStart("child", path);
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.RedirectStandardOutput = start.RedirectStandardError = true;
                using (var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start fixture child."))
                {
                    var wait = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(path, "child.pid")) && wait.Elapsed < TimeSpan.FromSeconds(5) && !child.HasExited)
                        Thread.Sleep(10);
                    if (!File.Exists(Path.Combine(path, "child.pid")))
                        return 3;
                }
                if (mode == "root-exits")
                {
                    Console.Write("[]");
                    return 0;
                }
                break;
            case "hang":
            case "child":
                PublishPid(path, mode);
                break;
            default:
                return 2;
        }

        Thread.Sleep(TimeSpan.FromSeconds(20));
        return 0;
    }

    private static async Task WaitForPidAsync(string directory, string name, Task run)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!File.Exists(Path.Combine(directory, name + ".pid")))
        {
            if (run.IsCompleted)
            {
                await run;
                throw new InvalidOperationException("Diagnostics returned before the test process started.");
            }
            await Task.Delay(15, guard.Token);
        }
    }

    private static void PublishPid(string directory, string name)
    {
        var path = Path.Combine(directory, name + ".pid");
        File.WriteAllText(path + ".tmp", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.Move(path + ".tmp", path);
    }

    private static int ReadPid(string directory, string name) =>
        int.Parse(File.ReadAllText(Path.Combine(directory, name + ".pid")), CultureInfo.InvariantCulture);

    private static void AssertExited(int pid, string description)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
            Assert(process.HasExited, description + " is still running.");
    }

    private static async Task InTempAsync(Func<string, Task> action)
    {
        var directory = Directory.CreateTempSubdirectory("GameTune.Tests-");
        try { await action(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }
}

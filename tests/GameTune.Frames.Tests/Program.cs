using System.Diagnostics;
using System.Globalization;
using GameTune.Frames;

internal static class Program
{
    private const int Pid = 1234;
    private const string SyntheticHeader =
        "Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,msInPresentAPI,msBetweenPresents";

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--test-child", var mode])
            return await RunChildAsync(mode);
        if (args is ["--live-isolated-ui", var pid, var started, var image])
            return await CaptureIsolatedWindowAsync(pid, started, image);

        if (args.Length != 0)
            return 2;

        (string Name, Func<Task> Run)[] checks =
        [
            (nameof(ConsentAndValidation), ConsentAndValidation),
            (nameof(CommandIsPinnedAndScoped), Sync(CommandIsPinnedAndScoped)),
            (nameof(RejectsSubstituteAsset), RejectsSubstituteAsset),
            (nameof(SummarizesDominantSwapChain), Sync(SummarizesDominantSwapChain)),
            (nameof(RejectsForeignOrMalformedOutput), Sync(RejectsForeignOrMalformedOutput)),
            (nameof(HandlesEmptyAndInvalidSamples), Sync(HandlesEmptyAndInvalidSamples)),
            (nameof(TraceFailuresDoNotProduceMetrics), Sync(TraceFailuresDoNotProduceMetrics)),
            (nameof(ReadsBothPipes), ReadsBothPipes),
            (nameof(BoundsBothPipes), BoundsBothPipes),
            (nameof(TimesOutAndStopsChild), TimesOutAndStopsChild),
            (nameof(CancelsAndStopsChild), CancelsAndStopsChild)
        ];

        int passed = 0;
        foreach (var (name, run) in checks)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS {name}");
                passed++;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }

        Console.WriteLine($"{passed}/{checks.Length} passed. PresentMon was not launched.");
        return passed == checks.Length ? 0 : 1;
    }

    private static async Task<int> CaptureIsolatedWindowAsync(string pid, string started, string image)
    {
        if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int target) || target <= 0 ||
            !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out long creation) || creation <= 0 ||
            !Path.IsPathFullyQualified(image) || !Path.GetFileName(image).Equals("GameTune.exe", StringComparison.OrdinalIgnoreCase))
            return 2;
        using var testWindow = Process.GetProcessById(target);
        if (testWindow.HasExited || testWindow.StartTime.ToUniversalTime().Ticks != creation ||
            !string.Equals(testWindow.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase)) return 2;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var result = await PresentMonFrameCapture.CaptureAsync(new(target, 12, true, creation), timeout.Token);
        Console.WriteLine($"Official CLI capture status: {result.Status}");
        if (result.Metrics is not { } metrics) return 3;
        Console.WriteLine(FormattableString.Invariant($"Application presents: {metrics.SampleCount}; average {metrics.AverageFps:F2} FPS; P95 {metrics.P95FrameTimeMs:F2} ms; P99 {metrics.P99FrameTimeMs:F2} ms."));
        return 0;
    }

    private static async Task ConsentAndValidation()
    {
        AssertStatus(FrameCaptureStatus.ConsentRequired, await PresentMonFrameCapture.CaptureAsync(new(Pid, 1)));
        foreach (var request in new FrameCaptureRequest[] { new(0, 1, true), new(-1, 1, true),
                     new(Pid, 0, true), new(Pid, 61, true) })
        {
            AssertStatus(FrameCaptureStatus.InvalidRequest, await PresentMonFrameCapture.CaptureAsync(request));
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await PresentMonFrameCapture.CaptureAsync(new(Pid, 1, true), cancelled.Token);
            throw new Exception("Expected cancellation before any launch.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled.Token) { }
    }

    private static void CommandIsPinnedAndScoped()
    {
        const string session = "GameTune.Frames.f0000000000000000000000000000000";
        var command = PresentMonAsset.CaptureCommand(new(Pid, 60, true), session);
        var cleanup = PresentMonAsset.CleanupCommand(session);
        Assert(command.FileName == Path.Combine(AppContext.BaseDirectory, "PresentMon", "PresentMon-2.6.0-x64.exe") &&
            command.FileName == cleanup.FileName, "Both commands must use the same fixed path.");
        Assert(!command.UseShellExecute && command.CreateNoWindow &&
            command.RedirectStandardOutput && command.RedirectStandardError && command.RedirectStandardInput,
            "Expected a quiet, non-shell subprocess.");
        Assert(command.ArgumentList.SequenceEqual(["--process_id", "1234", "--timed", "60",
            "--terminate_after_timed", "--terminate_on_proc_exit", "--session_name", session,
            "--output_stdout", "--no_console_stats", "--v1_metrics", "--no_track_display",
            "--no_track_input", "--no_track_gpu"]), "Unexpected command or capture scope.");
        Assert(cleanup.ArgumentList.SequenceEqual(["--terminate_existing_session", "--session_name", session]),
            "Cleanup must touch only the current session.");
    }

    private static async Task RejectsSubstituteAsset()
    {
        using var fake = new MemoryStream("Synthetic executable fixture"u8.ToArray());
        using var oversized = new MemoryStream(new byte[2 * 1024 * 1024 + 1]);
        Assert(!await PresentMonAsset.VerifyAsync(fake, CancellationToken.None), "An unpinned asset was accepted.");
        Assert(!await PresentMonAsset.VerifyAsync(oversized, CancellationToken.None) && oversized.Position == 0,
            "Oversized assets should not be read.");
    }

    private static void SummarizesDominantSwapChain()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("uk-UA");
            var rows = Enumerable.Repeat(Row("10.5", name: "synthetic,game.exe"), 98)
                .Concat([Row("30"), Row("50"), Row("80"), Row("3", chain: "0x19")]);
            var result = Parse("\uFEFF" + SyntheticHeader + "\r\n" + string.Join("\r\n", rows));
            Assert(result is { Status: FrameCaptureStatus.Success, Metrics: { } }, "Expected aggregate metrics.");
            var metrics = result.Metrics!;
            double mean = (98 * 10.5 + 30 + 50 + 80) / 101;
            Assert(metrics.SampleCount == 101 && Near(metrics.MeanFrameTimeMs, mean), "Wrong sample count or mean.");
            Assert(metrics.P50FrameTimeMs == 10.5 && metrics.P95FrameTimeMs == 10.5 && metrics.P99FrameTimeMs == 50,
                "Wrong nearest-rank percentiles.");
            Assert(Near(metrics.AverageFps, 1000 / mean) && Near(metrics.OnePercentLowFps, 1000.0 / 65),
                "Wrong aggregate FPS or slow-tail FPS.");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static void RejectsForeignOrMalformedOutput()
    {
        AssertStatus(FrameCaptureStatus.InvalidOutput, Parse("PID,FrameTime\n1234,8"));
        AssertStatus(FrameCaptureStatus.InvalidOutput, Parse(SyntheticHeader + "\n" + Row("12") + "\n" + Row("8", 555)));
        AssertStatus(FrameCaptureStatus.InvalidOutput, Parse(SyntheticHeader + "\nsynthetic,1234,0x1"));
        AssertStatus(FrameCaptureStatus.InvalidOutput, Parse(SyntheticHeader + "\n" + Row("12", chain: "unknown")));
    }

    private static void HandlesEmptyAndInvalidSamples()
    {
        AssertStatus(FrameCaptureStatus.NoSamples, Parse(""));
        AssertStatus(FrameCaptureStatus.NoSamples, Parse(SyntheticHeader + "\n"));
        var badRows = new[] { "", "NA", "0", "-3", "NaN", "Infinity" }.Select(value => Row(value));
        AssertStatus(FrameCaptureStatus.NoSamples, Parse(SyntheticHeader + "\n" + string.Join('\n', badRows)));
        var tied = Parse(SyntheticHeader + "\n" + Row("18", chain: "0x2") + "\n" + Row("9", chain: "0x1"));
        Assert(tied.Metrics?.MeanFrameTimeMs == 9, "Expected a stable swap-chain tie-break.");
        var manyChains = Enumerable.Range(1, 129).Select(i => Row("12", chain: $"0x{i:x}"));
        AssertStatus(FrameCaptureStatus.OutputLimitExceeded, Parse(SyntheticHeader + "\n" + string.Join('\n', manyChains)));
    }

    private static void TraceFailuresDoNotProduceMetrics()
    {
        var output = SyntheticHeader + "\n" + Row("12");
        var failed = new ProcessRun(ProcessOutcome.Exited, true, 6, output);
        Assert(!PresentMonFrameCapture.NeedsTraceCleanup(failed), "Do not stop a session rejected at startup.");
        AssertStatus(FrameCaptureStatus.TraceUnavailable, PresentMonFrameCapture.Interpret(failed, Pid, default));
        AssertStatus(FrameCaptureStatus.IncompleteTrace, PresentMonFrameCapture.Interpret(
            new(ProcessOutcome.Exited, true, 0, output, "warning: 3 ETW events were lost."), Pid, default));
        Assert(PresentMonFrameCapture.NeedsTraceCleanup(new(ProcessOutcome.Exited, true, -1)),
            "A crashed child can leave its session behind.");
        Assert(!PresentMonFrameCapture.NeedsTraceCleanup(new(ProcessOutcome.Cancelled)),
            "Pre-start cancellation should not launch cleanup.");
    }

    private static async Task ReadsBothPipes()
    {
        var run = await RunAsync("normal");
        Assert(run is { Outcome: ProcessOutcome.Exited, Started: true, ExitCode: 17, Output: "synthetic stdout",
            Error: "synthetic stderr" }, "Both pipes and the exit code must be drained.");
    }

    private static async Task BoundsBothPipes()
    {
        foreach (string mode in new[] { "stdout-limit", "stderr-limit" })
        {
            var run = await RunAsync(mode);
            Assert(run is { Outcome: ProcessOutcome.OutputLimit, Started: true, Output: "", Error: "" },
                $"Expected the {mode} child to stop without returning partial output.");
        }
    }

    private static async Task TimesOutAndStopsChild()
    {
        var run = await RunAsync("hang", TimeSpan.FromMilliseconds(300));
        Assert(run is { Outcome: ProcessOutcome.TimedOut, Started: true }, "Expected a timed-out and reaped child.");
        Assert(PresentMonFrameCapture.NeedsTraceCleanup(run), "A forced stop must check its session.");
    }

    private static async Task CancelsAndStopsChild()
    {
        using var cancel = new CancellationTokenSource();
        var running = RunAsync("hang", cancellationToken: cancel.Token);
        cancel.Cancel();
        var run = await running;
        Assert(run is { Outcome: ProcessOutcome.Cancelled, Started: true }, "Expected a cancelled and reaped child.");
    }

    private static Task<ProcessRun> RunAsync(string mode, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--test-child");
        start.ArgumentList.Add(mode);
        return BoundedProcess.RunAsync(start, timeout ?? TimeSpan.FromSeconds(10), 4096, 4096, cancellationToken);
    }

    private static async Task<int> RunChildAsync(string mode)
    {
        if (mode == "normal")
        {
            Console.Write("synthetic stdout");
            Console.Error.Write("synthetic stderr");
            return 17;
        }
        if (mode is "stdout-limit" or "stderr-limit")
        {
            var pipe = mode == "stdout-limit" ? Console.Out : Console.Error;
            pipe.Write(new string('x', 8192));
            pipe.Flush();
        }
        await Task.Delay(TimeSpan.FromSeconds(15));
        return 0;
    }

    private static string Row(string milliseconds, int pid = Pid, string chain = "0x17", string name = "synthetic.exe") =>
        FormattableString.Invariant($"{name},{pid},{chain},DXGI,0,0,0,1.25,0.05,{milliseconds}");

    private static FrameCaptureResult Parse(string output) => PresentMonCsv.Summarize(output, Pid, default);

    private static void AssertStatus(FrameCaptureStatus expected, FrameCaptureResult result) =>
        Assert(result.Status == expected && result.Metrics is null, $"Expected {expected}, got {result.Status}.");

    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-9;

    private static Func<Task> Sync(Action check) => () =>
    {
        check();
        return Task.CompletedTask;
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

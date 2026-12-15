using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Frames;

public static class PresentMonFrameCapture
{
    public const int MinimumDurationSeconds = 1;
    public const int MaximumDurationSeconds = 60;

    private const int OutputLimit = 8 * 1024 * 1024;
    private const int ErrorLimit = 32 * 1024;
    private const uint Synchronize = 0x00100000;
    private const uint QueryLimitedInformation = 0x00001000;
    private const uint WaitTimeout = 258;
    private static int active;

    public static async Task<FrameCaptureResult> CaptureAsync(
        FrameCaptureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UserConsented)
            return new(FrameCaptureStatus.ConsentRequired);
        if (request.ProcessId <= 0 || request.DurationSeconds is < MinimumDurationSeconds or > MaximumDurationSeconds)
            return new(FrameCaptureStatus.InvalidRequest);

        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return new(FrameCaptureStatus.UnsupportedPlatform);
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            return new(FrameCaptureStatus.Busy);

        try
        {
            return await Task.Run(() => CaptureCoreAsync(request, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref active, 0);
        }
    }

    private static async Task<FrameCaptureResult> CaptureCoreAsync(
        FrameCaptureRequest request, CancellationToken cancellationToken)
    {
        // Keep the original process object alive and check its liveness without querying its name.
        using var target = OpenProcess(Synchronize | (request.ExpectedStartedUtcTicks is null ? 0 : QueryLimitedInformation), 0, request.ProcessId);
        if (target.IsInvalid || WaitForSingleObject(target, 0) != WaitTimeout ||
            request.ExpectedStartedUtcTicks is long expected && !MatchesCreationTime(target, expected))
            return new(FrameCaptureStatus.TargetUnavailable);

        FileStream asset;
        try
        {
            asset = PresentMonAsset.Open();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(FrameCaptureStatus.AssetMissing);
        }
        catch (InvalidDataException)
        {
            return new(FrameCaptureStatus.AssetUntrusted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(FrameCaptureStatus.AssetUnreadable);
        }

        using (asset)
        {
            try
            {
                if (!await PresentMonAsset.VerifyAsync(asset, cancellationToken).ConfigureAwait(false))
                    return new(FrameCaptureStatus.AssetUntrusted);
            }
            catch (IOException)
            {
                return new(FrameCaptureStatus.AssetUnreadable);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (WaitForSingleObject(target, 0) != WaitTimeout)
                return new(FrameCaptureStatus.TargetUnavailable);

            string session = $"GameTune.Frames.{Guid.NewGuid():N}";
            var run = await BoundedProcess.RunAsync(PresentMonAsset.CaptureCommand(request, session),
                TimeSpan.FromSeconds(request.DurationSeconds + 5), OutputLimit, ErrorLimit, cancellationToken)
                .ConfigureAwait(false);

            if (run.Outcome == ProcessOutcome.StopFailed)
                return new(FrameCaptureStatus.CleanupFailed);
            if (NeedsTraceCleanup(run) && !await TryCleanupTraceAsync(session).ConfigureAwait(false))
                return new(FrameCaptureStatus.CleanupFailed);

            cancellationToken.ThrowIfCancellationRequested();
            if (run is { Outcome: ProcessOutcome.Exited, ExitCode: 0 } &&
                WaitForSingleObject(target, 0) != WaitTimeout)
                return new(FrameCaptureStatus.TargetUnavailable);

            return Interpret(run, request.ProcessId, cancellationToken);
        }
    }

    private static bool MatchesCreationTime(SafeProcessHandle process, long expected)
    {
        if (!GetProcessTimes(process, out var created, out _, out _, out _) || created < 0) return false;
        try { return DateTime.FromFileTimeUtc(created).Ticks == expected; }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    internal static bool NeedsTraceCleanup(ProcessRun run) => run.Started &&
        (run.Outcome != ProcessOutcome.Exited || run.ExitCode is < 0 or > 6);

    private static async Task<bool> TryCleanupTraceAsync(string session)
    {
        // A forced stop can leave an ETW session behind. The pinned CLI's cleanup command
        // exits before any recording or privilege handling and targets only this run's name.
        var cleanup = await BoundedProcess.RunAsync(PresentMonAsset.CleanupCommand(session),
            TimeSpan.FromSeconds(3), ErrorLimit, ErrorLimit, CancellationToken.None).ConfigureAwait(false);
        return cleanup.Outcome == ProcessOutcome.Exited &&
            (cleanup.ExitCode == 0 || (cleanup.ExitCode == 7 &&
                cleanup.Error.Contains("no existing sessions found", StringComparison.Ordinal)));
    }

    internal static FrameCaptureResult Interpret(ProcessRun run, int processId, CancellationToken cancellationToken)
    {
        return run switch
        {
            { Outcome: ProcessOutcome.TimedOut } => new(FrameCaptureStatus.TimedOut),
            { Outcome: ProcessOutcome.OutputLimit } => new(FrameCaptureStatus.OutputLimitExceeded),
            { Outcome: ProcessOutcome.Exited, ExitCode: 6 } => new(FrameCaptureStatus.TraceUnavailable),
            { Outcome: ProcessOutcome.Exited, ExitCode: 0 } when HasTraceLoss(run.Error) =>
                new(FrameCaptureStatus.IncompleteTrace),
            { Outcome: ProcessOutcome.Exited, ExitCode: 0 } =>
                PresentMonCsv.Summarize(run.Output, processId, cancellationToken),
            _ => new(FrameCaptureStatus.CaptureFailed)
        };
    }

    private static bool HasTraceLoss(string error) =>
        error.Contains("ETW buffers were lost", StringComparison.Ordinal) ||
        error.Contains("ETW events were lost", StringComparison.Ordinal) ||
        error.Contains("overflowed present events detected", StringComparison.Ordinal);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, int inheritHandle, int processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}

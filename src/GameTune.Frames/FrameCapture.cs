namespace GameTune.Frames;

public sealed record FrameCaptureRequest(int ProcessId, int DurationSeconds, bool UserConsented = false, long? ExpectedStartedUtcTicks = null);

public enum FrameCaptureStatus
{
    Unavailable,
    Success,
    ConsentRequired,
    InvalidRequest,
    UnsupportedPlatform,
    Busy,
    TargetUnavailable,
    AssetMissing,
    AssetUntrusted,
    AssetUnreadable,
    TraceUnavailable,
    CaptureFailed,
    TimedOut,
    OutputLimitExceeded,
    CleanupFailed,
    InvalidOutput,
    NoSamples,
    IncompleteTrace
}

public sealed record FrameTimeMetrics(
    int SampleCount,
    double MeanFrameTimeMs,
    double P50FrameTimeMs,
    double P95FrameTimeMs,
    double P99FrameTimeMs,
    double AverageFps,
    double OnePercentLowFps,
    double? PointOnePercentLowFps,
    int LongIntervals);

public sealed class FrameCaptureResult
{
    public FrameCaptureStatus Status { get; }
    public FrameTimeMetrics? Metrics { get; }

    internal FrameCaptureResult(FrameCaptureStatus status, FrameTimeMetrics? metrics = null)
    {
        Status = status;
        Metrics = metrics;
    }
}

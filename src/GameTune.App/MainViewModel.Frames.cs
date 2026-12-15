using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using GameTune.Frames;

namespace GameTune.App;

public sealed partial class MainViewModel
{
    private string _framePid = "";
    private string _frameStatus = "NotMeasured";
    private FrameTarget? _frameTarget;
    private (FrameTarget Target, FrameTimeMetrics Metrics)? _frameBaseline;
    private FrameTimeMetrics? _frameRepeat;
    private CancellationTokenSource? _frameCancellation;
    private Task? _frameTask;

    public ICommand SelectFrameTargetCommand { get; }
    public ICommand CaptureFramesCommand { get; }
    public ICommand CancelFrameCaptureCommand { get; }
    public ICommand ResetFramesCommand { get; }
    public bool HasFrameTarget => _frameTarget is not null;
    public bool FrameCaptureRunning => _frameCancellation is not null;
    public string FrameStatus => L[_frameStatus];
    public string FrameConsent => _frameTarget is { } target ? L.Format("FrameConfirm", target.Name, target.Pid) : "";
    public string FramePid
    {
        get => _framePid;
        set
        {
            if (_framePid == value) return;
            _framePid = value;
            _frameTarget = null;
            Refresh();
        }
    }

    public IReadOnlyList<DisplayRow> FrameRows
    {
        get
        {
            if (_frameBaseline is not { } reference) return [];
            var rows = new List<DisplayRow> { new(L["FrameBaseline"], FormatFrames(reference.Metrics)) };
            if (_frameRepeat is { } repeat)
            {
                rows.Add(new(L["FrameRepeat"], FormatFrames(repeat)));
                rows.Add(new(L["FrameDifference"], L.Format("FrameDifferenceValue", repeat.AverageFps - reference.Metrics.AverageFps,
                    repeat.P99FrameTimeMs - reference.Metrics.P99FrameTimeMs)));
            }
            return rows;
        }
    }

    private string FormatFrames(FrameTimeMetrics metrics) => L.Format("FrameValue", metrics.SampleCount, metrics.AverageFps,
        metrics.OnePercentLowFps, metrics.PointOnePercentLowFps is double tail ? tail.ToString("N1", L.Culture) : L["Unavailable"],
        metrics.P50FrameTimeMs, metrics.P95FrameTimeMs, metrics.P99FrameTimeMs, metrics.LongIntervals);

    private void SelectFrameTarget()
    {
        _frameTarget = null;
        _frameStatus = "FrameTargetUnavailable";
        if (_audit is null && CanUseMeasurementTools && int.TryParse(_framePid.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                using var current = Process.GetCurrentProcess();
                if (!process.HasExited && process.SessionId == current.SessionId)
                {
                    _frameTarget = new(pid, process.StartTime.ToUniversalTime().Ticks, process.ProcessName);
                    _frameStatus = "FrameTargetReady";
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or ArgumentException or NotSupportedException) { }
        }
        Refresh();
    }

    private async Task CaptureFramesAsync()
    {
        if (_audit is not null || !CanUseMeasurementTools || _frameTarget is not { } target) return;
        _frameTarget = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _frameCancellation = stop;
        _frameStatus = "Active";
        Refresh();
        try
        {
            var capture = await PresentMonFrameCapture.CaptureAsync(new(target.Pid, 15, UserConsented: true,
                ExpectedStartedUtcTicks: target.StartedUtcTicks), stop.Token);
            _frameStatus = capture.Status switch
            {
                FrameCaptureStatus.Success => "FrameComplete",
                FrameCaptureStatus.AssetMissing or FrameCaptureStatus.AssetUnreadable or FrameCaptureStatus.AssetUntrusted => "FrameAssetUnavailable",
                FrameCaptureStatus.TraceUnavailable => "FrameTraceUnavailable",
                FrameCaptureStatus.NoSamples => "FrameNoSamples",
                FrameCaptureStatus.TargetUnavailable => "FrameTargetUnavailable",
                FrameCaptureStatus.CleanupFailed => "FrameCleanupFailed",
                _ => "FrameInvalidCapture",
            };
            if (capture is { Status: FrameCaptureStatus.Success, Metrics: { } metrics })
            {
                if (_frameBaseline is { } reference && reference.Target == target) _frameRepeat = metrics;
                else { _frameBaseline = (target, metrics); _frameRepeat = null; }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { _frameStatus = "cancelled"; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        { _frameStatus = "FrameInvalidCapture"; }
        finally { _frameCancellation = null; Refresh(); }
    }

    private void ResetFrameReadings()
    {
        _frameBaseline = null;
        _frameRepeat = null;
        _frameTarget = null;
        _frameStatus = "NotMeasured";
        Refresh();
    }

    private sealed record FrameTarget(int Pid, long StartedUtcTicks, string Name);
}

using System.ComponentModel;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Maintenance;

public enum WindowsHealthOperation
{
    DismCheckHealth = 1,
    DismScanHealth = 2,
    SfcVerifyOnly = 3,
}

public enum WindowsHealthStatus
{
    Unavailable,
    InvalidOperation,
    Busy,
    ElevationDeclined,
    Cancelled,
    TimedOut,
    Failed,
    Completed,
    NonZeroExit,
}

/// <summary>Tool completion and exit status, not a diagnosis of Windows health.</summary>
public readonly record struct WindowsHealthResult(WindowsHealthStatus Status, uint? NativeExitCode = null);

/// <summary>Runs a single allowlisted, non-repair Windows health operation after on-demand elevation.</summary>
public sealed class WindowsHealthExecutor
{
    private static int active;
    private readonly Func<IHealthSession> createSession;
    private readonly TimeSpan elevationTimeout;

    public WindowsHealthExecutor() : this(HealthSession.Create, TimeSpan.FromMinutes(2)) { }

    internal WindowsHealthExecutor(Func<IHealthSession> createSession, TimeSpan elevationTimeout)
    {
        this.createSession = createSession;
        this.elevationTimeout = elevationTimeout;
    }

    /// <summary>Checks the installed worker boundary without launching a process or prompting for elevation.</summary>
    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (!IsSupported || cancellationToken.IsCancellationRequested)
            return false;
        try
        {
            using var install = ProtectedInstall.Open();
            return !cancellationToken.IsCancellationRequested;
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return false;
        }
    }, CancellationToken.None);

    public Task<WindowsHealthResult> ExecuteAsync(WindowsHealthOperation operation,
        CancellationToken cancellationToken = default)
    {
        if (WorkerProtocol.Token(operation) is null)
            return Task.FromResult(new WindowsHealthResult(WindowsHealthStatus.InvalidOperation));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new WindowsHealthResult(WindowsHealthStatus.Cancelled));
        if (!IsSupported)
            return Task.FromResult(new WindowsHealthResult(WindowsHealthStatus.Unavailable));
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            return Task.FromResult(new WindowsHealthResult(WindowsHealthStatus.Busy));

        return Task.Run(() => ExecuteCoreAsync(operation, cancellationToken), CancellationToken.None);
    }

    private async Task<WindowsHealthResult> ExecuteCoreAsync(WindowsHealthOperation operation, CancellationToken cancellationToken)
    {
        Task<WorkerLaunch>? pendingLaunch = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var session = createSession();
            using var launchDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            launchDeadline.CancelAfter(elevationTimeout);
            pendingLaunch = session.LaunchAsync(operation, launchDeadline.Token);
            using var worker = await pendingLaunch.WaitAsync(launchDeadline.Token).ConfigureAwait(false);
            pendingLaunch = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (worker.Pid == 0)
                return new(worker.Status);

            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            watchdog.CancelAfter(WorkerProtocol.ResultTimeout(operation));
            return await session.ExchangeAsync(worker.Pid, watchdog.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(cancellationToken.IsCancellationRequested ? WindowsHealthStatus.Cancelled : WindowsHealthStatus.TimedOut);
        }
        catch (TimeoutException)
        {
            return new(WindowsHealthStatus.TimedOut);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return new(cancellationToken.IsCancellationRequested ? WindowsHealthStatus.Cancelled : WindowsHealthStatus.Failed);
        }
        finally
        {
            if (pendingLaunch is { } abandoned)
                _ = ReleaseAfterLaunchAsync(abandoned);
            else
                Volatile.Write(ref active, 0);
        }
    }

    private static async Task ReleaseAfterLaunchAsync(Task<WorkerLaunch> launch)
    {
        try { using var ignored = await launch.ConfigureAwait(false); }
        catch (Exception ex) when (IsOperationalFailure(ex) || ex is OperationCanceledException) { }
        finally { Volatile.Write(ref active, 0); }
    }

    // Build 14393 is the first Windows release that honors the native dependent-load restriction.
    private static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) &&
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.X64 && Environment.Is64BitProcess;

    internal static bool IsOperationalFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or Win32Exception or SecurityException or NotSupportedException or InvalidOperationException or ArgumentException;
}

internal interface IHealthSession : IDisposable
{
    Task<WorkerLaunch> LaunchAsync(WindowsHealthOperation operation, CancellationToken cancellationToken);
    Task<WindowsHealthResult> ExchangeAsync(uint workerPid, CancellationToken cancellationToken);
}

internal sealed class WorkerLaunch(uint pid, WindowsHealthStatus status, SafeProcessHandle? process = null) : IDisposable
{
    public uint Pid { get; } = pid;
    public WindowsHealthStatus Status { get; } = status;

    public void Dispose() => process?.Dispose();
}

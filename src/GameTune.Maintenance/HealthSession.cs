using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Maintenance;

internal sealed class HealthSession(string id, NamedPipeServerStream pipe) : IHealthSession
{
    internal string PipeName => WorkerProtocol.PipePrefix + id;

    internal static HealthSession Create()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var callerSid = identity.User ?? throw new UnauthorizedAccessException();
        var sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{callerSid.Value})";
        if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _))
            throw new Win32Exception();

        var id = Guid.NewGuid().ToString("N");
        SafePipeHandle pipeHandle;
        try
        {
            var attributes = new Native.SecurityAttributes(descriptor);
            const uint duplexFirstOverlapped = 0x40080003, rejectRemoteClients = 8;
            pipeHandle = Native.CreateNamedPipe(WorkerProtocol.PipePrefix + id, duplexFirstOverlapped, rejectRemoteClients,
                1, 64, 64, 0, ref attributes);
        }
        finally { Native.LocalFree(descriptor); }

        if (pipeHandle.IsInvalid)
        {
            var error = new Win32Exception();
            pipeHandle.Dispose();
            throw error;
        }
        try { return new HealthSession(id, new NamedPipeServerStream(PipeDirection.InOut, true, false, pipeHandle)); }
        catch { pipeHandle.Dispose(); throw; }
    }

    public Task<WorkerLaunch> LaunchAsync(WindowsHealthOperation operation, CancellationToken cancellationToken)
    {
        if (WorkerProtocol.Token(operation) is not { } token)
            return Task.FromResult(new WorkerLaunch(0, WindowsHealthStatus.InvalidOperation));
        var completion = new TaskCompletionSource<WorkerLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
        // ShellExecuteEx can wait for secure-desktop UAC. Keep it off the UI and hold the install lease on this thread.
        new Thread(() =>
        {
            try { completion.SetResult(Launch(token, cancellationToken)); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "GameTune maintenance elevation" }.Start();
        return completion.Task;
    }

    private WorkerLaunch Launch(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProtectedInstall install;
        try { install = ProtectedInstall.Open(); }
        catch (Exception ex) when (WindowsHealthExecutor.IsOperationalFailure(ex))
        {
            return new(0, WindowsHealthStatus.Unavailable);
        }

        using (install)
        {
            const uint apartmentAndNoOleDde = 0x6;
            if (Native.CoInitializeEx(IntPtr.Zero, apartmentAndNoOleDde) < 0)
                return new(0, WindowsHealthStatus.Failed);
            try
            {
                var launch = new Native.ShellExecuteInfo
                {
                    Size = System.Runtime.InteropServices.Marshal.SizeOf<Native.ShellExecuteInfo>(),
                    Mask = 0x00000540, // NOCLOSEPROCESS | NOASYNC | FLAG_NO_UI
                    Verb = "runas",
                    File = install.WorkerPath,
                    Parameters = $"{WorkerProtocol.Version} {token} {id} {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}",
                    Directory = Environment.SystemDirectory,
                    Show = 0,
                };
                cancellationToken.ThrowIfCancellationRequested();
                if (!Native.ShellExecuteEx(ref launch))
                    return new(0, System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 1223
                        ? WindowsHealthStatus.ElevationDeclined : WindowsHealthStatus.Failed);
                var process = new SafeProcessHandle(launch.Process, ownsHandle: true);
                var pid = process.IsInvalid ? 0 : Native.GetProcessId(process);
                if (pid != 0)
                    return new(pid, WindowsHealthStatus.Failed, process);
                process.Dispose();
                return new(0, WindowsHealthStatus.Failed);
            }
            finally { Native.CoUninitialize(); }
        }
    }

    public async Task<WindowsHealthResult> ExchangeAsync(uint workerPid, CancellationToken cancellationToken)
    {
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(WorkerProtocol.ConnectTimeout);
        await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
        if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var actualPid) || actualPid != workerPid)
            return new(WindowsHealthStatus.Failed);

        cancellationToken.ThrowIfCancellationRequested();
        await pipe.WriteAsync(new byte[] { WorkerProtocol.StartGate }, cancellationToken).ConfigureAwait(false);
        var result = new byte[WorkerProtocol.ResultSize];
        await pipe.ReadExactlyAsync(result, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return WorkerProtocol.DecodeResult(result);
    }

    public void Dispose() => pipe.Dispose();
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace GameTune.Diagnostics;

internal static class ProbeProcess
{
    internal const int MaxOutputBytes = 32_768;
    internal const int MaxErrorBytes = 16_384;
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(3);

    // The owned helper must read "GO" from stdin before running any collector code.
    internal static async Task<ReadOnlyMemory<byte>> ReadAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var job = ProbeJob.Create();

        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        using var process = Process.Start(start) ?? throw new IOException("Collector did not start.");
        using var input = process.StandardInput;
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        Task[]? workers = null;
        var attached = false;
        ReadOnlyMemory<byte> result;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            job.Attach(process.SafeHandle);
            attached = true;
            deadline.Token.ThrowIfCancellationRequested();

            input.WriteLine("GO");
            input.Close();
            var stdout = CaptureAsync(output.BaseStream);
            var stderr = DiscardAsync(error.BaseStream);
            var exit = CheckExitAsync(process);
            workers = [stdout, stderr, exit];
            var pending = new List<Task>(workers);
            while (pending.Count > 0)
            {
                // Fail fast on any pipe/exit error, even if another pipe is still open.
                var finished = await Task.WhenAny(pending).WaitAsync(deadline.Token).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
                pending.Remove(finished);
                // Descendants can keep inherited pipes open even after the root exits.
                if (finished == exit)
                    await job.StopAsync(deadline.Token).ConfigureAwait(false);
            }

            deadline.Token.ThrowIfCancellationRequested();
            result = await stdout.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Collector timed out.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(CleanupTimeout);
            try
            {
                if (attached)
                    await job.StopAsync(cleanup.Token).ConfigureAwait(false);
                else
                    StopBeforeHandshake(process);
                await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                if (workers is not null)
                    await ObserveAsync(workers).WaitAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is Win32Exception or OperationCanceledException)
            {
                // Request kill-on-close before disposing any pipes a descendant might still hold.
                job.Dispose();
                throw new ProbeCleanupException(ex);
            }
        }

        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<ReadOnlyMemory<byte>> CaptureAsync(Stream stream)
    {
        var bytes = new byte[MaxOutputBytes + 1];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(total)).ConfigureAwait(false);
            if (read == 0)
                return bytes.AsMemory(0, total);
            total += read;
        }
        throw new IOException("Collector output exceeded its limit.");
    }

    private static async Task DiscardAsync(Stream stream)
    {
        var bytes = new byte[4096];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(bytes.AsMemory()).ConfigureAwait(false)) != 0)
        {
            total += read;
            if (total > MaxErrorBytes)
                throw new IOException("Collector error output exceeded its limit.");
        }
    }

    private static async Task CheckExitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException("Collector did not complete successfully.");
    }

    private static async Task ObserveAsync(Task[] workers) =>
        await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private static void StopBeforeHandshake(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (Win32Exception) when (process.HasExited) { }
        }
    }
}

// Not a provider-data failure: callers must not see success or cancellation if cleanup was unconfirmed.
internal sealed class ProbeCleanupException(Exception cause)
    : Exception("Collector process cleanup could not be confirmed.", cause);

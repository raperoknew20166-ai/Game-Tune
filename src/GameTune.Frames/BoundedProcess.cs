using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace GameTune.Frames;

internal enum ProcessOutcome { Exited, StartFailed, IoFailed, TimedOut, OutputLimit, Cancelled, StopFailed }

internal sealed record ProcessRun(
    ProcessOutcome Outcome, bool Started = false, int? ExitCode = null, string Output = "", string Error = "");

internal static class BoundedProcess
{
    internal static async Task<ProcessRun> RunAsync(
        ProcessStartInfo command, TimeSpan timeout, int outputLimit, int errorLimit,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(ProcessOutcome.Cancelled);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var child = new Process { StartInfo = command };
        try
        {
            if (!child.Start())
                return new(ProcessOutcome.StartFailed);
        }
        catch (Exception ex) when (IsProcessError(ex))
        {
            return new(ProcessOutcome.StartFailed);
        }

        ProcessOutcome failure;
        Task? pendingWork = null;
        try
        {
            if (command.RedirectStandardInput)
                child.StandardInput.Close();

            var output = ReadAsync(child.StandardOutput, outputLimit, deadline.Token);
            var error = ReadAsync(child.StandardError, errorLimit, deadline.Token);
            var exit = child.WaitForExitAsync(deadline.Token);
            Task[] tasks = [output, error, exit];
            pendingWork = Task.WhenAll(tasks);
            await AwaitFailFastAsync(tasks, deadline.Token).ConfigureAwait(false);
            return new(ProcessOutcome.Exited, true, child.ExitCode, await output.ConfigureAwait(false),
                await error.ConfigureAwait(false));
        }
        catch (OutputLimitException)
        {
            failure = ProcessOutcome.OutputLimit;
        }
        catch (OperationCanceledException)
        {
            failure = cancellationToken.IsCancellationRequested ? ProcessOutcome.Cancelled : ProcessOutcome.TimedOut;
        }
        catch (Exception ex) when (IsProcessError(ex) || ex is IOException)
        {
            failure = ProcessOutcome.IoFailed;
        }

        deadline.Cancel();
        if (pendingWork is not null)
        {
            _ = pendingWork.ContinueWith(static task => { _ = task.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return new(await TryStopAsync(child).ConfigureAwait(false) ? failure : ProcessOutcome.StopFailed, true);
    }

    private static async Task AwaitFailFastAsync(Task[] tasks, CancellationToken cancellationToken)
    {
        var pending = new List<Task>(tasks);
        while (pending.Count != 0)
        {
            var completed = await Task.WhenAny(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            pending.Remove(completed);
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader, int limit, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var output = new StringBuilder();
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return output.ToString();
            if (count > limit - output.Length)
                throw new OutputLimitException();

            output.Append(buffer, 0, count);
        }
    }

    private static async Task<bool> TryStopAsync(Process child)
    {
        try
        {
            if (!child.HasExited)
                child.Kill();
        }
        catch (Exception ex) when (IsProcessError(ex))
        {
            // It may have exited between HasExited and Kill. Confirm below.
        }

        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await child.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsProcessError(ex) || ex is OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsProcessError(Exception ex) => ex is Win32Exception or InvalidOperationException;

    private sealed class OutputLimitException : Exception;
}

using System.Diagnostics;
using System.Text;

namespace GameTune.Tuning;

public sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Запуск системных утилит без окна, с таймаутом и отменой. Процесс убивается вместе с деревом при отмене.</summary>
public static class ProcessRunner
{
    public static string SystemDirectory => Environment.GetFolderPath(Environment.SpecialFolder.System);

    public static string SystemTool(string name) => Path.Combine(SystemDirectory, name);

    public static string PowerShell => Path.Combine(SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static async Task<ProcessResult> RunAsync(string file, IEnumerable<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken, Encoding? encoding = null, Action<string>? onLine = null)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
            WorkingDirectory = SystemDirectory,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (output) output.AppendLine(e.Data);
            onLine?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (error) error.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish in {timeout.TotalSeconds:0} s.");
        }
        process.WaitForExit(); // дочитать вывод
        lock (output) lock (error)
            return new ProcessResult(process.ExitCode, output.ToString(), error.ToString());
    }

    /// <summary>Скрипт Windows PowerShell 5.1. Вывод в UTF-8, чтобы русские и украинские строки не ломались.</summary>
    public static Task<ProcessResult> PowerShellAsync(string script, TimeSpan timeout, CancellationToken cancellationToken,
        Action<string>? onLine = null)
    {
        var prologue = "$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;$ErrorActionPreference='Stop';";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(prologue + script));
        return RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            timeout, cancellationToken, Encoding.UTF8, onLine);
    }

    /// <summary>Строка для вставки в PowerShell-скрипт в одинарных кавычках.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}

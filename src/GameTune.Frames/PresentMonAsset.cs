using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace GameTune.Frames;

internal static class PresentMonAsset
{
    internal const string FileName = "PresentMon-2.6.0-x64.exe";
    internal const string Sha256 = "B2A706BC6AD475749E3B7E3409263AA1E6906D45BDCF993F6DBC0F660188F1AF";

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "PresentMon");
    private static string Executable => Path.Combine(Folder, FileName);

    internal static FileStream Open()
    {
        if ((File.GetAttributes(Folder) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Executable) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("The pinned asset must be an ordinary deployed file.");
        }

        // Keep this handle open through launch and cleanup, denying write/delete sharing.
        return new FileStream(Executable, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal static async Task<bool> VerifyAsync(Stream asset, CancellationToken cancellationToken)
    {
        if (asset.Length is <= 0 or > 2 * 1024 * 1024)
            return false;

        byte[] digest = await SHA256.HashDataAsync(asset, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(digest) == Sha256;
    }

    internal static ProcessStartInfo CaptureCommand(FrameCaptureRequest request, string sessionName) =>
        Command("--process_id", request.ProcessId.ToString(CultureInfo.InvariantCulture),
            "--timed", request.DurationSeconds.ToString(CultureInfo.InvariantCulture),
            "--terminate_after_timed", "--terminate_on_proc_exit", "--session_name", sessionName,
            "--output_stdout", "--no_console_stats", "--v1_metrics",
            "--no_track_display", "--no_track_input", "--no_track_gpu");

    internal static ProcessStartInfo CleanupCommand(string sessionName) =>
        Command("--terminate_existing_session", "--session_name", sessionName);

    private static ProcessStartInfo Command(params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = Executable,
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        start.Environment["PATH"] = Environment.SystemDirectory;
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        return start;
    }
}

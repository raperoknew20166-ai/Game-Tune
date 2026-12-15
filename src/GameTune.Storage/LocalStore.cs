using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTune.Storage;

public sealed record AppSettings(string? Language = null, bool Animations = true, WindowLayout? Window = null);

public sealed record ScanRun(DateTimeOffset Timestamp, int ComponentsChecked, int Findings, string Status);
public sealed record OptimizationRun(DateTimeOffset Timestamp, string Stage, string Decision, string Outcome,
    long BeforeMicroseconds = -1, long AfterMicroseconds = -1);

public sealed class LocalStore
{
    private const int SettingsLockTimeoutMs = 5_000;
    private const int MaxSettingsBytes = 4_096;
    private readonly string settingsPath;
    private readonly string settingsLockPath;
    private readonly string historyPath;

    public LocalStore(string? directory = null)
    {
        if (directory is null)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData))
                throw new InvalidOperationException("The local application data directory is unavailable.");

            directory = Path.Combine(localAppData, "GameTune");
        }

        DirectoryPath = Path.GetFullPath(directory);
        settingsPath = Path.Combine(DirectoryPath, "settings.json");
        settingsLockPath = Path.Combine(DirectoryPath, "settings.lock");
        historyPath = Path.Combine(DirectoryPath, "history.sqlite3");
    }

    public string DirectoryPath { get; }

    public AppSettings LoadSettings()
    {
        try
        {
            EnsureLocalTargets(settingsPath, settingsLockPath);
            using var settingsLock = AcquireSettingsLock();
            using var file = File.OpenRead(settingsPath);
            if (file.Length > MaxSettingsBytes)
                return new AppSettings();

            var settings = JsonSerializer.Deserialize(file, StorageJsonContext.Default.AppSettings) ?? new AppSettings();
            return settings with
            {
                Language = IsSupportedLanguage(settings.Language) ? settings.Language : null,
                Window = settings.Window is { IsValid: true } ? settings.Window : null,
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsSupportedLanguage(settings.Language))
            throw new ArgumentException("Language must be null or a recognized culture name.", nameof(settings));
        if (settings.Window is { IsValid: false })
            throw new ArgumentException("Invalid window layout.", nameof(settings));

        var stagingPath = settingsPath + ".tmp";
        EnsureLocalTargets(settingsPath, settingsLockPath, stagingPath);
        Directory.CreateDirectory(DirectoryPath);
        using var settingsLock = AcquireSettingsLock();

        // The lock permits one fixed staging file, so a crashed writer cannot accumulate temp files.
        File.Delete(stagingPath);
        using (var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(staging, settings, StorageJsonContext.Default.AppSettings);
            staging.Flush(flushToDisk: true);
        }

        File.Move(stagingPath, settingsPath, overwrite: true);
    }

    public void AddRun(ScanRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentOutOfRangeException.ThrowIfNegative(run.ComponentsChecked);
        ArgumentOutOfRangeException.ThrowIfNegative(run.Findings);
        if (run.Status is not ("completed" or "cancelled" or "failed"))
            throw new ArgumentException("Status must be completed, cancelled, or failed.", nameof(run));

        EnsureLocalHistory();
        Directory.CreateDirectory(DirectoryPath);
        HistoryDatabase.AddRun(historyPath, run);
    }

    public IReadOnlyList<ScanRun> ReadRuns()
    {
        EnsureLocalHistory();
        return HistoryDatabase.ReadRuns(historyPath);
    }

    public void AddOptimizationRun(OptimizationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!IsStatusCode(run.Stage) || !IsStatusCode(run.Decision) || !IsStatusCode(run.Outcome) ||
            run.BeforeMicroseconds is < -1 or > 60_000_000 || run.AfterMicroseconds is < -1 or > 60_000_000)
        {
            throw new ArgumentException("Invalid optimization summary.", nameof(run));
        }

        EnsureLocalHistory();
        Directory.CreateDirectory(DirectoryPath);
        HistoryDatabase.AddOptimizationRun(historyPath, run);
    }

    public IReadOnlyList<OptimizationRun> ReadOptimizationRuns()
    {
        EnsureLocalHistory();
        return HistoryDatabase.ReadOptimizationRuns(historyPath);
    }

    private static bool IsStatusCode(string value) =>
        value is { Length: > 0 and <= 48 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private void EnsureLocalHistory() =>
        EnsureLocalTargets(historyPath, historyPath + "-journal", historyPath + "-wal", historyPath + "-shm");

    private void EnsureLocalTargets(params string[] files)
    {
        var root = Path.GetPathRoot(DirectoryPath);
        if (root is not { Length: 3 } || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("GameTune data needs a local fixed drive.");

        for (var directory = new DirectoryInfo(DirectoryPath); directory is not null; directory = directory.Parent)
            RejectRedirect(directory.FullName);
        foreach (var file in files)
            RejectRedirect(file);
    }

    private static void RejectRedirect(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("GameTune data must not use redirected paths.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private FileStream AcquireSettingsLock()
    {
        var wait = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Keep the lock file in place; deleting it could split waiters across two files.
                return new FileStream(settingsLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && wait.ElapsedMilliseconds < SettingsLockTimeoutMs)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static bool IsSupportedLanguage(string? language)
    {
        if (language is null)
            return true;

        if (language.Length is < 2 or > 85 || language.Any(c => c != '-' && !char.IsAsciiLetterOrDigit(c)))
            return false;

        try
        {
            _ = CultureInfo.GetCultureInfo(language, predefinedOnly: true);
            return true;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;

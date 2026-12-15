using System.Runtime.InteropServices;

namespace GameTune.Tuning;

public sealed record CleanupCategory(string Id, bool DefaultOn);
public sealed record CleanupEstimate(string Id, long Bytes, int Files);
public sealed record CleanupResult(string Id, long FreedBytes, int DeletedFiles, int SkippedFiles);

/// <summary>
/// Очистка мусора. Удаляет только файлы внутри известных временных папок, не ходит по ссылкам (junction/symlink),
/// пропускает занятые файлы. Во временных папках не трогает файлы моложе суток — их может использовать установщик.
/// </summary>
public static class Cleaner
{
    public static readonly IReadOnlyList<CleanupCategory> Categories =
    [
        new("user-temp", true),
        new("windows-temp", true),
        new("update-cache", true),
        new("delivery-cache", true),
        new("error-reports", true),
        new("shader-cache", false),
        new("crash-dumps", false),
        new("recycle-bin", false),
    ];

    private static readonly TimeSpan TempAge = TimeSpan.FromHours(24);

    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static string LocalLow => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow");

    private static IReadOnlyList<string> FoldersOf(string id) => id switch
    {
        "user-temp" => [Path.GetTempPath()],
        "windows-temp" => [Path.Combine(Windows, "Temp")],
        "update-cache" => [Path.Combine(Windows, @"SoftwareDistribution\Download")],
        "delivery-cache" => [Path.Combine(Windows, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache")],
        "error-reports" => [Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportQueue"),
            Path.Combine(ProgramData, @"Microsoft\Windows\WER\Temp")],
        "shader-cache" => [Path.Combine(Local, "D3DSCache"), Path.Combine(Local, @"NVIDIA\DXCache"), Path.Combine(Local, @"NVIDIA\GLCache"),
            Path.Combine(LocalLow, @"NVIDIA\PerDriverVersion\DXCache"), Path.Combine(LocalLow, @"NVIDIA\PerDriverVersion\GLCache"),
            Path.Combine(Local, @"AMD\DxCache"), Path.Combine(Local, @"AMD\DxcCache"), Path.Combine(Local, @"AMD\VkCache")],
        "crash-dumps" => [Path.Combine(Windows, "Minidump"), Path.Combine(Local, "CrashDumps")],
        _ => [],
    };

    private static IReadOnlyList<string> SingleFilesOf(string id) => id switch
    {
        "crash-dumps" => [Path.Combine(Windows, "MEMORY.DMP")],
        _ => [],
    };

    private static bool AgeFiltered(string id) => id is "user-temp" or "windows-temp";

    public static async Task<IReadOnlyList<CleanupEstimate>> EstimateAsync(CancellationToken cancellationToken) =>
        await Task.Run(() => Categories.Select(c => Estimate(c.Id, cancellationToken)).ToArray(), cancellationToken).ConfigureAwait(false);

    private static CleanupEstimate Estimate(string id, CancellationToken cancellationToken)
    {
        if (id == "recycle-bin")
        {
            var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            return SHQueryRecycleBin(null, ref info) == 0 ? new(id, info.i64Size, (int)Math.Min(info.i64NumItems, int.MaxValue)) : new(id, 0, 0);
        }
        long bytes = 0;
        var files = 0;
        foreach (var file in FilesOf(id, cancellationToken))
        {
            bytes += file.Length;
            files++;
        }
        return new(id, bytes, files);
    }

    public static async Task<CleanupResult> CleanAsync(string id, CancellationToken cancellationToken)
    {
        if (id == "recycle-bin")
        {
            var before = Estimate(id, cancellationToken);
            var code = SHEmptyRecycleBin(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
            return code == 0 ? new(id, before.Bytes, before.Files, 0) : new(id, 0, 0, before.Files);
        }

        var stopped = new List<string>();
        try
        {
            if (id == "update-cache")
            {
                // Файлы обновлений заняты службами, их нужно остановить на время очистки.
                foreach (var service in new[] { "wuauserv", "bits" })
                {
                    var result = await ProcessRunner.RunAsync(ProcessRunner.SystemTool("net.exe"), ["stop", service, "/y"],
                        TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                    if (result.Ok)
                        stopped.Add(service);
                }
            }
            if (id == "delivery-cache")
            {
                var before = Estimate(id, cancellationToken);
                var result = await ProcessRunner.PowerShellAsync("Delete-DeliveryOptimizationCache -Force; 'ok'", TimeSpan.FromMinutes(2), cancellationToken)
                    .ConfigureAwait(false);
                if (result.Ok)
                {
                    var after = Estimate(id, cancellationToken);
                    return new(id, Math.Max(0, before.Bytes - after.Bytes), Math.Max(0, before.Files - after.Files), after.Files);
                }
            }
            return await Task.Run(() => DeleteFiles(id, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var service in stopped)
                await ProcessRunner.RunAsync(ProcessRunner.SystemTool("net.exe"), ["start", service], TimeSpan.FromMinutes(1), CancellationToken.None)
                    .ConfigureAwait(false);
        }
    }

    private static CleanupResult DeleteFiles(string id, CancellationToken cancellationToken)
    {
        long freed = 0;
        int deleted = 0, skipped = 0;
        foreach (var file in FilesOf(id, cancellationToken).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var size = file.Length;
                if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
                    file.Attributes &= ~FileAttributes.ReadOnly;
                file.Delete();
                freed += size;
                deleted++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                skipped++; // файл занят программой — это нормально
            }
        }
        foreach (var root in FoldersOf(id).Where(SafeRoot))
            RemoveEmptyFolders(root, cancellationToken);
        return new(id, freed, deleted, skipped);
    }

    private static IEnumerable<FileInfo> FilesOf(string id, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - TempAge;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };
        foreach (var root in FoldersOf(id).Where(SafeRoot))
        {
            if (!Directory.Exists(root))
                continue;
            IEnumerable<FileInfo> files;
            try { files = new DirectoryInfo(root).EnumerateFiles("*", options); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (AgeFiltered(id) && file.LastWriteTimeUtc > cutoff)
                    continue;
                yield return file;
            }
        }
        foreach (var path in SingleFilesOf(id))
            if (File.Exists(path))
                yield return new FileInfo(path);
    }

    private static void RemoveEmptyFolders(string root, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        string[] folders;
        try { folders = Directory.GetDirectories(root, "*", options); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        foreach (var folder in folders.OrderByDescending(f => f.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Защита от ошибки в пути: никогда не чистим корень диска, папку Windows или профиль целиком.</summary>
    internal static bool SafeRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var forbidden = new[]
        {
            Path.GetPathRoot(full) ?? "", Windows, ProgramData, Local,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        }.Where(p => p.Length > 0).Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)));
        return full.Count(c => c == Path.DirectorySeparatorChar) >= 2 &&
               !forbidden.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
    }

    private const uint SherbNoConfirmation = 0x1, SherbNoProgressUi = 0x2, SherbNoSound = 0x4;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}

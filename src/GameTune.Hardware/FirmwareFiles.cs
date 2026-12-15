using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using GameTune.Tuning;

namespace GameTune.Hardware;

public sealed record UsbDrive(string Root, string Label, string Format, long FreeBytes);

/// <summary>
/// Файлы BIOS и драйверов платы. GameTune только скачивает, проверяет и раскладывает файлы —
/// сама прошивка BIOS всегда делается встроенной утилитой платы (M-FLASH, EZ Flash, Q-Flash, Instant Flash).
/// </summary>
public static class FirmwareFiles
{
    /// <summary>Папка с BIOS в «Загрузках» пользователя — её легко найти и скопировать на флешку вручную.</summary>
    public static string BiosFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "GameTune BIOS");

    public static async Task<string> DownloadVerifiedAsync(HttpClient client, VendorFile file, string folder,
        IProgress<(long Done, long? Total)> progress, CancellationToken cancellationToken)
    {
        if (!VendorSupport.IsMsiHost(file.Url) && !NvidiaDrivers.IsNvidiaHost(file.Url))
            throw new InvalidOperationException("Refusing to download from " + file.Url.Host);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(file.Url.LocalPath));
        var partial = target + ".part";
        using var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? (file.SizeBytes > 0 ? file.SizeBytes : null);
        try
        {
            using var sha = SHA256.Create();
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                int read;
                var last = DateTime.MinValue;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    done += read;
                    if (DateTime.UtcNow - last > TimeSpan.FromMilliseconds(250))
                    {
                        progress.Report((done, total));
                        last = DateTime.UtcNow;
                    }
                }
                progress.Report((done, total));
            }
            sha.TransformFinalBlock([], 0, 0);
            // Контрольная сумма с сайта производителя: файл не испорчен и не подменён.
            if (file.Sha256 is { } expected && !string.Equals(Convert.ToHexString(sha.Hash!), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 mismatch");
            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch
        {
            try { File.Delete(partial); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Распаковывает архив BIOS и возвращает файл прошивки (самый крупный файл, не readme и не exe).</summary>
    public static string ExtractBios(string zip)
    {
        var folder = Path.Combine(Path.GetDirectoryName(zip)!, Path.GetFileNameWithoutExtension(zip));
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
        ZipFile.ExtractToDirectory(zip, folder);
        File.Delete(zip);
        var candidates = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetExtension(f).ToLowerInvariant().Is(".txt", ".pdf", ".exe", ".bat", ".nsh", ".efi", ".url", ".htm", ".html"))
            .Select(f => new FileInfo(f)).OrderByDescending(f => f.Length).ToArray();
        return candidates.FirstOrDefault()?.FullName ?? throw new FileNotFoundException("No BIOS image in the archive.");
    }

    /// <summary>Флешки, подключённые сейчас. Утилиты прошивки плат читают только FAT32 (некоторые — и NTFS).</summary>
    public static IReadOnlyList<UsbDrive> RemovableDrives() => DriveInfo.GetDrives()
        .Where(d => d.DriveType == DriveType.Removable && d.IsReady)
        .Select(d => new UsbDrive(d.RootDirectory.FullName, d.VolumeLabel, d.DriveFormat, d.AvailableFreeSpace))
        .ToArray();

    /// <summary>Копирует файл BIOS в корень флешки. Для MSI дополнительно кладёт копию MSI.ROM для кнопки Flash BIOS.</summary>
    public static IReadOnlyList<string> CopyToUsb(string biosFile, UsbDrive drive, BoardVendor vendor)
    {
        var copied = new List<string>();
        var target = Path.Combine(drive.Root, Path.GetFileName(biosFile));
        File.Copy(biosFile, target, overwrite: true);
        copied.Add(target);
        if (vendor == BoardVendor.Msi)
        {
            var button = Path.Combine(drive.Root, "MSI.ROM");
            File.Copy(biosFile, button, overwrite: true);
            copied.Add(button);
        }
        return copied;
    }

    /// <summary>
    /// Приостанавливает BitLocker на системном диске на указанное число перезагрузок. Данные остаются зашифрованными,
    /// после этих перезагрузок защита включится сама. Иначе после прошивки BIOS Windows попросит ключ восстановления.
    /// </summary>
    public static async Task SuspendBitLockerAsync(int reboots, CancellationToken cancellationToken)
    {
        var script = $"Suspend-BitLocker -MountPoint $env:SystemDrive -RebootCount {reboots} | Out-Null; 'ok'";
        var result = await ProcessRunner.PowerShellAsync(script, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        if (!result.Ok || !result.Output.Contains("ok", StringComparison.Ordinal))
            throw new InvalidOperationException(result.Error.Trim().Split('\n').FirstOrDefault() ?? "Suspend-BitLocker failed.");
    }

    /// <summary>
    /// Ставит драйвер платы: распаковывает архив во временную папку, находит установщик, проверяет его подпись,
    /// запускает (окно установщика производителя) и после выхода удаляет всё скачанное.
    /// </summary>
    public static async Task<(int? ExitCode, bool SignatureOk, string? OpenedFolder)> InstallDriverPackageAsync(string zip, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Path.GetTempPath(), "GameTune-driver-" + Guid.NewGuid().ToString("N")[..8]);
        ZipFile.ExtractToDirectory(zip, folder);
        try
        {
            var installer = FindInstaller(folder);
            if (installer is null)
                return (null, false, null);
            if (!await DriverDownloads.IsSignedByAsync(installer, "", cancellationToken).ConfigureAwait(false))
                return (null, false, null);
            var result = await ProcessRunner.RunAsync(installer, [], TimeSpan.FromHours(1), CancellationToken.None).ConfigureAwait(false);
            return (result.ExitCode, true, null);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            try { File.Delete(zip); } catch (IOException) { }
        }
    }

    internal static string? FindInstaller(string folder)
    {
        var exes = Directory.EnumerateFiles(folder, "*.exe", SearchOption.AllDirectories)
            .Select(f => (Path: f, Depth: Path.GetRelativePath(folder, f).Count(c => c == Path.DirectorySeparatorChar), Name: Path.GetFileName(f).ToLowerInvariant()))
            .ToArray();
        return exes.OrderBy(e => e.Name switch
            {
                "setup.exe" => 0,
                var n when n.Contains("chipset") || n.Contains("software") || n.Contains("install") => 1,
                var n when n.StartsWith("setup") => 2,
                _ => 3,
            }).ThenBy(e => e.Depth).Select(e => e.Path).FirstOrDefault();
    }

    private static bool Is(this string value, params string[] options) => options.Contains(value);
}

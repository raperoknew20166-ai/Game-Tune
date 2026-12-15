using System.Diagnostics;
using Microsoft.Win32;

namespace GameTune.Tuning;

public enum StartupSource { UserRun, MachineRun, MachineRun32, UserFolder, CommonFolder }

public sealed record StartupItem(string Key, string Name, string Command, StartupSource Source, bool Enabled, string? Publisher, string? Description);

/// <summary>
/// Автозагрузка в том же формате, что и у Диспетчера задач: запись не удаляется, а помечается отключённой
/// в разделе StartupApproved. Поэтому любой пункт можно включить обратно здесь же или в Диспетчере задач.
/// </summary>
public static class StartupManager
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public static IReadOnlyList<StartupItem> List()
    {
        var items = new List<StartupItem>();
        ReadRun(items, RegistryHive.CurrentUser, Run, StartupSource.UserRun);
        ReadRun(items, RegistryHive.LocalMachine, Run, StartupSource.MachineRun);
        ReadRun(items, RegistryHive.LocalMachine, Run32, StartupSource.MachineRun32);
        ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupSource.UserFolder);
        ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupSource.CommonFolder);
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static void SetEnabled(StartupItem item, bool enabled)
    {
        var (hive, approvedKey) = ApprovedLocation(item.Source);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.CreateSubKey(approvedKey, true) ?? throw new UnauthorizedAccessException(approvedKey);
        var data = new byte[12];
        data[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled)
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
        key.SetValue(ApprovedName(item), data, RegistryValueKind.Binary);
    }

    private static void ReadRun(List<StartupItem> items, RegistryHive hive, string path, StartupSource source)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(path, false);
        if (key is null)
            return;
        foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
        {
            var command = key.GetValue(name)?.ToString() ?? "";
            var (publisher, description) = Describe(ExecutableOf(command));
            items.Add(new StartupItem($"{source}|{name}", name, command, source, IsEnabled(source, name), publisher, description));
        }
    }

    private static void ReadFolder(List<StartupItem> items, string folder, StartupSource source)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return;
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
        {
            var fileName = Path.GetFileName(file);
            var target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(file) : file;
            var (publisher, description) = Describe(target);
            items.Add(new StartupItem($"{source}|{fileName}", Path.GetFileNameWithoutExtension(file), target ?? file, source,
                IsEnabled(source, fileName), publisher, description));
        }
    }

    private static bool IsEnabled(StartupSource source, string name)
    {
        var (hive, approvedKey) = ApprovedLocation(source);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(approvedKey, false);
        // Нет отметки — значит включено. Нечётный первый байт (03, 07) — отключено.
        return key?.GetValue(name) is not byte[] { Length: > 0 } data || (data[0] & 1) == 0;
    }

    private static (RegistryHive Hive, string Key) ApprovedLocation(StartupSource source) => source switch
    {
        StartupSource.UserRun => (RegistryHive.CurrentUser, Approved + "Run"),
        StartupSource.MachineRun => (RegistryHive.LocalMachine, Approved + "Run"),
        StartupSource.MachineRun32 => (RegistryHive.LocalMachine, Approved + "Run32"),
        StartupSource.UserFolder => (RegistryHive.CurrentUser, Approved + "StartupFolder"),
        _ => (RegistryHive.LocalMachine, Approved + "StartupFolder"),
    };

    private static string ApprovedName(StartupItem item) => item.Key.Split('|', 2)[1];

    /// <summary>Путь к exe из командной строки вида "C:\x\app.exe" --minimized или C:\x\app.exe /tray.</summary>
    internal static string? ExecutableOf(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }
        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text.Split(' ', 2)[0];
    }

    private static (string? Publisher, string? Description) Describe(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path))
                return (null, null);
            var info = FileVersionInfo.GetVersionInfo(path);
            return (Blank(info.CompanyName), Blank(info.FileDescription));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return (null, null); }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ShortcutTarget(string lnk)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null)
                return null;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic shortcut = shell.CreateShortcut(lnk);
                string target = shortcut.TargetPath;
                return string.IsNullOrWhiteSpace(target) ? null : target;
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
        }
        catch (Exception) { return null; }
    }
}

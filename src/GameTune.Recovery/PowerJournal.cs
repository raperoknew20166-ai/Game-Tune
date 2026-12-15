using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GameTune.Windows.Power;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Recovery;

internal enum PowerPhase : byte { Prepared = 1, Retained, Restoring, Closed, NoChange, Drifted }

internal sealed record PowerEntry(Guid Id, Guid Before, Guid Target, PowerPhase Phase)
{
    public bool IsClosed => Phase is PowerPhase.Closed or PowerPhase.NoChange;
}

internal sealed class JournalBusyException : IOException;

internal sealed class PowerJournal : IDisposable
{
    private static ReadOnlySpan<byte> Magic => "GTPWRJNL"u8;
    private const byte Version = 1;
    private const int PrefixSize = 58, Size = PrefixSize + 32;
    private const uint ReadAccess = 0x80000000, WriteAccess = 0x40000000, ListDirectory = 0x00000001;
    private const uint OpenExisting = 3, OpenAlways = 4, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint MoveReplaceExisting = 1, MoveWriteThrough = 8;
    private readonly List<SafeFileHandle> _directories = [];
    private readonly string _root;
    private readonly string _path;
    private SafeFileHandle? _writer;

    private PowerJournal(string root)
    {
        _root = root;
        _path = Path.Combine(root, "power-scheme.journal");
    }

    public static PowerJournal? Open(string? directory, bool create)
    {
        if (directory is null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                throw new IOException("Local application data is unavailable.");
            directory = Path.Combine(local, "GameTune", "PowerRecovery");
        }

        var parts = ValidatePath(directory, out var driveRoot);
        var journal = new PowerJournal(Path.Combine(driveRoot, Path.Combine(parts)));
        var opened = false;
        try
        {
            var drive = new DriveInfo(driveRoot);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat is not ("NTFS" or "ReFS"))
                throw new IOException("The power journal requires a local fixed NTFS or ReFS volume.");

            var path = driveRoot;
            var volumeRoot = OpenDirectory(path) ?? throw new IOException("Drive root is unavailable.");
            journal._directories.Add(volumeRoot);
            ValidateVolumeRoot(volumeRoot);
            // Hold each ancestor without delete sharing, and never follow a reparse point when opening it.
            foreach (var part in parts)
            {
                path = Path.Combine(path, part);
                var handle = OpenDirectory(path);
                if (handle is null)
                {
                    if (!create)
                        return null;
                    Directory.CreateDirectory(path);
                    handle = OpenDirectory(path) ?? throw new IOException("Journal directory is unavailable.");
                }
                journal._directories.Add(handle);
            }

            journal._writer = OpenPath(Path.Combine(journal._root, "power-scheme.lock"), ReadAccess | WriteAccess,
                FileShare.None, OpenAlways, directory: false, writer: true);
            if (journal._writer is null)
                throw new IOException("Writer lock is unavailable.");
            opened = true;
            return journal;
        }
        finally
        {
            if (!opened)
                journal.Dispose();
        }
    }

    public PowerEntry? Read()
    {
        using var handle = OpenPath(_path, ReadAccess, FileShare.Read, OpenExisting, directory: false);
        if (handle is null)
            return null;
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length != Size)
            throw new InvalidDataException("Invalid power journal size.");

        Span<byte> data = stackalloc byte[Size];
        try { stream.ReadExactly(data); }
        catch (EndOfStreamException error) { throw new InvalidDataException("Incomplete power journal.", error); }

        if (stream.ReadByte() != -1 || !data[..8].SequenceEqual(Magic) || data[8] != Version ||
            !CryptographicOperations.FixedTimeEquals(data[PrefixSize..], SHA256.HashData(data[..PrefixSize])))
            throw new InvalidDataException("Invalid power journal format or checksum.");

        var entry = new PowerEntry(new Guid(data[10..26]), new Guid(data[26..42]), new Guid(data[42..58]), (PowerPhase)data[9]);
        Validate(entry);
        return entry;
    }

    public void Save(PowerEntry entry, PowerEntry? expected)
    {
        Validate(entry);
        if (Read() != expected)
            throw new InvalidDataException("The power journal changed unexpectedly.");

        Span<byte> data = stackalloc byte[Size];
        Magic.CopyTo(data);
        data[8] = Version;
        data[9] = (byte)entry.Phase;
        entry.Id.TryWriteBytes(data[10..26]);
        entry.Before.TryWriteBytes(data[26..42]);
        entry.Target.TryWriteBytes(data[42..58]);
        SHA256.HashData(data[..PrefixSize], data[PrefixSize..]);

        var staging = Path.Combine(_root, $"power-scheme-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                created = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }

            // Same-directory, no copy fallback. Orphan staging files are never considered for recovery.
            if (Read() != expected)
                throw new InvalidDataException("The power journal changed before commit.");
            var flags = MoveWriteThrough | (expected is null ? 0 : MoveReplaceExisting);
            if (!MoveFileEx(Extended(staging), Extended(_path), flags))
                throw IoError("Could not commit the power journal.", Marshal.GetLastPInvokeError());
            created = false;
            if (Read() != entry)
                throw new InvalidDataException("The committed power journal does not match.");
        }
        finally
        {
            if (created)
            {
                try { File.Delete(staging); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public void Dispose()
    {
        _writer?.Dispose();
        for (var i = _directories.Count - 1; i >= 0; i--)
            _directories[i].Dispose();
    }

    private static void Validate(PowerEntry entry)
    {
        if (entry.Id == Guid.Empty || entry.Before != PowerSchemes.PowerSaver || entry.Target != PowerSchemes.Balanced ||
            !Enum.IsDefined(entry.Phase))
            throw new InvalidDataException("Unsupported power journal entry.");
    }

    private static string[] ValidatePath(string directory, out string driveRoot)
    {
        var path = directory.Replace('/', '\\').TrimEnd('\\');
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new IOException("A fully qualified local directory is required.");
        driveRoot = path[..3];
        var parts = path[3..].Split('\\');
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in parts)
        {
            if (part.Length == 0 || part[^1] is '.' or ' ' || part.IndexOfAny(invalid) >= 0 || IsDeviceName(part))
                throw new IOException("Unsafe power journal directory name.");
        }
        return parts;
    }

    private static bool IsDeviceName(string part)
    {
        var name = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(name[3]) || name[3] is '\u00b9' or '\u00b2' or '\u00b3');
    }

    private static void ValidateVolumeRoot(SafeFileHandle handle)
    {
        // SUBST and other DOS aliases are not direct volume drive-letter mappings.
        const uint volumeNameNt = 2, fileNameOpened = 8;
        const string localVolume = @"\Device\HarddiskVolume";
        var buffer = new StringBuilder(256);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, volumeNameNt | fileNameOpened);
        if (length == 0)
            throw IoError("Could not identify the power journal volume.", Marshal.GetLastPInvokeError());
        var path = buffer.ToString().TrimEnd('\\');
        if (length >= buffer.Capacity || !path.StartsWith(localVolume, StringComparison.OrdinalIgnoreCase) ||
            path.AsSpan(localVolume.Length).Contains('\\'))
            throw new IOException("The journal drive does not identify a local volume root.");
    }

    private static SafeFileHandle? OpenDirectory(string path) =>
        OpenPath(path, ListDirectory, FileShare.ReadWrite, OpenExisting, directory: true);

    private static SafeFileHandle? OpenPath(string path, uint access, FileShare share, uint disposition, bool directory,
        bool writer = false)
    {
        var handle = CreateFile(Extended(path), access, share, IntPtr.Zero, disposition,
            OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (writer && error is 32 or 33)
                throw new JournalBusyException();
            // A pinned parent exists. Only a missing leaf is equivalent to absence.
            if (error == 2 && disposition == OpenExisting)
                return null;
            throw IoError("Could not open the power journal path.", error);
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw IoError("Could not validate the power journal path.", Marshal.GetLastPInvokeError());
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                directory != info.Attributes.HasFlag(FileAttributes.Directory) || !directory && info.Links != 1)
                throw new IOException("Unsafe power journal path or file link.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string Extended(string path) => @"\\?\" + path;

    private static IOException IoError(string message, int error) => new(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string replacement, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] StringBuilder path, uint maxLength, uint flags);
}

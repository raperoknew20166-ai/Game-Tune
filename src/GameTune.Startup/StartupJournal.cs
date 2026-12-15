using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Startup;

internal sealed class StartupJournal : IStartupJournal
{
    internal const string FileName = "startup-vm.journal";
    private const string LockName = "startup-vm.lock";
    private const int Header = 60, Digest = 32, Maximum = Header + StartupImage.MaxBytes + Digest;
    private const uint ReadAccess = 0x80000000, WriteAccess = 0x40000000, ListDirectory = 1;
    private const uint OpenExisting = 3, OpenAlways = 4, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint ReplaceExisting = 1, WriteThroughMove = 8;
    private static ReadOnlySpan<byte> Magic => "GTSTART1"u8;

    private readonly StartupPolicy _policy;
    private readonly string _root;
    private readonly string _file;
    private readonly List<SafeFileHandle> _directories = [];
    private SafeFileHandle? _writer;

    private StartupJournal(string root, StartupPolicy policy) =>
        (_root, _file, _policy) = (root, Path.Combine(root, FileName), policy);

    internal static StartupJournal? Open(string directory, StartupPolicy policy, JournalAccess access)
    {
        var full = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(full);
        if (!string.Equals(directory, full, StringComparison.OrdinalIgnoreCase) || root is null ||
            root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1..] != @":\" || full.Length == root.Length)
            throw new IOException("A canonical local journal directory is required.");

        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The startup journal requires local NTFS.");

        var journal = new StartupJournal(full, policy);
        var success = false;
        try
        {
            var parent = OpenDirectory(root) ?? throw new IOException("Journal volume is unavailable.");
            journal._directories.Add(parent);
            ValidateVolumeRoot(parent);

            var path = root;
            // Keep the chain pinned without delete sharing; never follow a junction or symbolic link.
            foreach (var part in full[root.Length..].Split('\\'))
            {
                if (!SafePathPart(part))
                    throw new IOException("Unsafe startup journal directory name.");
                path = Path.Combine(path, part);
                var handle = OpenDirectory(path);
                if (handle is null)
                {
                    if (path != full || access != JournalAccess.Disable)
                        return null;
                    Directory.CreateDirectory(Extended(path));
                    handle = OpenDirectory(path) ?? throw new IOException("Journal directory is unavailable.");
                }

                journal._directories.Add(handle);
            }

            if (access != JournalAccess.Read)
            {
                journal._writer = OpenPath(Path.Combine(full, LockName), ReadAccess | WriteAccess,
                    FileShare.None, OpenAlways, directory: false, writer: true) ?? throw new IOException("Lock is unavailable.");
            }

            success = true;
            return journal;
        }
        finally
        {
            if (!success)
                journal.Dispose();
        }
    }

    public StartupJournalEntry? Read()
    {
        using var handle = OpenPath(_file, ReadAccess, FileShare.Read | FileShare.Delete, OpenExisting, directory: false);
        if (handle is null)
            return null;

        using var stream = new FileStream(handle, FileAccess.Read);
        var length = stream.Length;
        if (length < Header + Digest || length > Maximum)
            throw new InvalidDataException("Invalid startup journal size.");
        Span<byte> bytes = stackalloc byte[(int)length];
        try { stream.ReadExactly(bytes); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated startup journal.", ex); }

        var data = bytes[..^Digest];
        if (stream.ReadByte() != -1 || !data[..8].SequenceEqual(Magic) ||
            !CryptographicOperations.FixedTimeEquals(data[8..40], Convert.FromHexString(_policy.Scope)) ||
            !CryptographicOperations.FixedTimeEquals(bytes[^Digest..], SHA256.HashData(data)) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[58..60]) != data.Length - Header)
            throw new InvalidDataException("Invalid startup journal format, scope or checksum.");

        var entry = new StartupJournalEntry(new Guid(data[40..56]), (StartupPhase)data[56],
            new(data[57], Convert.ToHexString(data[Header..])));
        Validate(entry);
        return entry;
    }

    public void Save(StartupJournalEntry entry, StartupJournalEntry? expected)
    {
        Validate(entry);
        if (_writer is null || !ValidTransition(entry, expected) || Read() != expected)
            throw new InvalidDataException("Unexpected startup journal transition.");

        var raw = Convert.FromHexString(entry.Original.RawHex);
        Span<byte> bytes = stackalloc byte[Header + raw.Length + Digest];
        var data = bytes[..^Digest];
        Magic.CopyTo(data);
        Convert.FromHexString(_policy.Scope).CopyTo(data[8..40]);
        entry.Id.TryWriteBytes(data[40..56]);
        data[56] = (byte)entry.Phase;
        data[57] = checked((byte)entry.Original.Type);
        BinaryPrimitives.WriteUInt16LittleEndian(data[58..60], (ushort)raw.Length);
        raw.CopyTo(data[Header..]);
        SHA256.HashData(data, bytes[^Digest..]);

        var staging = Extended(Path.Combine(_root, $"startup-vm-{Guid.NewGuid():N}.tmp"));
        var created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            // Publish on the same volume, with no copy fallback. Never take recovery data from a staging file.
            if (Read() != expected)
                throw new InvalidDataException("Startup journal changed during publication.");
            if (!MoveFileExW(staging, Extended(_file), WriteThroughMove | (expected is null ? 0 : ReplaceExisting)))
                throw Error("Could not publish the startup journal.", Marshal.GetLastPInvokeError());
            created = false;
            if (Read() != entry)
                throw new InvalidDataException("Startup journal failed publication read-back.");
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

    private void Validate(StartupJournalEntry entry)
    {
        if (entry.Id == Guid.Empty || !Enum.IsDefined(entry.Phase) || !_policy.Allows(entry.Original))
            throw new InvalidDataException("Startup journal violates the fixed fixture policy.");
    }

    private static bool ValidTransition(StartupJournalEntry next, StartupJournalEntry? current) => current is null
        ? next.Phase == StartupPhase.Prepared
        : current.Id == next.Id && current.Original == next.Original && (current.Phase, next.Phase) is
            (StartupPhase.Prepared, StartupPhase.Disabled) or (StartupPhase.Disabled, StartupPhase.Restoring) or
            (StartupPhase.Restoring, StartupPhase.Restored);

    private static bool SafePathPart(string part)
    {
        if (part.Length == 0 || part[^1] is '.' or ' ' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        var stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
              (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00b9' or '\u00b2' or '\u00b3'));
    }

    private static void ValidateVolumeRoot(SafeFileHandle handle)
    {
        const string prefix = @"\Device\HarddiskVolume";
        var path = new StringBuilder(256);
        const uint volumeNameNt = 2, fileNameOpened = 8;
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, volumeNameNt | fileNameOpened);
        if (length == 0)
            throw Error("Could not identify startup journal volume.", Marshal.GetLastPInvokeError());
        var resolved = path.ToString().TrimEnd('\\');
        if (length >= path.Capacity || !resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            resolved.Length == prefix.Length || resolved[prefix.Length..].Any(c => !char.IsAsciiDigit(c)))
            throw new IOException("The journal drive is not a direct local volume root.");
    }

    private static SafeFileHandle? OpenDirectory(string path) =>
        OpenPath(path, ListDirectory, FileShare.ReadWrite, OpenExisting, directory: true);

    private static SafeFileHandle? OpenPath(string path, uint access, FileShare share, uint disposition, bool directory,
        bool writer = false)
    {
        var handle = CreateFileW(Extended(path), access, share, 0, disposition,
            OpenReparsePoint | (directory ? BackupSemantics : 0), 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (writer && error is 32 or 33)
                throw new JournalBusyException();
            if (error == 2 && disposition == OpenExisting)
                return null;
            throw Error("Could not open startup journal path.", error);
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw Error("Could not validate startup journal path.", Marshal.GetLastPInvokeError());
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                directory != ((info.Attributes & FileAttributes.Directory) != 0) || (!directory && info.Links != 1))
                throw new InvalidDataException("Unsafe startup journal path or file link.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string Extended(string path) => @"\\?\" + path;
    private static IOException Error(string message, int error) => new(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string replacement, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] StringBuilder path, uint size, uint flags);
}

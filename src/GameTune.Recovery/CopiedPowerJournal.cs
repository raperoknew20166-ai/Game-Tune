using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using GameTune.Windows.Power;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Recovery;

internal enum CopiedPowerPhase : byte { Prepared = 1, Editing, Activating, Closed }

[Flags]
internal enum CopiedPowerFlags : byte { None = 0, SkipRestore = 1, PreserveCopy = 2 }

internal sealed record CopiedPowerEntry(Guid Owner, Guid Original, Guid Copy, uint OriginalEpp, string Fingerprint,
    CopiedPowerPhase Phase, CopiedPowerFlags Flags = CopiedPowerFlags.None)
{
    internal string Name => CopiedSchemePolicy.Name(Owner);
    internal bool Matches(CopiedSchemeImage image) => image.Name == Name && image.Fingerprint == Fingerprint &&
        Phase switch
        {
            CopiedPowerPhase.Prepared => image.AcEpp == OriginalEpp,
            CopiedPowerPhase.Editing => image.AcEpp == OriginalEpp || image.AcEpp == CopiedSchemePolicy.AcEpp,
            CopiedPowerPhase.Activating => image.AcEpp == CopiedSchemePolicy.AcEpp,
            _ => false
        };
}

internal sealed class CopiedPowerJournal(PowerJournal lease, string directory) : IDisposable
{
    private static ReadOnlySpan<byte> Magic => "GTCOPY01"u8;
    private const int PrefixSize = 94, Size = PrefixSize + 32;
    private const uint ReadAccess = 0x80000000, OpenExisting = 3, OpenReparsePoint = 0x00200000;
    private const uint ReplaceExisting = 1, WriteThrough = 8;
    private readonly string _path = Path.Combine(directory, "copied-power-scheme.journal");

    internal static CopiedPowerJournal? Open(string? directory, bool create)
    {
        if (directory is null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0)
                throw new IOException("Local application data is unavailable.");
            directory = Path.Combine(local, "GameTune", "PowerRecovery");
        }

        // Share the legacy writer lock and its pinned, non-reparse directory chain without sharing a format.
        var lease = PowerJournal.Open(directory, create);
        return lease is null ? null : new(lease, directory.Replace('/', '\\').TrimEnd('\\'));
    }

    internal bool LegacyPending() => lease.Read() is { IsClosed: false };

    internal CopiedPowerEntry? Read()
    {
        using var handle = CreateFileW(Extended(_path), ReadAccess, FileShare.Read, 0, OpenExisting, OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2)
                return null;
            throw StorageError("Could not open the copied power journal.", error);
        }

        if (!GetFileInformationByHandle(handle, out var info))
            throw StorageError("Could not validate the copied power journal.", Marshal.GetLastPInvokeError());
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || info.Links != 1)
            throw new InvalidDataException("Unsafe copied power journal file.");

        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length != Size)
            throw new InvalidDataException("Invalid copied power journal length.");
        Span<byte> bytes = stackalloc byte[Size];
        try { stream.ReadExactly(bytes); }
        catch (EndOfStreamException error) { throw new InvalidDataException("Incomplete copied power journal.", error); }
        if (!bytes[..8].SequenceEqual(Magic) ||
            !CryptographicOperations.FixedTimeEquals(bytes[PrefixSize..], SHA256.HashData(bytes[..PrefixSize])))
            throw new InvalidDataException("Invalid copied power journal format or checksum.");

        var entry = new CopiedPowerEntry(new(bytes[10..26]), new(bytes[26..42]), new(bytes[42..58]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[58..62]), Convert.ToHexString(bytes[62..94]),
            (CopiedPowerPhase)bytes[8], (CopiedPowerFlags)bytes[9]);
        Validate(entry);
        return entry;
    }

    internal void Save(CopiedPowerEntry entry, CopiedPowerEntry? expected)
    {
        Validate(entry);
        if (Read() != expected)
            throw new InvalidDataException("The copied power journal changed.");

        Span<byte> bytes = stackalloc byte[Size];
        Magic.CopyTo(bytes);
        bytes[8] = (byte)entry.Phase;
        bytes[9] = (byte)entry.Flags;
        entry.Owner.TryWriteBytes(bytes[10..26]);
        entry.Original.TryWriteBytes(bytes[26..42]);
        entry.Copy.TryWriteBytes(bytes[42..58]);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[58..62], entry.OriginalEpp);
        Convert.FromHexString(entry.Fingerprint).CopyTo(bytes[62..94]);
        SHA256.HashData(bytes[..PrefixSize], bytes[PrefixSize..]);

        var staging = Path.Combine(directory, $"copied-power-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(Extended(staging), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (Read() != expected)
                throw new InvalidDataException("The copied power journal changed before commit.");
            if (!MoveFileExW(Extended(staging), Extended(_path), WriteThrough | (expected is null ? 0 : ReplaceExisting)))
                throw StorageError("Could not commit the copied power journal.", Marshal.GetLastPInvokeError());
            created = false;
            if (Read() != entry)
                throw new InvalidDataException("Could not verify the committed copied power journal.");
        }
        finally
        {
            if (created)
            {
                try { File.Delete(Extended(staging)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public void Dispose() => lease.Dispose();

    private static void Validate(CopiedPowerEntry entry)
    {
        if (entry.Owner == Guid.Empty || entry.Owner == entry.Copy || entry.Owner == entry.Original ||
            entry.Original == Guid.Empty || entry.Original == entry.Copy || !CopiedSchemePolicy.IsCopy(entry.Copy) ||
            entry.OriginalEpp > 100 || entry.OriginalEpp == CopiedSchemePolicy.AcEpp || !Enum.IsDefined(entry.Phase) ||
            (entry.Flags & ~(CopiedPowerFlags.SkipRestore | CopiedPowerFlags.PreserveCopy)) != 0 ||
            entry.Fingerprint.Length != 64 || !entry.Fingerprint.All(Uri.IsHexDigit))
            throw new InvalidDataException("Unsupported copied power journal entry.");
    }

    private static string Extended(string path) => @"\\?\" + path;
    private static IOException StorageError(string message, int error) => new(message, new Win32Exception(error));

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
}

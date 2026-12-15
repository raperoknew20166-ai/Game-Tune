using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace GameTune.Windows.Power;

public sealed partial class WindowsPowerProfile
{
    internal static ICopiedPowerScheme? CreateCopiedSchemeBackend(bool disposableVmConfirmed)
    {
#if GAMETUNE_INTERNAL_VM_POWER_TRIAL
        if (disposableVmConfirmed && SupportsTrialPlatform())
            return new CopiedSchemeBackend();
#endif
        return null;
    }

#if GAMETUNE_INTERNAL_VM_POWER_TRIAL
    private sealed unsafe partial class CopiedSchemeBackend : ICopiedPowerScheme
    {
        private const uint NoMoreItems = 259, FileNotFound = 2, AlreadyExists = 183, RegDword = 4;
        private const uint AccessSubgroup = 17, AccessSetting = 18;
        private static readonly Guid NoSubgroup = new("fea3413e-7e05-4911-9a71-700331f1c294");
        private static readonly Guid EnergyPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

        public Guid? ReadActive() => ReadActiveScheme();
        public bool? ReadAc() => ReadAcPower();

        public bool? Exists(Guid scheme) => Enumerate(null, null, AccessScheme, 512)?.Contains(scheme);

        public string? ReadName(Guid scheme) => ReadSchemeName(scheme);

        public uint? ReadAcEpp(Guid scheme) =>
            PowerReadACValueIndex(0, in scheme, in ProcessorSubgroup, in EnergyPreference, out var value) == 0 && value <= 100
                ? value : null;

        // The fingerprint excludes only the name (checked separately) and the one AC index we own.
        public CopiedSchemeImage? ReadImage(Guid scheme)
        {
            var name = ReadName(scheme);
            if (name is null || Enumerate(scheme, null, AccessSubgroup, 128) is not { } groups)
                return null;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            uint size = (uint)buffer.Length;
            uint result;
            fixed (byte* data = buffer)
                result = PowerReadDescription(0, in scheme, null, null, data, ref size);
            if (!AppendValue(hash, result, type: 0, buffer, size))
                return null;

            groups.Add(NoSubgroup);
            AppendNumber(hash, (uint)groups.Count);
            uint? epp = null;
            var count = 0;
            foreach (var group in groups)
            {
                var settings = Enumerate(scheme, group, AccessSetting, 512);
                if (settings is null || (count += settings.Count) > 1024)
                    return null;
                hash.AppendData(group.ToByteArray());
                AppendNumber(hash, (uint)settings.Count);
                foreach (var setting in settings)
                {
                    hash.AppendData(setting.ToByteArray());
                    uint type;
                    size = (uint)buffer.Length;
                    fixed (byte* data = buffer)
                        result = PowerReadACValue(0, in scheme, in group, in setting, out type, data, ref size);
                    if (group == ProcessorSubgroup && setting == EnergyPreference)
                    {
                        if (result != 0 || type != RegDword || size != sizeof(uint))
                            return null;
                        epp = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                    }
                    else if (!AppendValue(hash, result, type, buffer, size))
                        return null;

                    size = (uint)buffer.Length;
                    fixed (byte* data = buffer)
                        result = PowerReadDCValue(0, in scheme, in group, in setting, out type, data, ref size);
                    if (!AppendValue(hash, result, type, buffer, size))
                        return null;
                }
            }

            return epp is <= 100 && ReadName(scheme) == name
                ? new(name, Convert.ToHexString(hash.GetHashAndReset()), epp.Value)
                : null;
        }

        public CopyCreation Duplicate(Guid original, Guid copy)
        {
            if (original == Guid.Empty || original == copy || !CopiedSchemePolicy.IsCopy(copy) ||
                Exists(copy) != false || ReadAc() != true || ReadActive() != original)
                return CopyCreation.Failed;

            var destination = &copy;
            var pointer = destination;
            var result = PowerDuplicateScheme(0, in original, &pointer);
            if (pointer != destination)
            {
                if (pointer != null)
                    LocalFree((nint)pointer);
                return CopyCreation.Failed;
            }
            return result switch { 0 => CopyCreation.Created, AlreadyExists => CopyCreation.Collision, _ => CopyCreation.Failed };
        }

        public bool Mark(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected)
        {
            if (!ValidCopy(copy, owner) || copy == original || ReadImage(copy) != expected ||
                ReadActive() != original)
                return false;
            var name = CopiedSchemePolicy.Name(owner);
            fixed (char* chars = name)
                return PowerWriteFriendlyName(0, in copy, null, null, (byte*)chars, (uint)(name.Length + 1) * sizeof(char)) == 0;
        }

        public bool WriteFixedAcEpp(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected) =>
            copy != original && Matches(copy, owner, expected) && ReadAc() == true && ReadActive() == original &&
            PowerWriteACValueIndex(0, in copy, in ProcessorSubgroup, in EnergyPreference, CopiedSchemePolicy.AcEpp) == 0;

        public bool Activate(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected) =>
            copy != original && expected.AcEpp == CopiedSchemePolicy.AcEpp && Matches(copy, owner, expected) &&
            ReadAc() == true && ReadActive() == original && PowerSetActiveScheme(0, in copy) == 0;

        public bool Restore(Guid original, Guid copy, Guid owner) =>
            original != copy && original != Guid.Empty && Exists(original) == true && IsMarked(copy, owner) &&
            ReadActive() == copy && PowerSetActiveScheme(0, in original) == 0;

        public bool Delete(Guid copy, Guid owner, CopiedSchemeImage expected) =>
            Matches(copy, owner, expected) && ReadActive() is Guid active && active != copy &&
            PowerDeleteScheme(0, in copy) == 0;

        private bool Matches(Guid copy, Guid owner, CopiedSchemeImage expected) =>
            ValidCopy(copy, owner) && expected.Name == CopiedSchemePolicy.Name(owner) && ReadImage(copy) == expected;

        private bool IsMarked(Guid copy, Guid owner) => ValidCopy(copy, owner) && ReadName(copy) == CopiedSchemePolicy.Name(owner);

        private static bool ValidCopy(Guid copy, Guid owner) => CopiedSchemePolicy.IsCopy(copy) && owner != Guid.Empty && owner != copy;

        private static SortedSet<Guid>? Enumerate(Guid? scheme, Guid? group, uint access, uint limit)
        {
            var schemeValue = scheme.GetValueOrDefault();
            var groupValue = group.GetValueOrDefault();
            var items = new SortedSet<Guid>();
            for (uint index = 0; index <= limit; index++)
            {
                uint size = 16;
                var result = PowerEnumerate(0, scheme.HasValue ? (nint)(&schemeValue) : 0,
                    group.HasValue ? (nint)(&groupValue) : 0, access, index, out var item, ref size);
                if (result == NoMoreItems || (result == FileNotFound && group == NoSubgroup && index == 0))
                    return items;
                if (index == limit || result != 0 || size != 16 || item == Guid.Empty || !items.Add(item))
                    break;
            }
            return null;
        }

        private static bool AppendValue(IncrementalHash hash, uint result, uint type, ReadOnlySpan<byte> buffer, uint size)
        {
            if (result == FileNotFound)
            {
                AppendNumber(hash, FileNotFound);
                return true;
            }
            if (result != 0 || size > buffer.Length)
                return false;
            AppendNumber(hash, 0);
            AppendNumber(hash, type);
            AppendNumber(hash, size);
            hash.AppendData(buffer[..(int)size]);
            return true;
        }

        private static void AppendNumber(IncrementalHash hash, uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerDuplicateScheme(nint root, in Guid source, Guid** destination);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerDeleteScheme(nint root, in Guid scheme);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteFriendlyName(nint root, in Guid scheme, Guid* subgroup, Guid* setting, byte* buffer, uint size);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerWriteACValueIndex(nint root, in Guid scheme, in Guid subgroup, in Guid setting, uint index);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadDescription(nint root, in Guid scheme, Guid* subgroup, Guid* setting, byte* buffer, ref uint size);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadACValue(nint root, in Guid scheme, in Guid subgroup, in Guid setting, out uint type, byte* buffer, ref uint size);

        [LibraryImport("powrprof.dll")]
        private static partial uint PowerReadDCValue(nint root, in Guid scheme, in Guid subgroup, in Guid setting, out uint type, byte* buffer, ref uint size);
    }
#endif
}

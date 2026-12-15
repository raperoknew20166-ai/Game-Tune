using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GameTune.Gpu;

internal static unsafe class DriverSignature
{
    private static readonly Guid DriverCatalogAction = new("f750e6c3-38ee-11d1-85e5-00c04fc295ee");
    private static readonly Guid AuthenticodeAction = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
    private const uint ChoiceFile = 1;
    private const uint ChoiceCatalog = 2;
    private const uint UiNone = 2;
    private const uint StateVerify = 1;
    private const uint StateClose = 2;
    private const uint CacheOnlyUrlRetrieval = 0x1000;

    internal static int Verify(string path, SafeFileHandle file)
    {
        fixed (char* filePath = path)
        {
            // NVIDIA's installed System32 DLL may be signed by its driver package catalog only.
            var catalogStatus = VerifyCatalog(file, filePath);
            if (catalogStatus is int status)
                return status;

            var subject = new FileSubject { Size = (uint)sizeof(FileSubject), Path = filePath, File = file.DangerousGetHandle() };
            return VerifyTrust(ChoiceFile, &subject);
        }
    }

    private static int? VerifyCatalog(SafeFileHandle file, char* filePath)
    {
        if (!CryptCATAdminAcquireContext2(out var admin, in DriverCatalogAction, "SHA256", 0, 0))
            return null;

        try
        {
            const int sha256Length = 32;
            byte* hash = stackalloc byte[sha256Length];
            uint length = sha256Length;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref length, hash, 0) || length != sha256Length)
                return null;

            var catalog = CryptCATAdminEnumCatalogFromHash(admin, hash, length, 0, 0);
            if (catalog == 0)
                return null;

            try
            {
                var info = new CatalogInfo { Size = (uint)sizeof(CatalogInfo) };
                if (!CryptCATCatalogInfoFromContext(catalog, &info, 0))
                    return null;

                var tag = Convert.ToHexString(new ReadOnlySpan<byte>(hash, sha256Length));
                fixed (char* memberTag = tag)
                {
                    var subject = new CatalogSubject
                    {
                        Size = (uint)sizeof(CatalogSubject),
                        CatalogPath = info.Path,
                        MemberTag = memberTag,
                        MemberPath = filePath,
                        File = file.DangerousGetHandle(),
                        Hash = hash,
                        HashLength = length,
                        Admin = admin
                    };
                    return VerifyTrust(ChoiceCatalog, &subject);
                }
            }
            finally
            {
                CryptCATAdminReleaseCatalogContext(admin, catalog, 0);
            }
        }
        finally
        {
            CryptCATAdminReleaseContext(admin, 0);
        }
    }

    private static int VerifyTrust(uint choice, void* subject)
    {
        var data = new TrustData
        {
            Size = (uint)sizeof(TrustData),
            UiChoice = UiNone,
            UnionChoice = choice,
            Subject = subject,
            StateAction = StateVerify,
            ProviderFlags = CacheOnlyUrlRetrieval
        };
        try
        {
            return WinVerifyTrust(-1, in AuthenticodeAction, ref data);
        }
        finally
        {
            data.StateAction = StateClose;
            WinVerifyTrust(-1, in AuthenticodeAction, ref data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileSubject
    {
        internal uint Size;
        internal char* Path;
        internal nint File;
        internal nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CatalogInfo
    {
        internal uint Size;
        internal fixed char Path[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CatalogSubject
    {
        internal uint Size, Version;
        internal char* CatalogPath, MemberTag, MemberPath;
        internal nint File;
        internal byte* Hash;
        internal uint HashLength;
        internal nint CatalogContext, Admin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal nint PolicyCallbackData, SipClientData;
        internal uint UiChoice, RevocationChecks, UnionChoice;
        internal void* Subject;
        internal uint StateAction;
        internal nint StateData, UrlReference;
        internal uint ProviderFlags, UiContext;
        internal nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, in Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(out nint admin, in Guid subsystem, string hashAlgorithm, nint strongHashPolicy, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(nint admin, SafeFileHandle file, ref uint length, byte* hash, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint CryptCATAdminEnumCatalogFromHash(nint admin, byte* hash, uint length, uint flags, nint previous);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(nint catalog, CatalogInfo* info, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(nint admin, nint catalog, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(nint admin, uint flags);
}

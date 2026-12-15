using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("GameTune.Recovery")]
[assembly: InternalsVisibleTo("GameTune.CopiedPower.Tests")]

namespace GameTune.Windows.Power;

internal sealed record CopiedSchemeImage(string Name, string Fingerprint, uint AcEpp);

internal enum CopyCreation { Created, Collision, Failed }

internal interface ICopiedPowerScheme
{
    Guid? ReadActive();
    bool? ReadAc();
    bool? Exists(Guid scheme);
    string? ReadName(Guid scheme);
    uint? ReadAcEpp(Guid scheme);
    CopiedSchemeImage? ReadImage(Guid scheme);
    CopyCreation Duplicate(Guid original, Guid copy);
    bool Mark(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected);
    bool WriteFixedAcEpp(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected);
    bool Activate(Guid original, Guid copy, Guid owner, CopiedSchemeImage expected);
    bool Restore(Guid original, Guid copy, Guid owner);
    bool Delete(Guid copy, Guid owner, CopiedSchemeImage expected);
}

internal static class CopiedSchemePolicy
{
    internal const uint AcEpp = 50;

    internal static string Name(Guid owner) => $"GameTune temporary trial {owner:N}";

    internal static bool IsCopy(Guid copy) => copy != Guid.Empty && copy != PowerSchemes.Balanced &&
        copy != PowerSchemes.PowerSaver && copy != new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c") &&
        copy != new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
}

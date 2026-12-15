namespace GameTune.Windows.Power;

public static class PowerSchemes
{
    public static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
}

// BalancedAvailable is false when the exact Balanced scheme cannot be confirmed.
public sealed record PowerSnapshot(Guid? ActiveScheme, bool BalancedAvailable, bool? OnAcPower);

public interface IPowerProfile
{
    PowerSnapshot Read();

    bool TrySetActive(Guid scheme);
}

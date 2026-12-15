using GameTune.Diagnostics;

internal static class TestSupport
{
    internal static readonly ScanStep[] CompletedSteps =
    [
        new(0, 3, "inventory"), new(1, 3, "events"), new(2, 3, "summary"), new(3, 3, "summary")
    ];

    internal static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    internal static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}

internal sealed class StepLog(Action<ScanStep>? observe = null) : IProgress<ScanStep>
{
    internal List<ScanStep> Steps { get; } = [];

    public void Report(ScanStep value)
    {
        Steps.Add(value);
        observe?.Invoke(value);
    }
}

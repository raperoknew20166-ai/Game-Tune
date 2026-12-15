namespace GameTune.Advisors;

/// <summary>A localization key, optional scan evidence (empty when none), and an optional documentation URL.</summary>
/// <remarks>The key identifies the status or manual action. Detail is not a diagnosis or an action result.</remarks>
public sealed record Advice(string Key, string Detail, string? Source = null);

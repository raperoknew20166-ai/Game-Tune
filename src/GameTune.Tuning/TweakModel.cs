using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameTune.Tuning;

/// <summary>Текст на трёх языках: en, ru, uk (тот же порядок, что и в Strings.json приложения).</summary>
public sealed class LocalizedText : List<string>
{
    public string Get(string language) => Count == 0 ? string.Empty : this[language switch
    {
        "ru" when Count > 1 => 1,
        "uk" when Count > 2 => 2,
        _ => 0,
    }];
}

public enum TweakCategory { Gaming, Performance, Privacy, Interface, Network }
public enum TweakRisk { Low, Medium, High }

/// <summary>Значение реестра, которое твик хочет установить. <see cref="Delete"/> — удалить значение.</summary>
public sealed record RegistryChange
{
    public required string Path { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Type { get; init; } = "DWord";
    public string? Value { get; init; }
    public bool Delete { get; init; }
}

public sealed record ServiceChange
{
    public required string Name { get; init; }
    /// <summary>Automatic, AutomaticDelayed, Manual или Disabled.</summary>
    public required string Start { get; init; }
}

public sealed record TweakDefinition
{
    public required string Id { get; init; }
    public TweakCategory Category { get; init; }
    public TweakRisk Risk { get; init; }
    /// <summary>Входит в «одну кнопку».</summary>
    public bool Recommended { get; init; }
    public bool Reboot { get; init; }
    /// <summary>Только для настольных ПК (без батареи).</summary>
    public bool DesktopOnly { get; init; }
    public required LocalizedText Name { get; init; }
    public required LocalizedText Description { get; init; }
    public IReadOnlyList<RegistryChange> Registry { get; init; } = [];
    public IReadOnlyList<ServiceChange> Services { get; init; } = [];
    /// <summary>Пути задач планировщика, которые твик отключает.</summary>
    public IReadOnlyList<string> Tasks { get; init; } = [];
    /// <summary>Специальное действие, которое нельзя выразить через реестр: ultimate-power, hibernate-off.</summary>
    public string? Action { get; init; }
    /// <summary>Перезапустить Проводник после применения, чтобы изменение стало видно.</summary>
    public bool RestartExplorer { get; init; }
}

public static class TweakCatalog
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static IReadOnlyList<TweakDefinition> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GameTune.Tuning.tweaks.json")
            ?? throw new InvalidOperationException("Missing tweak catalog.");
        return Parse(stream);
    }

    public static IReadOnlyList<TweakDefinition> Parse(Stream stream)
    {
        var items = JsonSerializer.Deserialize<List<TweakDefinition>>(stream, Options)
            ?? throw new InvalidOperationException("Empty tweak catalog.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (!ids.Add(item.Id))
                throw new InvalidOperationException("Duplicate tweak id: " + item.Id);
            if (item.Name.Count < 3 || item.Description.Count < 3)
                throw new InvalidOperationException("Tweak needs en/ru/uk text: " + item.Id);
            if (item.Registry.Count == 0 && item.Services.Count == 0 && item.Tasks.Count == 0 && item.Action is null)
                throw new InvalidOperationException("Tweak does nothing: " + item.Id);
            foreach (var change in item.Registry)
            {
                RegistryPath.Parse(change.Path);
                if (!change.Delete && change.Value is null)
                    throw new InvalidOperationException($"Tweak {item.Id} has no value for {change.Name}");
                if (!change.Delete)
                    RegistryValue.FromText(change.Type, change.Value!);
            }
            foreach (var service in item.Services)
                ServiceStart.ToRegistry(service.Start);
        }
        return items;
    }
}

public enum TweakState { NotApplied, Applied, Partial, Unknown }

public sealed record TweakStatus(TweakDefinition Definition, TweakState State, bool Journaled, bool Available, string? Note);

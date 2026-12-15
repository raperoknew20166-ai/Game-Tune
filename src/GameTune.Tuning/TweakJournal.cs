using System.Text.Json;

namespace GameTune.Tuning;

public sealed record RegistryOriginal(string Path, string Name, RegistryValue? Original, string? CreatedKey);
public sealed record TaskOriginal(string Path, bool Enabled);

public sealed record JournalEntry
{
    public DateTimeOffset AppliedAt { get; init; }
    public List<RegistryOriginal> Registry { get; init; } = [];
    public List<TaskOriginal> Tasks { get; init; } = [];
    /// <summary>Данные спецдействия: прежний план питания, созданный план, прежнее состояние гибернации.</summary>
    public Dictionary<string, string> Action { get; init; } = [];
}

/// <summary>
/// Журнал исходных значений. Пишется ДО изменения системы, поэтому даже после сбоя посреди применения
/// откат знает, что было раньше. Хранит самые первые исходные значения: повторное применение их не затирает.
/// </summary>
public sealed class TweakJournal
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, JournalEntry> _entries;

    public TweakJournal(string path)
    {
        _path = path;
        _entries = Load(path);
    }

    public IReadOnlyCollection<string> Ids { get { lock (_gate) return _entries.Keys.ToArray(); } }

    public JournalEntry? Get(string id)
    {
        lock (_gate)
            return _entries.GetValueOrDefault(id);
    }

    public void Put(string id, JournalEntry entry)
    {
        lock (_gate)
        {
            _entries[id] = entry;
            Save();
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            if (_entries.Remove(id))
                Save();
        }
    }

    /// <summary>Отмечает в других записях, что раздел <paramref name="createdKey"/> создан GameTune и его можно удалить при их откате.</summary>
    public void Adopt(string fromId, string createdKey)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var (id, entry) in _entries)
            {
                if (string.Equals(id, fromId, StringComparison.OrdinalIgnoreCase))
                    continue;
                for (var i = 0; i < entry.Registry.Count; i++)
                {
                    var item = entry.Registry[i];
                    if (item.CreatedKey is null && (string.Equals(item.Path, createdKey, StringComparison.OrdinalIgnoreCase) ||
                        item.Path.StartsWith(createdKey + "\\", StringComparison.OrdinalIgnoreCase)))
                    {
                        entry.Registry[i] = item with { CreatedKey = createdKey };
                        changed = true;
                    }
                }
            }
            if (changed)
                Save();
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_entries, Options));
        File.Move(temp, _path, overwrite: true);
    }

    private static Dictionary<string, JournalEntry> Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new(StringComparer.OrdinalIgnoreCase);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, JournalEntry>>(File.ReadAllText(path));
            return new(loaded ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            // Повреждённый журнал не удаляем: откладываем копию рядом, чтобы её можно было восстановить руками.
            File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss"), overwrite: true);
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }
}

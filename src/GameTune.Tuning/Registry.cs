using System.Globalization;
using Microsoft.Win32;

namespace GameTune.Tuning;

public enum Hive { LocalMachine, CurrentUser, Users, ClassesRoot }

public readonly record struct RegistryPath(Hive Hive, string SubKey)
{
    public static RegistryPath Parse(string path)
    {
        var text = path.Replace('/', '\\').Trim().TrimEnd('\\');
        var split = text.IndexOf('\\');
        var root = (split < 0 ? text : text[..split]).TrimEnd(':').ToUpperInvariant();
        var sub = split < 0 ? string.Empty : text[(split + 1)..];
        var hive = root switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => Hive.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => Hive.CurrentUser,
            "HKU" or "HKEY_USERS" => Hive.Users,
            "HKCR" or "HKEY_CLASSES_ROOT" => Hive.ClassesRoot,
            _ => throw new FormatException("Unknown registry hive: " + path),
        };
        if (sub.Length == 0)
            throw new FormatException("Refusing to touch a registry hive root: " + path);
        return new RegistryPath(hive, sub);
    }

    public RegistryPath? Parent
    {
        get
        {
            var split = SubKey.LastIndexOf('\\');
            return split <= 0 ? null : this with { SubKey = SubKey[..split] };
        }
    }

    public override string ToString() => Hive switch
    {
        Hive.LocalMachine => "HKLM",
        Hive.CurrentUser => "HKCU",
        Hive.Users => "HKU",
        _ => "HKCR",
    } + "\\" + SubKey;
}

/// <summary>Значение реестра в переносимом текстовом виде, чтобы его можно было записать в журнал.</summary>
public sealed record RegistryValue(string Kind, string Text)
{
    public static RegistryValue FromText(string kind, string text)
    {
        var normalized = kind.ToLowerInvariant() switch
        {
            "dword" => "DWord",
            "qword" => "QWord",
            "string" or "sz" => "String",
            "expandstring" => "ExpandString",
            "binary" => "Binary",
            "multistring" => "MultiString",
            _ => throw new FormatException("Unsupported registry type: " + kind),
        };
        var value = new RegistryValue(normalized, text);
        _ = value.ToObject(); // проверка формата
        return value;
    }

    public object ToObject() => Kind switch
    {
        "DWord" => unchecked((int)ParseUnsigned(Text, uint.MaxValue)),
        "QWord" => unchecked((long)ParseUnsigned(Text, ulong.MaxValue)),
        "Binary" => Convert.FromHexString(Text.Replace(" ", "").Replace(",", "")),
        "MultiString" => Text.Split('\n'),
        _ => Text,
    };

    public RegistryValueKind ValueKind => Kind switch
    {
        "DWord" => RegistryValueKind.DWord,
        "QWord" => RegistryValueKind.QWord,
        "Binary" => RegistryValueKind.Binary,
        "MultiString" => RegistryValueKind.MultiString,
        "ExpandString" => RegistryValueKind.ExpandString,
        _ => RegistryValueKind.String,
    };

    public static RegistryValue FromObject(RegistryValueKind kind, object value) => kind switch
    {
        RegistryValueKind.DWord => new("DWord", unchecked((uint)Convert.ToInt32(value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.QWord => new("QWord", unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture)),
        RegistryValueKind.Binary => new("Binary", Convert.ToHexString((byte[])value)),
        RegistryValueKind.MultiString => new("MultiString", string.Join('\n', (string[])value)),
        RegistryValueKind.ExpandString => new("ExpandString", value.ToString() ?? string.Empty),
        _ => new("String", value.ToString() ?? string.Empty),
    };

    /// <summary>Сравнение по смыслу: DWord "0x10" и "16" равны, регистр hex не важен.</summary>
    public bool SameAs(RegistryValue other)
    {
        if (Kind != other.Kind)
            return Kind is "String" or "ExpandString" && other.Kind is "String" or "ExpandString" && Text == other.Text;
        return Kind switch
        {
            "DWord" or "QWord" => ParseUnsigned(Text, ulong.MaxValue) == ParseUnsigned(other.Text, ulong.MaxValue),
            "Binary" => string.Equals(Text.Replace(" ", "").Replace(",", ""), other.Text.Replace(" ", "").Replace(",", ""), StringComparison.OrdinalIgnoreCase),
            _ => Text == other.Text,
        };
    }

    private static ulong ParseUnsigned(string text, ulong max)
    {
        var trimmed = text.Trim();
        ulong value;
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            value = ulong.Parse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        else if (trimmed.StartsWith('-'))
            value = unchecked((ulong)long.Parse(trimmed, CultureInfo.InvariantCulture)) & max;
        else
            value = ulong.Parse(trimmed, CultureInfo.InvariantCulture);
        if (value > max)
            throw new FormatException("Registry number is out of range: " + text);
        return value;
    }
}

/// <summary>Доступ к реестру. Отдельный интерфейс нужен, чтобы тесты работали на фейке, а не на настоящей системе.</summary>
public interface IRegistryStore
{
    bool KeyExists(RegistryPath key);
    RegistryValue? Read(RegistryPath key, string name);
    void Write(RegistryPath key, string name, RegistryValue value);
    void DeleteValue(RegistryPath key, string name);
    /// <summary>Удаляет ключ, только если в нём нет ни значений, ни подключей. Возвращает true, если ключ удалён или его нет.</summary>
    bool DeleteKeyIfEmpty(RegistryPath key);
}

public sealed class WindowsRegistryStore : IRegistryStore
{
    private static RegistryKey Root(Hive hive) => RegistryKey.OpenBaseKey(hive switch
    {
        Hive.LocalMachine => RegistryHive.LocalMachine,
        Hive.CurrentUser => RegistryHive.CurrentUser,
        Hive.Users => RegistryHive.Users,
        _ => RegistryHive.ClassesRoot,
    }, RegistryView.Registry64);

    public bool KeyExists(RegistryPath key)
    {
        using var root = Root(key.Hive);
        using var opened = root.OpenSubKey(key.SubKey, false);
        return opened is not null;
    }

    public RegistryValue? Read(RegistryPath key, string name)
    {
        using var root = Root(key.Hive);
        using var opened = root.OpenSubKey(key.SubKey, false);
        if (opened is null)
            return null;
        var value = opened.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is null ? null : RegistryValue.FromObject(opened.GetValueKind(name), value);
    }

    public void Write(RegistryPath key, string name, RegistryValue value)
    {
        using var root = Root(key.Hive);
        using var opened = root.CreateSubKey(key.SubKey, true)
            ?? throw new UnauthorizedAccessException("Cannot open " + key);
        opened.SetValue(name, value.ToObject(), value.ValueKind);
    }

    public void DeleteValue(RegistryPath key, string name)
    {
        using var root = Root(key.Hive);
        using var opened = root.OpenSubKey(key.SubKey, true);
        opened?.DeleteValue(name, false);
    }

    public bool DeleteKeyIfEmpty(RegistryPath key)
    {
        using var root = Root(key.Hive);
        using (var opened = root.OpenSubKey(key.SubKey, false))
        {
            if (opened is null)
                return true;
            // Пустое значение по умолчанию («(По умолчанию)») не считается содержимым.
            var names = opened.GetValueNames().Where(n => n.Length > 0 || opened.GetValue(n) is not (null or "")).ToArray();
            if (names.Length > 0 || opened.SubKeyCount > 0)
                return false;
        }
        root.DeleteSubKey(key.SubKey, false);
        return true;
    }
}

/// <summary>Тип запуска службы хранится в HKLM\SYSTEM\CurrentControlSet\Services\имя\Start (+ DelayedAutostart).</summary>
public static class ServiceStart
{
    public static RegistryPath KeyOf(string service) =>
        new(Hive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\" + service);

    public static (int Start, int? Delayed) ToRegistry(string start) => start.ToLowerInvariant() switch
    {
        "automatic" => (2, 0),
        "automaticdelayed" => (2, 1),
        "manual" => (3, null),
        "disabled" => (4, null),
        _ => throw new FormatException("Unsupported service start type: " + start),
    };
}

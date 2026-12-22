using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Реестр в памяти для тестов сканеров игр: «HKEY_LOCAL_MACHINE\…\Ключ» → значения.
// Подключи выводятся из путей сами, родителей заводить не нужно.
internal sealed class FakeRegistryView : IRegistryView
{
    private readonly Dictionary<string, Dictionary<string, object>> keys = new(StringComparer.OrdinalIgnoreCase);

    public FakeRegistryView Set(string key, string name, object value)
    {
        key = key.TrimEnd('\\');
        if (!keys.TryGetValue(key, out var values))
        {
            values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            keys[key] = values;
        }

        values[name] = value;
        return this;
    }

    public FakeRegistryView Key(string key)
    {
        key = key.TrimEnd('\\');
        if (!keys.ContainsKey(key))
        {
            keys[key] = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        return this;
    }

    public IReadOnlyList<string> SubKeyNames(string key)
    {
        var prefix = key.TrimEnd('\\') + "\\";
        return keys.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[prefix.Length..].Split('\\')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public object? Value(string key, string name) =>
        keys.TryGetValue(key.TrimEnd('\\'), out var values) && values.TryGetValue(name, out var value) ? value : null;

    public bool KeyExists(string key)
    {
        key = key.TrimEnd('\\');
        return keys.ContainsKey(key) || keys.Keys.Any(k => k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> ValueNames(string key) =>
        keys.TryGetValue(key.TrimEnd('\\'), out var values) ? values.Keys.ToList() : [];
}

using Microsoft.Win32;

namespace ClubPortableLinker;

// Чтение реестра через интерфейс, а не напрямую через Registry.LocalMachine.
//
// Зачем: сканеры игр (рецепты, хуки) читают реестр машины, и без этой прослойки их нельзя
// проверить тестом — xUnit увидел бы реестр сборочного ПК, а не нужный сценарий («ветка
// Installs есть, Uninstall нет», «InstallDir с прямыми слешами»). Тесты подставляют реестр
// в памяти, линкер — настоящий. Только чтение: писать в реестр по-прежнему можно лишь через
// .reg и reg.exe, как и раньше.
public interface IRegistryView
{
    /// <summary>Имена подключей. Ветки нет или нет доступа — пустой список.</summary>
    IReadOnlyList<string> SubKeyNames(string key);

    /// <summary>Значение (строки — как есть). Нет ветки, значения или доступа — null.</summary>
    object? Value(string key, string name);

    bool KeyExists(string key);

    /// <summary>Имена значений ключа (пустое имя — значение «по умолчанию»). Нет ветки/доступа — пусто.</summary>
    IReadOnlyList<string> ValueNames(string key);
}

// Ключи везде полные: «HKEY_LOCAL_MACHINE\SOFTWARE\…» (принимаются и короткие HKLM/HKCU).
public sealed class WindowsRegistryView : IRegistryView
{
    public static readonly WindowsRegistryView Instance = new();

    private WindowsRegistryView()
    {
    }

    public IReadOnlyList<string> SubKeyNames(string key)
    {
        try
        {
            using var sub = Open(key);
            return sub?.GetSubKeyNames() ?? [];
        }
        catch
        {
            return [];
        }
    }

    public object? Value(string key, string name)
    {
        try
        {
            using var sub = Open(key);
            return sub?.GetValue(name);
        }
        catch
        {
            return null;
        }
    }

    public bool KeyExists(string key)
    {
        try
        {
            using var sub = Open(key);
            return sub is not null;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<string> ValueNames(string key)
    {
        try
        {
            using var sub = Open(key);
            return sub?.GetValueNames() ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static RegistryKey? Open(string key)
    {
        var (hive, path) = Split(key);
        return hive is null || path.Length == 0 ? null : hive.OpenSubKey(path);
    }

    internal static (RegistryKey? Hive, string Path) Split(string key)
    {
        var parts = (key ?? "").Trim().TrimEnd('\\').Split('\\', 2);
        if (parts.Length < 2)
        {
            return (null, "");
        }

        RegistryKey? hive = parts[0].ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => Registry.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => Registry.CurrentUser,
            "HKEY_CLASSES_ROOT" or "HKCR" => Registry.ClassesRoot,
            _ => null
        };

        return (hive, parts[1]);
    }
}

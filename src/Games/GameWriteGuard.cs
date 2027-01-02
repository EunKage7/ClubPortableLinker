namespace ClubPortableLinker;

// Что вправе попасть в .reg игры. Такой .reg импортируется под администратором на КАЖДОМ
// старте пакета, на каждом клубном ПК, — поэтому запись проверяется до того, как она станет
// файлом, а не после.
//
// Три источника записей, и правило у каждого своё:
//   • шаблон рецепта (Games.Write) — только под Registry.Owns.Prefixes этого рецепта;
//   • ветка, которую назвал САМ ФАЙЛ ИГРЫ (EA installerdata.xml: Apex просит «Respawn\Apex»),
//     лежит вне веток EA по определению. Ослабить общее правило нельзя — тогда подложенный
//     в папку игры xml писал бы в HKLM куда угодно. Поэтому отдельное узкое правило:
//     HKLM\SOFTWARE[\WOW6432Node]\<Вендор>\<Игра>, вендор не системный и не чужой платформы,
//     имена значений — только из белого списка рецепта (Games.OnDisk.HookValues);
//   • ветка, которую сканер берёт с живой машины в пакет (--sync-games), — под Owns рецепта
//     или ровно одна запись Uninstall\<имя> (Battle.net держит путь игры именно там).
public static class GameWriteGuard
{
    // Вендоры, под которыми живёт сама Windows и чужие подсистемы. Сюда игре писать нельзя.
    private static readonly string[] DeniedVendors =
    [
        "Microsoft", "Classes", "Policies", "WOW6432Node", "Clients", "RegisteredApplications",
        "Wow6432Node", "Windows", "Intel", "Khronos", "Valve", "Wow64", "ODBC", "Setup"
    ];

    /// <summary>Запись из шаблона рецепта: только под его собственными ветками.</summary>
    public static string? CheckTemplate(LauncherRecipe recipe, RegistryValue value)
    {
        if (BadText(value) is { } text)
        {
            return text;
        }

        return RecipeStore.IsOwnedKey(recipe, value.Key)
            ? null
            : $"ветка {value.Key} не лежит под ветками рецепта «{recipe.Id}»";
    }

    /// <summary>Запись, которую назвал файл игры (хук). null — можно писать, иначе причина отказа.</summary>
    public static string? CheckHook(LauncherRecipe recipe, RegistryValue value, IEnumerable<LauncherRecipe>? allRecipes = null)
    {
        if (BadText(value) is { } text)
        {
            return text;
        }

        var allowed = recipe.Games?.OnDisk?.HookValues ?? [];
        if (!allowed.Contains(value.Name, StringComparer.OrdinalIgnoreCase))
        {
            return $"значение «{value.Name}» не разрешено рецептом «{recipe.Id}» (Games.OnDisk.HookValues)";
        }

        if (RecipeStore.IsOwnedKey(recipe, value.Key))
        {
            return null;   // своя ветка платформы — как шаблон
        }

        var segments = value.Key.Trim().TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 ||
            !segments[0].Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ||
            !segments[1].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase))
        {
            return $"ветка {value.Key}: игра может прописать себя только в HKEY_LOCAL_MACHINE\\SOFTWARE";
        }

        var rest = segments.Skip(2).ToList();
        if (rest.Count > 0 && rest[0].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
        {
            rest.RemoveAt(0);
        }

        // Ровно «Вендор\Игра» или «Вендор\Игра\Подветка»: голый вендор — это чужая программа
        // целиком, а глубже трёх уровней игре прописываться незачем.
        if (rest.Count is < 2 or > 3)
        {
            return $"ветка {value.Key}: ожидается SOFTWARE\\<Вендор>\\<Игра>";
        }

        if (DeniedVendors.Contains(rest[0], StringComparer.OrdinalIgnoreCase) ||
            ForeignSoftware.Vendors.Contains(rest[0], StringComparer.OrdinalIgnoreCase))
        {
            return $"ветка {value.Key}: вендор «{rest[0]}» системный или чужой — игре туда нельзя";
        }

        // Файл игры EA не вправе писать в ветки Ubisoft или Blizzard: это уже чужая платформа.
        foreach (var other in allRecipes ?? RecipeStore.All)
        {
            if (!other.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase) && RecipeStore.IsOwnedKey(other, value.Key))
            {
                return $"ветка {value.Key} принадлежит платформе «{other.Name}»";
            }
        }

        return null;
    }

    /// <summary>Ветка с живой машины, которую сканер отдаёт в пакет. null — можно брать.</summary>
    public static string? CheckCapture(LauncherRecipe recipe, string key)
    {
        if (RecipeStore.IsOwnedKey(recipe, key))
        {
            return null;
        }

        var normalized = key.Trim().TrimEnd('\\');
        foreach (var root in RecipeHooks.UninstallRoots)
        {
            if (normalized.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase) &&
                !normalized[(root.Length + 1)..].Contains('\\'))
            {
                return null;   // ровно одна запись Uninstall, не вся ветка
            }
        }

        return $"ветка {key} не лежит под ветками рецепта «{recipe.Id}»";
    }

    // Подставленные {id}/{name}/{dir} не должны ломать .reg: перевод строки в значении
    // открыл бы новую секцию, а «\» в имени — сменил бы ветку.
    private static string? BadText(RegistryValue value)
    {
        if (value.Key.Any(char.IsControl) || value.Name.Any(char.IsControl) || value.Value.Any(char.IsControl))
        {
            return $"ветка {value.Key}: управляющие символы в записи";
        }

        if (value.Key.Contains('[') || value.Key.Contains(']') || value.Key.Contains("\\\\") || value.Name.Contains('"'))
        {
            return $"ветка {value.Key}: недопустимые символы в имени ветки или значения";
        }

        return null;
    }
}

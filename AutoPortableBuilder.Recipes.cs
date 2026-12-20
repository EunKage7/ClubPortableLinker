namespace ClubPortableLinker;

public static class RecipeDetector
{
    public static readonly string[] KnownOn = ["name", "path", "link", "link-target"];
    public static readonly string[] KnownKinds = ["contains", "word", "segment", "equals", "prefix"];
}

// Сборка по рецепту лаунчера (recipes/<id>.json) — то, что раньше делали Is<Лаунчер> и
// Add<Лаунчер>Rules. Поведение повторяет старый код один в один: тот же поиск exe, тот же
// корень, те же папки через AddKnownDirectoryLink, тот же Run.bat. Проверяется golden-тестами
// (RecipeParityTests) против прежних правил.
public static partial class AutoPortableBuilder
{
    // Узнаёт ли рецепт то, что сейчас собирают. Exclude побеждает Match.
    internal static bool RecipeDetects(LauncherRecipe recipe, AppProfile profile, IEnumerable<string> paths)
    {
        var pathList = paths as IReadOnlyCollection<string> ?? paths.ToList();
        return recipe.Detect.Match.Any(m => MatchHits(m, profile, pathList))
            && !recipe.Detect.Exclude.Any(m => MatchHits(m, profile, pathList));
    }

    private static bool MatchHits(RecipeMatch match, AppProfile profile, IReadOnlyCollection<string> paths)
    {
        IEnumerable<string> subjects = match.On.ToLowerInvariant() switch
        {
            "name" => [profile.Name],
            "path" => paths,
            "link" => profile.Links.Select(link => link.Source),
            "link-target" => profile.Links.Select(link => link.Target),
            _ => []
        };

        return subjects.Any(subject => match.Any.Any(word => WordHits(match.Kind, subject ?? "", word)));
    }

    private static bool WordHits(string kind, string subject, string word)
    {
        return kind.ToLowerInvariant() switch
        {
            "contains" => subject.Contains(word, StringComparison.OrdinalIgnoreCase),
            "word" => MatchesAppName(subject, word),
            "segment" => HasPathSegment(subject, word),
            "equals" => subject.Equals(word, StringComparison.OrdinalIgnoreCase),
            "prefix" => subject.StartsWith(word, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    // Папки установки из рецепта с раскрытыми переменными окружения.
    internal static string[] RecipeInstallDirs(LauncherRecipe recipe) =>
        recipe.Detect.Install
            .Select(i => Environment.ExpandEnvironmentVariables(i.Dir))
            .ToArray();

    // Найти exe лаунчера: имена из Launcher.Exe по порядку (запасные — только если основного нет
    // нигде), в папках профиля, собираемых путях и папках установки рецепта.
    internal static string? FindRecipeExe(LauncherRecipe recipe, AppProfile profile, IReadOnlyCollection<string> paths)
    {
        if (recipe.Launcher is null)
        {
            return null;
        }

        var installDirs = RecipeInstallDirs(recipe);
        foreach (var exe in recipe.Launcher.Exe)
        {
            var found = FindNamedExe(profile, paths, exe, installDirs);
            if (!string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        return null;
    }

    internal static string RecipeRoot(LauncherRecipe recipe, string exe)
    {
        var parentNamed = recipe.Launcher?.Root.ParentNamed;
        var root = !string.IsNullOrWhiteSpace(parentNamed) && !(recipe.Launcher?.Root.ExeDir ?? false)
            ? FindParentDirectoryNamed(exe, parentNamed)
            : null;
        return root ?? Path.GetDirectoryName(exe) ?? "";
    }

    internal static string ExpandRecipePath(string value, string root) =>
        Environment.ExpandEnvironmentVariables(value.Replace("{root}", root, StringComparison.OrdinalIgnoreCase));

    // Полный портабл по рецепту: ссылки на папки + Run.bat. false — exe не найден (как раньше:
    // правило не сработало, платформа не подтверждена, её реестр не экспортируется).
    internal static bool AddRecipeRules(LauncherRecipe recipe, AppProfile profile, IReadOnlyCollection<string> paths, Action<string> log)
    {
        var exe = FindRecipeExe(recipe, profile, paths);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return false;
        }

        var root = RecipeRoot(recipe, exe);
        foreach (var folder in recipe.Folders)
        {
            // Пустые/несуществующие/самовосстанавливающиеся папки AddKnownDirectoryLink пропустит сам.
            AddKnownDirectoryLink(profile, ExpandRecipePath(folder.Path, root), log);
        }

        if (recipe.Launcher?.Batch is { } batch)
        {
            profile.Batches.Add(new BatchRule
            {
                Name = batch.Name,
                Path = @"{portableRoot}\Run.bat",
                TargetExe = exe,
                Arguments = batch.Args,
                WorkingDirectory = batch.WorkDir.Equals("root", StringComparison.OrdinalIgnoreCase)
                    ? root
                    : Path.GetDirectoryName(exe) ?? root
            });
        }

        var why = recipe.Folders.Select(f => f.Why).Where(w => !string.IsNullOrWhiteSpace(w));
        log($"{recipe.Name}: ссылки ({string.Join(", ", why)}) и запуск через Run.bat (рецепт {recipe.Id}).");
        return true;
    }

    // Применить встроенный рецепт на месте прежнего if (IsX && AddXRules) — порядок правил
    // в AddSpecialAppRules сохраняется, он влияет на дедупликацию ссылок и порядок .reg.
    private static void ApplyRecipe(string id, AppProfile profile, IReadOnlyCollection<string> paths, ISet<string> confirmed, Action<string> log)
    {
        var recipe = RecipeStore.Require(id);
        if (RecipeDetects(recipe, profile, paths) && AddRecipeRules(recipe, profile, paths, log))
        {
            confirmed.Add(recipe.Id);
        }
    }

    private static void ExportRecipeRegistry(string id, AppProfile profile, ISet<string> confirmed, string portableRoot, Action<string> log)
    {
        if (!confirmed.Contains(id))
        {
            return;
        }

        foreach (var key in RecipeStore.Require(id).Registry.Export)
        {
            ExportRegistryKey(profile, portableRoot, key, log);
        }
    }

    // Спецификация пути библиотеки из рецепта. Скрипт = общая шапка + тело Library-<Имя>.ps1,
    // вшитое рядом с рецептом; <Имя> остаётся прежним Id (Library-Ubisoft.ps1, LIB_UBISOFT),
    // чтобы PreRun в новых пакетах совпадал со старыми байт в байт.
    // Берётся из ВСТРОЕННОГО рецепта: скрипт оператор всё равно подменить не может, а
    // LibrarySpecs строится при загрузке типа — битый файл рядом с exe не должен ронять линкер.
    internal static LibrarySpec RecipeLibrarySpec(string id)
    {
        var recipe = RecipeStore.BuiltIn.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Нет встроенного рецепта «{id}» — пересоберите линкер.");
        var library = recipe.Library ?? throw new InvalidOperationException($"У рецепта «{id}» нет Library.");
        var script = library.Script ?? throw new InvalidOperationException($"У рецепта «{id}» нет Library.Script.");
        var body = RecipeStore.BuiltInText(script)
            ?? throw new InvalidOperationException($"Скрипт {script} не вшит в exe — пересоберите линкер.");
        var specId = Path.GetFileNameWithoutExtension(script)["Library-".Length..];
        return new LibrarySpec(specId, (_, _, c) => c.Any(x => x.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase)), [.. library.Folders], LibraryScriptHeader + body);
    }
}

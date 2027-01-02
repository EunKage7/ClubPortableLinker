using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Запоминание (2026-12-22): программа, которой линкер не знал, прошла репетицию «чистый ПК» —
// значит, пакет описывает её правильно, и это знание сохраняется рецептом рядом с exe. На следующей
// сборке (другой ПК клуба, новая версия) линкер узнаёт её сам.
//
// Папки и ветки берём из ПРОВЕРЕННОГО пакета, а не из разведки: там уже лежит и то, что добавила
// самопочинка. Встроенный рецепт и рецепт, написанный человеком, не перекрываем никогда.
public static class RecipeLearner
{
    public sealed record Result(string? Path, string Message);

    // Знает ли линкер программу без нас: встроенный рецепт, правило каталога или рецепт оператора.
    public static bool IsKnown(AppProfile profile, string mainFolder, IReadOnlyList<LauncherRecipe> recipes) =>
        recipes.Any(r => !r.Learned && AutoPortableBuilder.RecipeDetects(r, profile, [mainFolder]))
        || LauncherCatalog.All.Any(l => LauncherCatalog.TryLocate(l) is { } located && ProgramFootprint.IsUnder(mainFolder, located));

    public static Result Learn(AppProfile profile, FootprintReport report, IReadOnlyList<LauncherRecipe> recipes, string? folder = null)
    {
        if (IsKnown(profile, report.MainFolder, recipes))
        {
            return new Result(null, "");
        }

        if (report.MainExe is null)
        {
            return new Result(null, "Рецепт не сохранён: не понял, какой exe у программы главный.");
        }

        var recipe = Build(profile, report);
        if (recipes.Any(r => !r.Learned && r.Id.Equals(recipe.Id, StringComparison.OrdinalIgnoreCase))
            || !MayOverwrite(Path.Combine(folder ?? RecipeStore.OperatorRoot, recipe.Id + ".json")))
        {
            return new Result(null, $"Рецепт не сохранён: файл «{recipe.Id}» уже есть, чужое знание не перекрываю.");
        }

        var errors = RecipeStore.Validate(recipe, recipe.Id);
        if (errors.Count > 0)
        {
            return new Result(null, "Рецепт не сохранён: " + string.Join("; ", errors));
        }

        var path = ProgramFootprint.SaveDraft(recipe, folder);
        RecipeStore.Reload();
        return new Result(path, $"Запомнил программу «{recipe.Name}»: в следующий раз узнаю её сам.");
    }

    // Смотрим сам файл, а не загруженные рецепты: человек мог поправить его, пока линкер открыт.
    // Не читается — тоже чужая работа (недописанная правка), не трогаем.
    private static bool MayOverwrite(string file) =>
        !File.Exists(file) || RecipeStore.Parse(file, File.ReadAllText(file), builtIn: false, log: null) is { Learned: true };

    internal static LauncherRecipe Build(AppProfile profile, FootprintReport report)
    {
        var recipe = ProgramFootprint.DraftRecipe(report);
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        recipe.Learned = true;
        recipe.Mode = "full";
        recipe.AllowedModes = ["full"];
        recipe.ModeReason = "Программа живёт на C: и после отката пропадает; полный пакет проверен репетицией «чистый ПК».";
        recipe.Verified = new RecipeVerified { Mode = $"{today}: репетиция «чистый ПК» в мастере" };
        recipe.Notes = $"Выучен линкером {today}. Поправил руками — убери строку Learned, иначе следующая сборка перезапишет файл.";

        // «Launcher», «Client», «App» — так папку зовут десятки программ: по такому имени рецепт
        // узнавал бы чужие. Тогда опознаём по имени самой программы.
        if (IsGenericName(Path.GetFileName(report.MainFolder)))
        {
            recipe.Detect.Match.Clear();
            recipe.Detect.Match.Add(new RecipeMatch
            {
                On = "name", Kind = "equals",
                Any = [.. new[] { report.Product, profile.Name }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)]
            });
        }

        var why = report.Folders.ToDictionary(f => ProgramFootprint.Norm(f.Path), f => f.Why, StringComparer.OrdinalIgnoreCase);
        var exeFolder = Path.GetDirectoryName(report.MainExe) ?? report.MainFolder;
        recipe.Folders = [.. profile.Links
            .Select(l => ProgramFootprint.Norm(PathTokens.Expand(l.Source, profile)))
            .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => new RecipeFolder
            {
                // {root} — папка exe; если exe лежит глубже (bin\app.exe), пишем путь как есть.
                Path = p.Equals(ProgramFootprint.Norm(exeFolder), StringComparison.OrdinalIgnoreCase) ? "{root}" : ProgramFootprint.Portablize(p),
                Why = why.GetValueOrDefault(p) ?? "программа хранит здесь свои данные (проверено репетицией)"
            })];

        recipe.Registry.Export.Clear();
        recipe.Registry.Owns.Prefixes.Clear();
        // Только ветки самой программы: игры у каждого клуба свои, в рецепте им не место.
        var own = new AppProfile { Name = profile.Name, PortableRoot = profile.PortableRoot, ConfigDirectory = profile.ConfigDirectory, RegistryFiles = profile.RegistryFiles };
        foreach (var key in RollbackDrill.RootKeysOf(GameSync.ReadCoveredRegistryKeys(own)))
        {
            if (ProgramFootprint.OwnPrefix(key) is not { } prefix)
            {
                continue;
            }

            if (!recipe.Registry.Owns.Prefixes.Contains(prefix, StringComparer.OrdinalIgnoreCase))
            {
                recipe.Registry.Owns.Prefixes.Add(prefix);
            }

            recipe.Registry.Export.Add(key);
        }

        recipe.Registry.Export.RemoveAll(k => !RecipeStore.IsOwnedKey(recipe, k));
        ProgramFootprint.OwnFolders(recipe, report.MainFolder);
        return recipe;
    }

    internal static bool IsGenericName(string name)
    {
        var words = Regex.Split(name, @"[^\p{L}\p{Nd}]+").Where(w => w.Length > 0).ToList();
        return ProgramFootprint.Compact(name).Length < 4
               || words.All(w => AutoPortableBuilder.TokenStopWords.Contains(w, StringComparer.OrdinalIgnoreCase) || w.All(char.IsDigit));
    }
}

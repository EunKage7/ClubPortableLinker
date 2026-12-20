using Microsoft.Win32;

namespace ClubPortableLinker;

// Одна установленная игра внутри платформы, как её видит сама платформа.
public sealed record InstalledGame(
    string Platform,
    string Name,
    string? InstallDir,
    IReadOnlyList<string> RegistryKeys,
    string Source,
    // Рецепт платформы (recipes/<id>.json); null — платформа без рецепта (GOG, Steam).
    string? RecipeId = null);

// Обнаружение игр, УЖЕ установленных в платформу, и веток реестра, которыми платформа
// их помнит.
//
// Зачем: главный смысл линкера — чтобы на клубном ПК лаунчер видел игры. Данные игры
// можно перенести файлами, но Ubisoft, EA и Blizzard держат «где лежит игра» в РЕЕСТРЕ,
// а на бездисковой машине C: откатывается при каждой перезагрузке — вместе с этими
// ветками. Если ветки не уехали в пакет, клиент увидит пустую библиотеку и предложит
// скачать игру заново, хотя её файлы лежат рядом на игровом диске.
//
// Раньше оператор должен был помнить это сам: снимок реестра → поставить игру →
// «Сохранить reg игры». Забыл про одну игру из десяти — узнаёшь об этом в клубе.
// Здесь линкер выясняет это сам: спрашивает у платформы её собственный список игр.
public static class PlatformGameScanner
{
    public static IReadOnlyList<InstalledGame> ScanAll(Action<string>? log = null) =>
        ScanAll(RecipeStore.All, WindowsRegistryView.Instance, log);

    // Платформы с рецептом (Ubisoft, EA, Battle.net, Epic…) — по секции Games рецепта
    // (RecipeGameScanner). GOG и Steam рецепта пока не имеют, их сканеры остаются здесь.
    internal static IReadOnlyList<InstalledGame> ScanAll(
        IEnumerable<LauncherRecipe> recipes, IRegistryView registry, Action<string>? log)
    {
        var games = new List<InstalledGame>();
        var scans = RecipeGameScanner.GameRecipes(recipes)
            .Select(recipe => (Func<IReadOnlyList<InstalledGame>>)(() => RecipeGameScanner.ScanInstalled(recipe, registry, log)))
            .Concat([ScanGog, ScanSteam]);

        foreach (var scan in scans)
        {
            try
            {
                games.AddRange(scan());
            }
            catch (Exception ex)
            {
                log?.Invoke("Сканер игр: " + ex.Message);
            }
        }

        // Путь отдаём ФАКТИЧЕСКИЙ. Платформа помнит игру там, куда её ставили
        // («C:\Program Files\Epic Games\rocketleague»), но после портирования эта папка —
        // junction в пакет на игровом диске. Разрешаем ссылки здесь, чтобы все команды
        // (--list-games, --scan-games, verify) видели одно и то же расположение.
        return games.Select(ResolveRealLocation).ToList();
    }

    internal static InstalledGame ResolveRealLocation(InstalledGame game)
    {
        var real = ResolveThroughLinks(game.InstallDir);
        return real is null || string.Equals(real, game.InstallDir, StringComparison.OrdinalIgnoreCase)
            ? game
            : game with { InstallDir = real };
    }

    // Идём вверх по пути, пока не найдём звено-ссылку, и подставляем её цель. Повторяем:
    // ссылка может вести в папку, которая сама лежит за другой ссылкой.
    internal static string? ResolveThroughLinks(string? path, int maxHops = 8)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var current = path!;
        for (var hop = 0; hop < maxHops; hop++)
        {
            var replaced = false;
            var probe = current;
            var tail = "";

            while (!string.IsNullOrEmpty(probe))
            {
                try
                {
                    if (Directory.Exists(probe))
                    {
                        var info = new DirectoryInfo(probe);
                        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            var target = info.ResolveLinkTarget(false)?.FullName ?? info.LinkTarget;
                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                current = Path.Combine(target!, tail.TrimStart('\\'));
                                replaced = true;
                                break;
                            }
                        }
                    }
                }
                catch
                {
                    return current;   // нет доступа — считаем путь тем, что есть
                }

                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent))
                {
                    break;
                }

                tail = Path.Combine(probe[parent.Length..].TrimStart('\\'), tail);
                probe = parent;
            }

            if (!replaced)
            {
                break;
            }
        }

        return current.TrimEnd('\\');
    }

    // Игры платформы, относящиеся к конкретному пакету: сопоставляем по имени профиля
    // (пакет Ubisoft → игры Ubisoft) — так оператор не получит в пакет Steam чужие игры EA.
    // Плюс игры по схеме, которую линкер выучил у этого пакета (LearnedGames): неизвестный
    // лаунчер без рецепта, но с захваченной первой игрой.
    public static IReadOnlyList<InstalledGame> ScanForProfile(AppProfile profile, Action<string>? log = null)
    {
        var games = FilterForProfile(profile, ScanAll(log), RecipeStore.All).ToList();
        foreach (var learned in LearnedGames.ScanForProfile(profile, WindowsRegistryView.Instance, log).Select(ResolveRealLocation))
        {
            if (!games.Any(g => g.Name.Equals(learned.Name, StringComparison.OrdinalIgnoreCase)))
            {
                games.Add(learned);
            }
        }

        return games;
    }

    internal static IReadOnlyList<InstalledGame> FilterForProfile(
        AppProfile profile, IEnumerable<InstalledGame> games, IEnumerable<LauncherRecipe> recipes)
    {
        var hints = ProfileHints(profile);
        var recipeIds = RecipesOfProfile(profile, recipes);
        return games.Where(game => GameMatchesProfile(game.RecipeId, game.Platform, recipeIds, hints)).ToList();
    }

    internal static List<string> ProfileHints(AppProfile profile) =>
        new[] { profile.Name }
            .Concat(profile.AllLinks().Select(l => l.Source))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

    // Рецепты, которые узнают этот пакет, — тем же правилом Detect, что при сборке.
    internal static HashSet<string> RecipesOfProfile(AppProfile profile, IEnumerable<LauncherRecipe> recipes)
    {
        var paths = profile.AllLinks().Select(l => l.Source).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        return recipes
            .Where(r => r.Games is not null && AutoPortableBuilder.RecipeDetects(r, profile, paths))
            .Select(r => r.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Игра пакета, если её рецепт узнаёт пакет. Привязка по ID рецепта, а не по имени:
    // раньше одна и та же платформа звалась «Epic» в одном сканере и «Epic Games» в другом,
    // и совпадение держалось на везении. Для игр без рецепта (GOG, Steam) и для пакета, который
    // ни один рецепт не узнал, — прежнее сравнение имён по целым сегментам пути.
    internal static bool GameMatchesProfile(string? gameRecipeId, string platform, ISet<string> profileRecipeIds, IReadOnlyList<string> hints)
    {
        if (gameRecipeId is not null && profileRecipeIds.Count > 0)
        {
            return profileRecipeIds.Contains(gameRecipeId);
        }

        return hints.Any(h => PlatformMatchesHint(platform, h));
    }

    // Относится ли игра платформы к этому пакету.
    //
    // Раньше сравнивали двусторонним Contains по сырым строкам, и получалось тихое враньё
    // в обе стороны: leaf «EA» совпадал со «Steam» (st-EA-m), пустой leaf совпадал со ВСЕМИ
    // платформами (Contains("") == true), а пакет с именем «Uplay» не находил ни одной
    // игры Ubisoft. Теперь сравниваем по словам, а для известных платформ — по их
    // собственным именам и синонимам.
    internal static bool PlatformMatchesHint(string platform, string hint)
    {
        if (string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        // Сравниваем ЦЕЛЫЕ сегменты пути (папки), а не слова внутри них. Слово внутри
        // названия чужой игры не должно отдавать её чужому пакету: «D:\Games\Epic Battle
        // Fantasy» содержит слово «Epic», но к платформе Epic отношения не имеет. А вот
        // папка «Epic Games» или «BattleNet» — имеет.
        var segments = hint
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(seg => seg.Length > 0)
            .ToList();

        if (segments.Count == 0)
        {
            return false;
        }

        foreach (var alias in AliasesOf(platform))
        {
            var normalizedAlias = Normalize(alias);
            if (normalizedAlias.Length < 2)
            {
                continue;
            }

            if (segments.Any(seg => seg.Equals(normalizedAlias, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    // Приводим имя к сравнимому виду: только буквы и цифры, без пробелов, точек и дефисов.
    // Так «Battle.net», «BattleNet» и «Battle net» становятся одним и тем же.
    private static string Normalize(string value)
    {
        return new string(value.Where(char.IsLetterOrDigit).ToArray());
    }

    private static IEnumerable<string> AliasesOf(string platform)
    {
        yield return platform;

        // Синонимы платформ с рецептом (Ubisoft, EA, Battle.net, Epic) — из recipes/<id>.json.
        if (RecipeStore.ByName(platform) is { } recipe)
        {
            foreach (var alias in recipe.Aliases)
            {
                yield return alias;
            }

            yield break;
        }

        switch (platform)
        {
            case "GOG Galaxy":
                yield return "GOG";
                yield return "Galaxy";
                break;
        }
    }

    private static string ShortName(string value)
    {
        var leaf = value.Replace('/', '\\').TrimEnd('\\');
        var idx = leaf.LastIndexOf('\\');
        return idx >= 0 ? leaf[(idx + 1)..] : leaf;
    }

    // ── GOG Galaxy ────────────────────────────────────────────────────────────────
    private static IReadOnlyList<InstalledGame> ScanGog()
    {
        var games = new List<InstalledGame>();
        const string root = @"SOFTWARE\WOW6432Node\GOG.com\Games";
        using var key = Registry.LocalMachine.OpenSubKey(root);
        if (key is null)
        {
            return games;
        }

        foreach (var id in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(id);
            var dir = sub?.GetValue("path") as string;
            var name = sub?.GetValue("gameName") as string;
            games.Add(new InstalledGame(
                "GOG Galaxy",
                string.IsNullOrWhiteSpace(name) ? "GOG-игра " + id : name!,
                string.IsNullOrWhiteSpace(dir) ? null : dir!.TrimEnd('\\'),
                [$@"HKEY_LOCAL_MACHINE\{root}\{id}"],
                "реестр GOG.com\\Games"));
        }

        return games;
    }

    // ── Steam ─────────────────────────────────────────────────────────────────────
    // Держит игры в файлах steamapps\*.acf, реестр для их видимости не нужен —
    // поэтому для Steam ветки не собираем, только показываем, что установлено.
    private static IReadOnlyList<InstalledGame> ScanSteam()
    {
        var games = new List<InstalledGame>();
        var libraries = new List<string>();

        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
        {
            if (key?.GetValue("InstallPath") is string steamPath && Directory.Exists(steamPath))
            {
                libraries.Add(Path.Combine(steamPath, "steamapps"));
                var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    foreach (var line in File.ReadLines(vdf))
                    {
                        var marker = "\"path\"";
                        var idx = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0)
                        {
                            continue;
                        }

                        var parts = line.Split('"', StringSplitOptions.RemoveEmptyEntries);
                        var path = parts.LastOrDefault()?.Replace(@"\\", @"\").Trim();
                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        {
                            libraries.Add(Path.Combine(path, "steamapps"));
                        }
                    }
                }
            }
        }

        foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
        {
            foreach (var acf in Directory.EnumerateFiles(lib, "appmanifest_*.acf"))
            {
                string? name = null, installDir = null;
                foreach (var line in File.ReadLines(acf))
                {
                    if (name is null && line.Contains("\"name\"", StringComparison.OrdinalIgnoreCase))
                    {
                        name = line.Split('"', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                    }
                    else if (installDir is null && line.Contains("\"installdir\"", StringComparison.OrdinalIgnoreCase))
                    {
                        installDir = line.Split('"', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                    }

                    if (name is not null && installDir is not null)
                    {
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var full = installDir is null ? null : Path.Combine(lib, "common", installDir);
                games.Add(new InstalledGame("Steam", name!, full, [], Path.GetFileName(acf)));
            }
        }

        return games;
    }
}

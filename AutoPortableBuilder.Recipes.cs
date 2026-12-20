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

    // Рецепты, которые сборка применяет своим кодом (ApplyRecipe / Add*Rules) — общий проход их
    // не трогает, иначе правило сработало бы дважды.
    internal static readonly HashSet<string> CodeAppliedRecipes = new(StringComparer.OrdinalIgnoreCase)
    {
        "epic", "battlenet", "ea", "ubisoft", "wargaming", "lesta"
    };

    // Все остальные рецепты (встроенные и оператора, в т.ч. черновики разведки --write-recipe):
    // сработал Detect и нашёлся exe — папки, запуск, реестр, секреты и спутники из рецепта.
    private static void ApplyGenericRecipes(AppProfile profile, IReadOnlyCollection<string> paths, ISet<string> confirmed, Action<string> log)
    {
        foreach (var recipe in RecipeStore.All)
        {
            if (CodeAppliedRecipes.Contains(recipe.Id) || confirmed.Contains(recipe.Id) || !RecipeDetects(recipe, profile, paths))
            {
                continue;
            }

            if (recipe.Launcher is null || recipe.Launcher.Exe.Count == 0)
            {
                // Рецепт-знание без точного exe (лаунчер не изучен живьём): папки, реестр, секреты
                // и спутники — из рецепта, запуск найдёт общий поиск главного exe.
                var root = paths.FirstOrDefault(Directory.Exists) ?? "";
                foreach (var folder in recipe.Folders)
                {
                    AddKnownDirectoryLink(profile, ExpandRecipePath(folder.Path, root), log);
                }

                log($"{recipe.Name}: рецепт {recipe.Id} без точного exe — запуск найду сам.");
                confirmed.Add(recipe.Id);
                continue;
            }

            if (AddRecipeRules(recipe, profile, paths, log))
            {
                confirmed.Add(recipe.Id);
            }
        }
    }

    private static void ExportGenericRecipeRegistry(AppProfile profile, ISet<string> confirmed, string portableRoot, Action<string> log)
    {
        foreach (var recipe in RecipeStore.All.Where(r => !CodeAppliedRecipes.Contains(r.Id) && confirmed.Contains(r.Id)))
        {
            foreach (var key in recipe.Registry.Export)
            {
                ExportRegistryKey(profile, portableRoot, key, log);
            }
        }
    }

    // Секреты и спутники сработавших рецептов → блоки PortablePreRun.bat.
    private static void WriteRecipeExtras(AppProfile profile, string portableRoot, ISet<string> confirmed, Action<string> log)
    {
        foreach (var recipe in RecipeStore.All.Where(r => confirmed.Contains(r.Id)))
        {
            var secrets = SecretWipeLines(recipe, profile);
            if (secrets.Count > 0)
            {
                UpsertPreRunBlock(portableRoot, $"cpl-secrets {recipe.Id}", secrets, log);
                log($"{recipe.Name}: сессия аккаунта в пакете не живёт — Run.bat стирает её перед запуском ({string.Join(", ", recipe.Secrets.Select(x => x.Why))}).");
            }

            foreach (var req in recipe.Requires)
            {
                UpsertPreRunBlock(portableRoot, $"cpl-requires {req.Id}", RequirementLines(req), log);
                log($"{recipe.Name}: нужен {req.Name} ({req.Why}) — Run.bat проверит и запустит его с игрового диска.");
            }
        }
    }

    // rd/del только того, что лежит ВНУТРИ папок, которые пакет и так держит у себя (ссылки):
    // стирать живой профиль оператора мимо пакета линкер не вправе.
    internal static List<string> SecretWipeLines(LauncherRecipe recipe, AppProfile profile)
    {
        var sources = profile.AllLinks().Select(l => ProgramFootprint.Norm(Environment.ExpandEnvironmentVariables(l.Source))).ToList();
        var lines = new List<string>();
        foreach (var secret in recipe.Secrets.Where(x => RecipeStore.IsSafeSecretPath(x.Path)))
        {
            var expanded = ProgramFootprint.Norm(Environment.ExpandEnvironmentVariables(secret.Path));
            if (!sources.Any(src => ProgramFootprint.IsUnder(expanded, src) && !expanded.Equals(src, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var path = secret.Path.Trim();
            lines.Add($"if exist \"{path}\\\" rd /s /q \"{path}\" 2>nul");
            lines.Add($"if exist \"{path}\" del /f /q \"{path}\" 2>nul");
        }

        if (lines.Count == 0)
        {
            return lines;
        }

        // Только в части, которая запускает программу: ClientUp при загрузке (machine) не трогает.
        lines.Insert(0, $"if /i \"%CPL_PHASE%\"==\"machine\" goto :cpl_sec_{Label(recipe.Id)}_done");
        lines.Insert(0, "rem Account session must not live in a shared club package: wiped before every start.");
        lines.Add($":cpl_sec_{Label(recipe.Id)}_done");
        return lines;
    }

    // Спутник: уже работает (процесс/служба) — ничего; иначе ищем запускатель на игровых дисках
    // (сначала диск самого пакета) и стартуем свёрнутым. Нужен админ — только машинная часть.
    internal static List<string> RequirementLines(RecipeRequirement req)
    {
        var label = Label(req.Id);
        var lines = new List<string>
        {
            $"rem Requirement {req.Id}: {req.Why}",
            $"if /i \"%CPL_PHASE%\"==\"user\" goto :cpl_req_{label}_done"
        };
        if (!string.IsNullOrWhiteSpace(req.Service))
        {
            lines.Add($"sc query \"{req.Service}\" 2>nul | find \"RUNNING\" >nul && goto :cpl_req_{label}_done");
        }

        if (!string.IsNullOrWhiteSpace(req.Process))
        {
            lines.Add($"tasklist /fi \"imagename eq {req.Process}\" 2>nul | find /i \"{req.Process}\" >nul && goto :cpl_req_{label}_done");
        }

        if (req.Start.Count > 0)
        {
            var drives = string.Join(" ", new[] { "%~d0" }.Concat(GameDiskRoots).Select(d => $"\"{d}\""));
            var list = string.Join(" ", req.Start.Select(x => $"\"{x}\""));
            lines.Add("set \"CPL_REQ=\"");
            lines.Add($"for %%r in ({drives}) do for %%s in ({list}) do if not defined CPL_REQ if exist \"%%~r\\%%~s\" set \"CPL_REQ=%%~r\\%%~s\"");
            lines.Add($"if defined CPL_REQ (start \"{req.Name}\" /min /d \"%CPL_REQ%\\..\" cmd /c \"%CPL_REQ%\") else echo   [!] {req.Name} не найден на игровом диске. {req.Hint}");
        }
        else if (!string.IsNullOrWhiteSpace(req.Hint))
        {
            lines.Add($"echo   [!] {req.Name} не запущен. {req.Hint}");
        }

        lines.Add($":cpl_req_{label}_done");
        return lines;
    }

    private static string Label(string id) => new(id.Where(char.IsLetterOrDigit).ToArray());

    // Разведка незнакомой программы во время сборки: папки, которых нет в списке (LocalLow,
    // Вендор\Продукт, Документы), ветки реестра по ссылкам на папку, протоколы, правила файрвола.
    // Для встроенных лаунчеров молчит — у них свой рецепт.
    private static FootprintReport? ExploreForBuild(string appName, List<string> paths, Action<string> log)
    {
        var main = paths.FirstOrDefault(Directory.Exists);
        if (main is null)
        {
            return null;
        }

        try
        {
            return ProgramFootprint.Analyze(main, appName, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log($"Разведка не удалась ({ex.Message}) — собираю по имени, как раньше.");
            return null;
        }
    }

    // Разведка добавляет своё, если программу не узнало ни одно правило, или узнали только
    // рецепты, чей режим ещё не проверен откатом (их список папок — гипотеза).
    internal static bool TrustFootprint(ISet<string> confirmed) =>
        confirmed.All(id => RecipeStore.Get(id) is { } r && !CodeAppliedRecipes.Contains(r.Id) && r.Verified?.Mode is null);

    private static void AddFootprintFolders(AppProfile profile, List<string> paths, FootprintReport? report, Action<string> log)
    {
        if (report is null)
        {
            return;
        }

        foreach (var folder in report.Folders.Where(f => f.Take))
        {
            if (paths.Any(p => ProgramFootprint.IsUnder(folder.Path, p)) || IsTemporaryInstallerFolder(folder.Path))
            {
                continue;
            }

            log($"Разведка: + {folder.Path} — {folder.Why}");
            AddKnownDirectoryLink(profile, folder.Path, log);
            paths.Add(folder.Path);
        }

        foreach (var skipped in report.Skipped)
        {
            log($"Разведка: пропущено {skipped.Path} — {skipped.Why}");
        }
    }

    private static void ApplyFootprintRegistry(AppProfile profile, string portableRoot, FootprintReport? report, ISet<string> confirmed, Action<string> log)
    {
        if (report is null)
        {
            return;
        }

        // Своё у встроенного лаунчера описывает его рецепт/правило — разведка только для незнакомых
        // и для рецептов-гипотез (не проверены на откате): там она страхует рецепт.
        if (TrustFootprint(confirmed))
        {
            var exported = ReadExportedKeys(profile);
            foreach (var finding in report.Registry.Concat(report.Protocols).Where(f => f.Take))
            {
                if (exported.Any(k => GameSync.KeyCoveredBy(finding.Path, k)) || IsForeignLauncherKey(finding.Path, confirmed, log))
                {
                    continue;
                }

                log($"Разведка: реестр {finding.Path} — {finding.Why}");
                ExportRegistryKey(profile, portableRoot, finding.Path, log);
            }
        }

        if (report.FirewallRules.Count > 0)
        {
            UpsertPreRunBlock(portableRoot, "cpl-firewall", ProgramFootprint.FirewallPreRunLines(report.FirewallRules, profile.Name), log);
            log($"Файрвол: {report.FirewallRules.Count} разрешений программы вернутся на клиенте (иначе окно «Разрешить доступ?» на каждом ПК).");
        }
    }

    private static List<string> ReadExportedKeys(AppProfile profile)
    {
        var keys = new List<string>();
        foreach (var file in profile.RegistryFiles)
        {
            try
            {
                var text = File.ReadAllText(PathTokens.Expand(file, profile));
                keys.AddRange(LearnedGames.ParseReg(text).Select(b => b.Key));
            }
            catch
            {
                // нет файла — нечего сравнивать
            }
        }

        return keys;
    }
}

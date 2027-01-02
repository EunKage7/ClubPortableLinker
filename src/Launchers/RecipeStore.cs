using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

/// <summary>Загрузка и проверка рецептов лаунчеров (recipes/&lt;id&gt;.json).</summary>
/// <remarks>
/// Встроенные рецепты вшиты в exe ресурсами (exe самодостаточен: потеряли папку — всё работает).
/// Оператор может положить свой рецепт в папку «recipes» рядом с exe: тот же Id перекрывает
/// встроенный, журнал об этом пишет. Битый или опасный файл не роняет линкер — он пропускается
/// с причиной, остальные рецепты работают.
/// </remarks>
public static class RecipeStore
{
    public const string DirectoryName = "recipes";
    public const int CurrentSchemaVersion = 2;
    private const string ResourcePrefix = "ClubPortableLinker.recipes.";

    public static readonly string[] Modes = ["none", "reg", "full"];

    // Обработчики того, что в данные не ложится. Реализации — RecipeHooks.cs.
    public static HashSet<string> KnownHooks => RecipeHooks.Names;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static volatile Lazy<IReadOnlyList<LauncherRecipe>> Cache = new(() => Load(null));
    private static readonly Lazy<IReadOnlyList<LauncherRecipe>> BuiltInCache = new(() => Load(null, operatorRoot: "", includeOperator: false));

    /// <summary>Только вшитые в exe рецепты, без файлов оператора.</summary>
    public static IReadOnlyList<LauncherRecipe> BuiltIn => BuiltInCache.Value;

    /// <summary>Все рецепты (встроенные + перекрытые оператором), загружаются один раз.</summary>
    public static IReadOnlyList<LauncherRecipe> All => Cache.Value;

    /// <summary>Перечитать рецепты: линкер только что выучил программу, перезапуск не нужен.</summary>
    public static void Reload() => Cache = new(() => Load(null));

    public static LauncherRecipe? Get(string id) =>
        All.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Рецепт по имени платформы (как его пишут сканеры игр и каталог).</summary>
    public static LauncherRecipe? ByName(string name) =>
        All.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Рецепт, который обязан быть вшит в exe. Нет его — сборка exe битая, молчать нельзя.</summary>
    public static LauncherRecipe Require(string id) =>
        Get(id) ?? throw new InvalidOperationException($"Нет рецепта «{id}» — exe собран без recipes\\{id}.json, пересоберите линкер.");

    public static string OperatorRoot => Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
        DirectoryName);

    public static IReadOnlyList<LauncherRecipe> Load(Action<string>? log, string? operatorRoot = null, bool includeOperator = true)
    {
        var byId = new Dictionary<string, LauncherRecipe>(StringComparer.OrdinalIgnoreCase);

        foreach (var (file, text) in BuiltInFiles())
        {
            var recipe = Parse(file, text, builtIn: true, log);
            if (recipe is null)
            {
                continue;
            }

            if (!byId.TryAdd(recipe.Id, recipe))
            {
                log?.Invoke($"Рецепт {file} пропущен: Id «{recipe.Id}» уже занят.");
            }
        }

        string root = "";
        try { root = includeOperator ? operatorRoot ?? OperatorRoot : ""; }
        catch { /* нет пути к exe — работаем на встроенных */ }

        if (root.Length > 0 && Directory.Exists(root))
        {
            var seenOperator = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string text;
                try { text = File.ReadAllText(path); }
                catch (Exception ex)
                {
                    log?.Invoke($"Рецепт {Path.GetFileName(path)} пропущен (не читается): {ex.Message}");
                    continue;
                }

                var recipe = Parse(path, text, builtIn: false, log);
                if (recipe is null)
                {
                    continue;
                }

                if (!seenOperator.Add(recipe.Id))
                {
                    log?.Invoke($"Рецепт {Path.GetFileName(path)} пропущен: Id «{recipe.Id}» уже занят.");
                    continue;
                }

                if (byId.ContainsKey(recipe.Id))
                {
                    log?.Invoke($"Рецепт «{recipe.Id}» перекрыт файлом оператора: {path}");
                }

                byId[recipe.Id] = recipe;
            }
        }

        // Порядок стабильный — по Id, чтобы журнал и тесты не плавали.
        return [.. byId.Values.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Разобрать и проверить один рецепт. null — рецепт отклонён (причина в журнале).</summary>
    public static LauncherRecipe? Parse(string file, string text, bool builtIn, Action<string>? log)
    {
        var name = Path.GetFileName(file);
        LauncherRecipe? recipe;
        try
        {
            recipe = JsonSerializer.Deserialize<LauncherRecipe>(text, JsonOptions);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Рецепт {name} пропущен (не читается): {ex.Message}");
            return null;
        }

        if (recipe is null)
        {
            log?.Invoke($"Рецепт {name} пропущен: пустой файл.");
            return null;
        }

        recipe.SourceFile = file;
        recipe.BuiltIn = builtIn;

        var errors = Validate(recipe, Path.GetFileNameWithoutExtension(file));
        if (errors.Count > 0)
        {
            log?.Invoke($"Рецепт {name} пропущен: {string.Join("; ", errors)}");
            return null;
        }

        foreach (var hook in Hooks(recipe).Where(h => !KnownHooks.Contains(h)))
        {
            // Не отказ: рецепт работает, выключена только функция с этим хуком.
            log?.Invoke($"Рецепт {recipe.Id}: хук «{hook}» не найден, обновите линкер.");
        }

        if (recipe.Library?.Script is { Length: > 0 } && !builtIn)
        {
            // Скрипт исполняется на КАЖДОМ старте пакета — подложить свой .ps1 через папку
            // рядом с exe нельзя. Остальные поля библиотеки рецепт оператора задаёт сам.
            log?.Invoke($"Рецепт {recipe.Id}: Library.Script разрешён только встроенным рецептам — поле проигнорировано.");
            recipe.Library.Script = null;
        }

        if (recipe.Credentials.Count > 0 && !builtIn)
        {
            // Иначе рецепт со стороны назвал бы чужую запись (Git, почта) и унёс её в пакет.
            log?.Invoke($"Рецепт {recipe.Id}: Credentials разрешены только встроенным рецептам — поле проигнорировано.");
            recipe.Credentials = [];
        }

        return recipe;
    }

    /// <summary>Проверки, без которых рецепт опасен или бессмыслен. Пустой список — рецепт годен.</summary>
    public static List<string> Validate(LauncherRecipe recipe, string? fileId)
    {
        var errors = new List<string>();
        if (recipe.SchemaVersion != CurrentSchemaVersion)
        {
            errors.Add($"SchemaVersion {recipe.SchemaVersion}, нужен {CurrentSchemaVersion}");
            return errors;
        }

        if (!Regex.IsMatch(recipe.Id ?? "", "^[a-z0-9][a-z0-9-]*$"))
        {
            errors.Add($"Id «{recipe.Id}» — нужны строчные латинские буквы, цифры и дефис");
        }
        else if (fileId is not null && !(recipe.Id ?? "").Equals(fileId, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Id «{recipe.Id}» не совпадает с именем файла «{fileId}»");
        }

        if (string.IsNullOrWhiteSpace(recipe.Name))
        {
            errors.Add("нет Name");
        }

        if (!Modes.Contains(recipe.Mode))
        {
            errors.Add($"Mode «{recipe.Mode}» — допустимо none, reg, full");
        }

        if (recipe.AllowedModes.Count > 0 && !recipe.AllowedModes.Contains(recipe.Mode))
        {
            errors.Add($"Mode «{recipe.Mode}» нет в AllowedModes");
        }

        foreach (var mode in recipe.AllowedModes.Where(m => !Modes.Contains(m)))
        {
            errors.Add($"AllowedModes: «{mode}» — допустимо none, reg, full");
        }

        foreach (var match in recipe.Detect.Match.Concat(recipe.Detect.Exclude))
        {
            if (!RecipeDetector.KnownOn.Contains(match.On))
            {
                errors.Add($"Detect: On «{match.On}» — допустимо {string.Join(", ", RecipeDetector.KnownOn)}");
            }

            if (!RecipeDetector.KnownKinds.Contains(match.Kind))
            {
                errors.Add($"Detect: Kind «{match.Kind}» — допустимо {string.Join(", ", RecipeDetector.KnownKinds)}");
            }
        }

        if (recipe.Library?.Script is { Length: > 0 } script &&
            !Regex.IsMatch(script, @"^Library-[A-Za-z0-9]+\.ps1$"))
        {
            errors.Add($"Library.Script «{script}» — имя вида Library-<Имя>.ps1");
        }

        foreach (var prefix in recipe.Registry.Owns.Prefixes.Where(IsTooBroadPrefix))
        {
            errors.Add($"Owns.Prefixes: «{prefix}» слишком широкий — нужна своя ветка вендора (SOFTWARE\\<Вендор>)");
        }

        // Безопасность: всё, что уйдёт в .reg и импортируется под админом, обязано лежать под
        // собственными ветками рецепта. Иначе чужой/подложенный рецепт писал бы куда угодно.
        var writes = recipe.Registry.Export
            .Concat(recipe.Games?.Write.Where(w => string.IsNullOrWhiteSpace(w.File)).Select(w => w.Key) ?? []);
        foreach (var key in writes)
        {
            if (!IsOwnedKey(recipe, key))
            {
                errors.Add($"ключ «{key}» не лежит под Registry.Owns.Prefixes");
            }
        }

        if (recipe.Games is { } games)
        {
            errors.AddRange(ValidateGames(recipe, games));
        }

        // Секреты стираются rd /s на каждом старте: только конкретная папка внутри профиля
        // программы, без переменных cmd, кавычек и выхода наверх («..»).
        foreach (var secret in recipe.Secrets)
        {
            if (!IsSafeSecretPath(secret.Path))
            {
                errors.Add($"Secrets: путь «{secret.Path}» — нужен %APPDATA%/%LOCALAPPDATA%\\<программа>\\<папка>, без .. и спецсимволов");
            }
        }

        // То же для файлов: PreRun правит их на каждом старте, значит только в папках лаунчера.
        var files = (recipe.Library?.Files ?? [])
            .Concat(recipe.Games?.Write.Select(w => w.File ?? "").Where(f => f.Length > 0) ?? []);
        foreach (var file in files)
        {
            if (!IsOwnedFile(recipe, file))
            {
                errors.Add($"файл «{file}» не лежит в Registry.Owns.Folders");
            }
        }

        return errors;
    }

    // Секция Games: корни реестра игр тоже уходят в пакет (--sync-games берёт подключи целиком),
    // поэтому они под тем же правилом Owns, что и Export.
    private static IEnumerable<string> ValidateGames(LauncherRecipe recipe, RecipeGames games)
    {
        if (!RecipeGameScanner.Discoveries.Contains(games.Discovery, StringComparer.OrdinalIgnoreCase))
        {
            yield return $"Games.Discovery «{games.Discovery}» — допустимо {string.Join(", ", RecipeGameScanner.Discoveries)}";
        }

        if (games.Discovery.Equals("registry", StringComparison.OrdinalIgnoreCase))
        {
            var roots = games.Registry?.AllRoots.ToList() ?? [];
            if (roots.Count == 0)
            {
                yield return "Games.Discovery = registry, но нет Games.Registry.Root/Roots";
            }

            foreach (var root in roots.Where(root => !IsOwnedKey(recipe, root)))
            {
                yield return $"Games.Registry: корень «{root}» не лежит под Registry.Owns.Prefixes";
            }
        }

        if (games.Discovery.Equals("files", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(games.Files?.Dir) || string.IsNullOrWhiteSpace(games.Files?.Pattern)))
        {
            yield return "Games.Discovery = files, но нет Games.Files.Dir/Pattern";
        }

        // json и ini в схеме есть, но не исполняются: такой рецепт годен, просто вписывать не умеем.
        foreach (var write in games.Write.Where(w => w.File is { Length: > 0 } && string.Equals(w.Format, "xml", StringComparison.OrdinalIgnoreCase)))
        {
            if (GameFileWriter.Problem(write) is { } problem)
            {
                yield return "Games.Write: " + problem;
            }
        }

        foreach (var key in games.Registry?.ConfirmKeys ?? [])
        {
            if (GameWriteGuard.CheckCapture(recipe, key.Replace("{id}", "0", StringComparison.OrdinalIgnoreCase)) is not null)
            {
                yield return $"Games.Registry.ConfirmKeys: «{key}» — только свои ветки или одна запись Uninstall";
            }
        }

        foreach (var name in games.OnDisk?.HookValues ?? [])
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Contains('"'))
            {
                yield return $"Games.OnDisk.HookValues: недопустимое имя «{name}»";
            }
        }
    }

    internal static bool IsSafeSecretPath(string path)
    {
        var p = (path ?? "").Trim();
        var m = Regex.Match(p, @"^%(APPDATA|LOCALAPPDATA)%\\(?<rest>.+)$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return false;
        }

        var rest = m.Groups["rest"].Value;
        return rest.Split('\\').Length >= 2
            && !rest.Contains("..")
            && rest.IndexOfAny(['%', '"', '&', '|', '<', '>', '^', '!', '*', '?']) < 0;
    }

    /// <summary>Лежит ли файл (как записан в рецепте, с %ПЕРЕМЕННЫМИ%) внутри папок лаунчера.</summary>
    public static bool IsOwnedFile(LauncherRecipe recipe, string file)
    {
        var normalized = NormalizePath(file);
        if (normalized.Length == 0 || normalized.Contains(@"\..\") || normalized.EndsWith(@"\.."))
        {
            return false;
        }

        return recipe.Registry.Owns.Folders
            .Select(NormalizePath)
            .Where(folder => folder.Length > 0)
            .Any(folder => normalized.StartsWith(folder + @"\", StringComparison.OrdinalIgnoreCase));
    }

    // Сравниваем как записано (до раскрытия переменных): рецепт одинаков на любом ПК.
    private static string NormalizePath(string path) =>
        (path ?? "").Trim().Replace('/', '\\').TrimEnd('\\');

    /// <summary>Лежит ли полный ключ (HKEY_…\…) под вендорными ветками рецепта.</summary>
    public static bool IsOwnedKey(LauncherRecipe recipe, string key)
    {
        var normalized = (key ?? "").Trim().TrimEnd('\\');
        return recipe.Registry.Owns.Prefixes.Any(prefix => KeyUnderPrefix(normalized, prefix));
    }

    // Ветка вендора — ровно «SOFTWARE\<Вендор>[\…]», и не системная: иначе рецепт объявил бы
    // своими полреестра (Classes, Microsoft, Policies) и протащил их в .reg под админом.
    private static readonly string[] SystemVendors = ["Microsoft", "Classes", "Policies", "WOW6432Node", "Clients", "RegisteredApplications", "Wow6432Node"];

    internal static bool IsTooBroadPrefix(string prefix)
    {
        var parts = (prefix ?? "").Trim().Trim('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2
            || !parts[0].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)
            || (SystemVendors.Contains(parts[1], StringComparer.OrdinalIgnoreCase) && !IsNarrowSystemEntry(parts));
    }

    // Под системными ветками программе принадлежат ровно три вида записей, и только поштучно:
    // свой протокол (Classes\<схема>: roblox-player, discord), своя запись «Установка и удаление»
    // и свой App Paths\<exe>. Обработчики типов файлов (exefile, *, Directory…) — никогда: это
    // перехват запуска чего угодно (PackageTrust их тоже режет при экспорте).
    internal static readonly string[] SystemClasses =
    [
        "*", "CLSID", "Interface", "TypeLib", "AppID", "Directory", "Folder", "Drive", "AllFilesystemObjects",
        "DesktopBackground", "exefile", "batfile", "cmdfile", "comfile", "piffile", "scrfile", "htafile", "lnkfile",
        "http", "https", "ftp", "file", "mailto", "magnet", "ms-settings", "Applications", "SystemFileAssociations", "Unknown"
    ];

    internal static bool IsNarrowSystemEntry(string[] parts)
    {
        if (parts.Length == 3 && parts[1].Equals("Classes", StringComparison.OrdinalIgnoreCase))
        {
            var scheme = parts[2];
            return !scheme.StartsWith('.') && !scheme.StartsWith('{') && !scheme.Contains('*') &&
                   !SystemClasses.Contains(scheme, StringComparer.OrdinalIgnoreCase);
        }

        return parts.Length == 6
               && parts[1].Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
               && parts[2].Equals("Windows", StringComparison.OrdinalIgnoreCase)
               && parts[3].Equals("CurrentVersion", StringComparison.OrdinalIgnoreCase)
               && (parts[4].Equals("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                   (parts[4].Equals("App Paths", StringComparison.OrdinalIgnoreCase) && parts[5].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool KeyUnderPrefix(string key, string prefix)
    {
        prefix = prefix.Trim().Trim('\\');
        if (prefix.Length == 0 || !prefix.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var roots = new[]
        {
            @"HKEY_CURRENT_USER\" + prefix,
            @"HKEY_LOCAL_MACHINE\" + prefix,
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + prefix[@"SOFTWARE\".Length..]
        };

        // Ровно ветка или её подключ: «SOFTWARE\Ubisoft» не должен покрывать «SOFTWARE\UbisoftEvil».
        return roots.Any(root =>
            key.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> Hooks(LauncherRecipe recipe)
    {
        if (recipe.Games?.OnDisk?.IdHook is { Length: > 0 } idHook) { yield return idHook; }
        if (recipe.Games?.Registry?.Hook is { Length: > 0 } regHook) { yield return regHook; }
    }

    /// <summary>Текст встроенного файла рядом с рецептами (скрипт библиотеки). null — не вшит.</summary>
    public static string? BuiltInText(string fileName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourcePrefix + fileName);
        if (stream is null)
        {
            return null;
        }

        // StreamReader съедает BOM: в пакет скрипт пишется заново со своим BOM.
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static IEnumerable<(string File, string Text)> BuiltInFiles()
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) &&
                                 n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            var file = resource[ResourcePrefix.Length..];
            yield return (file, BuiltInText(file) ?? "");
        }
    }
}

using System.Text.Json;

namespace ClubPortableLinker;

// Игры лаунчера по его рецепту (секция Games в recipes/<id>.json) — вместо отдельного метода
// на каждую платформу в PlatformGameScanner/DiskGameScanner.
//
// Два вопроса, оба — по данным рецепта:
//   • что лаунчер САМ помнит об установленных играх (Discovery: registry — подключи веток
//     реестра, files — манифесты в папке лаунчера);
//   • что это за игра, если смотреть на её папку на диске (OnDisk: файл-маркер + хук,
//     который достаёт номер), и что прописать, чтобы лаунчер её увидел (Write + хук).
//
// Новая платформа с понятной схемой (номер — подключ, путь — значение) добавляется рецептом
// без новой версии exe. Всё, что идёт в .reg, проходит GameWriteGuard.
public static class RecipeGameScanner
{
    public static readonly string[] Discoveries = ["registry", "files", "disk-scan", "none"];

    /// <summary>Рецепты, по которым ищутся игры (встроенные + оператора), в стабильном порядке.</summary>
    public static IEnumerable<LauncherRecipe> GameRecipes(IEnumerable<LauncherRecipe>? recipes = null) =>
        (recipes ?? RecipeStore.All).Where(r => r.Games is not null);

    // ── Что помнит лаунчер ───────────────────────────────────────────────────────

    public static IReadOnlyList<InstalledGame> ScanInstalled(
        LauncherRecipe recipe, IRegistryView registry, Action<string>? log = null)
    {
        var games = recipe.Games;
        if (games is null)
        {
            return [];
        }

        return games.Discovery.ToLowerInvariant() switch
        {
            "registry" when games.Registry is not null => ScanRegistry(recipe, games.Registry, registry, log),
            "files" when games.Files is not null => ScanFiles(recipe, games.Files),
            // disk-scan: лаунчер сам находит игры на дисках, перечислять нечего.
            // none: лаунчер игр не ставит.
            _ => []
        };
    }

    private static IReadOnlyList<InstalledGame> ScanRegistry(
        LauncherRecipe recipe, RecipeGamesRegistry spec, IRegistryView registry, Action<string>? log)
    {
        var found = new List<InstalledGame>();
        Dictionary<string, RecipeHooks.UninstallEntry>? uninstallCache = null;
        var hookKnown = spec.Hook is not { Length: > 0 } hook || RecipeHooks.Names.Contains(hook);

        foreach (var root in spec.AllRoots)
        {
            foreach (var subkey in registry.SubKeyNames(root))
            {
                if (spec.SkipSubkeys.Contains(subkey, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = $@"{root}\{subkey}";
                string? dir = null;
                foreach (var valueName in spec.AllInstallDirValues)
                {
                    if (registry.Value(key, valueName) is string text && !string.IsNullOrWhiteSpace(text))
                    {
                        dir = text;
                        break;
                    }
                }

                var game = new RecipeHooks.RegistryGame(
                    subkey,
                    string.IsNullOrWhiteSpace(dir) ? null : dir,
                    [key],
                    spec.Source ?? "реестр " + recipe.Name);

                if (spec.Hook is { Length: > 0 } && hookKnown)
                {
                    game = RecipeHooks.Enrich(spec.Hook, game, registry, ref uninstallCache);
                }

                var installDir = NormalizeDir(game.InstallDir);
                if (spec.RequireInstallDir && installDir is null)
                {
                    continue;
                }

                var keys = new List<string>();
                foreach (var captured in game.Keys)
                {
                    if (GameWriteGuard.CheckCapture(recipe, captured) is { } reason)
                    {
                        log?.Invoke($"Игры {recipe.Name}: {reason} — в пакет не беру.");
                        continue;
                    }

                    keys.Add(captured);
                }

                found.Add(new InstalledGame(
                    recipe.Name,
                    GameName(spec, subkey, installDir, key, registry),
                    installDir,
                    keys,
                    game.Source,
                    recipe.Id));
            }
        }

        return found;
    }

    private static string GameName(RecipeGamesRegistry spec, string subkey, string? dir, string key, IRegistryView registry)
    {
        var fallback = (spec.NameFallback ?? "{id}").Replace("{id}", subkey, StringComparison.OrdinalIgnoreCase);
        var mode = spec.Name ?? "subkey";

        if (mode.Equals("folder", StringComparison.OrdinalIgnoreCase))
        {
            return dir is null ? fallback : FolderName(dir, fallback);
        }

        if (mode.StartsWith("value:", StringComparison.OrdinalIgnoreCase))
        {
            return registry.Value(key, mode["value:".Length..]) is string name && !string.IsNullOrWhiteSpace(name)
                ? name
                : fallback;
        }

        return subkey;
    }

    private static IReadOnlyList<InstalledGame> ScanFiles(LauncherRecipe recipe, RecipeGamesFiles spec)
    {
        var found = new List<InstalledGame>();
        var dir = Environment.ExpandEnvironmentVariables(spec.Dir ?? "");
        if (dir.Length == 0 || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(spec.Pattern))
        {
            return found;
        }

        // JSON-манифесты (Epic .item) и xml-настройки со списком игр (Wargaming, Lesta). Другой формат — не выдумываем.
        var xml = string.Equals(spec.Format, "xml", StringComparison.OrdinalIgnoreCase);
        if (!xml && !string.Equals(spec.Format ?? "json", "json", StringComparison.OrdinalIgnoreCase))
        {
            return found;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, spec.Pattern).ToList();
        }
        catch
        {
            return found;
        }

        foreach (var file in files)
        {
            try
            {
                if (xml)
                {
                    var settings = new System.Xml.XmlDocument { XmlResolver = null };
                    settings.LoadXml(File.ReadAllText(file));
                    foreach (System.Xml.XmlNode node in settings.SelectNodes(spec.InstallDirKey ?? "/none")!)
                    {
                        if (NormalizeDir(node.InnerText.Trim()) is { } dirInFile)
                        {
                            found.Add(new InstalledGame(recipe.Name, FolderName(dirInFile, dirInFile), dirInFile, [], Path.GetFileName(file), recipe.Id));
                        }
                    }

                    continue;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var name = spec.NameKey is { Length: > 0 } nk && root.TryGetProperty(nk, out var n) ? n.GetString() : null;
                var installDir = spec.InstallDirKey is { Length: > 0 } ik && root.TryGetProperty(ik, out var i) ? i.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                found.Add(new InstalledGame(
                    recipe.Name,
                    name!,
                    string.IsNullOrWhiteSpace(installDir) ? null : installDir!.TrimEnd('\\'),
                    [],   // реестр не нужен: путь живёт в манифесте, манифест уезжает с папкой лаунчера
                    "манифест " + Path.GetFileName(file),
                    recipe.Id));
            }
            catch
            {
                // битый манифест — не повод падать
            }
        }

        return found;
    }

    // ── Что это за папка на диске ────────────────────────────────────────────────

    public static DiscoveredGame? Identify(
        string folder, IEnumerable<LauncherRecipe>? recipes = null, IRegistryView? registry = null, Action<string>? log = null)
    {
        registry ??= WindowsRegistryView.Instance;
        var all = (recipes ?? RecipeStore.All).ToList();

        foreach (var recipe in GameRecipes(all))
        {
            var onDisk = recipe.Games!.OnDisk;
            if (onDisk?.Marker is not { Length: > 0 } marker)
            {
                continue;
            }

            // В рецепте маркер пишется через «\» (__Installer\installerdata.xml).
            var markerPath = Path.Combine(folder, marker.Replace('\\', Path.DirectorySeparatorChar));
            if (!File.Exists(markerPath) && !Directory.Exists(markerPath))
            {
                continue;
            }

            if (onDisk.MarkerContains is { Length: > 0 } text && !FileContains(markerPath, text))
            {
                continue;
            }

            RecipeHooks.Identity? identity = null;
            if (onDisk.IdHook is { Length: > 0 } hook && RecipeHooks.Names.Contains(hook))
            {
                identity = RecipeHooks.Identify(hook, folder, recipe, registry);
                if (identity is null)
                {
                    continue;   // маркер есть, но файл нечитаем (как раньше: такую папку не опознаём)
                }
            }

            var name = identity?.Name ?? FolderName(folder, folder);
            var id = identity?.Id;
            var plan = new List<RegistryValue>();

            plan.AddRange(PlanFromTemplates(recipe, folder, id, name, log));

            foreach (var value in identity?.HookPlan ?? [])
            {
                if (GameWriteGuard.CheckHook(recipe, value, all) is { } reason)
                {
                    log?.Invoke($"  {name}: {reason} — не прописываю.");
                    continue;
                }

                plan.Add(value);
            }

            return new DiscoveredGame(
                recipe.Name,
                name.Trim(),
                folder,
                id,
                identity?.Evidence ?? marker,
                plan,
                recipe.Id);
        }

        return null;
    }

    /// <summary>
    /// Записи реестра по шаблонам Games.Write: {id} — номер игры, {name} — имя, {dir} — папка в
    /// стиле пути лаунчера (Games.Registry.PathStyle). Каждая запись проверяется GameWriteGuard.
    /// Шаблон с {id} без известного номера пропускается: ветка с выдуманным номером хуже
    /// отсутствующей — в лаунчере появится установка-призрак.
    /// </summary>
    public static IReadOnlyList<RegistryValue> PlanFromTemplates(
        LauncherRecipe recipe, string folder, string? id, string name, Action<string>? log = null)
    {
        var plan = new List<RegistryValue>();
        var games = recipe.Games;
        if (games is null)
        {
            return plan;
        }

        // Номер и имя подставляются в ИМЯ ветки — «\» в них сменил бы ветку. Такие не пишем.
        if ((id?.Contains('\\') ?? false) || name.Contains('\\'))
        {
            log?.Invoke($"  {name}: номер или имя содержит «\\» — не прописываю.");
            return plan;
        }

        var dir = StyledDir(folder, games.Registry?.PathStyle);
        // Запись в файл лаунчера (File) — не реестр, её делает GameFileWriter.
        foreach (var write in games.Write.Where(w => string.IsNullOrWhiteSpace(w.File)))
        {
            if (id is null && (write.Key + write.Value + write.Data).Contains("{id}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = new RegistryValue(
                Fill(write.Key, id, name, dir),
                Fill(write.Value, id, name, dir),
                Fill(write.Data, id, name, dir));

            if (GameWriteGuard.CheckTemplate(recipe, value) is { } reason)
            {
                log?.Invoke($"  {name}: {reason} — не прописываю.");
                continue;
            }

            plan.Add(value);
        }

        return plan;
    }

    // Путь так, как его пишет сам лаунчер: Ubisoft — «D:/Games/X/» (с обратными слешами он игру
    // не подхватывает), Battle.net — «D:\Games\X».
    internal static string StyledDir(string folder, RecipePathStyle? style)
    {
        // Ровно как писали прежние сканеры: путь с диска не перекраиваем, только слеши и хвост.
        var path = style?.Slash is "/"
            ? folder.Replace('\\', '/').TrimEnd('/')
            : folder.TrimEnd('\\');
        var slash = style?.Slash is "/" ? "/" : "\\";
        return style?.Trailing == true ? path + slash : path;
    }

    private static string Fill(string template, string? id, string name, string dir) =>
        (template ?? "")
            .Replace("{id}", id ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", name, StringComparison.OrdinalIgnoreCase)
            .Replace("{dir}", dir, StringComparison.OrdinalIgnoreCase);

    // Папка, нечитаемый или неожиданно большой файл — не маркер.
    private static bool FileContains(string path, string text)
    {
        try
        {
            return new FileInfo(path) is { Exists: true, Length: < 4 * 1024 * 1024 }
                && File.ReadAllText(path).Contains(text, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // Путь из реестра — в обычный вид Windows: Ubisoft хранит его с прямыми слешами.
    private static string? NormalizeDir(string? dir) =>
        string.IsNullOrWhiteSpace(dir) ? null : dir.Replace('/', '\\').TrimEnd('\\');

    private static string FolderName(string dir, string fallback)
    {
        try
        {
            var leaf = new DirectoryInfo(dir).Name;
            return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
        }
        catch
        {
            return fallback;
        }
    }
}

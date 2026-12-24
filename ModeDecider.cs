using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace ClubPortableLinker;

// Вердикт ДО сборки: нужен ли линкер этому лаунчеру вообще и в каком режиме (2026-12-20).
//
// Режимы (recipes-schema v2, §1):
//   none — лаунчер сам находит игры по файлам на диске: хватит ярлыка и пути к библиотеке;
//   reg  — лаунчер в образе живёт, но про игру узнаёт из реестра или своего файла на C:
//          (Wargaming — preferences.xml), а это откатывается;
//   full — лаунчер (или то, без чего он не работает) живёт на C: и гибнет при откате.
//
// Mode в рецепте пишется для случая «лаунчер переживает откат» (стоит в образе клуба или на
// игровом диске). Стоит ли он в образе — знает только клуб, поэтому эффективный режим решается
// здесь, на ПК: папка на игровом диске / ответ «в образе» → режим рецепта; «не в образе» → full;
// папка на C: уже junction в пакет → «сейчас портабл», переход только советуем; не знаем → full
// с предупреждением (full работает в обоих случаях, а reg/none без образа ломаются молча).
//
// Откуда знания: сначала recipes/<id>.json (встроенные в exe + папка recipes\ рядом с exe,
// свой перекрывает встроенный), иначе — встроенная таблица ниже (то, что сейчас знают
// Is*/Add*Rules). Сами Is*/Add*Rules вердикт не трогает: сборка идёт по ним, как раньше.
public enum LauncherMode { None, Reg, Full }

public enum InImageAnswer { Unknown, Yes, No }

// Где на этом ПК лежит папка лаунчера — от этого зависит, переживёт ли он откат C:.
public enum LauncherPlacement { NotFound, GameDisk, SystemDrive, PortableLink }

public sealed record VerdictVariant(string Id, string Label, string? File, string? MinVersion, string? BelowVersion,
    string? RegistryKey, string? RegistryValue, string? RegistryEquals, LauncherMode? ModeOverride);

// Только то, что нужно вердикту. Полный загрузчик схемы v2 (Detect, Folders, Registry, Games…)
// — отдельная задача; когда он появится, этот читатель заменяется им без правок вердикта.
public sealed record LauncherRecipeInfo(
    string Id,
    string Name,
    IReadOnlyList<string> Aliases,
    LauncherMode Mode,
    string ModeReason,
    IReadOnlyList<LauncherMode> AllowedModes,
    bool Verified,
    string? ToVerify,
    IReadOnlyList<string> Exe,
    IReadOnlyList<string> InstallDirs,
    IReadOnlyList<VerdictVariant> Variants,
    string? LibraryKey,
    string? DiscoveryFallback,
    string Origin,
    // Программа целиком живёт в своей папке: пакет не нужен и без лаунчеров в образе, если папка
    // на игровом диске. Текст — что сделать вместо пакета. Пишется только после живой проверки.
    string? WithoutPackage = null);

public sealed class LauncherVerdict
{
    public required string Name { get; init; }
    public string? Id { get; init; }
    public KnownLauncher? Launcher { get; init; }
    public string? Folder { get; init; }
    public LauncherPlacement Placement { get; init; }
    public InImageAnswer InImage { get; init; }

    // Режим «если лаунчер переживает откат» — из рецепта или встроенной таблицы.
    public LauncherMode Recommended { get; init; }
    // Что делать на ЭТОМ ПК с учётом образа и того, где лежит папка.
    public LauncherMode Effective { get; init; }
    public required string Reason { get; init; }
    public required string Source { get; init; }
    public IReadOnlyList<LauncherMode> AllowedModes { get; init; } = [LauncherMode.Full];
    public bool Verified { get; init; }
    public string? ToVerify { get; init; }
    public string? VariantLabel { get; init; }
    public bool UnknownVersion { get; init; }
    public List<string> Warnings { get; } = [];
    public List<string> Advice { get; } = [];

    // none без проверки на откате выбирать молча нельзя: первый же клиент увидит пустую библиотеку.
    public bool NeedsConfirm => Effective == LauncherMode.None && !Verified;
    public bool IsPortableNow => Placement == LauncherPlacement.PortableLink;

    public string IfInImage => $"в образе — {ModeDecider.Label(Recommended)}" + (Verified ? "" : " (гипотеза, не проверено на откате)");
    // Программа живёт в одной папке: от образа ничего не зависит.
    public bool SelfContained { get; init; }
    public string IfNotInImage => SelfContained
        ? "не в образе — не нужен (программа целиком в своей папке на игровом диске)"
        : Recommended == LauncherMode.Full || AllowedModes.Contains(LauncherMode.Full)
        ? $"не в образе — {ModeDecider.Label(LauncherMode.Full)} (лаунчер живёт на C: и гибнет при откате — нужен портабл)"
        : $"не в образе — {ModeDecider.Label(Recommended)} (рецепт не разрешает full)";

    // Короткая подпись для колонки GUI.
    public string Pill => IsPortableNow
        ? "сейчас портабл"
        : ModeDecider.Label(Effective) + (Verified || Effective == LauncherMode.Full ? "" : "?");
}

public static class ModeDecider
{
    public static string Label(LauncherMode mode) => mode switch
    {
        LauncherMode.None => "не нужен",
        LauncherMode.Reg => "только reg",
        _ => "полный"
    };

    internal static LauncherMode? ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none" => LauncherMode.None,
        "reg" => LauncherMode.Reg,
        "full" => LauncherMode.Full,
        _ => null
    };

    internal static InImageAnswer ParseInImage(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "yes" or "да" or "y" or "true" => InImageAnswer.Yes,
        "no" or "нет" or "n" or "false" => InImageAnswer.No,
        _ => InImageAnswer.Unknown
    };

    internal static string InImageText(InImageAnswer answer) => answer switch
    {
        InImageAnswer.Yes => "yes",
        InImageAnswer.No => "no",
        _ => "unknown"
    };

    // ---- Встроенная таблица: то, что линкер уже знает без рецепта. ----
    // Ключ — KnownLauncher.Name. Чего нет в таблице, но есть в каталоге, — full: у каталога есть
    // Is*-правило полной сборки. Пометка verified=false — режим не прогнан на откате.
    private sealed record Fallback(LauncherMode Mode, string Reason, bool Verified, LauncherMode[] Allowed);

    private static readonly Dictionary<string, Fallback> Fallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        // Проверено 20.12 на живой WoT: после отката WGC игру сам НЕ находит — список игр в
        // ProgramData\Wargaming.net\GameCenter\preferences.xml (на C:). Основное знание — recipes/wargaming.json.
        ["Wargaming Game Center"] = new(LauncherMode.Reg,
            "WGC сам игры на диске не ищет: помнит их в preferences.xml (ProgramData) и HKCU Uninstall — всё на C:, откатывается.",
            true, [LauncherMode.Reg, LauncherMode.Full]),
        ["Arena Breakout Infinite"] = new(LauncherMode.None,
            "Пакет откатан 18.12 как ненужный: лаунчер стоит вместе с игрой, своего на C: не держит. Античит игра ставит сама.",
            false, [LauncherMode.None, LauncherMode.Full]),
        ["Ubisoft Connect"] = new(LauncherMode.Reg,
            "Лаунчер в Program Files (x86), но про игру знает только из HKLM\\…\\Ubisoft\\Launcher\\Installs\\<id> — ветка откатывается.",
            false, [LauncherMode.Reg, LauncherMode.Full]),
        ["EA App"] = new(LauncherMode.Reg,
            "Лаунчер в Program Files, игры узнаёт из реестра (HKLM\\…\\EA Games\\<игра>, Install Dir) — ветка откатывается.",
            false, [LauncherMode.Reg, LauncherMode.Full]),
        ["Battle.net"] = new(LauncherMode.Reg,
            "Лаунчер в Program Files (x86), игры — из Uninstall-веток Blizzard и product.db в ProgramData — откатываются.",
            false, [LauncherMode.Reg, LauncherMode.Full]),
    };

    // ---- Рецепты ----

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,  // рецепт оператора вправе быть с комментариями
        AllowTrailingCommas = true
    };

    private static string RecipesFolder =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "recipes");

    // Встроенные (ресурсы exe) + папка recipes\ рядом с exe; свой с тем же Id перекрывает встроенный.
    // Файлы без SchemaVersion 2 пропускаются (старые манифесты первого формата), битые — с записью в log.
    public static IReadOnlyList<LauncherRecipeInfo> LoadRecipes(Action<string>? log = null, string? operatorFolder = null)
    {
        var byId = new Dictionary<string, LauncherRecipeInfo>(StringComparer.OrdinalIgnoreCase);
        var asm = typeof(ModeDecider).Assembly;
        foreach (var res in asm.GetManifestResourceNames()
                     .Where(n => n.StartsWith("ClubPortableLinker.recipes.", StringComparison.OrdinalIgnoreCase) &&
                                 n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var stream = asm.GetManifestResourceStream(res);
                if (stream is null)
                {
                    continue;
                }

                using var reader = new StreamReader(stream);
                var fileId = res["ClubPortableLinker.recipes.".Length..^".json".Length];
                // Встроенные старые манифесты (Epic/EA/BattleNet.json) молча пропускаем — это не рецепты v2.
                if (ParseRecipe(reader.ReadToEnd(), fileId, "встроенный", null) is { } r)
                {
                    byId[r.Id] = r;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"Встроенный рецепт {res}: не прочитан ({ex.Message}).");
            }
        }

        var folder = operatorFolder ?? RecipesFolder;
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var r = ParseRecipe(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file), file, log);
                        if (r is null)
                        {
                            continue;
                        }

                        if (byId.ContainsKey(r.Id))
                        {
                            log?.Invoke($"Рецепт «{r.Id}» из {file} перекрывает встроенный.");
                        }

                        byId[r.Id] = r;
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Рецепт {file} пропущен: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"Папка рецептов {folder} не читается: {ex.Message}");
        }

        return byId.Values.ToList();
    }

    // null = файл не рецепт v2 или битый (причина — в log, если он передан).
    internal static LauncherRecipeInfo? ParseRecipe(string json, string fileId, string origin, Action<string>? log)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            log?.Invoke($"Рецепт {origin}: битый JSON ({ex.Message}) — беру встроенное правило.");
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("SchemaVersion", out var ver) || ver.ValueKind != JsonValueKind.Number || ver.GetInt32() != 2)
            {
                log?.Invoke($"Рецепт {origin}: нет SchemaVersion 2 — пропущен.");
                return null;
            }

            var id = Str(root, "Id");
            if (string.IsNullOrWhiteSpace(id) || !string.Equals(id, fileId, StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"Рецепт {origin}: Id «{id}» не совпадает с именем файла «{fileId}» — пропущен.");
                return null;
            }

            var mode = ParseMode(Str(root, "Mode"));
            if (mode is null)
            {
                log?.Invoke($"Рецепт {origin}: Mode должен быть none|reg|full — пропущен.");
                return null;
            }

            var allowed = Strings(root, "AllowedModes").Select(ParseMode).OfType<LauncherMode>().Distinct().ToList();
            if (allowed.Count == 0)
            {
                allowed.Add(mode.Value);
            }

            if (!allowed.Contains(mode.Value))
            {
                log?.Invoke($"Рецепт {origin}: Mode {Str(root, "Mode")} не входит в AllowedModes — пропущен.");
                return null;
            }

            var verified = false;
            string? toVerify = null;
            if (root.TryGetProperty("Verified", out var v) && v.ValueKind == JsonValueKind.Object)
            {
                verified = v.TryGetProperty("Mode", out var vm) && vm.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                toVerify = Str(v, "ToVerify");
            }

            var exe = new List<string>();
            if (root.TryGetProperty("Launcher", out var launcher) && launcher.ValueKind == JsonValueKind.Object)
            {
                exe.AddRange(Strings(launcher, "Exe"));
            }

            var installDirs = new List<string>();
            if (root.TryGetProperty("Detect", out var detect) && detect.ValueKind == JsonValueKind.Object &&
                detect.TryGetProperty("Install", out var install) && install.ValueKind == JsonValueKind.Array)
            {
                installDirs.AddRange(install.EnumerateArray().Select(i => Str(i, "Dir")).OfType<string>());
            }

            var variants = new List<VerdictVariant>();
            if (root.TryGetProperty("Variants", out var vars) && vars.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in vars.EnumerateArray())
                {
                    string? file = null, min = null, below = null, regKey = null, regValue = null, regEquals = null;
                    if (item.TryGetProperty("When", out var when) && when.ValueKind == JsonValueKind.Object)
                    {
                        file = Str(when, "File");
                        if (when.TryGetProperty("FileVersion", out var fv) && fv.ValueKind == JsonValueKind.Object)
                        {
                            min = Str(fv, "Min");
                            below = Str(fv, "Below");
                        }

                        if (when.TryGetProperty("Registry", out var reg) && reg.ValueKind == JsonValueKind.Object)
                        {
                            regKey = Str(reg, "Key");
                            regValue = Str(reg, "Value");
                            regEquals = Str(reg, "Equals");
                        }
                    }

                    LauncherMode? overrideMode = null;
                    if (item.TryGetProperty("Override", out var ov) && ov.ValueKind == JsonValueKind.Object)
                    {
                        overrideMode = ParseMode(Str(ov, "Mode"));
                    }

                    variants.Add(new VerdictVariant(Str(item, "Id") ?? "", Str(item, "Label") ?? Str(item, "Id") ?? "",
                        file, min, below, regKey, regValue, regEquals, overrideMode));
                }
            }

            string? libraryKey = null;
            if (root.TryGetProperty("Library", out var lib) && lib.ValueKind == JsonValueKind.Object)
            {
                var files = Strings(lib, "Files").ToList();
                libraryKey = (files.Count > 0 ? files[0] + " → " : "") + (Str(lib, "Key") ?? "");
            }

            string? fallback = null;
            if (root.TryGetProperty("Games", out var games) && games.ValueKind == JsonValueKind.Object &&
                games.TryGetProperty("DiskScan", out var scan) && scan.ValueKind == JsonValueKind.Object)
            {
                fallback = Str(scan, "Fallback");
            }

            return new LauncherRecipeInfo(id, Str(root, "Name") ?? id, Strings(root, "Aliases").ToList(), mode.Value,
                Str(root, "ModeReason") ?? "", allowed, verified, toVerify, exe, installDirs, variants, libraryKey, fallback,
                origin, mode == LauncherMode.None && verified ? Str(root, "WithoutPackage") : null);
        }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static IEnumerable<string> Strings(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];

    // ---- Поиск лаунчера по тому, что ввёл оператор ----

    // Рецепт к записи каталога: по Id, затем по имени, затем по псевдониму.
    internal static LauncherRecipeInfo? RecipeFor(KnownLauncher launcher, IReadOnlyList<LauncherRecipeInfo> recipes) =>
        recipes.FirstOrDefault(r => string.Equals(r.Id, launcher.Id, StringComparison.OrdinalIgnoreCase))
        ?? recipes.FirstOrDefault(r => string.Equals(r.Name, launcher.Name, StringComparison.OrdinalIgnoreCase))
        ?? recipes.FirstOrDefault(r => r.Aliases.Any(a => string.Equals(a, launcher.Name, StringComparison.OrdinalIgnoreCase)));

    // Что имел в виду оператор под «ubisoft» / «Ubisoft Connect» / «uplay». Сначала точное
    // совпадение (Id, имя, псевдоним), потом единственное вхождение подстроки. Неоднозначно — null
    // и список кандидатов, чтобы не выдать вердикт про чужой лаунчер.
    internal static (KnownLauncher? Launcher, LauncherRecipeInfo? Recipe, IReadOnlyList<string> Candidates) Resolve(
        string query, IReadOnlyList<KnownLauncher> catalog, IReadOnlyList<LauncherRecipeInfo> recipes)
    {
        var q = query.Trim();
        bool Eq(string? a) => string.Equals(a, q, StringComparison.OrdinalIgnoreCase);
        bool Has(string? a) => a is not null && a.Contains(q, StringComparison.OrdinalIgnoreCase);

        var recipe = recipes.FirstOrDefault(r => Eq(r.Id) || Eq(r.Name) || r.Aliases.Any(Eq));
        var known = catalog.FirstOrDefault(l => Eq(l.Id) || Eq(l.Name))
                    ?? (recipe is null ? null : catalog.FirstOrDefault(l => RecipeFor(l, [recipe]) is not null));
        if (known is not null || recipe is not null)
        {
            return (known, recipe ?? (known is null ? null : RecipeFor(known, recipes)), []);
        }

        var hits = catalog.Where(l => Has(l.Name) || Has(l.Id) || Has(l.Hint)).ToList();
        var recipeHits = recipes.Where(r => Has(r.Name) || Has(r.Id) || r.Aliases.Any(Has))
            .Where(r => !hits.Any(l => RecipeFor(l, [r]) is not null)).ToList();
        if (hits.Count == 1 && recipeHits.Count == 0)
        {
            return (hits[0], RecipeFor(hits[0], recipes), []);
        }

        if (hits.Count == 0 && recipeHits.Count == 1)
        {
            return (null, recipeHits[0], []);
        }

        return (null, null, hits.Select(h => h.Name).Concat(recipeHits.Select(r => r.Name)).ToList());
    }

    // ---- Где лежит лаунчер ----

    public static LauncherPlacement Probe(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return LauncherPlacement.NotFound;
        }

        try
        {
            // Junction на самой папке или на любом родителе (C:\Program Files (x86)\Ubisoft →
            // D:\Programs\Ubisoft\Data\…) — лаунчер уже живёт в пакете.
            for (var dir = new DirectoryInfo(folder); dir?.Parent is not null; dir = dir.Parent)
            {
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return LauncherPlacement.PortableLink;
                }
            }

            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var root = Path.GetPathRoot(Path.GetFullPath(folder)) ?? "";
            return string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase)
                ? LauncherPlacement.SystemDrive
                : LauncherPlacement.GameDisk;
        }
        catch
        {
            return LauncherPlacement.SystemDrive;
        }
    }

    // ---- Версия лаунчера (Variants) ----

    internal static VerdictVariant? MatchVariant(LauncherRecipeInfo recipe, string folder, out bool anyVariants)
    {
        anyVariants = recipe.Variants.Count > 0;
        foreach (var v in recipe.Variants)
        {
            if (VariantMatches(v, folder))
            {
                return v;
            }
        }

        return null;
    }

    private static bool VariantMatches(VerdictVariant v, string folder)
    {
        try
        {
            if (v.File is not null)
            {
                var file = Environment.ExpandEnvironmentVariables(v.File.Replace("{root}", folder, StringComparison.OrdinalIgnoreCase));
                if (!File.Exists(file))
                {
                    return false;
                }

                if (v.MinVersion is not null || v.BelowVersion is not null)
                {
                    var raw = FileVersionInfo.GetVersionInfo(file).FileVersion;
                    if (!Version.TryParse(raw?.Split(' ')[0], out var have))
                    {
                        return false;
                    }

                    if (v.MinVersion is not null && Version.TryParse(v.MinVersion, out var min) && have < min)
                    {
                        return false;
                    }

                    if (v.BelowVersion is not null && Version.TryParse(v.BelowVersion, out var below) && have >= below)
                    {
                        return false;
                    }
                }
            }
            else if (v.MinVersion is not null || v.BelowVersion is not null)
            {
                return false; // версия без файла — не с чем сравнивать
            }

            if (v.RegistryKey is not null)
            {
                var value = Registry.GetValue(v.RegistryKey, v.RegistryValue ?? "", null);
                if (value is null)
                {
                    return false;
                }

                if (v.RegistryEquals is not null &&
                    !string.Equals(Convert.ToString(value), v.RegistryEquals, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return v.File is not null || v.RegistryKey is not null;
        }
        catch
        {
            return false;
        }
    }

    // ---- Сам вердикт ----

    public static LauncherVerdict Decide(KnownLauncher launcher, InImageAnswer inImage,
        IReadOnlyList<LauncherRecipeInfo>? recipes = null, string? folder = null, Func<string?, LauncherPlacement>? probe = null)
    {
        recipes ??= LoadRecipes();
        folder ??= LauncherCatalog.TryLocate(launcher);
        return Build(launcher.Name, launcher.Id, launcher, RecipeFor(launcher, recipes), folder, inImage, probe ?? Probe);
    }

    public static LauncherVerdict Decide(LauncherRecipeInfo recipe, InImageAnswer inImage, string? folder = null,
        Func<string?, LauncherPlacement>? probe = null)
    {
        folder ??= recipe.InstallDirs.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(Directory.Exists);
        return Build(recipe.Name, recipe.Id, null, recipe, folder, inImage, probe ?? Probe);
    }

    // Лаунчер, о котором линкер не знает ничего: собирать full снимком — безопасный дефолт.
    public static LauncherVerdict Unknown(string name, InImageAnswer inImage)
    {
        var verdict = new LauncherVerdict
        {
            Name = name,
            InImage = inImage,
            Recommended = LauncherMode.Full,
            Effective = LauncherMode.Full,
            Reason = "лаунчер линкеру не знаком — ни рецепта, ни встроенного правила",
            Source = "нет данных",
            Verified = true
        };
        verdict.Advice.Add("Собирайте полный пакет снимком (Шаг 1 → установка → Шаг 2) или из папки программы.");
        verdict.Advice.Add("Когда проверите поведение после отката — заведите рецепт recipes\\<id>.json (схема v2).");
        return verdict;
    }

    // Лаунчер без рецепта и правила, но с папкой на этом ПК: режим по разведке (ProgramFootprint),
    // а не слепое «full». Это всё ещё гипотеза — Verified=false, none без подтверждения не выбрать.
    public static LauncherVerdict Explore(string name, string folder, InImageAnswer inImage, FootprintReport? report = null)
    {
        // Незнакомый лаунчер, который уже проверили откатом, — больше не догадка.
        if (LauncherCheckStore.Find(LauncherCheckStore.Load(), null, folder) is { } check)
        {
            return Build(check.Name, check.Id, null, null, folder, inImage, Probe, [check]);
        }

        report ??= ProgramFootprint.Analyze(folder, name);
        var mode = ParseMode(report.ModeGuess) ?? LauncherMode.Full;
        var placement = Probe(folder);
        var effective = placement == LauncherPlacement.GameDisk || inImage == InImageAnswer.Yes ? mode : LauncherMode.Full;
        var verdict = new LauncherVerdict
        {
            Name = string.IsNullOrWhiteSpace(name) ? report.Product : name,
            Folder = folder,
            Placement = placement,
            InImage = inImage,
            Recommended = mode,
            Effective = effective,
            Reason = report.ModeWhy,
            Source = "разведка программы на этом ПК (рецепта нет)",
            AllowedModes = mode switch
            {
                LauncherMode.None => [LauncherMode.None, LauncherMode.Reg, LauncherMode.Full],
                LauncherMode.Reg => [LauncherMode.Reg, LauncherMode.Full],
                _ => [LauncherMode.Full]
            },
            Verified = mode == LauncherMode.Full,
            ToVerify = "откатить C: и проверить, что программа запускается и видит свои игры"
        };

        if (mode != LauncherMode.Full)
        {
            verdict.Warnings.Add("Режим — догадка разведки, на откате не проверен.");
        }

        if (effective != mode)
        {
            verdict.Warnings.Add("Неизвестно, остаются ли лаунчеры на C: после перезагрузки. Собираю полный — он работает в обоих случаях.");
        }

        var found = report.Folders.Count(f => f.Take) + report.Registry.Count(f => f.Take) + report.Protocols.Count + report.Services.Count;
        verdict.Advice.Add($"Разведка нашла: папок {report.Folders.Count(f => f.Take)}, веток реестра {report.Registry.Count(f => f.Take)}, " +
                           $"протоколов {report.Protocols.Count}, служб {report.Services.Count}, правил файрвола {report.Firewall.Count} — всё это войдёт в пакет.");
        if (report.Libraries.Count > 0)
        {
            verdict.Advice.Add($"Путь к играм программа держит в {report.Libraries[0].Source} ({report.Libraries[0].Key}) — сейчас {report.Libraries[0].Value}.");
        }

        verdict.Advice.Add(found > 0
            ? "Подробно и с причинами: --footprint \"<папка>\"; черновик рецепта: --footprint \"<папка>\" --write-recipe."
            : "Собирайте полный пакет снимком (Шаг 1 → установка → Шаг 2).");
        return verdict;
    }

    private static LauncherVerdict Build(string name, string? id, KnownLauncher? launcher, LauncherRecipeInfo? recipe,
        string? folder, InImageAnswer inImage, Func<string?, LauncherPlacement> probe, IReadOnlyList<LauncherCheckRecord>? checks = null)
    {
        LauncherMode mode;
        string reason, source;
        bool verified;
        string? toVerify = null;
        IReadOnlyList<LauncherMode> allowed;
        if (recipe is not null)
        {
            mode = recipe.Mode;
            reason = string.IsNullOrWhiteSpace(recipe.ModeReason) ? "причина в рецепте не написана" : recipe.ModeReason;
            source = recipe.Origin == "встроенный" ? $"рецепт {recipe.Id} (встроенный)" : $"рецепт {recipe.Origin}";
            verified = recipe.Verified;
            toVerify = recipe.ToVerify;
            allowed = recipe.AllowedModes;
        }
        else if (Fallbacks.TryGetValue(name, out var fb))
        {
            mode = fb.Mode;
            reason = fb.Reason;
            source = "встроенное правило линкера (рецепта нет)";
            verified = fb.Verified;
            allowed = fb.Allowed;
        }
        else
        {
            mode = LauncherMode.Full;
            reason = "у линкера есть правило полной сборки: лаунчер держит своё на C: (Program Files, AppData, ProgramData)";
            source = "встроенное правило линкера (рецепта нет)";
            verified = true; // full — нынешнее поведение, работает и в образе, и без него
            allowed = [LauncherMode.Full];
        }

        var placement = probe(folder);

        // Версия лаунчера: рецепт описал варианты, а установленный не подошёл ни под один —
        // лаунчер обновился (новый Epic), рецепт мог устареть. Режим считаем непроверенным.
        string? variantLabel = null;
        var unknownVersion = false;
        if (recipe is not null && folder is not null && placement != LauncherPlacement.NotFound)
        {
            var variant = MatchVariant(recipe, folder, out var any);
            if (variant is not null)
            {
                variantLabel = variant.Label;
                if (variant.ModeOverride is { } ov)
                {
                    mode = ov;
                }
            }
            else if (any)
            {
                unknownVersion = true;
                verified = false;
            }
        }

        // Живая проверка на этом ПК (--check-launcher) сильнее рецепта: она опыт, а рецепт — запись.
        var check = LauncherCheckStore.Find(checks ?? LauncherCheckStore.Load(), id, folder);
        var staleCheck = check is not null && LauncherCheckStore.IsStale(check);
        if (check is not null)
        {
            mode = ParseMode(check.Mode)!.Value;
            reason = check.Reason;
            source = $"живая проверка {check.CheckedUtc}" + (check.Version.Length > 0 ? $", версия {check.Version}" : "");
            verified = !staleCheck;
            unknownVersion = false;
            toVerify = staleCheck ? "лаунчер с тех пор обновился — повтори проверку" : null;
            allowed = allowed.Append(mode).Append(LauncherMode.Full).Distinct().ToList();
        }

        var selfContained = mode == LauncherMode.None && verified && recipe?.WithoutPackage is { Length: > 0 };
        var effective = placement switch
        {
            LauncherPlacement.PortableLink => LauncherMode.Full,
            _ when selfContained => LauncherMode.None,
            // Проверка оставляла на месте ветки установщика, то есть мерила «установлен в образе».
            LauncherPlacement.GameDisk => check is null || inImage == InImageAnswer.Yes ? mode : LauncherMode.Full,
            _ => inImage switch
            {
                InImageAnswer.Yes => mode,
                InImageAnswer.No => allowed.Contains(LauncherMode.Full) || mode == LauncherMode.Full ? LauncherMode.Full : mode,
                _ => LauncherMode.Full
            }
        };

        var verdict = new LauncherVerdict
        {
            Name = name,
            Id = id,
            Launcher = launcher,
            Folder = folder,
            Placement = placement,
            InImage = inImage,
            Recommended = mode,
            Effective = effective,
            Reason = reason,
            Source = source,
            AllowedModes = allowed,
            Verified = verified,
            ToVerify = toVerify,
            VariantLabel = variantLabel,
            UnknownVersion = unknownVersion,
            SelfContained = selfContained
        };

        if (unknownVersion)
        {
            verdict.Warnings.Add("Неизвестная версия лаунчера: ни один вариант рецепта не подошёл — рецепт мог устареть (лаунчер обновился).");
        }

        if (mode != LauncherMode.Full)
        {
            if (placement == LauncherPlacement.PortableLink && selfContained)
            {
                verdict.Warnings.Add($"Пакет уже собран, но он не нужен. {recipe!.WithoutPackage} Линкер сам ничего не меняет.");
            }
            else if (placement == LauncherPlacement.PortableLink)
            {
                verdict.Warnings.Add($"Сейчас лаунчер — портабл (папка на C: — ссылка в пакет). Если лаунчер остаётся на C: после отката, хватит режима «{Label(mode)}»: " +
                                     "переход возможен, но линкер сам ничего не меняет.");
            }
            else if (placement != LauncherPlacement.GameDisk && !selfContained && inImage == InImageAnswer.Unknown)
            {
                verdict.Warnings.Add("Неизвестно, остаются ли лаунчеры на C: после перезагрузки. Собираю полный — он работает в обоих случаях, " +
                                     $"а «{Label(mode)}» без образа молча сломается. Ответ: --in-image yes|no (в окне спросит само).");
            }

            if (!verified)
            {
                verdict.Warnings.Add("Режим не проверен на откате — это гипотеза." +
                                     (string.IsNullOrWhiteSpace(toVerify) ? "" : " Проверить: " + toVerify));
            }
        }

        AddAdvice(verdict, recipe);
        return verdict;
    }

    private static void AddAdvice(LauncherVerdict v, LauncherRecipeInfo? recipe)
    {
        switch (v.Effective)
        {
            case LauncherMode.None when recipe?.WithoutPackage is { Length: > 0 } instead && v.Placement != LauncherPlacement.GameDisk:
                v.Advice.Add($"Пакет не нужен. {instead}");
                break;

            case LauncherMode.None:
            {
                var exe = recipe?.Exe.FirstOrDefault();
                if (v.Folder is not null && exe is not null)
                {
                    v.Advice.Add($"Пакет не нужен. Ярлык на клиенте: \"{Path.Combine(v.Folder, exe)}\".");
                }
                else if (v.Folder is not null)
                {
                    v.Advice.Add($"Пакет не нужен. Ярлык на главный exe в «{v.Folder}».");
                }
                else
                {
                    v.Advice.Add("Пакет не нужен. Поставьте лаунчер в образ (или на игровой диск) и сделайте ярлык.");
                }

                v.Advice.Add("Игры держите на игровом диске (D:\\Games, D:\\OnlineGames)." +
                             (recipe?.LibraryKey is { Length: > 0 } key ? $" Путь библиотеки лаунчера: {key}." : ""));
                if (recipe?.DiscoveryFallback is { Length: > 0 } fallback)
                {
                    v.Advice.Add($"Если игр не видно: {fallback}.");
                }

                break;
            }

            case LauncherMode.Reg:
                v.Advice.Add("Ссылки на сам лаунчер не нужны — нужна регистрация игр (ветки реестра или файл лаунчера на C:) и путь библиотеки.");
                if (RecipeStore.Get(v.Id ?? "") is { } writable && GameFileWriter.Supports(writable))
                {
                    v.Advice.Add($"Соберите лёгкий пакет: «Лаунчеры на ПК» → «Лёгкий пакет» или --light-package --launcher {writable.Id} --destination \"D:\\Programs\\{writable.Name}\". " +
                                 "Его Run.bat вписывает игры с игрового диска и запускает лаунчер.");
                    break;
                }

                v.Advice.Add("Отдельного reg-пакета линкер пока не собирает: регистрация игр — --register-games / --sync-games " +
                             "на пакете (или полный пакет, как раньше).");
                break;

            default:
                if (v.IsPortableNow)
                {
                    v.Advice.Add("Пакет уже есть: --verify-package и --rollback-drill покажут, жив ли он.");
                }
                else
                {
                    v.Advice.Add("Собирайте полный пакет: «Найти и собрать» в окне или --auto-folder.");
                }

                break;
        }
    }

    // Текст вердикта для CLI и журнала окна.
    public static IEnumerable<string> Describe(LauncherVerdict v)
    {
        yield return $"{v.Name}: {(v.IsPortableNow ? "сейчас портабл (полный)" : Label(v.Effective).ToUpperInvariant())}" +
                     (v.NeedsConfirm ? " — гипотеза, нужна проверка" : "");
        yield return $"  Почему: {v.Reason}";
        yield return $"  Откуда: {v.Source}" + (v.VariantLabel is null ? "" : $", версия: {v.VariantLabel}");
        if (v.Source != "нет данных")
        {
            yield return $"  На этом ПК: {PlacementText(v)}";
        }

        yield return $"  Лаунчеры в образе: {InImageHuman(v.InImage)}";
        if (v.Recommended != LauncherMode.Full)
        {
            yield return $"  Варианты: {v.IfInImage}";
            yield return $"            {v.IfNotInImage}";
        }

        foreach (var w in v.Warnings)
        {
            yield return "  ! " + w;
        }

        foreach (var a in v.Advice)
        {
            yield return "  → " + a;
        }
    }

    private static string InImageHuman(InImageAnswer a) => a switch
    {
        InImageAnswer.Yes => "да",
        InImageAnswer.No => "нет",
        _ => "не знаю"
    };

    internal static string PlacementText(LauncherVerdict v) => v.Placement switch
    {
        LauncherPlacement.NotFound => "не найден в типовых папках",
        LauncherPlacement.GameDisk => $"{v.Folder} — на игровом диске, откат его не тронет",
        LauncherPlacement.PortableLink => $"{v.Folder} — ссылка в пакет (уже портабл)",
        _ => $"{v.Folder} — на системном диске"
    };
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Неизвестный лаунчер ставит игры — как сделать, чтобы клиент их видел, без рецепта.
//
// Способ А (был): снимок реестра → игра ставится → «Сохранить reg игры» (--reg-capture).
// Надёжно, но руками на КАЖДУЮ игру: забыл одну — клиент её не увидит.
// Способ Б (здесь): линкер смотрит на уже захваченные игры пакета и выводит, КАК этот
// лаунчер регистрирует игры: «под веткой R у каждой игры свой подключ, путь — в значении V».
// Схема пишется в пакет (.portable\learned-games.json) и дальше работает как секция Games
// рецепта: --sync-games, --serve и мастер сами находят новые игры этого лаунчера и забирают
// их ветки. Одна игра — гипотеза (схема по одному примеру), две и больше — подтверждена.
//
// Итог: А один раз для первой игры, дальше Б сам. Если лаунчер помнит игры не в реестре,
// а в своём файле (json/ini в его папке) — разбор это находит и говорит: файл уже в пакете,
// reg не нужен.
//
// Безопасность — как у рецепта: всё, что попадёт в .reg, лежит под одним корнем, корень —
// не система, не Classes/Policies, не ветка платформы, у которой есть свой рецепт.
public sealed class LearnedGamesFile
{
    public int Version { get; set; } = 1;
    public string Launcher { get; set; } = "";
    public string Learned { get; set; } = "";
    public List<string> FromGames { get; set; } = [];
    public bool Confirmed { get; set; }
    public RecipeGames Games { get; set; } = new();
    public List<string> OwnsPrefixes { get; set; } = [];
    public List<string> FileHints { get; set; } = [];
}

public sealed record LearnResult(LearnedGamesFile? Learned, IReadOnlyList<string> Notes);

public static class LearnedGames
{
    public const string FileName = "learned-games.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex InstallValueName = new(@"install|path|dir|location|folder|root|game", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] NameValues = ["DisplayName", "Name", "GameName", "Title", "ProductName"];

    private static readonly string[] DeniedVendors =
        ["Microsoft", "Classes", "Policies", "Windows", "Clients", "RegisteredApplications", "Intel", "Khronos", "ODBC", "Setup"];

    public static string PathFor(string portableRoot) =>
        Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, FileName);

    // ── Блок .reg-файла: ветка и её строковые значения ──────────────────────────

    public sealed record RegBlock(string Key, IReadOnlyDictionary<string, string> Values);

    internal static List<RegBlock> ParseReg(string text)
    {
        var blocks = new List<RegBlock>();
        string? key = null;
        Dictionary<string, string>? values = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (key is not null)
                {
                    blocks.Add(new RegBlock(key, values!));
                }

                key = line[1..^1];
                values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (key is null)
            {
                continue;
            }

            var match = Regex.Match(line, "^(?:@|\"(?<n>(?:[^\"\\\\]|\\\\.)*)\")=\"(?<v>(?:[^\"\\\\]|\\\\.)*)\"$");
            if (match.Success)
            {
                var name = match.Groups["n"].Success ? Unescape(match.Groups["n"].Value) : "";
                values![name] = Unescape(match.Groups["v"].Value);
            }
        }

        if (key is not null)
        {
            blocks.Add(new RegBlock(key, values!));
        }

        return blocks;
    }

    private static string Unescape(string value) => value.Replace("\\\\", "\\").Replace("\\\"", "\"");

    // ── Вывести схему ────────────────────────────────────────────────────────────

    internal sealed record Candidate(string Game, string Root, string Leaf, string ValueName, string Dir, string? NameValue, int Score);

    internal static LearnedGamesFile? Infer(
        string launcher,
        IEnumerable<(string Game, IReadOnlyList<RegBlock> Blocks)> games,
        IEnumerable<LauncherRecipe> recipes,
        List<string> notes)
    {
        var best = new List<Candidate>();
        foreach (var (game, blocks) in games)
        {
            Candidate? top = null;
            foreach (var block in blocks)
            {
                if (IsSystemKey(block.Key))
                {
                    continue;
                }

                foreach (var (name, value) in block.Values)
                {
                    if (!Regex.IsMatch(value, @"^[A-Za-z]:[\\/]"))
                    {
                        continue;
                    }

                    var dir = ProgramFootprint.Norm(value);
                    var leaf = LeafOf(block.Key);
                    var score = (InstallValueName.IsMatch(name) ? 3 : 0)
                        + (Similar(Path.GetFileName(dir), game) ? 2 : 0)
                        + (Similar(leaf, game) ? 2 : 0)
                        + Math.Min(block.Key.Count(c => c == '\\'), 6) / 3;
                    var nameValue = NameValues.FirstOrDefault(n => block.Values.TryGetValue(n, out var v) && Similar(v, game));
                    var candidate = new Candidate(game, ParentOf(block.Key), leaf, name, dir, nameValue, score);
                    if (top is null || candidate.Score > top.Score)
                    {
                        top = candidate;
                    }
                }
            }

            if (top is null)
            {
                notes.Add($"«{game}»: в её reg нет пути к папке игры — схему по ней не вывести.");
                continue;
            }

            best.Add(top);
        }

        var group = best
            .GroupBy(c => (c.Root.ToLowerInvariant(), c.ValueName.ToLowerInvariant()))
            .OrderByDescending(g => g.Count())
            .FirstOrDefault()?.ToList();
        if (group is null || group.Count == 0)
        {
            return null;
        }

        var root = group[0].Root;
        var below = SegmentsBelowSoftware(root);
        if (below is null)
        {
            notes.Add($"Корень {root} не под SOFTWARE — такую схему не беру.");
            return null;
        }

        if (below.Count == 0 || DeniedVendors.Contains(below[0], StringComparer.OrdinalIgnoreCase))
        {
            notes.Add($"Корень {root} — системная ветка, игры туда не пишут.");
            return null;
        }

        // SOFTWARE\<Вендор> как корень (каждая игра — ветка прямо под вендором) — только если
        // это подтверждено хотя бы двумя играми: по одной так легко принять за схему весь вендор.
        if (below.Count < 2 && group.Count < 2)
        {
            notes.Add($"Корень {root} — ветка целого вендора; по одной игре не рискую. Захватите ещё одну игру.");
            return null;
        }

        var prefix = "SOFTWARE\\" + string.Join("\\", below);
        foreach (var other in recipes)
        {
            if (RecipeStore.IsOwnedKey(other, root))
            {
                notes.Add($"Корень {root} принадлежит платформе «{other.Name}» — её игры ловит рецепт «{other.Id}».");
                return null;
            }
        }

        var nameMode = group.All(c => Similar(c.Leaf, c.Game)) ? "subkey"
            : group.All(c => c.NameValue is not null && c.NameValue == group[0].NameValue) ? "value:" + group[0].NameValue
            : "folder";

        var learned = new LearnedGamesFile
        {
            Launcher = launcher,
            Learned = DateTime.Now.ToString("yyyy-MM-dd"),
            FromGames = group.Select(c => c.Game).ToList(),
            Confirmed = group.Count >= 2,
            OwnsPrefixes = [prefix],
            Games = new RecipeGames
            {
                Discovery = "registry",
                Registry = new RecipeGamesRegistry
                {
                    Root = root,
                    InstallDirValue = group[0].ValueName,
                    Name = nameMode,
                    RequireInstallDir = true,
                    Source = $"выучено по играм пакета ({string.Join(", ", group.Select(c => c.Game))})"
                }
            }
        };

        var others = best.Except(group).ToList();
        foreach (var odd in others)
        {
            notes.Add($"«{odd.Game}» регистрируется иначе ({odd.Root}\\…\\{odd.ValueName}) — она остаётся на ручном захвате.");
        }

        return learned;
    }

    private static bool IsSystemKey(string key) =>
        key.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) ||
        key.Contains(@"\Classes\", StringComparison.OrdinalIgnoreCase) ||
        key.Contains(@"\Policies\", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith(@"HKEY_LOCAL_MACHINE\SYSTEM", StringComparison.OrdinalIgnoreCase);

    // Части пути ниже SOFTWARE (и WOW6432Node). null — ветка не под SOFTWARE.
    internal static List<string>? SegmentsBelowSoftware(string key)
    {
        var parts = key.Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
        var i = parts.FindIndex(p => p.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase));
        if (i is < 1 or > 1)
        {
            return null;
        }

        var rest = parts.Skip(i + 1).ToList();
        if (rest.Count > 0 && rest[0].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase))
        {
            rest.RemoveAt(0);
        }

        return rest;
    }

    private static bool Similar(string? a, string? b)
    {
        var x = ProgramFootprint.Compact(a ?? "").ToLowerInvariant();
        var y = ProgramFootprint.Compact(b ?? "").ToLowerInvariant();
        return x.Length >= 3 && y.Length >= 3 && (x == y || x.Contains(y) || y.Contains(x));
    }

    private static string ParentOf(string key)
    {
        var i = key.TrimEnd('\\').LastIndexOf('\\');
        return i > 0 ? key[..i] : key;
    }

    private static string LeafOf(string key)
    {
        var i = key.TrimEnd('\\').LastIndexOf('\\');
        return i >= 0 ? key[(i + 1)..] : key;
    }

    // ── Пакет ────────────────────────────────────────────────────────────────────

    public static LearnResult Learn(AppProfile profile, string portableRoot, Action<string> log) =>
        Learn(profile, portableRoot, WindowsRegistryView.Instance, RecipeStore.All, log);

    internal static LearnResult Learn(AppProfile profile, string portableRoot, IRegistryView registry,
        IEnumerable<LauncherRecipe> recipes, Action<string> log)
    {
        var notes = new List<string>();
        var games = new List<(string, IReadOnlyList<RegBlock>)>();
        foreach (var module in profile.Games)
        {
            var blocks = new List<RegBlock>();
            foreach (var file in module.RegistryFiles)
            {
                var path = PathTokens.Expand(file, profile);
                try
                {
                    blocks.AddRange(ParseReg(File.ReadAllText(path)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    notes.Add($"«{module.Name}»: не читается {Path.GetFileName(path)} ({ex.Message}).");
                }
            }

            if (blocks.Count > 0)
            {
                games.Add((module.Name, blocks));
            }
        }

        if (games.Count == 0)
        {
            notes.Add("В пакете нет захваченных игр. Сначала одну игру захватите способом А: снимок реестра → установка в лаунчере → «Сохранить reg игры» (--reg-snapshot / --reg-capture).");
            return new LearnResult(null, notes);
        }

        var learned = Infer(profile.Name, games, recipes.ToList(), notes);
        var gameDirs = games.SelectMany(g => g.Item2).SelectMany(b => b.Values.Values)
            .Where(v => Regex.IsMatch(v, @"^[A-Za-z]:[\\/]")).Select(ProgramFootprint.Norm)
            .Where(d => !d.StartsWith(Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var hints = FileHints(portableRoot, gameDirs);

        if (learned is null)
        {
            if (hints.Count > 0)
            {
                notes.Add("Лаунчер помнит игры в своём файле, а не в реестре: " + string.Join("; ", hints) +
                          ". Файл лежит в пакете и едет вместе с ним — reg этим играм не нужен.");
            }

            return new LearnResult(null, notes);
        }

        learned.FileHints = hints;
        var recipe = AsRecipe(learned);
        var live = RecipeGameScanner.ScanInstalled(recipe, registry, log);
        var fresh = live.Where(g => !profile.Games.Any(m => m.Name.Equals(g.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        notes.Add($"Схема: игры под {learned.Games.Registry!.Root}\\<игра>, путь в «{learned.Games.Registry.InstallDirValue}»" +
                  (learned.Confirmed ? $" (подтверждено {learned.FromGames.Count} играми)." : " (по одной игре — гипотеза, подтвердится второй)."));
        if (fresh.Count > 0)
        {
            notes.Add($"По схеме на ПК нашлось ещё игр: {fresh.Count} ({string.Join(", ", fresh.Select(g => g.Name).Take(8))}) — заберёт --sync-games.");
        }

        Save(portableRoot, learned);
        return new LearnResult(learned, notes);
    }

    // Упоминания папок игр в конфигах пакета (Data\...): лаунчер ведёт список игр в файле.
    internal static List<string> FileHints(string portableRoot, IReadOnlyList<string> gameDirs)
    {
        var hints = new List<string>();
        var data = Path.Combine(portableRoot, PackageLayout.DataFolder);
        if (gameDirs.Count == 0 || !Directory.Exists(data))
        {
            return hints;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 8
        };
        var ext = new[] { ".json", ".ini", ".cfg", ".xml", ".yaml", ".yml", ".vdf", ".dat", ".txt" };
        var checkedFiles = 0;
        foreach (var file in Directory.EnumerateFiles(data, "*", options))
        {
            if (checkedFiles++ > 2000 || hints.Count >= 5)
            {
                break;
            }

            if (!ext.Contains(Path.GetExtension(file).ToLowerInvariant()))
            {
                continue;
            }

            try
            {
                if (new FileInfo(file).Length > 2 * 1024 * 1024)
                {
                    continue;
                }

                var text = File.ReadAllText(file).Replace("\\\\", "\\").Replace('/', '\\');
                if (gameDirs.Any(d => text.Contains(d, StringComparison.OrdinalIgnoreCase)))
                {
                    hints.Add(Path.GetRelativePath(portableRoot, file));
                }
            }
            catch
            {
                // занятый/битый файл — не повод падать
            }
        }

        return hints;
    }

    public static void Save(string portableRoot, LearnedGamesFile learned)
    {
        var path = PathFor(portableRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(learned, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public static LearnedGamesFile? Load(string portableRoot)
    {
        var path = PathFor(portableRoot);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LearnedGamesFile>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    // Схема как рецепт: сканер игр, защита записи и --sync-games работают с ней как с любым рецептом.
    public static LauncherRecipe AsRecipe(LearnedGamesFile learned) => new()
    {
        SchemaVersion = RecipeStore.CurrentSchemaVersion,
        Id = "learned-" + Regex.Replace(ProgramFootprint.Compact(learned.Launcher).ToLowerInvariant(), "[^a-z0-9]", ""),
        Name = learned.Launcher,
        Mode = "reg",
        Registry = new RecipeRegistry { Owns = new RecipeOwns { Prefixes = [.. learned.OwnsPrefixes] } },
        Games = learned.Games
    };

    // Игры лаунчера по выученной схеме — для GameSync. Пакеты без схемы ничего не получают.
    public static IReadOnlyList<InstalledGame> ScanForProfile(AppProfile profile, IRegistryView registry, Action<string>? log)
    {
        string root;
        try
        {
            root = PathTokens.Expand(profile.PortableRoot, profile);
        }
        catch
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(root) || Load(root) is not { Games.Registry: not null } learned)
        {
            return [];
        }

        var recipe = AsRecipe(learned);
        // Схема могла устареть: появился рецепт платформы — тогда он главный, выученное молчит.
        if (RecipeStore.All.Any(r => learned.Games.Registry.AllRoots.Any(k => RecipeStore.IsOwnedKey(r, k))))
        {
            return [];
        }

        if (RecipeStore.Validate(recipe, null) is { Count: > 0 } errors)
        {
            log?.Invoke($"Выученная схема игр пакета «{profile.Name}» не годится: {string.Join("; ", errors)}");
            return [];
        }

        return RecipeGameScanner.ScanInstalled(recipe, registry, log);
    }
}

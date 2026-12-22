using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Что у лаунчера откатится вместе с C: и где в этом записаны игры.
public sealed partial class LauncherCheck
{
    private static readonly string SystemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    private static bool OnSystemDrive(string path) => path.StartsWith(SystemRoot, StringComparison.OrdinalIgnoreCase);

    internal static string? Refusal(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return $"Папки нет: {folder}. Укажи папку, где стоит лаунчер.";
        }

        if (WizardBackend.IsSharedContainer(folder))
        {
            return $"{folder} — общая папка Windows, а не лаунчер. Укажи папку самого лаунчера.";
        }

        if (ModeDecider.Probe(folder) == LauncherPlacement.PortableLink)
        {
            return "Лаунчер уже живёт в пакете. Пакет проверяй кнопкой «Проверить», а чтобы проверить сам лаунчер, сначала верни его на C: (--restore-package).";
        }

        if (AppDataVirtualization.RedirectingPackage is { } package)
        {
            return $"Линкер запущен из приложения {package}, и Windows подменяет ему AppData. Запусти линкер из Проводника.";
        }

        return null;
    }

    // Рецепт-подсказка: где ещё лаунчер хранит данные. По папке, а если она незнакомая — по exe
    // (новый лаунчер Epic запускается тем же EpicGamesLauncher.exe, но из другого места).
    internal static LauncherRecipe? RelatedRecipe(string folder, string exe) =>
        RecipeStore.All.FirstOrDefault(r => InRecipeFolder(r, folder))
        ?? RecipeStore.All.FirstOrDefault(r => r.Launcher?.Exe.Contains(Path.GetFileName(exe), StringComparer.OrdinalIgnoreCase) == true);

    private static bool InRecipeFolder(LauncherRecipe recipe, string folder) => recipe.Detect.Install
        .Select(i => Environment.ExpandEnvironmentVariables(i.Dir))
        .Any(dir => ProgramFootprint.IsUnder(folder, dir));

    // Лаунчер из папки рецепта — это он и есть. Из другой папки — отдельная запись.
    internal static string RecordId(string folder, string name, LauncherRecipe? recipe)
    {
        if (recipe is not null && InRecipeFolder(recipe, folder))
        {
            return recipe.Id;
        }

        var id = KnownLauncher.MakeSlug(name);
        if (id.Length < 2)
        {
            id = "launcher";
        }

        return recipe is not null || RecipeStore.Get(id) is not null || LauncherCatalog.All.Any(l => l.Id == id) ? id + "-new" : id;
    }

    internal static CheckState CollectState(string main, string exe, FootprintReport report, LauncherRecipe? recipe, string? gameFolder)
    {
        var state = new CheckState { MainFolder = main, Exe = exe };

        var folders = report.TakenFolders
            .Concat((recipe?.Folders ?? []).Select(f => f.Path).Where(p => !p.Contains("{root}", StringComparison.OrdinalIgnoreCase))
                .Select(Environment.ExpandEnvironmentVariables))
            .Select(ProgramFootprint.Norm)
            .Where(f => f.Length > 3 && !f.Contains('%') && OnSystemDrive(f) && Directory.Exists(f))
            .SelectMany(f => Around(f, main))
            .Where(f => !PutThereByInstaller(f));
        foreach (var path in Outermost(folders))
        {
            state.DataPaths.Add(path);
        }

        var roots = report.Registry.Concat(report.Protocols).Where(f => f.Take).Select(f => f.Path)
            .Concat(recipe?.Registry.Export ?? [])
            .Concat(recipe?.Games?.Registry?.AllRoots ?? [])
            .Where(k => !k.Contains(@"\SOFTWARE\Microsoft\", StringComparison.OrdinalIgnoreCase) && !k.Contains(@"\SOFTWARE\Classes\", StringComparison.OrdinalIgnoreCase) &&
                        !k.Contains(@"\WOW6432Node\Microsoft\", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        roots = RollbackDrill.RootKeysOf(roots);

        FindGames(state, recipe, roots, gameFolder);
        if (state.Games.Count == 0)
        {
            return state;
        }

        CollectRegistry(state, WindowsRegistryView.Instance, roots);
        CollectFiles(state);
        return state;
    }

    // Папка данных вокруг программы (ProgramData\Wargaming.net вокруг GameCenter): берём всё, кроме
    // самой программы, — её в образе откат не тронет.
    internal static IEnumerable<string> Around(string folder, string main)
    {
        if (ProgramFootprint.IsUnder(folder, main) || WizardBackend.IsSharedContainer(folder))
        {
            return [];
        }

        if (!ProgramFootprint.IsUnder(main, folder))
        {
            return [folder];
        }

        try
        {
            return Directory.EnumerateFileSystemEntries(folder)
                .Where(e => !e.EndsWith(CheckRollback.AsideSuffix, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => Around(e, main)).ToList();
        }
        catch
        {
            return [];
        }
    }

    // Сюда пишут установщики: в образе это есть, откат не тронет, а похожее имя бывает у чужих программ.
    internal static bool PutThereByInstaller(string path) => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
    }.Any(root => ProgramFootprint.IsUnder(path, root));

    private static IEnumerable<string> Outermost(IEnumerable<string> paths)
    {
        var all = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all.Where(p => !all.Any(o => !o.Equals(p, StringComparison.OrdinalIgnoreCase) && ProgramFootprint.IsUnder(p, o)));
    }

    // ---- игры ----

    private static void FindGames(CheckState state, LauncherRecipe? recipe, IReadOnlyList<string> roots, string? gameFolder)
    {
        void Add(string name, string dir)
        {
            dir = ProgramFootprint.Norm(dir);
            if (state.Games.Count < 5 && Directory.Exists(dir) && !OnSystemDrive(dir) &&
                !ProgramFootprint.IsUnder(dir, state.MainFolder) && !ProgramFootprint.IsUnder(state.MainFolder, dir) &&
                !state.Games.Any(g => ProgramFootprint.IsUnder(dir, g.Folder) || ProgramFootprint.IsUnder(g.Folder, dir)))
            {
                state.Games.Add(new CheckGame(name, dir));
            }
        }

        if (!string.IsNullOrWhiteSpace(gameFolder))
        {
            Add(Path.GetFileName(gameFolder.TrimEnd('\\')), Path.GetFullPath(gameFolder));
            return;
        }

        if (recipe is not null)
        {
            foreach (var game in RecipeGameScanner.ScanInstalled(recipe, WindowsRegistryView.Instance).Where(g => g.InstallDir is not null))
            {
                Add(game.Name, game.InstallDir!);
            }
        }

        // Незнакомый лаунчер: любой путь на игровой диск, который он у себя записал и где лежит игра.
        var system = SystemRoot.TrimEnd('\\');
        var files = state.DataPaths.Append(state.MainFolder).SelectMany(PathMentions.Files).Where(f => !PathMentions.IsNoise(f)).Take(20000);
        var paths = files.SelectMany(f => PathMentions.ReadShared(f) is { } data ? PathMentions.Paths(data) : [])
            .Concat(roots.SelectMany(r => RegistryStrings(WindowsRegistryView.Instance, r, 6)).SelectMany(s => PathMentions.Paths(Encoding.UTF8.GetBytes(s.Text))))
            .Where(p => !p.StartsWith(system, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (GameFolderOf(path) is { } dir)
            {
                Add(Path.GetFileName(dir), dir);
            }
        }
    }

    // «D:\Games\WoT\win64\WoT.exe» → D:\Games\WoT. Библиотека (D:\Games) — папка одних папок;
    // игра — первая от корня папка, где уже лежат файлы и рядом есть exe.
    internal static string? GameFolderOf(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = parts.Length > 1 ? parts[0] + "\\" : "";
        foreach (var part in parts.Skip(1))
        {
            current = Path.Combine(current, part.Trim());
            try
            {
                if (!Directory.Exists(current))
                {
                    return null;
                }

                if (Directory.EnumerateFiles(current).Any(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) &&
                    Directory.EnumerateFiles(current, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }).Any())
                {
                    // Пакет линкера — не игра.
                    return ConfigStore.HasHiddenManifest(current) ? null : current;
                }
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    // ---- реестр ----

    internal static IEnumerable<(string Key, string Name, string Text)> RegistryStrings(IRegistryView registry, string key, int depth)
    {
        foreach (var name in registry.ValueNames(key))
        {
            var text = registry.Value(key, name) switch
            {
                string s => s,
                string[] lines => string.Join('\n', lines),
                _ => null
            };
            if (text is not null)
            {
                yield return (key, name, text);
            }
        }

        if (depth > 0)
        {
            foreach (var found in registry.SubKeyNames(key).SelectMany(sub => RegistryStrings(registry, key + "\\" + sub, depth - 1)))
            {
                yield return found;
            }
        }
    }

    internal static void CollectRegistry(CheckState state, IRegistryView registry, IReadOnlyList<string> roots)
    {
        bool MentionsGame(string text) => state.Games.Any(g => PathMentions.Contains(text, g.Folder));
        bool MentionsMain(string key) => RegistryStrings(registry, key, 6).Any(s => PathMentions.Contains(s.Text, state.MainFolder));

        foreach (var root in roots)
        {
            foreach (var (key, name, _) in RegistryStrings(registry, root, 6).Where(s => MentionsGame(s.Text)).ToList())
            {
                // Ветка игры (Installs\1875) снимается целиком. Корень вендора и ветка, где записан
                // сам лаунчер, — нет: их ставит установщик, в образе они есть.
                if (key.Equals(root, StringComparison.OrdinalIgnoreCase) || MentionsMain(key))
                {
                    state.GameValues.Add((key, name));
                }
                else if (!state.GameKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    state.GameKeys.Add(key);
                }
            }
        }

        // Игру издатель записывает и в свою ветку (Respawn\Apex), а не только в ветку лаунчера. Останься
        // она на месте, лаунчер нашёл бы игру по ней, и проверка соврала бы «не нужен». Чужая ветка,
        // поэтому снимаем одно значение, а не ключ.
        foreach (var vendors in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node", @"HKEY_CURRENT_USER\SOFTWARE" })
        {
            foreach (var root in registry.SubKeyNames(vendors).Where(n => !SystemVendors.Contains(n)).Select(n => vendors + "\\" + n).ToList())
            {
                foreach (var (key, name, _) in RegistryStrings(registry, root, 4)
                             .Where(s => PathValueName.IsMatch(s.Name) && !roots.Any(r => GameSync.KeyCoveredBy(s.Key, r)) && MentionsGame(s.Text)).ToList())
                {
                    state.GameValues.Add((key, name));
                }
            }
        }

        // Записи «Установка и удаление» самих игр: по ним лаунчеры тоже находят установленное.
        foreach (var uninstall in ProgramFootprint.UninstallRoots)
        {
            foreach (var key in registry.SubKeyNames(uninstall).Select(sub => uninstall + "\\" + sub))
            {
                if (state.Games.Any(g => ProgramFootprint.UninstallPointsInto(registry, key, g.Folder)) &&
                    !ProgramFootprint.UninstallPointsInto(registry, key, state.MainFolder))
                {
                    state.GameKeys.Add(key);
                }
            }
        }

        var keys = RollbackDrill.RootKeysOf(state.GameKeys);
        state.GameKeys.Clear();
        state.GameKeys.AddRange(keys);
        state.GameValues.RemoveAll(v => keys.Any(k => GameSync.KeyCoveredBy(v.Key, k)));

        // HKCU лаунчер пишет сам уже после установки. Ветку, где записана его папка, оставляем:
        // такую заводит установщик «для одного пользователя».
        foreach (var root in roots.Where(r => r.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) && registry.KeyExists(r) && !MentionsMain(r)))
        {
            state.UserKeys.Add(root);
        }
    }

    private static readonly HashSet<string> SystemVendors = new(StringComparer.OrdinalIgnoreCase)
        { "Microsoft", "Classes", "Policies", "WOW6432Node", "Clients", "RegisteredApplications" };

    private static readonly Regex PathValueName = new(@"install|path|dir|location|folder|root", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---- файлы ----

    // Слова, по которым видно, что в файле лежит вход в аккаунт. Вернуть копию такого файла значит
    // запустить лаунчер со старым токеном: сервер выдаст новый, а прежний на диске протухнет, и
    // человека выкинет из аккаунта уже после проверки.
    private static readonly Regex SessionWords = new(
        @"token|passw|session|cookie|rememberme|credential|refresh_|oauth|sso", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static void CollectFiles(CheckState state)
    {
        foreach (var file in state.DataPaths.SelectMany(PathMentions.Files))
        {
            Classify(state, file);
        }

        // Папка программы на игровом диске откат переживает, её файлы не трогаем.
        if (!OnSystemDrive(state.MainFolder))
        {
            return;
        }

        foreach (var file in PathMentions.Files(state.MainFolder))
        {
            if (Classify(state, file))
            {
                state.MainFiles.Add(file);
            }
        }
    }

    private static bool Classify(CheckState state, string file)
    {
        if (PathMentions.IsNoise(file) || PathMentions.ReadShared(file) is not { } data ||
            !state.Games.Any(g => PathMentions.Contains(data, g.Folder)))
        {
            return false;
        }

        var secret = SessionWords.IsMatch(Encoding.Latin1.GetString(data)) ||
                     Array.IndexOf(data, (byte)0) >= 0 && SessionWords.IsMatch(Encoding.Unicode.GetString(data));
        (secret ? state.SessionFiles : state.GameFiles).Add(file);
        return true;
    }
}
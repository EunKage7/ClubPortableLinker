using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace ClubPortableLinker;

public sealed record RegistrationResult(int Registered, int AlreadyVisible, int Unknown, int Failed);

// Прописывание игр обратно в платформу.
//
// Задача, которой раньше не было вовсе: линкер умел только СПРАШИВАТЬ платформу, что у неё
// установлено, и захватывать её ветки в пакет. Но в клубе постоянно наоборот — файлы игры
// на игровом диске есть, а записи о ней нет:
//
//   · игру принесли папкой с другой машины или восстановили из бэкапа;
//   · лаунчер переустановили, и он забыл библиотеку;
//   · игру перенесли на другой диск, и путь в ветке указывает в никуда;
//   · образ C: откатился, а ветки в пакет захвачены не были.
//
// Во всех этих случаях лаунчер показывает пустую библиотеку и предлагает качать игру заново.
// Здесь линкер выясняет по файлам самой игры, что это за игра, и восстанавливает записи.
//
// Записи не только пишутся в реестр этой машины, но и кладутся в пакет отдельными .reg —
// иначе на клубном ПК всё повторится после первого же отката образа.
public static class GameRegistrar
{
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");

    // Платформы БЕЗ рецепта, которые помнят установки файлами, а не реестром. Для них
    // отсутствие веток — норма, а не проблема. У платформ с рецептом это говорит сам рецепт:
    // Games.Discovery = "files" (Epic).
    private static readonly HashSet<string> FileBasedPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "Steam"
    };

    internal static bool IsFileBased(DiscoveredGame game) =>
        game.RecipeId is { } id && RecipeStore.Get(id)?.Games is { } games
            ? games.Discovery.Equals("files", StringComparison.OrdinalIgnoreCase)
            : FileBasedPlatforms.Contains(game.Platform);

    /// <summary>Есть ли у «файлового» лаунчера своя запись об игре в этой папке.</summary>
    internal static bool KnownToLauncher(DiscoveredGame game)
    {
        var dir = game.InstallDir.TrimEnd('\\', '/');
        bool Same(string? other) => other is not null &&
            string.Equals(other.Trim().Replace('/', '\\').TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase);

        try
        {
            if (game.RecipeId is { } id && RecipeStore.Get(id) is { Games.Files: not null } recipe)
            {
                return RecipeGameScanner.ScanInstalled(recipe, WindowsRegistryView.Instance).Any(g => Same(g.InstallDir));
            }

            // Steam: <библиотека>\steamapps\appmanifest_*.acf рядом с common\<папка игры>.
            var steamapps = Path.GetDirectoryName(Path.GetDirectoryName(dir));
            return steamapps is not null && Directory.Exists(steamapps) &&
                   Directory.EnumerateFiles(steamapps, "appmanifest_*.acf")
                       .Select(file => System.Text.RegularExpressions.Regex.Match(File.ReadAllText(file), "\"installdir\"\\s+\"([^\"]+)\""))
                       .Any(m => m.Success && m.Groups[1].Value.Equals(Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }
    }

    // Папка внутри пакета для восстановленных записей. Отдельно от Registry\Games (туда
    // пишет --sync-games захваченные ветки), чтобы было видно, что сделано руками линкера,
    // а что снято с живой машины.
    private const string RegisteredFolder = "Registered";

    public static RegistrationResult Register(
        AppProfile profile,
        IReadOnlyList<DiscoveredGame> games,
        bool apply,
        Action<string> log)
    {
        var portableRoot = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        var registered = 0;
        var alreadyVisible = 0;
        var unknown = 0;
        var failed = 0;

        foreach (var found in games)
        {
            var game = found;
            // В пакет платформы кладём только ЕЁ игры. Первый прогон это показал жёстко:
            // StarCraft II уехал в манифест пакета Ubisoft Connect — на клубной машине
            // такой пакет импортировал бы ветки Blizzard, а верификатор объявил бы их
            // чужими (registry_foreign_key) и был бы прав.
            //
            // В реестр машины запись всё равно вносим: оператор просил вернуть игру,
            // и она вернётся. Просто хранить её будет пакет своей платформы.
            var ours = BelongsToPackage(profile, game);
            if (!ours)
            {
                log($"  {game.Name} ({game.Platform}): другая платформа — в этот пакет не кладу.");
            }

            if (game.Standalone)
            {
                log($"  {game.Name}: платформа не опознана — регистрировать не в чем.");
                log($"      Такую игру упаковывают отдельной командой: --portable-game.");
                unknown++;
                continue;
            }

            if (game.RegistryPlan.Count == 0)
            {
                // Два разных случая, и путать их нельзя: у одного всё в порядке, у второго
                // нужна помощь оператора.
                if (IsFileBased(game))
                {
                    // Steam и Epic помнят игры своими файлами. Выдумывать за них запись опасно
                    // (Wargaming и Lesta — нет, их запись описана в рецепте), но и «всё в порядке» говорим, только если лаунчер игру
                    // действительно знает: принесённую папкой игру он не видит.
                    if (KnownToLauncher(game))
                    {
                        log($"  {game.Name} ({game.Platform}): платформа помнит игры файлами, запись об этой игре есть — ничего не меняю.");
                        alreadyVisible++;
                    }
                    else if (game.RecipeId is { } fileRecipe && RecipeStore.Get(fileRecipe) is { } recipe && GameFileWriter.Supports(recipe))
                    {
                        var problem = GameFileWriter.Write(recipe, [game.InstallDir], apply);
                        log($"  {game.Name} ({game.Platform})");
                        log($"      папка: {game.InstallDir}");
                        log(problem is null
                            ? $"      {(apply ? "вписано" : "впишу")} в {GameFileWriter.FilePath(GameFileWriter.FileWrite(recipe)!)}"
                            : $"      ОШИБКА: {problem}");
                        _ = problem is null ? registered++ : failed++;
                    }
                    else
                    {
                        log($"  {game.Name} ({game.Platform}): файлы игры есть, но {game.Platform} о ней НЕ ЗНАЕТ.");
                        log($"      Добавьте её в самом лаунчере: «Установить» (или «Импортировать») в папку {game.InstallDir}.");
                        unknown++;
                    }
                }
                else
                {
                    // Платформу опознали, а номер установки — нет. Прописать ветку с
                    // выдуманным номером хуже, чем не прописать: в лаунчере появится
                    // установка-призрак, которую он будет пытаться чинить.
                    log($"  {game.Name} ({game.Platform}): НЕ ОПРЕДЕЛЁН номер установки.");
                    log($"      Укажите его вручную: --register-games --game-id <номер>");
                    log($"      Номер виден в самом лаунчере или в ветке Uninstall прежней установки.");
                    unknown++;
                }

                continue;
            }

            // Последний рубеж перед .reg, который потом импортируется под админом на каждом
            // старте пакета: план мог прийти не из сканера (номер задан вручную, будущие
            // вызовы), поэтому проверяем здесь ещё раз тем же правилом.
            var refused = game.RegistryPlan
                .Select(value => (value, reason: RefusedValue(game, value)))
                .Where(item => item.reason is not null)
                .ToList();
            if (refused.Count > 0)
            {
                foreach (var (_, reason) in refused)
                {
                    log($"  {game.Name}: {reason} — не прописываю.");
                }

                game = game with { RegistryPlan = game.RegistryPlan.Except(refused.Select(r => r.value)).ToList() };
                if (game.RegistryPlan.Count == 0)
                {
                    failed++;
                    continue;
                }
            }

            if (AlreadyCorrect(game))
            {
                log($"  {game.Name}: уже видна платформе, путь совпадает — ничего не меняю.");
                alreadyVisible++;
                continue;
            }

            log($"  {game.Name} ({game.Platform})");
            log($"      папка: {game.InstallDir}");
            foreach (var value in game.RegistryPlan)
            {
                log($"      {value.Key}");
                log($"          {value.Name} = {value.Value}");
            }

            if (!apply)
            {
                registered++;
                continue;
            }

            // Чужую игру пишем во временный .reg: в реестр она попадёт, а в пакете
            // ей не место.
            var regFile = ours
                ? WriteRegFile(portableRoot, game, log)
                : WriteTempRegFile(game, log);

            if (regFile is null)
            {
                failed++;
                continue;
            }

            if (ImportRegFile(regFile))
            {
                log("      прописано в реестр этой машины");
            }
            else
            {
                log("      ОШИБКА: реестр не принял запись — игра останется невидимой");
                failed++;
                continue;
            }

            if (ours)
            {
                AttachToProfile(profile, game, regFile, portableRoot);
            }

            registered++;
        }

        return new RegistrationResult(registered, alreadyVisible, unknown, failed);
    }

    // Игра относится к платформе этого пакета? Сравниваем не только с именем профиля:
    // пакет может называться «BattleNet», а платформа — «Battle.net», поэтому смотрим
    // ещё и на пути ссылок пакета, как это делает PlatformGameScanner.ScanForProfile.
    internal static bool BelongsToPackage(AppProfile profile, DiscoveredGame game) =>
        BelongsToPackage(profile, game, RecipeStore.All);

    internal static bool BelongsToPackage(AppProfile profile, DiscoveredGame game, IEnumerable<LauncherRecipe> recipes)
    {
        // Платформа с рецептом: игра наша, если рецепт её платформы узнаёт этот пакет.
        if (game.RecipeId is not null)
        {
            var recipeIds = PlatformGameScanner.RecipesOfProfile(profile, recipes);
            if (recipeIds.Count > 0)
            {
                return recipeIds.Contains(game.RecipeId);
            }
        }


        var words = game.Platform
            .Split([' ', '.', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length >= 3)
            .ToList();

        if (words.Count == 0)
        {
            return false;
        }

        var haystack = new List<string> { profile.Name };
        haystack.AddRange(profile.AllLinks().Select(link => link.Source));

        var flat = string.Join(" ", haystack).Replace(".", "");
        return words.Any(word => flat.Contains(word.Replace(".", ""), StringComparison.OrdinalIgnoreCase));
    }

    // Можно ли писать эту запись игры. null — можно. Платформа без рецепта (GOG) — прежние
    // шаблоны из кода, их не трогаем.
    internal static string? RefusedValue(DiscoveredGame game, RegistryValue value, IEnumerable<LauncherRecipe>? recipes = null)
    {
        var all = (recipes ?? RecipeStore.All).ToList();
        var recipe = game.RecipeId is null
            ? null
            : all.FirstOrDefault(r => r.Id.Equals(game.RecipeId, StringComparison.OrdinalIgnoreCase));
        if (game.RecipeId is not null && recipe is null)
        {
            return $"рецепт «{game.RecipeId}» не найден";
        }

        if (recipe is null)
        {
            return null;
        }

        return GameWriteGuard.CheckTemplate(recipe, value) is null
            ? null
            : GameWriteGuard.CheckHook(recipe, value, all);
    }

    // Реестру запись нужна, пакету — нет. Такой .reg живёт до перезагрузки во временной
    // папке и никуда не уезжает.
    private static string? WriteTempRegFile(DiscoveredGame game, Action<string> log)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"cpl-register-{Guid.NewGuid():N}.reg");
            File.WriteAllText(path, BuildRegContent(game), new UnicodeEncoding(false, true));
            return path;
        }
        catch (Exception ex)
        {
            log($"      ОШИБКА записи .reg: {ex.Message}");
            return null;
        }
    }

    // Запись уже есть и указывает В ЭТУ ЖЕ папку — трогать нечего. Проверять обязательно:
    // иначе команда бодро «чинила» бы каждый прогон то, что не сломано, и оператор перестал
    // бы отличать реальные находки от шума.
    private static bool AlreadyCorrect(DiscoveredGame game)
    {
        foreach (var value in game.RegistryPlan)
        {
            var current = ReadValue(value.Key, value.Name);
            if (current is null)
            {
                return false;
            }

            // Пути сравниваем как пути: платформы пишут их то с прямыми слешами, то с
            // обратными, то с завершающим слешем, то без — «D:/Games/X/» и «D:\Games\X»
            // это одно и то же место.
            if (LooksLikePath(value.Value))
            {
                if (!SamePath(current, value.Value))
                {
                    return false;
                }
            }
            else if (!string.Equals(current.Trim(), value.Value.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool SamePath(string left, string right)
    {
        static string Normalize(string value) =>
            value.Replace('/', '\\').TrimEnd('\\').Trim();

        return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikePath(string value)
    {
        return value.Contains('\\') || value.Contains('/');
    }

    private static string? ReadValue(string key, string name)
    {
        var parts = key.TrimEnd('\\').Split('\\', 2);
        if (parts.Length < 2)
        {
            return null;
        }

        var hive = parts[0].ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => Registry.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => Registry.CurrentUser,
            "HKEY_CLASSES_ROOT" or "HKCR" => Registry.ClassesRoot,
            _ => null
        };

        try
        {
            using var sub = hive?.OpenSubKey(parts[1]);
            return sub?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    // Файл пишем в формате reg.exe (UTF-16 LE с BOM): его же импортирует Run.bat на клиенте.
    private static string? WriteRegFile(string portableRoot, DiscoveredGame game, Action<string> log)
    {
        try
        {
            var directory = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry", RegisteredFolder);
            Directory.CreateDirectory(directory);

            var fileName = SafeFileName($"{game.Platform}__{game.Name}") + ".reg";
            var path = Path.Combine(directory, fileName);

            File.WriteAllText(path, BuildRegContent(game), new UnicodeEncoding(false, true));
            return path;
        }
        catch (Exception ex)
        {
            log($"      ОШИБКА записи .reg: {ex.Message}");
            return null;
        }
    }

    internal static string BuildRegContent(DiscoveredGame game)
    {
        var content = new StringBuilder("Windows Registry Editor Version 5.00").AppendLine().AppendLine();
        foreach (var group in game.RegistryPlan.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            content.AppendLine($"[{group.Key}]");
            foreach (var value in group)
            {
                // Обратные слеши и кавычки в .reg экранируются, иначе путь
                // «D:\Games\X» превратился бы при импорте в «D:GamesX».
                var escaped = value.Value.Replace("\\", "\\\\").Replace("\"", "\\\"");
                content.AppendLine($"\"{value.Name}\"=\"{escaped}\"");
            }

            content.AppendLine();
        }

        return content.ToString();
    }

    private static bool ImportRegFile(string regFile)
    {
        try
        {
            var info = new ProcessStartInfo(RegExePath, $"import \"{regFile}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromMinutes(1));
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // Запись должна уехать в клуб вместе с пакетом, иначе на клиенте всё повторится после
    // первого отката образа. Кладём её в модуль игры — так же, как это делает --sync-games.
    private static void AttachToProfile(AppProfile profile, DiscoveredGame game, string regFile, string portableRoot)
    {
        var relative = Path.GetRelativePath(portableRoot, regFile).Replace('/', '\\');
        var token = @"{portableRoot}\" + relative;

        var module = profile.Games.FirstOrDefault(g =>
            string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase));

        if (module is null)
        {
            module = new GameModule { Name = game.Name, Enabled = true };
            profile.Games.Add(module);
        }

        if (!module.RegistryFiles.Contains(token, StringComparer.OrdinalIgnoreCase))
        {
            module.RegistryFiles.Add(token);
        }
    }

    private static string SafeFileName(string value)
    {
        var name = value;
        foreach (var bad in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(bad, '_');
        }

        return name.Length > 90 ? name[..90] : name;
    }
}

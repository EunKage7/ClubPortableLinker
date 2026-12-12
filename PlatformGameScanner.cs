using Microsoft.Win32;

namespace ClubPortableLinker;

// Одна установленная игра внутри платформы, как её видит сама платформа.
public sealed record InstalledGame(
    string Platform,
    string Name,
    string? InstallDir,
    IReadOnlyList<string> RegistryKeys,
    string Source);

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
    public static IReadOnlyList<InstalledGame> ScanAll(Action<string>? log = null)
    {
        var games = new List<InstalledGame>();
        foreach (var scan in new Func<IReadOnlyList<InstalledGame>>[]
                 {
                     ScanUbisoft, ScanEa, ScanBattleNet, ScanEpic, ScanGog, ScanSteam
                 })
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
    public static IReadOnlyList<InstalledGame> ScanForProfile(AppProfile profile, Action<string>? log = null)
    {
        var all = ScanAll(log);
        var hints = new[] { profile.Name }
            .Concat(profile.AllLinks().Select(l => l.Source))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        return all.Where(game => hints.Any(h => PlatformMatchesHint(game.Platform, h))).ToList();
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

        switch (platform)
        {
            case "Ubisoft Connect":
                yield return "Ubisoft";
                yield return "Uplay";
                yield return "UbisoftConnect";
                break;
            case "Battle.net":
                yield return "Battlenet";
                yield return "Blizzard";
                break;
            case "EA App":
                yield return "EA";
                yield return "EADesktop";
                yield return "Origin";
                break;
            case "GOG Galaxy":
                yield return "GOG";
                yield return "Galaxy";
                break;
            case "Epic":
                yield return "EpicGames";
                break;
        }
    }

    private static string ShortName(string value)
    {
        var leaf = value.Replace('/', '\\').TrimEnd('\\');
        var idx = leaf.LastIndexOf('\\');
        return idx >= 0 ? leaf[(idx + 1)..] : leaf;
    }

    // ── Ubisoft Connect ───────────────────────────────────────────────────────────
    // Ставит игру куда угодно, а путь запоминает в HKLM\...\Ubisoft\Launcher\Installs\<id>.
    // Именно эта ветка и теряется на бездисковом клиенте.
    private static IReadOnlyList<InstalledGame> ScanUbisoft()
    {
        var games = new List<InstalledGame>();
        const string root = @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        using var key = Registry.LocalMachine.OpenSubKey(root);
        if (key is null)
        {
            return games;
        }

        foreach (var id in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(id);
            var dir = sub?.GetValue("InstallDir") as string;
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            dir = dir.Replace('/', '\\').TrimEnd('\\');
            games.Add(new InstalledGame(
                "Ubisoft Connect",
                NameFromFolder(dir, "Ubisoft-игра " + id),
                dir,
                [$@"HKEY_LOCAL_MACHINE\{root}\{id}"],
                "реестр Ubisoft Launcher\\Installs"));
        }

        return games;
    }

    // ── EA App ────────────────────────────────────────────────────────────────────
    // Путь установки лежит в HKLM\SOFTWARE\WOW6432Node\EA Games\<игра>\Install Dir.
    private static IReadOnlyList<InstalledGame> ScanEa()
    {
        var games = new List<InstalledGame>();
        foreach (var root in new[] { @"SOFTWARE\WOW6432Node\EA Games", @"SOFTWARE\EA Games" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(root);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                var dir = (sub?.GetValue("Install Dir") ?? sub?.GetValue("InstallDir")) as string;
                games.Add(new InstalledGame(
                    "EA App",
                    name,
                    string.IsNullOrWhiteSpace(dir) ? null : dir.TrimEnd('\\'),
                    [$@"HKEY_LOCAL_MACHINE\{root}\{name}"],
                    "реестр EA Games"));
            }
        }

        return games;
    }

    // ── Battle.net ────────────────────────────────────────────────────────────────
    // Blizzard раскладывает данные об игре по ДВУМ местам, и путь — не там, где ждёшь:
    //   • HKLM\...\Blizzard Entertainment\<игра> — только Capabilities (протоколы), пути нет;
    //   • HKLM\...\Uninstall\<игра>\InstallLocation — вот здесь настоящий путь.
    // Поймано живьём на StarCraft II: сканер видел игру, но говорил «папка неизвестна».
    // Для клиента в пакет нужны ОБЕ ветки: по первой лаунчер понимает, что игра
    // зарегистрирована, по второй — где она лежит.
    private static IReadOnlyList<InstalledGame> ScanBattleNet()
    {
        var games = new List<InstalledGame>();
        var uninstall = ReadUninstallEntries();

        foreach (var root in new[] { @"SOFTWARE\WOW6432Node\Blizzard Entertainment", @"SOFTWARE\Blizzard Entertainment" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(root);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetSubKeyNames())
            {
                if (name.Equals("Battle.net", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Agent", StringComparison.OrdinalIgnoreCase))
                {
                    continue;   // это сам клиент, а не игра
                }

                using var sub = key.OpenSubKey(name);
                var dir = (sub?.GetValue("InstallPath") ?? sub?.GetValue("InstallLocation")) as string;

                var keys = new List<string> { $@"HKEY_LOCAL_MACHINE\{root}\{name}" };
                var source = "реестр Blizzard Entertainment";

                if (uninstall.TryGetValue(name, out var entry))
                {
                    if (string.IsNullOrWhiteSpace(dir))
                    {
                        dir = entry.InstallLocation;
                    }

                    keys.Add(entry.RegistryKey);
                    source += " + запись Uninstall";
                }

                games.Add(new InstalledGame(
                    "Battle.net",
                    name,
                    string.IsNullOrWhiteSpace(dir) ? null : dir!.TrimEnd('\\'),
                    keys,
                    source));
            }
        }

        return games;
    }

    private sealed record UninstallEntry(string RegistryKey, string? InstallLocation, string? Publisher);

    // Ветка Uninstall — общий для Windows справочник «что установлено и где». Многие
    // платформы кладут InstallLocation только сюда, поэтому она полезна не одному Blizzard.
    private static Dictionary<string, UninstallEntry> ReadUninstallEntries()
    {
        var map = new Dictionary<string, UninstallEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
                 {
                     @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                     @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
                 })
        {
            using var key = Registry.LocalMachine.OpenSubKey(root);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub is null)
                    {
                        continue;
                    }

                    var display = sub.GetValue("DisplayName") as string;
                    var location = sub.GetValue("InstallLocation") as string;
                    var publisher = sub.GetValue("Publisher") as string;
                    var entry = new UninstallEntry(
                        $@"HKEY_LOCAL_MACHINE\{root}\{name}",
                        string.IsNullOrWhiteSpace(location) ? null : location.TrimEnd('\\'),
                        publisher);

                    // Ключ ветки и DisplayName могут различаться («StarCraft II» против
                    // «StarCraft II 5.0.14») — кладём оба, чтобы найти по любому из них.
                    map[name] = entry;
                    if (!string.IsNullOrWhiteSpace(display))
                    {
                        map[display!] = entry;
                    }
                }
                catch
                {
                    // недоступная ветка — просто пропускаем
                }
            }
        }

        return map;
    }

    // ── Epic Games ────────────────────────────────────────────────────────────────
    // Epic хранит игры не в реестре, а манифестами .item в ProgramData — их и читаем.
    // Для клуба это проще: файл манифеста уезжает в пакет вместе с папкой ProgramData.
    private static IReadOnlyList<InstalledGame> ScanEpic()
    {
        var games = new List<InstalledGame>();
        var manifests = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests))
        {
            return games;
        }

        foreach (var file in Directory.EnumerateFiles(manifests, "*.item"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                var rootEl = doc.RootElement;
                var name = rootEl.TryGetProperty("DisplayName", out var d) ? d.GetString() : null;
                var dir = rootEl.TryGetProperty("InstallLocation", out var i) ? i.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                games.Add(new InstalledGame(
                    "Epic",
                    name!,
                    string.IsNullOrWhiteSpace(dir) ? null : dir!.TrimEnd('\\'),
                    [],   // реестр не нужен: путь живёт в манифесте
                    "манифест " + Path.GetFileName(file)));
            }
            catch
            {
                // битый манифест — не повод падать
            }
        }

        return games;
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

    private static string NameFromFolder(string dir, string fallback)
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

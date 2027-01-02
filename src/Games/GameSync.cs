using System.Diagnostics;

namespace ClubPortableLinker;

// Что линкер думает про конкретную игру платформы.
public sealed record GameCoverage(
    InstalledGame Game,
    bool InManifest,
    bool RegistryCovered,
    bool DataOnSystemDrive)
{
    // Увидит ли эту игру лаунчер на клубном ПК после отката образа C:.
    //
    // Файлы на системном диске убивают видимость ЛЮБОЙ игры, с реестром или без: после
    // отката образа ветка вернётся из пакета и будет указывать в стёртую папку. Раньше для
    // платформ с реестром это условие терялось, и игра Ubisoft, установленная в
    // «C:\Program Files (x86)\…» (дефолт установщика!), получала бодрое «видна на клиенте».
    public bool VisibleOnClient => !DataOnSystemDrive
        && (Game.RegistryKeys.Count == 0 || (InManifest && RegistryCovered));

    // Папку удалось определить? У некоторых записей её нет вовсе (StarCraft II Editor —
    // часть основной игры и своей папки не имеет). Врать «видна на клиенте», не зная, где
    // лежат файлы, нельзя: оператор поверит и увезёт пакет в клуб непроверенным.
    public bool InstallDirKnown => !string.IsNullOrWhiteSpace(Game.InstallDir);

    public string Verdict => VisibleOnClient
        ? InstallDirKnown
            ? "видна на клиенте"
            : "папка игры не определена — проверьте запуском"
        : DataOnSystemDrive
            ? "НЕ будет видна: файлы на C:, откатятся с образом"
            : Game.RegistryKeys.Count > 0 && !RegistryCovered
                ? "НЕ будет видна: нет reg в пакете"
                : "НЕ будет видна";
}

// Синхронизация «что реально установлено в платформе» с содержимым пакета.
//
// Ради этого линкер и существует: на бездисковом клубном ПК C: откатывается при каждой
// перезагрузке. Файлы игры лежат на игровом диске и никуда не денутся, а вот запись
// «игра установлена вот здесь» живёт в реестре — и исчезает. Лаунчер показывает пустую
// библиотеку и предлагает скачать 60 ГБ заново.
//
// Раньше это была ручная дисциплина оператора: снял снимок реестра → поставил игру →
// нажал «Сохранить reg игры». Пропустил одну игру — узнал об этом в клубе от клиента.
// Теперь линкер сам спрашивает у платформы её список игр и говорит прямо, какие из них
// клиент увидит, а какие нет.
public static class GameSync
{
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");

    // Разбор: что установлено в платформе и что из этого доедет до клиента.
    public static IReadOnlyList<GameCoverage> Analyze(AppProfile profile, Action<string>? log = null)
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return Analyze(
            // Игры, чьей папки на игровом диске нет, в разбор не берём. Лаунчер помнит удалённую
            // игру в своём реестре, и без этого фильтра захват тащил бы её reg в пакет снова и
            // снова — даже сразу после --sync-games --prune. Нет диска целиком (не воткнули
            // USB) — тоже не захватываем: пусть сначала появится.
            PlatformGameScanner.ScanForProfile(profile, log).Where(g => !FolderGone(g, systemRoot)),
            profile.Games.Select(g => g.Name),
            ReadCoveredRegistryKeys(profile),
            Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
    }

    // Чистое ядро без реестра и файлов: его и проверяют тесты. Сюда приходит уже
    // собранная картина мира — что установлено, что знает манифест, какие ветки покрыты.
    internal static IReadOnlyList<GameCoverage> Analyze(
        IEnumerable<InstalledGame> games,
        IEnumerable<string> manifestGameNames,
        IReadOnlyCollection<string> coveredRegistryKeys,
        string systemRoot)
    {
        var known = new HashSet<string>(manifestGameNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<GameCoverage>();

        foreach (var game in games)
        {
            var inManifest = known.Contains(game.Name);
            var regCovered = game.RegistryKeys.Count == 0
                || game.RegistryKeys.All(k => coveredRegistryKeys.Any(c => KeyCoveredBy(k, c)));
            var onSystem = !string.IsNullOrWhiteSpace(game.InstallDir)
                && game.InstallDir!.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase);

            result.Add(new GameCoverage(game, inManifest, regCovered, onSystem));
        }

        return result;
    }

    internal static bool FolderGone(InstalledGame game, string systemRoot)
    {
        if (string.IsNullOrWhiteSpace(game.InstallDir)
            || game.InstallDir!.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;   // папка неизвестна или на C: — это другие вердикты, не «удалена»
        }

        try
        {
            return !Directory.Exists(game.InstallDir) && !File.Exists(game.InstallDir);
        }
        catch
        {
            return false;
        }
    }

    // Ветка покрыта, только если совпадает целиком или лежит ВНУТРИ покрытой (граница «\\»).
    // Голый StartsWith объявлял «Installs\\4» покрытием для «Installs\\46», а
    // «World of Warcraft» — покрытием для «World of Warcraft Classic»: разные игры,
    // и вторая на клиенте не появилась бы.
    internal static bool KeyCoveredBy(string key, string covered)
    {
        if (string.IsNullOrWhiteSpace(covered))
        {
            return false;
        }

        var k = key.TrimEnd('\\');
        var c = covered.TrimEnd('\\');
        return k.Equals(c, StringComparison.OrdinalIgnoreCase)
            || k.StartsWith(c + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // Захватить в пакет то, чего в нём не хватает: ветки реестра новых игр.
    // Файлы игры не трогаем: она может лежать на игровом диске — там ей и место.
    public static int Sync(AppProfile profile, string portableRoot, Action<string> log) =>
        Sync(profile, portableRoot, Analyze(profile, log), log);

    internal static int Sync(AppProfile profile, string portableRoot, IReadOnlyList<GameCoverage> games, Action<string> log)
    {
        var added = 0;
        var gamesDir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry", "Games");

        foreach (var coverage in games)
        {
            var game = coverage.Game;
            if (coverage.VisibleOnClient && coverage.InManifest)
            {
                log($"  ✔ {game.Name}: уже в пакете, клиент увидит");
                continue;
            }

            if (game.RegistryKeys.Count == 0)
            {
                // Epic/Steam: видимость даёт не реестр, а манифесты и файлы. Захватывать
                // нечего — но если игра лежит на системном диске, предупреждаем.
                log(coverage.DataOnSystemDrive
                    ? $"  ⚠ {game.Name}: файлы на C: ({game.InstallDir}) — перенесите игру на игровой диск"
                    : $"  ✔ {game.Name}: реестр не нужен ({game.Source})");
                continue;
            }

            Directory.CreateDirectory(gamesDir);
            var module = profile.Games.FirstOrDefault(g => g.Name.Equals(game.Name, StringComparison.OrdinalIgnoreCase));
            if (module is { Enabled: false })
            {
                // Игру выключили галочкой — её reg лежит *.reg.off. Новый экспорт в *.reg тайком
                // вернул бы её на клиент: Run.bat импортирует все *.reg глобом.
                log($"  · {game.Name}: выключена в пакете галочкой — не захватываю. Включи галочку, если нужна.");
                continue;
            }

            if (module is null)
            {
                module = new GameModule { Name = game.Name, Enabled = true };
                profile.Games.Add(module);
            }

            var exported = 0;
            foreach (var key in game.RegistryKeys)
            {
                // В имя добавляем короткий отпечаток ПОЛНОГО пути ветки. У Blizzard обе
                // ветки одной игры кончаются одинаково («…\\Blizzard Entertainment\\StarCraft II»
                // и «…\\Uninstall\\StarCraft II»), и файл второй молча затирал первую:
                // в пакет уезжала половина регистрации, а игра навсегда оставалась невидимой.
                var fileName = SafeFileName(game.Name) + "__" + SafeFileName(LeafOf(key))
                    + "_" + ShortHash(key) + ".reg";
                var filePath = Path.Combine(gamesDir, fileName);
                if (!RunReg($"export \"{key}\" \"{filePath}\" /y"))
                {
                    log($"  ✖ {game.Name}: не удалось экспортировать {key}");
                    continue;
                }

                // «reg import» не умеет читать многострочные строковые значения, которые
                // «reg export» только что записал, — значение восстановилось бы пустым.
                RegistryExportFix.NormalizeMultilineValues(filePath);
                if (!PackageTrust.KeepExport(filePath, key, line => log("  " + line)))
                {
                    continue;
                }

                var token = @"{portableRoot}\" + ConfigStore.PortableDirectoryName + @"\Registry\Games\" + fileName;
                if (!module.RegistryFiles.Contains(token, StringComparer.OrdinalIgnoreCase))
                {
                    module.RegistryFiles.Add(token);
                }

                exported++;
            }

            if (exported > 0)
            {
                added++;
                log($"  + {game.Name}: захвачено веток реестра — {exported} ({game.Source})");
            }
        }

        return added;
    }

    // Ветки, которые пакет уже покрывает своими reg-файлами (и платформы, и игр).
    internal static List<string> ReadCoveredRegistryKeys(AppProfile profile)
    {
        var keys = new List<string>();
        foreach (var file in profile.AllRegistryFiles())
        {
            try
            {
                var path = PathTokens.Expand(file, profile);
                if (!File.Exists(path))
                {
                    continue;
                }

                foreach (var line in File.ReadLines(path))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                    {
                        keys.Add(trimmed[1..^1].TrimStart('-'));
                    }
                }
            }
            catch
            {
                // нечитаемый reg — просто не считаем его покрытием
            }
        }

        return keys;
    }

    // Короткий устойчивый отпечаток ветки: различает ключи, у которых совпал хвост.
    private static string ShortHash(string value)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value.ToUpperInvariant()));
        return Convert.ToHexString(bytes)[..6];
    }

    private static string LeafOf(string key)
    {
        var idx = key.LastIndexOf('\\');
        return idx >= 0 ? key[(idx + 1)..] : key;
    }

    private static string SafeFileName(string value)
    {
        var safe = new string(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return safe.Trim().Length == 0 ? "game" : safe.Trim();
    }

    private static bool RunReg(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(RegExePath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (process is null)
            {
                return false;
            }

            // Потоки обязательно вычитываем: заполненный pipe подвесил бы и reg.exe, и нас.
            var error = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            error.GetAwaiter().GetResult();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

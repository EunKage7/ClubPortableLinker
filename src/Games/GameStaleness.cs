using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

// Путь установки, найденный в reg-файле игры: какой файл, какая ветка, какое значение.
public sealed record GameRegPath(string RegFile, string Key, string ValueName, string Path);

public enum GamePathState
{
    /// <summary>В reg игры нет пути на игровом диске — судить не по чему.</summary>
    Unknown,
    /// <summary>Папка игры на месте.</summary>
    Ok,
    /// <summary>Папки нет на старой букве, но она есть на другом диске (диск переназвали, пакет увезли на сервер с E:).</summary>
    WrongDrive,
    /// <summary>Диска из reg сейчас нет вовсе — игру не трогаем: диск могли просто не подключить.</summary>
    DriveAbsent,
    /// <summary>Диск на месте, папки игры нет нигде — игру удалили или перенесли.</summary>
    Missing
}

// Итог по одной игре пакета.
public sealed record GameStaleness(
    GameModule Game,
    GamePathState State,
    IReadOnlyList<GameRegPath> Paths,
    string? NewRoot = null,
    bool LibraryPresent = false)
{
    public GameRegPath? Primary => Paths.Count > 0 ? Paths[0] : null;

    // Удалять регистрацию можно, только когда уверены, что игру именно удалили: диск на месте
    // и папка библиотеки (родитель папки игры) тоже. Нет библиотеки целиком — скорее
    // переименовали/не докопировали, а не удалили, и молча стирать регистрацию нельзя.
    public bool SafeToPrune => State == GamePathState.Missing && LibraryPresent;
}

// Пакет не протухает: игры, которых уже нет, и игры, уехавшие на другую букву.
//
// Зачем. Регистрация игры лежит в пакете .reg-файлом и импортируется на каждом клиенте.
//  • Игру удалили с игрового диска, а .reg остался → лаунчер показывает её «установленной»,
//    юзер жмёт «Играть», лаунчер начинает качать 60 ГБ заново — на C:, который откатится.
//  • Путь в .reg зашит буквой (D:\Games\… или D:/Games/… у Ubisoft). Пакет увезли на сервер,
//    где игровой диск E:, или переназвали диск → все игры пакета «пропали», хотя файлы целы.
// Раньше ни проверка, ни обслуживание этого не видели (в verify не было ни одного кода про
// папку игры из .reg), а GameSync чистил только пропавшие reg-файлы, а не пропавшие игры.
//
// Что делаем:
//  • game_path_wrong_drive — переписываем букву в .reg игры (оригинал — в .portable\Removed).
//  • game_files_missing    — с --prune убираем .reg игры в карантин .portable\Removed.
// Файлы игр не трогаем никогда: линкер их только линкует, а не владеет ими.
public static class GameStalenessCheck
{
    // Имена значений, где лаунчеры держат папку игры. Порядок = приоритет: первое найденное
    // становится «главным» путём игры (по нему ищем другую букву и папку библиотеки).
    //  Ubisoft — InstallDir, EA — Install Dir, Blizzard — InstallPath, Uninstall — InstallLocation,
    //  Rockstar/GTA — InstallFolder. «Path» — последним: имя слишком общее, но лишний путь
    //  может только помочь признать игру живой (Missing требует, чтобы не было НИ ОДНОГО).
    private static readonly string[] InstallValueNames =
    [
        "InstallDir", "Install Dir", "InstallLocation", "InstallPath", "Install Path",
        "InstallFolder", "InstallDirectory", "GameInstallDir", "GamePath", "Path"
    ];

    private static readonly Regex StringValue = new(
        "^\"(?<name>(?:[^\"\\\\]|\\\\.)*)\"=\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"\\s*$",
        RegexOptions.Compiled);

    private static readonly Regex AbsolutePath = new(@"^[A-Za-z]:[\\/]", RegexOptions.Compiled);

    // ─── чтение .reg ────────────────────────────────────────────────────────────────

    public static IReadOnlyList<GameRegPath> ReadInstallPaths(string regFile)
    {
        try
        {
            return ParseInstallPaths(File.ReadAllText(regFile, DetectEncoding(regFile)), regFile);
        }
        catch
        {
            return [];
        }
    }

    // Чистое ядро для тестов. Берём только строковые значения "Имя"="X:\…": hex(2)/hex(1)
    // (раскрываемые и многострочные строки) лаунчеры для папки игры не используют.
    internal static IReadOnlyList<GameRegPath> ParseInstallPaths(string text, string regFile)
    {
        var found = new List<(int Priority, GameRegPath Path)>();
        string? key = null;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                // «[-ветка]» — удаление ветки, путей в ней нет.
                key = line.StartsWith("[-", StringComparison.Ordinal) ? null : line[1..^1];
                continue;
            }

            if (key is null)
            {
                continue;
            }

            var match = StringValue.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var name = Unescape(match.Groups["name"].Value);
            var priority = Array.FindIndex(InstallValueNames, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (priority < 0)
            {
                continue;
            }

            var value = Unescape(match.Groups["value"].Value).Trim();
            if (!AbsolutePath.IsMatch(value))
            {
                continue;
            }

            found.Add((priority, new GameRegPath(regFile, key, name, value)));
        }

        return found.OrderBy(f => f.Priority).Select(f => f.Path).ToList();
    }

    // ─── разбор ─────────────────────────────────────────────────────────────────────

    public static IReadOnlyList<GameStaleness> Analyze(AppProfile profile)
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var roots = CandidateRoots(systemRoot);
        var result = new List<GameStaleness>();

        // Выключенные галочкой игры не проверяем: их reg лежит *.reg.off и не импортируется,
        // а «файла reg нет» по ним — не находка (и чистка не должна вычёркивать их из манифеста).
        foreach (var game in profile.Games.Where(g => g.Enabled))
        {
            var paths = game.RegistryFiles
                .Select(entry => SafeFullPath(PathTokens.Expand(entry, profile)))
                .OfType<string>()
                .Where(File.Exists)
                .SelectMany(ReadInstallPaths)
                .ToList();

            result.Add(Classify(game, paths, systemRoot, PathExists, DriveReady, roots));
        }

        return result;
    }

    /// <summary>Папки игр не на системном диске, как они записаны в .reg пакета.</summary>
    internal static IReadOnlyList<string> InstallFolders(AppProfile profile)
    {
        var systemRoot = NormalizeRoot(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        return [.. profile.Games.Where(g => g.Enabled)
            .SelectMany(g => g.RegistryFiles)
            .Select(entry => SafeFullPath(PathTokens.Expand(entry, profile)))
            .OfType<string>().Where(File.Exists)
            .SelectMany(ReadInstallPaths)
            .Select(p => Normalize(p.Path).TrimEnd('\\'))
            .Where(p => !RootOf(p).Equals(systemRoot, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    // Чистое ядро: файловая система приходит делегатами, его и гоняют тесты.
    internal static GameStaleness Classify(
        GameModule game,
        IReadOnlyList<GameRegPath> paths,
        string systemRoot,
        Func<string, bool> exists,
        Func<string, bool> driveReady,
        IReadOnlyList<string> roots)
    {
        // Пути на системном диске — отдельная беда (откатятся с образом), её ловит
        // game_not_visible_on_client. Здесь судим только по игровым дискам.
        var candidates = paths
            .Where(p => !RootOf(p.Path).Equals(NormalizeRoot(systemRoot), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            return new GameStaleness(game, GamePathState.Unknown, paths);
        }

        if (candidates.Any(p => exists(Normalize(p.Path))))
        {
            return new GameStaleness(game, GamePathState.Ok, candidates);
        }

        var primary = Normalize(candidates[0].Path);
        var oldRoot = RootOf(primary);
        var tail = primary[oldRoot.Length..];

        foreach (var root in roots)
        {
            var candidateRoot = NormalizeRoot(root);
            if (candidateRoot.Equals(oldRoot, StringComparison.OrdinalIgnoreCase)
                || candidateRoot.Equals(NormalizeRoot(systemRoot), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (tail.Length > 0 && exists(candidateRoot + tail))
            {
                return new GameStaleness(game, GamePathState.WrongDrive, candidates, candidateRoot);
            }
        }

        if (!driveReady(oldRoot))
        {
            return new GameStaleness(game, GamePathState.DriveAbsent, candidates);
        }

        var parent = Path.GetDirectoryName(primary.TrimEnd('\\'));
        var libraryPresent = !string.IsNullOrEmpty(parent) && exists(parent);
        return new GameStaleness(game, GamePathState.Missing, candidates, LibraryPresent: libraryPresent);
    }

    // ─── починка ────────────────────────────────────────────────────────────────────

    /// <summary>Итог наведения порядка: сколько игр переписано на новую букву и сколько убрано.</summary>
    public sealed record TidyResult(int Retargeted, int Pruned, int Skipped)
    {
        public bool Changed => Retargeted > 0 || Pruned > 0;
    }

    /// <summary>
    /// Переписать букву диска у игр, уехавших на другой диск, и (с <paramref name="prune"/>)
    /// убрать регистрацию удалённых игр. Оригиналы .reg — в .portable\Removed\&lt;время&gt;.
    /// Без <paramref name="apply"/> — только план. Манифест сохраняет и целостность
    /// пересчитывает вызывающий, если <see cref="TidyResult.Changed"/>.
    /// </summary>
    /// <param name="onlyToRoot">Переписывать букву только на этот диск (обслуживание: туда,
    /// где лежит сам пакет). null — на любой, где нашлась игра.</param>
    /// <param name="pruneOnly">Какие из удалённых игр убирать (слежение: только те, чей срок
    /// вышел). null — все.</param>
    public static TidyResult Tidy(
        AppProfile profile,
        string portableRoot,
        bool prune,
        bool apply,
        Action<string> log,
        bool force = false,
        string? onlyToRoot = null,
        Func<GameStaleness, bool>? pruneOnly = null)
    {
        var retargeted = 0;
        var pruned = 0;
        var skipped = 0;
        string? quarantine = null;

        string Quarantine()
        {
            quarantine ??= Path.Combine(
                portableRoot, ConfigStore.PortableDirectoryName, PackageCleaner.QuarantineFolderName,
                "games-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(quarantine);
            return quarantine;
        }

        foreach (var item in Analyze(profile))
        {
            var name = item.Game.Name;
            switch (item.State)
            {
                case GamePathState.WrongDrive:
                {
                    var oldRoot = RootOf(Normalize(item.Primary!.Path));
                    if (onlyToRoot is not null
                        && !NormalizeRoot(onlyToRoot).Equals(item.NewRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        log($"  ⚠ {name}: папка игры нашлась на {item.NewRoot}, а reg указывает на {oldRoot}. Переписать: --sync-games --package \"…\"");
                        skipped++;
                        continue;
                    }

                    log($"  ↻ {name}: игра на {item.NewRoot}, в reg — {oldRoot}" + (apply ? " → переписываю" : " (план)"));
                    if (!apply)
                    {
                        retargeted++;
                        continue;
                    }

                    var files = item.Paths.Select(p => p.RegFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var ok = true;
                    foreach (var file in files)
                    {
                        var dirs = item.Paths
                            .Where(p => p.RegFile.Equals(file, StringComparison.OrdinalIgnoreCase))
                            .Select(p => Normalize(p.Path))
                            .Where(p => RootOf(p).Equals(oldRoot, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        try
                        {
                            File.Copy(file, Path.Combine(Quarantine(), Path.GetFileName(file)), overwrite: true);
                            var encoding = DetectEncoding(file);
                            var text = File.ReadAllText(file, encoding);
                            WriteAtomically(file, RetargetText(text, dirs, item.NewRoot!), encoding);
                        }
                        catch (Exception ex)
                        {
                            ok = false;
                            log($"    не удалось переписать {Path.GetFileName(file)}: {ex.Message}");
                        }
                    }

                    if (ok)
                    {
                        retargeted++;
                    }

                    break;
                }

                case GamePathState.Missing:
                {
                    var where = Normalize(item.Primary!.Path);
                    if (!prune || pruneOnly?.Invoke(item) == false)
                    {
                        log($"  ✖ {name}: папки игры нет ({where}) — лаунчер покажет её установленной и начнёт качать заново. Убрать регистрацию: --sync-games --prune");
                        skipped++;
                        continue;
                    }

                    if (!item.SafeToPrune && !force)
                    {
                        log($"  ⚠ {name}: нет и папки игры, и папки библиотеки ({Path.GetDirectoryName(where.TrimEnd('\\'))}). " +
                            "Похоже, библиотеку переименовали или не подключили — регистрацию не трогаю. Если игру удалили: --prune --force");
                        skipped++;
                        continue;
                    }

                    log($"  − {name}: папки игры нет ({where})" + (apply ? " → reg в карантин" : " (план: reg в карантин)"));
                    pruned++;
                    if (!apply)
                    {
                        continue;
                    }

                    var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in item.Game.RegistryFiles)
                    {
                        var file = SafeFullPath(PathTokens.Expand(entry, profile));
                        if (file is null || !File.Exists(file))
                        {
                            moved.Add(entry);   // файла нет — строка в манифесте тоже не нужна
                            continue;
                        }

                        try
                        {
                            File.Move(file, Path.Combine(Quarantine(), Path.GetFileName(file)), overwrite: true);
                            moved.Add(entry);
                        }
                        catch (Exception ex)
                        {
                            log($"    не удалось убрать {Path.GetFileName(file)}: {ex.Message}");
                        }
                    }

                    item.Game.RegistryFiles = item.Game.RegistryFiles.Where(e => !moved.Contains(e)).ToList();

                    // Модуль без ссылок и запуска после чистки пуст — убираем целиком. Отключать
                    // (Enabled=false) нельзя: если игру поставят снова, GameSync допишет reg в
                    // ВЫКЛЮЧЕННЫЙ модуль, и клиент её так и не увидит.
                    if (item.Game.RegistryFiles.Count == 0 && item.Game.Links.Count == 0 && item.Game.Batches.Count == 0)
                    {
                        profile.Games.Remove(item.Game);
                    }

                    break;
                }

                case GamePathState.DriveAbsent:
                    log($"  ⚠ {name}: диска {RootOf(Normalize(item.Primary!.Path))} сейчас нет — регистрацию не трогаю.");
                    skipped++;
                    break;
            }
        }

        if (apply && quarantine is not null)
        {
            log($"  Оригиналы reg — в {quarantine}");
        }

        return new TidyResult(retargeted, pruned, skipped);
    }

    // Подменить букву у папок игры в тексте .reg. Ищем обе формы записи: экранированную
    // («D:\\Games\\X» — так пишет reg export) и с прямыми слешами («D:/Games/X» — Ubisoft).
    // Меняем только префиксы известных папок игры, а не все «D:» подряд: в той же ветке может
    // лежать путь на другой, правильный диск.
    internal static string RetargetText(string text, IEnumerable<string> dirs, string newRoot)
    {
        var letter = NormalizeRoot(newRoot)[..1];
        foreach (var dir in dirs.Select(d => d.TrimEnd('\\')).Where(d => d.Length > 3).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tail = dir[1..];   // «:\Games\X»
            var escaped = tail.Replace("\\", "\\\\");
            var slashed = tail.Replace('\\', '/');
            foreach (var form in new[] { escaped, slashed })
            {
                // Граница справа: после папки — разделитель, кавычка или конец, чтобы
                // «D:\Games\Far Cry» не переписал «D:\Games\Far Cry 5» чужой игры.
                var pattern = "(?<![A-Za-z])[A-Za-z]" + Regex.Escape(form) + "(?=[\\\\/\"]|$)";
                text = Regex.Replace(
                    text,
                    pattern,
                    m => letter + m.Value[1..],
                    RegexOptions.IgnoreCase | RegexOptions.Multiline);
            }
        }

        return text;
    }

    // ─── мелочи ─────────────────────────────────────────────────────────────────────

    private static IReadOnlyList<string> CandidateRoots(string systemRoot)
    {
        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network && d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .Where(r => !NormalizeRoot(r).Equals(NormalizeRoot(systemRoot), StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static bool PathExists(string path)
    {
        try
        {
            return Directory.Exists(path) || File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool DriveReady(string root)
    {
        try
        {
            return new DriveInfo(root).IsReady;
        }
        catch
        {
            return false;
        }
    }

    internal static string Normalize(string path) => path.Replace('/', '\\');

    internal static string RootOf(string path) => NormalizeRoot(path.Length >= 2 ? path[..2] : path);

    private static string NormalizeRoot(string root) => char.ToUpperInvariant(root[0]) + @":\";

    private static string? SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static string Unescape(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length && (value[i + 1] == '\\' || value[i + 1] == '"'))
            {
                result.Append(value[i + 1]);
                i++;
                continue;
            }

            result.Append(value[i]);
        }

        return result.ToString();
    }

    // reg export пишет UTF-16LE с BOM; рукописные .reg бывают UTF-8 и ANSI (REGEDIT4).
    // Пишем обратно в той же кодировке — иначе reg import прочитает кракозябры в путях с
    // кириллицей. Правило одно на весь линкер — RegistryExportFix.DetectEncoding.
    internal static Encoding DetectEncoding(string path) => RegistryExportFix.DetectEncoding(path);

    // Атомарно: обрыв посреди записи не оставит полуфайл, который Run.bat импортирует под админом.
    private static void WriteAtomically(string path, string text, Encoding encoding)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, encoding);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}

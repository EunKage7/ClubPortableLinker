using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

/// <summary>
/// Раскладка пакета по образцу клубного образа: всё, что программа держит на C:, лежит в
/// пакете в <c>Data\</c> по ТОМУ ЖЕ пути — без буквы диска и без папки пользователя:
/// <code>
///   C:\Program Files (x86)\Battle.net          → Data\Program Files (x86)\Battle.net
///   C:\ProgramData\Battle.net                  → Data\ProgramData\Battle.net
///   C:\Users\&lt;кто угодно&gt;\AppData\Local\X      → Data\AppData\Local\X
///   C:\RAGEMP                                  → Data\RAGEMP
///   E:\Something                               → Data\E\Something
/// </code>
/// Одно правило на всех — и в линкере, и в самом Run.bat (подпрограмма :link считает тот
/// же путь на лету), поэтому в Run.bat достаточно ОДНОГО столбца: путь в Windows.
/// Реестр пакета при этом указывает на C:-пути, как при обычной установке, а ссылки делают
/// эти пути живыми — так реестр не зависит от того, где лежит пакет.
/// </summary>
public static class PackageLayout
{
    public const string DataFolder = "Data";

    // Разделы старой раскладки (до 2026-12-14): папки прямо в корне пакета.
    internal static readonly string[] LegacySections =
    [
        "ProgramFiles", "ProgramFilesX86", "ProgramData", "Local", "Roaming", "LocalLow",
        "Documents", "MyGames", "SavedGames", "UserLocal", "UserRoaming"
    ];

    // Папки профиля, которые узнаём в пути любого пользователя (C:\Users\<имя>\…).
    // Public/Default — общие, их считаем обычными папками диска.
    private static readonly Regex UserProfilePath = new(
        @"^[A-Za-z]:\\Users\\(?!Public\\|Default\\|Default User\\|All Users\\)[^\\]+\\(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Путь внутри Data\ для папки Windows (без ведущего «\»).</summary>
    public static string RelativeFor(string windowsPath)
    {
        var full = Path.GetFullPath(windowsPath).TrimEnd('\\');

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (!string.IsNullOrEmpty(profile) && full.StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return full[(profile.Length + 1)..];
        }

        var match = UserProfilePath.Match(full);
        if (match.Success)
        {
            return match.Groups["rest"].Value;
        }

        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\') + "\\";
        if (full.StartsWith(system, StringComparison.OrdinalIgnoreCase))
        {
            return full[system.Length..];
        }

        // Другой диск: «E:\X» → «E\X» (как и в Run.bat: двоеточие выбрасывается).
        return full.Replace(":", "");
    }

    /// <summary>Цель ссылки в манифесте: {portableRoot}\Data\…</summary>
    public static string TargetToken(string windowsPath)
        => @"{portableRoot}\" + DataFolder + "\\" + RelativeFor(windowsPath);

    /// <summary>Цель ссылки на диске для конкретного пакета.</summary>
    public static string TargetFor(string portableRoot, string windowsPath)
        => Path.Combine(Path.GetFullPath(portableRoot).TrimEnd('\\'), DataFolder, RelativeFor(windowsPath));

    /// <summary>Цель лежит там, куда её положило бы правило (значит, в Run.bat хватит одного пути).</summary>
    public static bool FollowsRule(AppProfile profile, LinkRule link)
    {
        try
        {
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            var expected = TargetFor(root, PathTokens.Expand(link.Source, profile));
            var actual = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
            return string.Equals(expected.TrimEnd('\\'), actual, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Пакет ещё в старой раскладке: есть ссылки, лежащие в разделах корня (ProgramFilesX86, Local…).</summary>
    public static bool IsLegacy(AppProfile profile)
        => LegacyLinks(profile).Any();

    private static IEnumerable<LinkRule> LegacyLinks(AppProfile profile)
    {
        foreach (var link in profile.AllLinks().Concat(profile.Games.Where(g => !g.Enabled).SelectMany(g => g.Links)))
        {
            var relative = link.Target.Replace('/', '\\');
            if (!relative.StartsWith(@"{portableRoot}\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var first = relative[@"{portableRoot}\".Length..].Split('\\')[0];
            if (LegacySections.Contains(first, StringComparer.OrdinalIgnoreCase))
            {
                yield return link;
            }
        }
    }

    /// <summary>
    /// Переложить пакет из старой раскладки в Data\. Только перемещения ВНУТРИ папки пакета
    /// (мгновенное переименование на том же диске) — данные не копируются и не удаляются.
    /// Ссылки Windows после этого смотрят на старое место — их перепривязывает следующее
    /// применение (Run.bat делает это при каждом запуске сам).
    /// Возвращает число переложенных папок.
    /// </summary>
    public static int Migrate(string packageRoot, bool apply, Action<string> log)
    {
        var root = Path.GetFullPath(packageRoot).TrimEnd('\\');
        var config = ConfigStore.Load(ConfigStore.GetManifestPath(root));
        var moves = new List<(string From, string To)>();

        foreach (var profile in config.Profiles)
        {
            profile.ConfigDirectory = root;
            foreach (var link in LegacyLinks(profile).ToList())
            {
                var from = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
                var newToken = TargetToken(PathTokens.Expand(link.Source, profile));
                var to = Path.GetFullPath(PathTokens.Expand(newToken, profile)).TrimEnd('\\');
                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                moves.Add((from, to));
                link.Target = newToken;
            }
        }

        if (moves.Count == 0)
        {
            log("Пакет уже в новой раскладке (Data\\) — перекладывать нечего.");
            return 0;
        }

        // Родители — первыми. Вложенная папка уезжает вместе с родителем; если её новое место
        // не совпало с тем, куда её привёз родитель, — довозим отдельным шагом. (Раньше дети
        // шли первыми, создавали место назначения родителя, и переезд всегда откатывался.)
        moves = moves
            .DistinctBy(m => m.From, StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m.From.Length)
            .ToList();

        foreach (var (from, to) in moves)
        {
            log($"  {Path.GetRelativePath(root, from)}  →  {Path.GetRelativePath(root, to)}");
        }

        if (!apply)
        {
            log($"Будет переложено папок: {moves.Count}. Чтобы выполнить — повторите с --apply.");
            return moves.Count;
        }

        foreach (var profile in config.Profiles)
        {
            RewriteBatchPaths(profile, moves, root);
        }

        // Пробный проход: каждую папку переименовываем туда-обратно ДО первого настоящего
        // перемещения. Живой случай (Battle.net, 18.12): ProgramData\Battle.net держал чужой
        // процесс — две папки успевали уехать, третья падала, всё откатывалось, а в пакете
        // оставался пустой скелет Data\. Теперь занятая папка ловится, пока ничего не тронуто.
        foreach (var (from, _) in moves)
        {
            var busy = ProbeMovable(from);
            if (busy is not null)
            {
                throw new InvalidOperationException(
                    $"Переезд не начат, ничего не тронуто: папку «{Path.GetRelativePath(root, from)}» держит другой процесс " +
                    "(не обязательно программа пакета: окно Проводника или файлового менеджера в этой папке, антивирус, " +
                    $"индексатор). Закройте пакет через Stop.bat и окна в этой папке или перезагрузите ПК и повторите. [{busy}]");
            }
        }

        var rewrites = new List<(string File, byte[] Original)>();
        var createdDirs = new List<string>();

        // Всё или ничего: если папку держит открытая программа, уже сделанные перемещения
        // возвращаются назад — иначе манифест (он сохраняется в конце) смотрел бы мимо данных.
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var (original, to) in moves)
            {
                // Где папка сейчас: если её родитель уже переехал — она приехала вместе с ним.
                var from = original;
                foreach (var (movedFrom, movedTo) in done)
                {
                    if (from.StartsWith(movedFrom + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        from = movedTo + from[movedFrom.Length..];
                        break;
                    }
                }

                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                {
                    continue;   // уже на месте — приехала с родителем
                }

                if (!Directory.Exists(from))
                {
                    log($"  нет папки (пропускаю, ссылка всё равно переведена): {original}");
                    continue;
                }

                if (Directory.Exists(to))
                {
                    throw new InvalidOperationException(
                        $"Не могу переложить «{from}»: на новом месте уже есть папка «{to}». Разберите вручную и повторите.");
                }

                for (var dir = Path.GetDirectoryName(to);
                     dir is not null && dir.Length > root.Length && !Directory.Exists(dir);
                     dir = Path.GetDirectoryName(dir))
                {
                    createdDirs.Add(dir);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Directory.Move(from, to);
                done.Add((from, to));
            }

            // Хвост — внутри того же «всё или ничего»: если не записался скрипт или манифест,
            // данные не должны остаться в Data\ при манифесте, смотрящем в старые папки.
            RewriteServiceScripts(root, moves, rewrites);
            ConfigStore.SavePackage(root, config);
        }
        catch (Exception ex)
        {
            foreach (var (file, original) in rewrites)
            {
                try
                {
                    File.WriteAllBytes(file, original);
                }
                catch
                {
                    log($"  НЕ вернул скрипт: {file} — проверьте вручную!");
                }
            }

            for (var i = done.Count - 1; i >= 0; i--)
            {
                try
                {
                    Directory.Move(done[i].To, done[i].From);
                }
                catch
                {
                    log($"  НЕ вернул назад: {done[i].To} → {done[i].From} — верните вручную!");
                }
            }

            // Пустой скелет Data\, созданный этим переездом, — тоже убираем (самые глубокие первыми).
            foreach (var dir in createdDirs.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch
                {
                    // пустая папка ничего не ломает
                }
            }

            throw new InvalidOperationException(
                "Переезд отменён, всё осталось как было: " + ex.Message
                + (ex is IOException or UnauthorizedAccessException
                    ? " Папку держит открытый процесс — закройте пакет через Stop.bat и окна Проводника в нём (или перезагрузите ПК)."
                    : ""), ex);
        }

        try
        {
            RemoveEmptyLegacySections(root, log);
        }
        catch
        {
            // пустые старые папки ничего не ломают
        }

        MoveLegacyLog(root);
        log($"Переложено папок: {moves.Count}. Теперь примените пакет — ссылки и Run.bat обновятся.");
        return moves.Count;
    }

    /// <summary>
    /// Переложить пакет в Data\ и сразу применить (ссылки на новое место, новый Run.bat).
    /// Подпись целостности перезаписывается — поэтому сперва проверяем, что пакет ей
    /// соответствовал: иначе переезд узаконил бы подложенный .reg.
    /// </summary>
    public static bool MigrateAndApply(string packageFolder, bool force, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var broken = PackageIntegrity.Verify(root, _ => { });
        if (broken.Count > 0 && !force)
        {
            log("Целостность пакета нарушена ещё до переезда — не трогаю:");
            foreach (var problem in broken)
            {
                log("  " + problem);
            }

            log("Проверьте пакет; если менялось осознанно — повторите с --force.");
            return false;
        }

        Migrate(root, apply: true, log);
        MoveLegacyLog(root);
        PackageIntegrity.Write(root, log);

        var ok = true;
        foreach (var profile in ConfigStore.Load(root).Profiles)
        {
            ok &= PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), log).Success;
        }

        if (ok)
        {
            RetireStaleScripts(root, log);
        }

        return ok;
    }

    /// <summary>
    /// Можно ли переименовать папку прямо сейчас: переименовываем рядом и обратно.
    /// null — можно (или папки нет); иначе — текст ошибки системы.
    /// </summary>
    internal static string? ProbeMovable(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return null;
        }

        var probe = dir + ".cpl-probe";
        if (Directory.Exists(probe) || File.Exists(probe))
        {
            return $"мешает служебная папка «{probe}» — удалите её";
        }

        try
        {
            Directory.Move(dir, probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }

        Directory.Move(probe, dir);   // если не вернулось — пусть падает громко, это важнее тишины
        return null;
    }

    private const string GeneratedScriptMarker = "Club Portable Linker";

    // Главный батник пакета. У пакетов прошлых версий он Run.cmd, содержимое то же самое.
    public static string RunScript(string root)
    {
        var bat = Path.Combine(root, "Run.bat");
        var cmd = Path.Combine(root, "Run.cmd");
        return !File.Exists(bat) && File.Exists(cmd) ? cmd : bat;
    }

    /// <summary>
    /// Старые Run.cmd/Stop.cmd от прошлых версий линкера лежат рядом с новым Run.bat и после
    /// переезда в Data\ смотрят в несуществующие папки: запуск такого файла перепривязал бы
    /// ссылки Windows в пустоту. Удалять нельзя — на них могут вести ярлыки клуба, — поэтому
    /// превращаем их в переходник на актуальный файл (оригинал — в .portable\BatchBackups).
    /// Трогаем только сгенерированные линкером файлы и только если они не текущий запускатель.
    /// </summary>
    internal static int RetireStaleScripts(string root, Action<string> log)
    {
        root = Path.GetFullPath(root).TrimEnd('\\');
        var config = ConfigStore.Load(ConfigStore.GetManifestPath(root));
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in config.Profiles)
        {
            profile.ConfigDirectory = root;
            foreach (var batch in profile.AllBatches())
            {
                try
                {
                    current.Add(Path.GetFullPath(PathTokens.Expand(batch.Path, profile)));
                }
                catch
                {
                    // кривой путь — не наш случай
                }
            }
        }

        var retired = 0;
        foreach (var (stale, fresh) in new[] { ("Run.cmd", "Run.bat"), ("Stop.cmd", "Stop.bat") })
        {
            if (!current.Contains(Path.Combine(root, stale)) && RetireScript(root, stale, fresh, log))
            {
                retired++;
            }
        }

        return retired;
    }

    // Один старый скрипт — в переходник на свежий. Написанные руками не трогаем.
    internal static bool RetireScript(string root, string stale, string fresh, Action<string> log)
    {
        var stalePath = Path.Combine(root, stale);
        if (!File.Exists(stalePath) || !File.Exists(Path.Combine(root, fresh)))
        {
            return false;
        }

        var text = File.ReadAllText(stalePath);
        if (!text.Contains(GeneratedScriptMarker, StringComparison.Ordinal)
            || text.Contains($"call \"%~dp0{fresh}\"", StringComparison.OrdinalIgnoreCase))
        {
            return false;   // написан руками или уже переходник
        }

        var backupDir = Path.Combine(root, ConfigStore.PortableDirectoryName, "BatchBackups");
        Directory.CreateDirectory(backupDir);
        File.Copy(stalePath, Path.Combine(backupDir, $"{stale}.{DateTime.Now:yyyyMMdd-HHmmss}.old"), overwrite: true);
        File.WriteAllText(stalePath,
            $"@echo off\r\nrem {GeneratedScriptMarker}: legacy {stale}, the package now runs via {fresh}.\r\n" +
            $"call \"%~dp0{fresh}\" %*\r\n",
            Encoding.ASCII);
        log($"  старый {stale} теперь просто вызывает {fresh} (оригинал — в .portable\\BatchBackups)");
        return true;
    }

    // Запускатели, рабочие папки и пути .bat-файлов, указывающие внутрь старых разделов.
    private static void RewriteBatchPaths(AppProfile profile, List<(string From, string To)> moves, string root)
    {
        foreach (var batch in profile.Batches.Concat(profile.Games.SelectMany(g => g.Batches)))
        {
            batch.TargetExe = Remap(batch.TargetExe, profile, moves, root);
            batch.WorkingDirectory = Remap(batch.WorkingDirectory, profile, moves, root);
        }
    }

    private static string Remap(string value, AppProfile profile, List<(string From, string To)> moves, string root)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        string full;
        try
        {
            full = Path.GetFullPath(PathTokens.Expand(value, profile)).TrimEnd('\\');
        }
        catch
        {
            return value;
        }

        foreach (var (from, to) in moves)
        {
            if (string.Equals(full, from, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase))
            {
                var moved = to + full[from.Length..];
                return @"{portableRoot}\" + Path.GetRelativePath(root, moved);
            }
        }

        return value;
    }

    // Служебные скрипты (PortablePreRun.bat и т.п.) ссылаются на старые папки через
    // %PORTABLE_ROOT%ProgramFilesX86\… — переводим на новые места.
    private static void RewriteServiceScripts(string root, List<(string From, string To)> moves, List<(string File, byte[] Original)> rewrites)
    {
        var service = Path.Combine(root, ConfigStore.PortableDirectoryName);
        if (!Directory.Exists(service))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(service, "*.*", SearchOption.AllDirectories)
                     .Where(f => f.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                              || f.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)))
        {
            if (file.Contains("\\BatchBackups\\", StringComparison.OrdinalIgnoreCase)
                || file.Contains("\\Removed\\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var bytes = File.ReadAllBytes(file);
            var utf8 = new UTF8Encoding(false, true);
            string text;
            try
            {
                text = utf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                continue;   // не UTF-8 — не трогаем, чтобы не испортить кодировку
            }

            var changed = text;
            foreach (var (from, to) in moves)
            {
                var oldRel = Path.GetRelativePath(root, from);
                var newRel = Path.GetRelativePath(root, to);
                // С границей имени: «…\Battle.net» не должен цеплять соседнюю «…\Battle.net_components».
                changed = ReplacePath(changed, "%PORTABLE_ROOT%" + oldRel, "%PORTABLE_ROOT%" + newRel);
                changed = ReplacePath(changed, from, to);
            }

            if (!ReferenceEquals(changed, text) && changed != text)
            {
                var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                rewrites.Add((file, bytes));
                File.WriteAllText(file, changed, new UTF8Encoding(bom));
            }
        }
    }

    internal static string ReplacePath(string text, string from, string to)
    {
        return Regex.Replace(text, Regex.Escape(from) + @"(?=[\\""'\r\n]|$)", to.Replace("$", "$$"),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static void RemoveEmptyLegacySections(string root, Action<string> log)
    {
        foreach (var section in LegacySections)
        {
            var dir = Path.Combine(root, section);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            if (!Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
                    .Any(e => File.Exists(e)))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // занято — не страшно, пустая папка ничего не ломает
                }
            }
            else
            {
                log($"  в старом разделе {section}\\ остались файлы вне ссылок — оставил как есть");
            }
        }
    }

    // relink-errors.log из корня → .portable\Logs\run.log (корень пакета — только Run/Stop/Data).
    internal static void MoveLegacyLog(string root)
    {
        var legacy = Path.Combine(root, "relink-errors.log");
        if (!File.Exists(legacy))
        {
            return;
        }

        try
        {
            var logs = Path.Combine(root, ConfigStore.PortableDirectoryName, "Logs");
            Directory.CreateDirectory(logs);
            var target = Path.Combine(logs, RunLogName);
            File.AppendAllText(target, File.ReadAllText(legacy));
            File.Delete(legacy);
        }
        catch
        {
            // журнал не стоит того, чтобы ронять переезд
        }
    }

    public const string RunLogName = "run.log";

    /// <summary>Оба возможных журнала Run.bat: новый и старый.</summary>
    public static string[] RunLogPaths(string root) =>
    [
        Path.Combine(root, ConfigStore.PortableDirectoryName, "Logs", RunLogName),
        Path.Combine(root, "relink-errors.log")
    ];
}

/// <summary>
/// Столбец `call :link "…"` в Run.bat — список папок пакета, который человек может править
/// руками. Линкер читает его обратно и подстраивает ссылки манифеста: дописал строку —
/// папка добавилась, удалил — убралась. Читается только Run.bat новой раскладки (с
/// заголовком столбца); старые батники не трогаем.
/// </summary>
public static class RunBatLinks
{
    private static readonly Regex LinkLine = new(
        @"^[ \t]*call[ \t]+:link[ \t]+""(?<w>[^""\r\n]+)""(?:[ \t]+""(?<t>[^""\r\n]+)"")?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    internal const string FingerprintPrefix = "rem cpl-column ";

    /// <summary>
    /// Отпечаток столбца: по нему линкер отличает «человек правил столбец» от «Run.bat просто
    /// не пересобран». Без него устаревший батник (чистка чужих записей, выключенная игра,
    /// сборка без применения) откатывал манифест к своему старому списку.
    /// </summary>
    internal static string Fingerprint(IEnumerable<string> linkLines)
    {
        var normalized = string.Join("\n", linkLines
            .Select(l => Regex.Replace(l.Trim(), @"[ \t]+", " "))
            .Where(l => l.StartsWith("call :link", StringComparison.OrdinalIgnoreCase)));
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>Столбец правили руками (отпечаток не совпал). Нет отпечатка — не правили.</summary>
    public static bool IsHandEdited(string runBatPath)
    {
        if (!File.Exists(runBatPath))
        {
            return false;
        }

        var text = File.ReadAllText(runBatPath);
        var header = text.IndexOf(PortableEngine.RunBatLinksHeader, StringComparison.Ordinal);
        var mark = text.IndexOf(FingerprintPrefix, StringComparison.Ordinal);
        if (header < 0 || mark < 0)
        {
            return false;
        }

        var end = text.IndexOf("rem ===== Запуск =====", header, StringComparison.Ordinal);
        var section = end > header ? text[header..end] : text[header..];
        var stored = text[(mark + FingerprintPrefix.Length)..].Split('\r', '\n', ' ')[0].Trim();
        return !string.Equals(stored, Fingerprint(section.Split('\n')), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Пути из столбца (уже раскрытые для этого ПК); null — это не Run.bat новой раскладки.</summary>
    public static List<(string Source, string? Target)>? Read(string runBatPath, string packageRoot)
        => ReadRaw(runBatPath, packageRoot)?.Select(e => (e.Source, e.Target)).ToList();

    private static List<(string Source, string? Target, string RawSource)>? ReadRaw(string runBatPath, string packageRoot)
    {
        if (!File.Exists(runBatPath))
        {
            return null;
        }

        var text = File.ReadAllText(runBatPath);
        var header = text.IndexOf(PortableEngine.RunBatLinksHeader, StringComparison.Ordinal);
        if (header < 0)
        {
            return null;
        }

        // Только верхняя часть: до строки запуска.
        var end = text.IndexOf("rem ===== Запуск =====", header, StringComparison.Ordinal);
        var section = end > header ? text[header..end] : text[header..];
        var root = Path.GetFullPath(packageRoot).TrimEnd('\\') + "\\";
        var result = new List<(string, string?, string)>();
        foreach (Match match in LinkLine.Matches(section))
        {
            var raw = match.Groups["w"].Value;
            var source = Resolve(raw, root);
            var flag = match.Groups["t"].Success && match.Groups["t"].Value.Equals("absorb", StringComparison.OrdinalIgnoreCase);
            var target = match.Groups["t"].Success && !flag ? Resolve(match.Groups["t"].Value, root) : null;
            if (source is not null)
            {
                result.Add((source, target, raw));
            }
        }

        return result;
    }

    private static string? Resolve(string value, string root)
    {
        var text = value
            .Replace("%PORTABLE_ROOT%", root, StringComparison.OrdinalIgnoreCase)
            .Replace("%~dp0", root, StringComparison.OrdinalIgnoreCase);
        // %% — экранированный процент в литерале; раскрываем переменные, потом возвращаем.
        text = Environment.ExpandEnvironmentVariables(text.Replace("%%", "\u0001")).Replace("\u0001", "%");
        try
        {
            return Path.IsPathRooted(text) ? Path.GetFullPath(text).TrimEnd('\\') : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSkippedInRunBat(AppProfile profile, LinkRule link)
    {
        try
        {
            var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
            var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
            return source.Contains('%') || target.Contains('%')
                || string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Подстроить ссылки профиля под столбец Run.bat. true — что-то поменялось.</summary>
    public static bool Sync(AppProfile profile, string packageRoot)
    {
        // Столбец принадлежит профилю, чей Run.bat это и есть: у пакета с несколькими
        // профилями чужой профиль иначе терял все свои ссылки.
        var root0 = Path.GetFullPath(packageRoot).TrimEnd('\\');
        var runBat = profile.Batches
            .Select(b => { try { return Path.GetFullPath(PathTokens.Expand(b.Path, profile)); } catch { return ""; } })
            .FirstOrDefault(p => string.Equals(Path.GetDirectoryName(p)?.TrimEnd('\\'), root0, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(Path.GetFileName(p), "Run.bat", StringComparison.OrdinalIgnoreCase));
        if (runBat is null || !IsHandEdited(runBat))
        {
            return false;
        }

        var entries = ReadRaw(runBat, packageRoot);
        if (entries is null)
        {
            return false;
        }

        string Key(string path) => PackageLayout.RelativeFor(path);
        var wanted = entries
            .GroupBy(e => Key(e.Source), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var root = root0;

        var changed = false;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in new[] { profile.Links }.Concat(profile.Games.Where(g => g.Enabled).Select(g => g.Links)))
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                string key;
                try
                {
                    key = Key(PathTokens.Expand(list[i].Source, profile));
                }
                catch
                {
                    continue;
                }

                // Такие ссылки Run.bat пишет строкой «rem ПРОПУСК …», а не call :link —
                // их отсутствие в столбце не значит, что человек их удалил.
                if (wanted.ContainsKey(key) || IsSkippedInRunBat(profile, list[i]))
                {
                    present.Add(key);
                }
                else
                {
                    list.RemoveAt(i);
                    changed = true;
                }
            }
        }

        foreach (var (key, entry) in wanted)
        {
            if (present.Contains(key))
            {
                continue;
            }

            // Цель — только внутри пакета. Run.bat не подписан, и путь «куда угодно» во втором
            // столбце иначе уводил бы папку Windows за пределы пакета мимо проверки целостности.
            string target;
            if (entry.Target is null)
            {
                target = PackageLayout.TargetToken(entry.Source);
            }
            else if (entry.Target.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            {
                target = @"{portableRoot}\" + entry.Target[(root.Length + 1)..];
            }
            else
            {
                continue;
            }

            // Source — переменными (%LOCALAPPDATA%\…), как его пишет сам Run.bat: абсолютный путь
            // этого пользователя на другом ПК повесил бы ссылку не в тот профиль.
            var raw = entry.RawSource.Replace("%%", "%");
            var portable = raw.StartsWith('%')
                           && !raw.StartsWith("%PORTABLE_ROOT%", StringComparison.OrdinalIgnoreCase)
                           && !raw.StartsWith("%~", StringComparison.Ordinal);
            profile.Links.Add(new LinkRule
            {
                Name = Path.GetFileName(entry.Source),
                Source = portable ? raw : entry.Source,
                Target = target,
                OverwriteEmptySource = true
            });
            changed = true;
        }

        return changed;
    }
}

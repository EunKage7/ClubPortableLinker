using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClubPortableLinker;

public sealed class RegistryKeySnapshot
{
    public HashSet<string> Keys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Fingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static partial class RegistryGameCollector
{
    private const int ExternalProcessTimeoutMs = 15000;

    // Полный путь к reg.exe — защита от подмены бинаря рядом с нашим exe (мы под админом).
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");

    private static readonly string[] RegistryRoots =
    [
        @"HKEY_CURRENT_USER\SOFTWARE",
        @"HKEY_LOCAL_MACHINE\SOFTWARE",
        @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node"
    ];

    public static RegistryKeySnapshot Capture(Action<string> log)
    {
        var snapshot = new RegistryKeySnapshot();
        foreach (var root in RegistryRoots)
        {
            foreach (var key in EnumerateKeys(root, maxDepth: 7))
            {
                snapshot.Keys.Add(key);
                var fingerprint = ReadKeyFingerprint(key);
                if (!string.IsNullOrWhiteSpace(fingerprint))
                {
                    snapshot.Fingerprints[key] = fingerprint;
                }
            }
        }

        log($"Reg-снимок сделан: {snapshot.Keys.Count} ключей, {snapshot.Fingerprints.Count} отпечатков значений.");
        return snapshot;
    }

    // Только имена ключей, без отпечатков значений: проверке «чистый ПК» нужно знать,
    // какие ветки появились после снимка, а читать значения всего HKLM\SOFTWARE — минуты.
    internal static HashSet<string> CurrentKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in RegistryRoots)
        {
            foreach (var key in EnumerateKeys(root, maxDepth: 7))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    // gameFolder (путь установки игры) добавляется в токены: reg-ключи, чьё ЗНАЧЕНИЕ
    // содержит этот путь (InstallLocation=D:\OnlineGames\<игра> и т.п.), тоже попадут
    // в захват — игра определяется и по пути папки, не только по имени.
    public static int CaptureGameRegistry(string packageFolder, string profileName, string gameName, string gameFolder, RegistryKeySnapshot? before, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(gameName))
        {
            throw new InvalidOperationException("Укажите название игры.");
        }

        var config = ConfigStore.Load(packageFolder);
        var profile = string.IsNullOrWhiteSpace(profileName)
            ? config.Profiles[0]
            : config.FindProfile(profileName);

        var portableRoot = profile.ConfigDirectory;
        var tokenSet = new HashSet<string>(BuildTokens(gameName), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(gameFolder))
        {
            var full = gameFolder.Trim().TrimEnd('\\', '/');
            if (full.Length >= 4) { tokenSet.Add(full); }
            var leaf = Path.GetFileName(full);
            // leaf «Games»/«Launcher» и т.п. — родовое слово, не токен (см. IsStopToken).
            if (leaf.Length >= 3 && !IsStopToken(leaf)) { tokenSet.Add(leaf); }
        }

        var tokens = (IReadOnlyCollection<string>)tokenSet.ToList();
        var targetFolder = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry", "Games", SafeFileName(gameName));
        Directory.CreateDirectory(targetFolder);

        // Reg игры пишем в её GameModule (а не в общий список платформы): так
        // reg привязан к конкретной игре, её можно включать/выключать, и план/
        // проверка показывают её отдельно. На рантайме reg всё равно тянется из
        // папок .portable\Registry, поэтому импорт не зависит от Enabled.
        var game = profile.Games.FirstOrDefault(g =>
            string.Equals(g.Name, gameName, StringComparison.OrdinalIgnoreCase));
        var gameIsNew = game is null;
        if (game is null)
        {
            game = new GameModule { Name = gameName, Enabled = true };
            profile.Games.Add(game);
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changedKeys = new List<string>();
        if (before is not null)
        {
            var after = Capture(log);
            foreach (var key in after.Keys.Except(before.Keys, StringComparer.OrdinalIgnoreCase))
            {
                var afterFingerprint = after.Fingerprints.GetValueOrDefault(key) ?? "";
                changedKeys.Add(key);
                if (!IsTooBroadRegistryKey(key) && (MatchesAnyToken(key, tokens) || MatchesAnyToken(afterFingerprint, tokens)))
                {
                    keys.Add(key);
                }
            }

            foreach (var (key, afterFingerprint) in after.Fingerprints)
            {
                if (!before.Keys.Contains(key) ||
                    string.Equals(before.Fingerprints.GetValueOrDefault(key), afterFingerprint, StringComparison.Ordinal))
                {
                    continue;
                }

                changedKeys.Add(key);
                if (!IsTooBroadRegistryKey(key) &&
                    (MatchesAnyToken(key, tokens) || MatchesAnyToken(afterFingerprint, tokens) || IsLikelyLauncherRegistryKey(key, profile)))
                {
                    keys.Add(key);
                }
            }

            changedKeys = changedKeys
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key)
                .ToList();

            if (changedKeys.Count > 0)
            {
                var changedFile = Path.Combine(targetFolder, "_changed_keys.txt");
                try
                {
                    File.WriteAllLines(
                        changedFile,
                        changedKeys.Select(SanitizeText).Where(line => !string.IsNullOrWhiteSpace(line)).Take(10000),
                        Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    log($"Список измененных ключей не записан: {ex.Message}");
                }

                log($"Измененных reg-ключей после снимка: {changedKeys.Count}. Список: {changedFile}");
            }
        }

        foreach (var key in SearchRegistryKeys(tokens))
        {
            keys.Add(key);
        }

        // Ветки, названные по студии, а не по игре (Respawn\Apex): ищем по пути установки.
        if (!string.IsNullOrWhiteSpace(gameFolder))
        {
            foreach (var key in FindKeysByInstallPath(gameFolder, log))
            {
                keys.Add(key);
            }
        }

        RefreshExistingRegistryFiles(profile, log);

        var exported = 0;
        foreach (var key in keys.GroupBy(NormalizeRegistryKey, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).OrderBy(key => key))
        {
            if (ContainsInvalidSurrogate(key) || IsTooBroadRegistryKey(key))
            {
                continue;
            }

            if (!ProcessReturnsZero(RegExePath, $"query \"{key}\""))
            {
                continue;
            }

            var fileName = SafeFileName(gameName + "__" + FriendlyRegistryName(key)) + ".reg";
            var filePath = Path.Combine(targetFolder, fileName);
            if (!ProcessReturnsZero(RegExePath, $"export \"{key}\" \"{filePath}\" /y"))
            {
                continue;
            }

            // «reg import» не читает многострочные строковые значения, записанные
            // «reg export»: значение уехало бы в пакет и вернулось пустым (код 0).
            RegistryExportFix.NormalizeMultilineValues(filePath);
            if (!PackageTrust.KeepExport(filePath, key, log))
            {
                continue;
            }

            // reg export ВСЕГДА рекурсивен, а в захват попадают и общие ветки лаунчера
            // (Ubisoft\Launcher\Installs, EA\Games и т.п.). Живой случай: пакет одной игры
            // (Rayman Origins, id 80) утаскивал с собой Installs\1875 → «D:/Games/Assassin's
            // Creed Syndicate/» и Installs\920 с InstallState=1 — игры, которых на машине нет.
            // На клубном ПК после импорта лаунчер показал бы их установленными, а Play вёл бы
            // в никуда. Поэтому выкидываем подключи, не относящиеся к ЭТОЙ игре.
            PruneForeignSubkeys(filePath, key, changedKeys, tokens, log);

            game.RegistryFiles.Add(@"{portableRoot}\" + Path.GetRelativePath(portableRoot, filePath));
            exported++;
            log($"Reg игры экспортирован: {key}");
        }

        game.RegistryFiles = game.RegistryFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Записи о reg-файлах, которых на диске уже нет, из манифеста убираем. Захват
        // ДОПИСЫВАЛ пути в GameModule, но никогда их не чистил: стоит файлу пропасть
        // (удалили вручную, ключ ушёл в стоп-лист при обновлении линкера) — verify навсегда
        // валится с «Reg-файл из manifest не найден», хотя пакет рабочий.
        var missing = game.RegistryFiles
            .Where(file => !File.Exists(PathTokens.Expand(file, profile)))
            .ToList();
        if (missing.Count > 0)
        {
            game.RegistryFiles = game.RegistryFiles.Except(missing, StringComparer.OrdinalIgnoreCase).ToList();
            log($"Из манифеста убраны записи о пропавших reg-файлах: {missing.Count}");
        }
        // Неудачный захват не должен мутировать пакет: пустой свежесозданный модуль убираем.
        if (gameIsNew && exported == 0 && game.RegistryFiles.Count == 0)
        {
            profile.Games.Remove(game);
        }

        ConfigStore.SavePackage(portableRoot, config);

        // Способ Б: по захваченным играм выучить, как лаунчер регистрирует игры, — дальше
        // --sync-games и --serve подхватывают новые сами. Только для лаунчеров без рецепта
        // игр: у Ubisoft/EA/Battle.net схема уже описана рецептом.
        if (exported > 0 && PlatformGameScanner.RecipesOfProfile(profile, RecipeStore.All.Where(r =>
                r.Games?.Discovery is "registry" or "files")).Count == 0)
        {
            try
            {
                foreach (var note in LearnedGames.Learn(profile, portableRoot, log).Notes)
                {
                    log("Схема игр: " + note);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                log($"Схему игр выучить не удалось: {ex.Message}");
            }
        }

        // Захват меняет манифест (добавляется GameModule со своими reg-файлами) и сами .reg —
        // ровно то, что закрывает integrity.json. Без пересчёта СВОЙ ЖЕ захват ломал проверку:
        // сразу после успешного --reg-capture verify давал «VERIFY FAIL: integrity_mismatch,
        // файл изменился: .portable\manifest.json». Оператор в клубе либо привыкает
        // игнорировать красную проверку, либо зря пересобирает рабочий пакет.
        try
        {
            PackageIntegrity.Write(portableRoot, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Контрольные суммы не обновлены: {ex.Message}. Проверьте пакет через --verify-package.");
        }

        if (exported == 0 && changedKeys.Count > 0)
        {
            log("Reg-файлы по названию не экспортированы, но список измененных ключей сохранен. Укажите более точное имя игры/лаунчера или пришлите список, и ключи можно добавить вручную.");
        }

        log($"Reg-файлов игры добавлено: {exported}");
        return exported;
    }

    // Чистит рекурсивный экспорт от подключей ЧУЖИХ игр. Оставляем блок самого ключа,
    // подключи, которые появились/изменились после снимка (значит, их завела ЭТА установка),
    // и подключи, чей путь матчится токенам игры. Всё остальное поддерево вырезаем.
    //
    // Без снимка (--reg-capture без --snapshot) чистить нечем: тогда единственный признак —
    // токены, и по ним резать опасно (у ключа игры имя может быть числовым id вроде «80»),
    // поэтому файл остаётся как есть.
    internal static void PruneForeignSubkeys(
        string filePath, string exportedKey, IReadOnlyCollection<string> changedKeys,
        IReadOnlyCollection<string> tokens, Action<string> log)
    {
        if (changedKeys.Count == 0)
        {
            return;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(filePath, Encoding.Unicode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Чистка — не повод ронять захват: файл уже экспортирован и рабочий.
            log($"  подключи не отфильтрованы ({Path.GetFileName(filePath)}): {ex.Message}");
            return;
        }

        var changed = new HashSet<string>(changedKeys.Select(NormalizeRegistryKey), StringComparer.OrdinalIgnoreCase);
        var root = NormalizeRegistryKey(exportedKey);

        // Предки изменённых ключей — промежуточные узлы на пути к нашим данным: сам
        // «…\Launcher\Installs» держать надо, иначе импорт не создаст родителя для «…\80».
        // ВНИЗ, а не вверх: по изменившемуся ПРЕДКУ фильтровать нельзя — установка игры
        // меняет общий «…\Installs» (в нём появляется подключ), и проверка вверх оставляла
        // бы всех его братьев, то есть ровно чужие игры (1875, 920), ради которых всё это.
        var ancestorsOfChanged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in changed)
        {
            var current = key;
            while (true)
            {
                var cut = current.LastIndexOf('\\');
                if (cut <= 0)
                {
                    break;
                }

                current = current[..cut];
                if (!ancestorsOfChanged.Add(current))
                {
                    break; // выше уже пройдено другим ключом
                }
            }
        }

        var kept = new List<string>();
        var dropped = new List<string>();
        var keepCurrent = true;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                // «[-HKEY…]» (удаление ключа) reg export не пишет, но ведущий '-' всё равно снимаем.
                var block = NormalizeRegistryKey(trimmed[1..^1].TrimStart('-'));
                keepCurrent = KeepBlock(block, root, changed, ancestorsOfChanged, tokens);
                if (!keepCurrent)
                {
                    dropped.Add(block);
                    continue;
                }
            }

            if (keepCurrent)
            {
                kept.Add(line);
            }
        }

        if (dropped.Count == 0)
        {
            return;
        }

        try
        {
            // Кодировка как у reg export: UTF-16 LE с BOM, иначе reg import файл не примет.
            File.WriteAllLines(filePath, kept, new UnicodeEncoding(false, true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"  подключи не отфильтрованы ({Path.GetFileName(filePath)}): {ex.Message}");
            return;
        }

        log($"  выброшено чужих подключей: {dropped.Count} ({string.Join(", ", dropped.Select(d => d[(d.LastIndexOf('\\') + 1)..]).Take(6))})");
    }

    private static bool KeepBlock(
        string block, string root, ISet<string> changed, ISet<string> ancestorsOfChanged,
        IReadOnlyCollection<string> tokens)
    {
        if (string.Equals(block, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!block.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
        {
            // Не потомок экспортированного ключа — не наше дело, не трогаем.
            return true;
        }

        // Сам подключ появился/изменился при установке — это её следы.
        if (changed.Contains(block))
        {
            return true;
        }

        // Внутри подключа что-то изменилось — он нужен как узел на пути к изменившемуся.
        if (ancestorsOfChanged.Contains(block))
        {
            return true;
        }

        return MatchesAnyToken(block, tokens);
    }

    public static int RefreshExistingRegistryFiles(AppProfile profile, Action<string> log)
    {
        var refreshed = 0;
        var fresh = new List<string>();
        // Обновляем reg как платформы, так и всех игр (независимо от Enabled —
        // файлы на диске держим актуальными).
        var allRegFiles = profile.RegistryFiles.Select(file => (file, game: (string?)null))
            .Concat(profile.Games.SelectMany(g => g.RegistryFiles.Select(file => (file, game: (string?)g.Name))))
            .ToList();
        foreach (var (regFile, gameName) in allRegFiles)
        {
            var path = PathTokens.Expand(regFile, profile);
            if (!File.Exists(path))
            {
                continue;
            }

            // Берём ВСЕ корневые ветви файла, а не только первую. Раньше экспорт первой
            // ветви с /y перезаписывал файл целиком, и остальные ветви исчезали безвозвратно
            // (реальный случай: Data\Regs\game.reg с тремя ветвями — на клиенте пропадал
            // 32-битный InstallDir, игра требовала переустановки).
            var branches = ReadRegistryBranches(path);
            if (branches.Count == 0)
            {
                continue;
            }

            if (gameName is null && PackageRegistrySettings.StaleHere(profile, branches))
            {
                log($"  {Path.GetFileName(path)}: на этом ПК пакет ещё не запускали, в реестре может быть пусто. Оставляю файл как есть; чтобы обновить, сперва открой программу через Run.bat.");
                continue;
            }

            if (RefreshRegistryFileBranches(path, branches, gameName, log))
            {
                refreshed++;
                fresh.AddRange(branches);
            }
        }

        if (refreshed > 0)
        {
            log($"Обновлены существующие reg-файлы платформы: {refreshed}");
            PackageRegistrySettings.Retire(profile, fresh);
        }

        return refreshed;
    }

    // Все КОРНЕВЫЕ ветви файла: только те, что не вложены в уже найденную (экспорт ветви
    // и так тянет подключи, повторно их выгружать не надо).
    private static List<string> ReadRegistryBranches(string regFile)
    {
        var roots = new List<string>();
        try
        {
            using var reader = new StreamReader(regFile, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("[HKEY_", StringComparison.OrdinalIgnoreCase) || !trimmed.EndsWith("]"))
                {
                    continue;
                }

                var key = trimmed.Trim('[', ']').TrimEnd('\\');
                if (key.Length == 0)
                {
                    continue;
                }

                var covered = roots.Any(root =>
                    key.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));
                if (!covered)
                {
                    // Ранее найденные ветви, вложенные в новую, заменяем ею.
                    roots.RemoveAll(root => root.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase));
                    roots.Add(key);
                }
            }
        }
        catch
        {
            // недоступный/занятый файл не должен ронять весь захват
        }

        return roots;
    }

    // Переэкспортирует файл, СКЛЕИВАЯ все его ветви. Пишем во временный файл и заменяем
    // только после успеха — иначе сбой на середине оставил бы обрезанный .reg вместо рабочего.
    private static bool RefreshRegistryFileBranches(string path, List<string> branches, string? gameName, Action<string> log)
    {
        var alive = branches.Where(branch => ProcessReturnsZero(RegExePath, $"query \"{branch}\"")).ToList();
        if (alive.Count == 0)
        {
            return false;
        }

        if (alive.Count != branches.Count)
        {
            // Части веток на этой машине нет — перезапись потеряла бы их из пакета навсегда.
            log($"  {Path.GetFileName(path)}: на этом ПК есть {alive.Count} из {branches.Count} веток — оставляю файл как есть.");
            return false;
        }

        var parts = new List<string>();
        var temps = new List<string>();
        try
        {
            foreach (var branch in alive)
            {
                var temp = Path.Combine(Path.GetTempPath(), "cpl-reg-" + Guid.NewGuid().ToString("N") + ".reg");
                temps.Add(temp);
                if (!ProcessReturnsZero(RegExePath, $"export \"{branch}\" \"{temp}\" /y") || !File.Exists(temp))
                {
                    log($"  не удалось обновить ветвь реестра: {branch}");
                    return false;
                }

                parts.Add(File.ReadAllText(temp, Encoding.Unicode));
            }

            // Заголовок «Windows Registry Editor Version 5.00» оставляем только от первой части.
            var merged = new StringBuilder(parts[0].TrimEnd());
            foreach (var part in parts.Skip(1))
            {
                var body = string.Join(Environment.NewLine, part
                    .Split(["\r\n", "\n"], StringSplitOptions.None)
                    .SkipWhile(l => l.StartsWith("Windows Registry Editor", StringComparison.OrdinalIgnoreCase) || l.Trim().Length == 0));
                merged.AppendLine().AppendLine().Append(body.TrimEnd());
            }

            merged.AppendLine();
            var finalTemp = Path.Combine(Path.GetTempPath(), "cpl-reg-" + Guid.NewGuid().ToString("N") + ".reg");
            temps.Add(finalTemp);
            // reg import ждёт UTF-16 LE с BOM — пишем ровно так же, как reg export.
            var text = merged.ToString();
            if (gameName is not null)
            {
                var tokens = BuildTokens(gameName);
                text = DropNewSiblings(text, File.ReadAllText(path), key => MatchesAnyToken(key, tokens),
                    key => log($"  {Path.GetFileName(path)}: новый подключ не этой игры, не беру — {key}"));
            }


            File.WriteAllText(finalTemp, text, new UnicodeEncoding(false, true));
            // Те же фильтры, что при первом экспорте.
            RegistryExportFix.NormalizeMultilineValues(finalTemp);
            if (!PackageTrust.KeepExport(finalTemp, branches[0], log))
            {
                return false;
            }

            if (!File.ReadAllBytes(finalTemp).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
            {
                // Прежний файл может быть единственной копией хорошей ветки: не затираем.
                var aside = AutoPortableBuilder.QuarantineRegistryFile(path);
                try
                {
                    File.Move(finalTemp, path);
                }
                catch
                {
                    File.Move(aside, path);
                    throw;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            log($"  не удалось обновить reg-файл {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
        finally
        {
            foreach (var temp in temps.Where(File.Exists))
            {
                try { File.Delete(temp); } catch { /* временный файл */ }
            }
        }
    }

    // reg export рекурсивен: обновление .reg игры возвращало в файл чужие подключи общих веток
    // лаунчера (Installs\<id> других игр), вырезанные при захвате. Новый подключ оставляем,
    // только если он назван по игре (ownKey) или его ближайший предок в старом файле был листом,
    // то есть целиком наш.
    internal static string DropNewSiblings(string fresh, string old, Func<string, bool> ownKey, Action<string> dropped)
    {
        static string? KeyOf(string line)
        {
            var trimmed = line.Trim();
            return trimmed.StartsWith("[HKEY_", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(']') ? trimmed[1..^1] : null;
        }

        var known = old.Split('\n').Select(KeyOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in known)
        {
            for (var cut = key.LastIndexOf('\\'); cut > 0; cut = key.LastIndexOf('\\', cut - 1))
            {
                containers.Add(key[..cut]);
            }
        }

        bool Keep(string key)
        {
            var current = key;
            while (!known.Contains(current))
            {
                var cut = current.LastIndexOf('\\');
                if (cut <= 0)
                {
                    return false;
                }

                current = current[..cut];
            }

            return current.Length == key.Length || !containers.Contains(current) || ownKey(key);
        }

        var kept = new StringBuilder();
        var keep = true;
        foreach (var line in fresh.Split('\n'))
        {
            if (KeyOf(line) is { } key)
            {
                keep = Keep(key);
                if (!keep)
                {
                    dropped(key);
                }
            }

            if (keep)
            {
                kept.Append(line).Append('\n');
            }
        }

        return kept.ToString().TrimEnd() + "\r\n\r\n";
    }

    private static string? ReadKeyFingerprint(string fullPath)
    {
        using var key = OpenKey(fullPath);
        if (key is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        try
        {
            foreach (var valueName in key.GetValueNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                var kind = key.GetValueKind(valueName);
                var value = key.GetValue(valueName);
                builder
                    .Append(valueName)
                    .Append('=')
                    .Append(kind)
                    .Append(':')
                    .Append(ValueToText(value))
                    .AppendLine();
            }

            foreach (var subKeyName in key.GetSubKeyNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("subkey:").AppendLine(subKeyName);
            }
        }
        catch
        {
            return null;
        }

        return builder.ToString();
    }

    private static string ValueToText(object? value)
    {
        return value switch
        {
            null => "",
            byte[] bytes => Convert.ToHexString(bytes),
            string[] values => string.Join("|", values),
            Array array => string.Join("|", array.Cast<object>().Select(item => item?.ToString() ?? "")),
            _ => SanitizeText(value.ToString() ?? "")
        };
    }

    private static IEnumerable<string> EnumerateKeys(string rootPath, int maxDepth)
    {
        yield return rootPath;

        var root = OpenKey(rootPath);
        if (root is null)
        {
            yield break;
        }

        using (root)
        {
            foreach (var key in EnumerateKeys(root, rootPath, 0, maxDepth))
            {
                yield return key;
            }
        }
    }

    private static IEnumerable<string> EnumerateKeys(RegistryKey key, string path, int depth, int maxDepth)
    {
        if (depth >= maxDepth)
        {
            yield break;
        }

        string[] subKeyNames;
        try
        {
            subKeyNames = key.GetSubKeyNames();
        }
        catch
        {
            yield break;
        }

        foreach (var subKeyName in subKeyNames)
        {
            var childPath = path + "\\" + subKeyName;
            yield return childPath;

            RegistryKey? child = null;
            try
            {
                child = key.OpenSubKey(subKeyName);
            }
            catch
            {
                // Ignore protected registry branches.
            }

            if (child is null)
            {
                continue;
            }

            using (child)
            {
                foreach (var grandChild in EnumerateKeys(child, childPath, depth + 1, maxDepth))
                {
                    yield return grandChild;
                }
            }
        }
    }

    private static RegistryKey? OpenKey(string fullPath)
    {
        var normalized = NormalizeRegistryKey(fullPath);
        var parts = normalized.Split('\\', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        var root = parts[0] switch
        {
            "HKEY_CURRENT_USER" => Registry.CurrentUser,
            "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
            "HKEY_CLASSES_ROOT" => Registry.ClassesRoot,
            "HKEY_USERS" => Registry.Users,
            _ => null
        };

        try
        {
            return root?.OpenSubKey(parts[1]);
        }
        catch
        {
            return null;
        }
    }

    // Ветки, которые называются НЕ по игре: издатель или студия.
    //
    // Apex Legends регистрируется в `HKLM\SOFTWARE\Respawn\Apex` со значением
    // `Install Dir = D:\Games\Apex\` — по имени такую ветку не найти (искали «Apex Legends»,
    // а вендор называется Respawn), и в списке корней лаунчеров её тоже нет: студий-издателей
    // столько, что перечислять их бессмысленно. Поэтому ищем не по имени, а по СОДЕРЖИМОМУ:
    // ключ, чьё строковое значение указывает в папку игры, к этой игре и относится.
    //
    // Обход ограничен двумя уровнями (вендор → продукт) и .NET-перечислением: рекурсивный
    // `reg query /s` по всему SOFTWARE идёт минутами.
    internal static IEnumerable<string> FindKeysByInstallPath(string gameFolder, Action<string>? log = null)
    {
        var needle = Normalize(gameFolder);
        if (needle.Length < 4)
        {
            yield break;
        }

        (RegistryKey Hive, string Path, string Display)[] roots =
        [
            (Registry.LocalMachine, @"SOFTWARE", @"HKEY_LOCAL_MACHINE\SOFTWARE"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node"),
            (Registry.CurrentUser, @"SOFTWARE", @"HKEY_CURRENT_USER\SOFTWARE")
        ];

        foreach (var (hive, path, display) in roots)
        {
            RegistryKey? root = null;
            try { root = hive.OpenSubKey(path); }
            catch { /* нет доступа к кусту */ }

            if (root is null)
            {
                continue;
            }

            using (root)
            {
                string[] vendors;
                try { vendors = root.GetSubKeyNames(); }
                catch { continue; }

                foreach (var vendor in vendors)
                {
                    // Системные ветки пропускаем: там десятки тысяч ключей и ни одной игры.
                    if (SkipVendors.Contains(vendor))
                    {
                        continue;
                    }

                    foreach (var key in MatchingKeys(root, vendor, needle, display, depth: 2))
                    {
                        log?.Invoke($"  ветка по пути установки: {key}");
                        yield return key;
                    }
                }
            }
        }
    }

    private static readonly HashSet<string> SkipVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Windows", "WOW6432Node", "Clients",
        "RegisteredApplications", "Intel", "AMD", "NVIDIA Corporation", "Khronos", "ODBC"
    };

    private static IEnumerable<string> MatchingKeys(
        RegistryKey parent, string name, string needle, string displayPrefix, int depth)
    {
        RegistryKey? key = null;
        try { key = parent.OpenSubKey(name); }
        catch { /* закрытая ветка */ }

        if (key is null)
        {
            yield break;
        }

        using (key)
        {
            var display = displayPrefix + "\\" + name;
            if (HasValuePointingTo(key, needle))
            {
                yield return display;
                // Глубже не идём: нашли ключ игры, его подключи заберутся вместе с ним.
                yield break;
            }

            if (depth <= 1)
            {
                yield break;
            }

            string[] children;
            try { children = key.GetSubKeyNames(); }
            catch { yield break; }

            foreach (var child in children)
            {
                foreach (var found in MatchingKeys(key, child, needle, display, depth - 1))
                {
                    yield return found;
                }
            }
        }
    }

    private static bool HasValuePointingTo(RegistryKey key, string needle)
    {
        try
        {
            foreach (var valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is not string text || text.Length < 4)
                {
                    continue;
                }

                var value = Normalize(text);
                // Именно «начинается с»: значение должно указывать В папку игры, а не просто
                // содержать её имя где-то в строке аргументов.
                if (value.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // значение недоступно — считаем, что совпадения нет
        }

        return false;
    }

    // Ubisoft пишет пути с прямыми слэшами (D:/Games/...), остальные — с обратными.
    private static string Normalize(string path) =>
        path.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();

    private static IEnumerable<string> SearchRegistryKeys(IReadOnlyCollection<string> tokens)
    {
        foreach (var token in tokens.Where(token => token.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var root in RegistryRoots)
            {
                var output = CaptureProcessOutput(RegExePath, $"query \"{root}\" /f \"{token}\" /k");
                foreach (var key in ParseRegQueryKeys(output, token))
                {
                    yield return key;
                }
            }

            foreach (var root in RegistryValueSearchRoots())
            {
                var output = CaptureProcessOutput(RegExePath, $"query \"{root}\" /f \"{token}\" /s");
                foreach (var key in ParseRegQueryKeys(output, token))
                {
                    yield return key;
                }
            }
        }
    }

    private static IEnumerable<string> RegistryValueSearchRoots()
    {
        yield return @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        // Install-ветки лаунчеров: ключ игры здесь называется appid-числом, а путь к игре
        // лежит в ЗНАЧЕНИИ (InstallDir=D:\Games\<игра>). Без этих корней игра без
        // before-снимка не находилась вовсе (/k ищет только по именам ключей).
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubisoft\Launcher\Installs";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com\Games";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\GOG.com\Games";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Electronic Arts";
        yield return @"HKEY_LOCAL_MACHINE\SOFTWARE\Electronic Arts";
        yield return @"HKEY_CURRENT_USER\SOFTWARE\Wargaming.net";
        yield return @"HKEY_CURRENT_USER\SOFTWARE\Lesta";
    }

    private static IEnumerable<string> ParseRegQueryKeys(string output, string token)
    {
        string? currentKey = null;
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase))
            {
                currentKey = line;
            }

            if (currentKey is not null &&
                line.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                emitted.Add(currentKey))
            {
                yield return currentKey;
            }
        }
    }

    // Вендорные ветки лаунчеров + маркеры, по которым понимаем, относится ли вендор
    // к ЭТОМУ пакету. Раньше вайтлист был безусловным: Steam, работающий в фоне во
    // время захвата игры Ubisoft, постоянно меняет HKCU\Software\Valve\Steam — его
    // ключи попадали в diff и экспортировались в пакет Ubisoft (кросс-контаминация).
    // Ветки платформ с рецептом (Ubisoft, EA, Battle.net, Epic) — из Registry.Owns рецептов.
    // Префиксы разных вендоров не пересекаются, поэтому порядок списка не важен.
    private static readonly Lazy<(string[] Prefixes, string[] Markers)[]> LauncherVendorBranchesLazy = new(() =>
        RecipeStore.All
            .Where(r => r.Registry.Owns.Prefixes.Count > 0)
            .Select(r => (r.Registry.Owns.Prefixes.ToArray(), r.Registry.Owns.Markers.ToArray()))
            .Concat(HardcodedVendorBranches ?? [])
            .ToArray());

    private static (string[] Prefixes, string[] Markers)[] LauncherVendorBranches => LauncherVendorBranchesLazy.Value;

    private static readonly (string[] Prefixes, string[] Markers)[] HardcodedVendorBranches =
    [
        (["SOFTWARE\\Roberts Space Industries", "SOFTWARE\\Cloud Imperium Games"], ["RSI", "Star Citizen", "Roberts", "Cloud Imperium"]),
        (["SOFTWARE\\RAGE-MP"], ["RAGE"]),
        (["SOFTWARE\\Valve\\Steam"], ["Steam"]),
        (["SOFTWARE\\GOG.com"], ["GOG"]),
        (["SOFTWARE\\Rockstar Games"], ["Rockstar"]),
        (["SOFTWARE\\Wargaming.net"], ["Wargaming"]),
        (["SOFTWARE\\Battlestate Games"], ["Battlestate", "BattleState", "Tarkov"]),
        (["SOFTWARE\\Mail.Ru", "SOFTWARE\\VK Play", "SOFTWARE\\VKPlay"], ["VK Play", "VKPlay"]),
        (["SOFTWARE\\Innova", "SOFTWARE\\4game"], ["4game", "Innova"]),
        (["SOFTWARE\\FACEIT"], ["FACEIT"])
    ];

    private static bool IsLikelyLauncherRegistryKey(string key, AppProfile profile)
    {
        var normalized = NormalizeRegistryKey(key);
        foreach (var (prefixes, markers) in LauncherVendorBranches)
        {
            var hit = prefixes.Any(prefix =>
                normalized.StartsWith(@"HKEY_CURRENT_USER\" + prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(@"HKEY_LOCAL_MACHINE\" + prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + prefix["SOFTWARE\\".Length..], StringComparison.OrdinalIgnoreCase));
            if (!hit)
            {
                continue;
            }

            // Вендор должен относиться к платформе пакета: имя профиля или его
            // ссылки упоминают вендора. Чужой (фоновый) лаунчер — не берём.
            return markers.Any(marker => ProfileMentions(profile, marker));
        }

        return false;
    }

    private static bool ProfileMentions(AppProfile profile, string marker)
    {
        if (profile.Name.Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return profile.Links.Any(link =>
            link.Source.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
            link.Target.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTooBroadRegistryKey(string key)
    {
        // Контейнеры тоже блокируем: инсталлятор создаёт Uninstall\<Игра> — у РОДИТЕЛЯ
        // Uninstall меняется отпечаток (в нём имена подключей), он матчится токеном и
        // раньше экспортировался ЦЕЛИКОМ — uninstall-записи всего софта уезжали в пакет
        // и реимпортировались на каждом клиенте. Конкретный подключ Uninstall\<Игра>
        // (точное равенство не совпадает) по-прежнему разрешён.
        var normalized = NormalizeRegistryKey(key).TrimEnd('\\');
        var roots = new[]
        {
            @"HKEY_CURRENT_USER\SOFTWARE",
            @"HKEY_LOCAL_MACHINE\SOFTWARE",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node"
        };

        foreach (var root in roots)
        {
            if (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, root + @"\Microsoft", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, root + @"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, root + @"\Microsoft\Windows\CurrentVersion", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, root + @"\Microsoft\Windows\CurrentVersion\Uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, root + @"\Classes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return IsSystemNoiseRegistryKey(normalized);
    }

    // Ветки, которые ПЕРВЫЙ ЖЕ запуск игры делает «изменёнными», хотя игры в них нет:
    // машинно-локальный кэш Windows про ВСЕ приложения. Живой случай (Rayman Origins):
    // в пакет уехал MuiCache с именами Far Cry 6, AC Syndicate, Battle.net и Flight
    // Simulator, а также DirectInput с подключами вида «<APP>.EXE<hash-пути>». Для
    // видимости игры они не нужны, а на клубной машине это чужой мусор с чужими хешами.
    private static bool IsSystemNoiseRegistryKey(string normalized)
    {
        string[] noise =
        [
            @"\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache",
            @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\DirectInput",
            @"\Microsoft\Windows\CurrentVersion\Notifications\QuietHours",
            @"\Microsoft\Internet Explorer\LowRegistry"
        ];

        // И сам контейнер, и всё его поддерево: подключи там — про конкретную машину.
        return noise.Any(marker =>
            normalized.EndsWith(marker, StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(marker + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static string SanitizeText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder.Append(ch);
                    builder.Append(value[++i]);
                }
                else
                {
                    builder.Append('_');
                }

                continue;
            }

            builder.Append(char.IsLowSurrogate(ch) ? '_' : ch);
        }

        return builder.ToString();
    }

    private static bool ContainsInvalidSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }

            if (char.IsLowSurrogate(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyCollection<string> BuildTokens(string name)
    {
        // Стоп-фильтр тот же, что в сборщике: родовое слово («Online», «Games»,
        // «Launcher»…) как reg-токен утаскивает ключи посторонних вендоров.
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = name.Trim();
        if (!IsStopToken(trimmed))
        {
            values.Add(trimmed);
        }

        var compact = Regex.Replace(name, @"[^\p{L}\p{Nd}]+", "");
        if (compact.Length >= 3 && !IsStopToken(compact))
        {
            values.Add(compact);
        }

        foreach (Match match in WordRegex().Matches(name))
        {
            if (match.Value.Length >= 3 && !IsStopToken(match.Value))
            {
                values.Add(match.Value);
            }
        }

        return values.ToList();
    }

    private static bool IsStopToken(string token)
    {
        return AutoPortableBuilder.TokenStopWords.Contains(token, StringComparer.OrdinalIgnoreCase);
    }

    private static bool MatchesAnyToken(string value, IReadOnlyCollection<string> tokens)
    {
        // Слэши нормализуем: Ubisoft пишет InstallDir с прямыми (D:/Games/...), а токен
        // из папки игры приходит с обратными (D:\Games\...) — без нормализации
        // полный путь не матчился никогда.
        var normalized = value.Replace('/', '\\');
        return tokens.Any(token =>
            normalized.Contains(token.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
    }

    private static bool ProcessReturnsZero(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        });

        if (process is null)
        {
            return false;
        }

        // Сливаем оба перенаправлённых потока, иначе reg query с объёмным
        // выводом может заполнить буфер pipe и ложно «истечь по таймауту».
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ExternalProcessTimeoutMs))
        {
            TryKill(process);
            return false;
        }

        outTask.GetAwaiter().GetResult();
        errTask.GetAwaiter().GetResult();
        return process.ExitCode == 0;
    }

    private static string CaptureProcessOutput(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        });

        if (process is null)
        {
            return "";
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ExternalProcessTimeoutMs))
        {
            TryKill(process);
            return "";
        }

        return outputTask.GetAwaiter().GetResult() + Environment.NewLine + errorTask.GetAwaiter().GetResult();
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process may have exited between timeout detection and kill.
        }
    }

    private static string FriendlyRegistryName(string key)
    {
        var normalized = NormalizeRegistryKey(key);
        return normalized
            .Replace(@"HKEY_CURRENT_USER\SOFTWARE\", "HKCU_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\", "HKLM_WOW6432_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_LOCAL_MACHINE\SOFTWARE\", "HKLM_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_CLASSES_ROOT\", "HKCR_", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKEY_USERS\", "HKU_", StringComparison.OrdinalIgnoreCase)
            .Replace('\\', '_');
    }

    private static string NormalizeRegistryKey(string key)
    {
        return key
            .Replace(@"HKCU\", @"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKLM\", @"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKCR\", @"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase)
            .Replace(@"HKU\", @"HKEY_USERS\", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('\\');
    }

    private static string SafeFileName(string value)
    {
        var safe = value.Replace('\\', '_').Replace('/', '_').Replace(':', '_');
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            safe = safe.Replace(invalid, '_');
        }

        return safe;
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex WordRegex();
}

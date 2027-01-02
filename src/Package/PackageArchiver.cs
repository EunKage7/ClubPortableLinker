using System.IO.Compression;

namespace ClubPortableLinker;

// Упаковка готового portable-пакета в zip. Общая логика для CLI и UI.
// Итог упаковки. Complete=false означает «архив НЕПОЛНЫЙ»: часть файлов не добавилась или
// целые папки не удалось прочитать. Раньше это тонуло в логе, а CLI/UI печатали «ZIP создан»
// и отдавали успех — оператор раскатывал битый дистрибутив на клубные ПК.
public sealed record ZipResult(int Added, int Failed, int SkippedServiceDirs, int UnreadableDirs)
{
    public bool Complete => Failed == 0 && UnreadableDirs == 0;
}

public static class PackageArchiver
{
    public static ZipResult CreateZip(string packageRoot, string outputZip, Action<string> log, Action<int, int>? onProgress = null, bool withoutLogin = false)
    {
        var root = Path.GetFullPath(packageRoot).TrimEnd('\\');
        var baseName = Path.GetFileName(root);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "package";
        }

        var fullOutput = Path.GetFullPath(outputZip);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);

        // Пишем во ВРЕМЕННЫЙ файл и заменяем цель только после успеха. Раньше архиватор
        // начинал с File.Delete(outputZip): обрыв сети/нехватка места на середине упаковки
        // 40-ГБ пакета уничтожал прежний рабочий дистрибутив (в CLI это уже обходили, а
        // UI-путь — нет; теперь атомарность внутри и работает для обоих).
        var tempZip = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";

        var skipped = 0;
        var unreadable = 0;
        // Материализуем список заранее — чтобы знать общее число файлов для прогресса.
        // Целевой архив исключаем из обхода. Оператор вправе сохранить ZIP прямо в папку
        // пакета (диалог это позволяет), и тогда СЛЕДУЮЩАЯ упаковка укладывала прошлый архив
        // внутрь нового — пакет «рос» вдвое с каждым разом, а причина была неочевидна.
        // «Без входа»: папки и файлы входа не едут, а .reg едут без похожих на вход значений.
        var login = withoutLogin ? PackageLogin.Find(root) : null;
        var loginPlaces = new HashSet<string>(login?.Places ?? [], StringComparer.OrdinalIgnoreCase);
        var replaced = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var reg in login?.RegistryFiles ?? [])
        {
            if (PackageLogin.Strip(File.ReadAllBytes(Path.Combine(root, reg))) is { } clean)
            {
                replaced[reg] = clean;
            }
        }

        if (replaced.Count > 0 && PackageIntegrity.For(root, replaced) is { } integrity)
        {
            replaced[Path.GetRelativePath(root, PackageIntegrity.GetPath(root))] = integrity;
        }

        // Пустые папки: на них ведут ссылки, и без них Run.bat на другом ПК говорит «в пакете нет папки».
        var emptyFolders = new List<string>();
        var files = EnumeratePackageFiles(root, fullOutput, () => skipped++, log, () => unreadable++, loginPlaces, emptyFolders).ToList();
        var total = files.Count;
        var added = 0;
        var failed = 0;
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var folder in emptyFolders)
                {
                    zip.CreateEntry(baseName + "/" + Path.GetRelativePath(root, folder).Replace('\\', '/') + "/");
                }

                foreach (var file in files)
                {
                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    try
                    {
                        if (replaced.TryGetValue(Path.GetRelativePath(root, file), out var bytes))
                        {
                            using var stream = zip.CreateEntry(baseName + "/" + relative, CompressionLevel.Optimal).Open();
                            stream.Write(bytes);
                        }
                        else
                        {
                            zip.CreateEntryFromFile(file, baseName + "/" + relative, CompressionLevel.Optimal);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Занятый/слишком длинный/недоступный файл не должен рушить весь архив.
                        failed++;
                        log($"  пропущен файл (не удалось добавить): {relative} — {ex.Message}");
                    }

                    added++;
                    // Троттлинг: не дёргаем UI на каждый файл (на десятках тысяч файлов
                    // это залипало бы) — раз в 25 файлов и в конце.
                    if (added % 25 == 0 || added == total)
                    {
                        onProgress?.Invoke(added, total);
                    }
                }

                if (failed > 0)
                {
                    log($"Не удалось добавить файлов: {failed} (остальные упакованы).");
                }
            }

            File.Move(tempZip, fullOutput, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try { File.Delete(tempZip); } catch { /* недописанный tmp подчищаем по возможности */ }
            }
        }

        if (skipped > 0)
        {
            log($"В zip не попало служебное (_Backups, _Replaced, .portable\\BatchBackups, карантин, журналы, запасная копия, {PackageHistory.FileName}, junction-папки): {skipped}.");
        }

        if (login is { Any: true })
        {
            log("Вход в аккаунт в архив не попал:");
            log(login.Describe(20));
            log("Настройки, которые лежат там же, тоже остались дома. Вход, спрятанный в другом месте, линкер мог не узнать.");
        }

        if (!HasProgramData(root))
        {
            log("ВНИМАНИЕ: данных программы в пакете нет (их вернули на C: или ещё не перенесли), архив почти пустой. Примените пакет и упакуйте заново.");
        }

        var result = new ZipResult(added, failed, skipped, unreadable);
        log($"Файлов в архиве: {added - failed}.");
        if (!result.Complete)
        {
            log($"ВНИМАНИЕ: архив НЕПОЛНЫЙ — не добавлено файлов: {failed}, не прочитано папок: {unreadable}.");
            log("Раздавать такой пакет нельзя: часть данных в него не попала.");
        }

        return result;
    }

    private static IEnumerable<string> EnumeratePackageFiles(string root, string? excludeFile, Action onSkip, Action<string> log, Action onUnreadable,
        IReadOnlySet<string> loginPlaces, List<string> emptyFolders)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var empty = true;

            foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(dir), dir, log, onUnreadable))
            {
                if (IsExcludedFileFromZip(root, file) || IsOwnArchive(root, file, excludeFile) || loginPlaces.Contains(Path.GetRelativePath(root, file)))
                {
                    onSkip();
                    continue;
                }

                empty = false;
                yield return file;
            }

            foreach (var sub in SafeEnumerate(() => Directory.EnumerateDirectories(dir), dir, log, onUnreadable))
            {
                // Не идём внутрь junction/symlink — иначе zip пойдёт по ссылке за пределы пакета.
                // Attributes читает диск и может бросить: папку удалили между перечислением и
                // чтением атрибута (TOCTOU при фоновом апдейтере), либо доступ запрещён. Раньше
                // исключение всплывало из ленивого итератора наружу через .ToList() и рушило ВСЮ
                // упаковку ZIP. Не смогли прочитать атрибуты — пропускаем (внутрь непроверенной
                // папки не идём: вдруг это как раз junction наружу пакета).
                bool isReparse;
                try
                {
                    isReparse = new DirectoryInfo(sub).Attributes.HasFlag(FileAttributes.ReparsePoint);
                }
                catch
                {
                    onSkip();
                    continue;
                }

                if (isReparse)
                {
                    onSkip();
                    continue;
                }

                if (IsExcludedFromZip(root, sub))
                {
                    onSkip();
                    continue;
                }

                empty = false;
                if (loginPlaces.Contains(Path.GetRelativePath(root, sub)))
                {
                    emptyFolders.Add(sub);
                    continue;
                }

                stack.Push(sub);
            }

            if (empty && dir != root)
            {
                emptyFolders.Add(dir);
            }
        }
    }

    // Журнал операций — история КОНКРЕТНОЙ машины (её имя, её пути, её замещённые данные).
    // В раздаваемом дистрибутиве ему делать нечего: на клиенте он только запутает разбор
    // полётов («операции с машины сборщика»), а свой журнал клиент заведёт при первом Run.bat.
    // Архивы пакета и временные обрывки упаковки (`<архив>.<guid>.tmp`) содержимым пакета
    // не являются.
    //
    // Исключать только ТЕКУЩИЙ выходной файл мало: оператор упаковывает пакет не один раз, и
    // прошлый архив, лежащий рядом, уезжал внутрь нового — пакет «рос» с каждой упаковкой
    // (проверено: во втором архиве нашёлся первый). Поэтому пропускаем и любой .zip, лежащий
    // прямо в КОРНЕ пакета: данные программы живут в разделах (Local, Roaming, ProgramFiles…),
    // а в корне у пакета только Run.bat, Stop.bat и служебная .portable — легитимному архиву
    // программы там взяться неоткуда.
    private static bool IsOwnArchive(string root, string file, string? excludeFile)
    {
        try
        {
            var full = Path.GetFullPath(file);

            if (!string.IsNullOrWhiteSpace(excludeFile)
                && (full.Equals(excludeFile, StringComparison.OrdinalIgnoreCase)
                    || (full.StartsWith(excludeFile + ".", StringComparison.OrdinalIgnoreCase)
                        && full.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var parent = Path.GetDirectoryName(full);
            return parent is not null
                && Path.GetFullPath(parent).TrimEnd('\\').Equals(Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // false — ссылки у пакета есть, а под ними ни одного файла.
    internal static bool HasProgramData(string root)
    {
        try
        {
            var profile = ConfigStore.Load(ConfigStore.ResolveConfigPath(root)).Profiles.FirstOrDefault();
            var links = profile?.AllLinks().ToList();
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return links is not { Count: > 0 } || links.Select(l => PathTokens.Expand(l.Target, profile!))
                .Any(t => Directory.Exists(t) && Directory.EnumerateFiles(t, "*", options).Any());
        }
        catch
        {
            return true;
        }
    }

    private static bool IsExcludedFileFromZip(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file).Replace('/', '\\');
        var historyPrefix = ConfigStore.PortableDirectoryName + "\\" + PackageHistory.FileName;
        // history.jsonl и повёрнутый history.jsonl.1
        return relative.StartsWith(historyPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedFromZip(string root, string directory)
    {
        // Бэкапы и убранные данные могут весить как сам пакет — в дистрибутив они не нужны.
        var name = Path.GetFileName(directory);
        if (string.Equals(name, "_Backups", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "_Replaced", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Резервные копии прежних Run.bat и следы репетиции отката.
        //
        // Бэкапы репетиции — это ветки реестра МАШИНЫ СБОРЩИКА, снятые перед сносом.
        // В клубе они бесполезны и не нужны: Run.bat импортирует только .portable\Registry,
        // так что вреда бы не было, но незачем возить чужой реестр по клубу.
        var relative = Path.GetRelativePath(root, directory).Replace('/', '\\');
        // Имена ПК, на которых пакет уже подключали: на новом Run.bat должен спросить заново.
        return relative.Equals(PackageLayout.DataFolder + "\\" + PackageUndo.KnownFolder, StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                relative,
                ConfigStore.PortableDirectoryName + "\\BatchBackups",
                StringComparison.OrdinalIgnoreCase)
            // Карантин и журналы этого ПК.
            || relative.Equals(ConfigStore.PortableDirectoryName + "\\" + PackageCleaner.QuarantineFolderName, StringComparison.OrdinalIgnoreCase)
            || relative.Equals(ConfigStore.PortableDirectoryName + "\\Logs", StringComparison.OrdinalIgnoreCase)
            // На диске запасная копия места не занимает (жёсткие ссылки), а в архиве это вторая программа целиком.
            || (relative.Equals(PackageLayout.DataFolder + "\\" + SpareCopy.FolderName, StringComparison.OrdinalIgnoreCase) && !SpareCopy.IsNeeded(root))
            || string.Equals(
                relative,
                ConfigStore.PortableDirectoryName + "\\Drill",
                StringComparison.OrdinalIgnoreCase);
    }

    // Раньше глотала ЛЮБОЕ исключение и возвращала пустой список без следа: целое поддерево
    // молча исчезало из архива, а CLI/UI бодро писали «ZIP создан». Теперь провал считается
    // и всплывает в статистику — по ней вызывающий отдаёт ненулевой код.
    private static IReadOnlyList<string> SafeEnumerate(Func<IEnumerable<string>> enumerate, string where, Action<string>? log, Action? onError)
    {
        try
        {
            return enumerate().ToList();
        }
        catch (Exception ex)
        {
            onError?.Invoke();
            log?.Invoke($"  НЕ ПРОЧИТАНО (в архив не попадёт): {where} — {ex.Message}");
            return Array.Empty<string>();
        }
    }
}

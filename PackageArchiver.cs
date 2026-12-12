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
    public static ZipResult CreateZip(string packageRoot, string outputZip, Action<string> log, Action<int, int>? onProgress = null)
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
        var files = EnumeratePackageFiles(root, fullOutput, () => skipped++, log, () => unreadable++).ToList();
        var total = files.Count;
        var added = 0;
        var failed = 0;
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    try
                    {
                        zip.CreateEntryFromFile(file, baseName + "/" + relative, CompressionLevel.Optimal);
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
            log($"В zip не попало служебное (_Backups, _Replaced, .portable\\BatchBackups, {PackageHistory.FileName}, junction-папки): {skipped}.");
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

    private static IEnumerable<string> EnumeratePackageFiles(string root, string? excludeFile, Action onSkip, Action<string> log, Action onUnreadable)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            foreach (var file in SafeEnumerate(() => Directory.EnumerateFiles(dir), dir, log, onUnreadable))
            {
                if (IsExcludedFileFromZip(root, file) || IsOwnArchive(root, file, excludeFile))
                {
                    onSkip();
                    continue;
                }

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

                stack.Push(sub);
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
        return string.Equals(
                relative,
                ConfigStore.PortableDirectoryName + "\\BatchBackups",
                StringComparison.OrdinalIgnoreCase)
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

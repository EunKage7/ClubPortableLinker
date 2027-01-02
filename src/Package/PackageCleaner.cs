namespace ClubPortableLinker;

/// <summary>Итог чистки пакета от чужих записей.</summary>
/// <param name="Links">Убрано ссылок из манифеста (данные не трогали — пакет не был применён).</param>
/// <param name="Detached">Из них отцеплено с ВОЗВРАТОМ данных: junction снят, папка чужой
/// программы уехала обратно на свой путь Windows.</param>
/// <param name="Blocked">Ссылки, которые тронуть нельзя (на пути Windows уже реальные данные).</param>
public sealed record CleanupResult(
    int Links,
    int RegistryFiles,
    string? QuarantineFolder,
    int Detached = 0,
    IReadOnlyList<string>? Blocked = null)
{
    public int Total => Links + RegistryFiles;

    public IReadOnlyList<string> BlockedLinks => Blocked ?? [];
}

// Чистка пакета от ЧУЖИХ программ, попавших в него по родовому слову в названии.
//
// Зачем отдельная команда, а не «поправить руками»: заражённые пакеты уже лежат на дисках
// клубов, собранные старыми версиями. Живой случай 2026-08-21 — пакет «EA Desktop» держал
// ссылку на `Roaming\Telegram Desktop` (2,3 ГБ переписки) и 22 чужие ветки реестра из 30:
// Telegram, Docker, GitHub, NVIDIA, Remote Desktop Manager и меню правой кнопки Рабочего
// стола Windows. Run.bat импортирует все .reg пакета глобом под администратором, то есть
// это уезжало бы на каждый клиентский ПК при каждом запуске.
//
// Чинить такое вручную нельзя: на сервере с десятком пакетов оператору нужна команда, а не
// инструкция «открой манифест и удали строки».
public static class PackageCleaner
{
    public const string QuarantineFolderName = "Removed";

    /// <summary>
    /// Убирает чужие ссылки и reg-файлы. Файлы НЕ удаляются, а переносятся в карантин
    /// внутри пакета: если правило ошиблось, оператор вернёт их руками.
    /// </summary>
    // Проходит по всем .reg пакета и переписывает многострочные строковые значения в hex(1).
    // Без --apply только сообщает. Возвращает число переписанных значений.
    private static int RepairMultilineValues(AppProfile profile, bool apply, Action<string> log)
    {
        var repaired = 0;
        foreach (var entry in profile.AllRegistryFiles())
        {
            var path = SafePath(PathTokens.Expand(entry, profile));
            if (path is null || !File.Exists(path))
            {
                continue;
            }

            if (!RegistryExportFix.HasMultilineStringValue(path))
            {
                continue;
            }

            if (!apply)
            {
                log($"  ЗНАЧЕНИЕ ПОТЕРЯЕТСЯ: {Path.GetFileName(path)} — многострочное, «reg import» вернёт пустое.");
                repaired++;
                continue;
            }

            var count = RegistryExportFix.NormalizeMultilineValues(path);
            if (count > 0)
            {
                log($"  ПОЧИНЕНО: {Path.GetFileName(path)} — значений переписано в hex: {count}");
                repaired += count;
            }
        }

        return repaired;
    }

    // .reg с запрещённой веткой (PackageTrust) — в карантин и из манифеста (и у игр тоже).
    // Без apply только сообщает. Возвращает число таких файлов.
    private static int QuarantineForbiddenRegistry(PortableConfig config, AppProfile profile, string root, bool apply, Action<string> log)
    {
        var manifestEntries = profile.RegistryFiles
            .Concat(profile.Games.SelectMany(game => game.RegistryFiles))
            .ToList();
        var files = PackageTrust.RegistryFilesImportedByRunBat(root)
            .Concat(manifestEntries.Select(entry => SafePath(PathTokens.Expand(entry, profile))).OfType<string>())
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(file => PackageTrust.FindForbidden(file).Count > 0)
            .ToList();

        foreach (var file in files)
        {
            log($"  ЗАПРЕЩЁННАЯ ВЕТКА ({PackageTrust.FindForbidden(file)[0]}): {Path.GetFileName(file)}");
        }

        if (!apply || files.Count == 0)
        {
            return files.Count;
        }

        var quarantine = Path.Combine(root, ConfigStore.PortableDirectoryName, QuarantineFolderName);
        Directory.CreateDirectory(quarantine);
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                File.Move(file, Path.Combine(quarantine, Path.GetFileName(file)), overwrite: true);
                moved.Add(file);
            }
            catch (Exception ex)
            {
                log($"  не удалось перенести {Path.GetFileName(file)}: {ex.Message}");
            }
        }

        bool IsMoved(string entry) => SafePath(PathTokens.Expand(entry, profile)) is { } full && moved.Contains(full);
        profile.RegistryFiles = profile.RegistryFiles.Where(entry => !IsMoved(entry)).ToList();
        foreach (var game in profile.Games)
        {
            game.RegistryFiles = game.RegistryFiles.Where(entry => !IsMoved(entry)).ToList();
        }

        ConfigStore.SavePackage(root, config);
        PackageIntegrity.Write(root, log);
        log($"  Запрещённых reg-файлов убрано в карантин: {moved.Count}");
        return files.Count;
    }

    public static CleanupResult Clean(string packageFolder, bool apply, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];

        log($"Чистка пакета: {profile.Name}");
        log(apply ? "  режим: убираю найденное" : "  режим: только показать (добавьте --apply)");

        var foreignLinks = profile.Links
            .Where(link => PackageVerifier.LooksLikeForeignName(profile.Name, LeafOfPath(link.Source)))
            .ToList();

        var foreignRegistry = profile.RegistryFiles
            .Select(entry => new { Entry = entry, Path = SafePath(PathTokens.Expand(entry, profile)) })
            .Where(item => item.Path is not null && IsForeignRegistryFile(profile.Name, item.Path))
            .ToList();

        foreach (var link in foreignLinks)
        {
            log($"  ЧУЖАЯ ССЫЛКА: {link.Source}");
        }

        foreach (var item in foreignRegistry)
        {
            log($"  ЧУЖАЯ ВЕТКА:  {Path.GetFileName(item.Path)}");
        }

        // Заодно чиним многострочные значения: «reg export» записал их так, что «reg import»
        // вернёт ПУСТУЮ строку с кодом 0. Это не «чужая запись», но ровно та же болезнь —
        // пакеты, собранные раньше, уже лежат по клубам, и руками это не правят.
        // Значение переписывается в hex(1), данные при этом не меняются.
        var repairedValues = RepairMultilineValues(profile, apply, log);

        // Чужие службы в ServicesPreRun.bat: файл наш и только наш, строки просто вычёркиваем.
        var foreignServices = AutoPortableBuilder.ForeignServices(profile, root);
        foreach (var (service, owner) in foreignServices)
        {
            log($"  ЧУЖАЯ СЛУЖБА: {service.Name} ({owner})");
        }

        // Запрещённые ветки (автозапуск, перехват exe, политики) — в любом .reg, который
        // импортирует Run.bat, включая подложенные мимо манифеста. В карантин.
        var forbiddenRemoved = QuarantineForbiddenRegistry(config, profile, root, apply, log);

        var servicesRemoved = apply ? AutoPortableBuilder.RemoveForeignServices(profile, root, _ => { }) : 0;
        if (servicesRemoved > 0)
        {
            log($"  Убрано чужих служб из ServicesPreRun.bat: {servicesRemoved}");
            PackageIntegrity.Write(root, log);
        }

        if (foreignLinks.Count == 0 && foreignRegistry.Count == 0)
        {
            if (forbiddenRemoved > 0)
            {
                return new CleanupResult(0, forbiddenRemoved, apply ? Path.Combine(root, ConfigStore.PortableDirectoryName, QuarantineFolderName) : null);
            }

            log(foreignServices.Count > 0 ? "  чужих ссылок и веток реестра не найдено" : "  чужих записей не найдено");
            if (repairedValues > 0 && apply)
            {
                // Файлы изменились — без пересчёта контроль целостности объявит пакет битым.
                PackageIntegrity.Write(root, log);
            }

            return new CleanupResult(0, 0, null);
        }

        if (!apply)
        {
            log($"  Найдено чужих записей: {foreignLinks.Count + foreignRegistry.Count}. Это ПЛАН, ничего не изменено.");
            return new CleanupResult(foreignLinks.Count, foreignRegistry.Count, null);
        }

        // Применённую чужую ссылку раньше просто ОТКАЗЫВАЛИСЬ трогать: «сначала откатите
        // пакет целиком». На клубном сервере пакеты применены всегда, поэтому чистка там
        // не делала ничего и выглядела сломанной — при этом не чистился даже реестр, хотя
        // он от ссылок не зависит вовсе.
        //
        // Теперь такую ссылку ОТЦЕПЛЯЕМ: снимаем junction и возвращаем данные чужой программы
        // на её законный путь Windows (тот же код, что и у отката пакета). Данные не теряются
        // и не остаются внутри чужого пакета. Откат всего пакета ради одной чужой папки не
        // нужен — он снял бы и все нужные ссылки.
        var quarantine = Path.Combine(root, ConfigStore.PortableDirectoryName, QuarantineFolderName);
        Directory.CreateDirectory(quarantine);

        foreach (var item in foreignRegistry)
        {
            if (!File.Exists(item.Path!))
            {
                continue; // уже в карантине как запрещённая ветка
            }

            try
            {
                var destination = Path.Combine(quarantine, Path.GetFileName(item.Path!));
                File.Move(item.Path!, destination, overwrite: true);
            }
            catch (Exception ex)
            {
                log($"  не удалось перенести {Path.GetFileName(item.Path!)}: {ex.Message}");
            }
        }

        // Ссылки: применённые — отцепляем с возвратом данных, остальные просто вычёркиваем.
        var detached = 0;
        var blocked = new List<string>();
        var removable = new List<LinkRule>();
        foreach (var link in foreignLinks)
        {
            var source = SafePath(PathTokens.Expand(link.Source, profile));
            if (!IsReparsePoint(source))
            {
                removable.Add(link);
                continue;
            }

            log($"  ОТЦЕПЛЯЮ: {link.Source} — снимаю ссылку и возвращаю данные на путь Windows.");
            try
            {
                PortableEngine.RestoreSingleLink(profile, link, log);
            }
            catch (Exception ex)
            {
                log($"  не удалось отцепить {link.Source}: {ex.Message}");
                blocked.Add(link.Source);
                continue;
            }

            // Возврат отказывается затирать реальные данные на пути Windows. Если ссылка
            // осталась на месте — значит он не отработал, и вычёркивать её из манифеста
            // нельзя: пакет забудет про папку, которая физически лежит внутри него.
            if (IsReparsePoint(SafePath(PathTokens.Expand(link.Source, profile))))
            {
                log($"  ОСТАНОВЛЕНО: ссылка «{link.Source}» всё ещё на месте — оставляю в манифесте.");
                blocked.Add(link.Source);
                continue;
            }

            detached++;
            removable.Add(link);
        }

        profile.Links = profile.Links.Except(removable).ToList();
        profile.RegistryFiles = profile.RegistryFiles
            .Except(foreignRegistry.Select(item => item.Entry))
            .ToList();

        ConfigStore.SavePackage(root, config);

        // Контроль целостности считался по СТАРОМУ составу — без пересчёта пакет сразу же
        // начал бы падать на проверке «файл пропал».
        PackageIntegrity.Write(root, log);

        log($"  Убрано: ссылок {removable.Count} (из них отцеплено с возвратом данных: {detached}), " +
            $"веток реестра {foreignRegistry.Count}.");
        log($"  Файлы не удалены — лежат в {Path.Combine(ConfigStore.PortableDirectoryName, QuarantineFolderName)}.");
        if (blocked.Count > 0)
        {
            log($"  НЕ ТРОНУТО: {blocked.Count} — на пути Windows уже реальные данные, их не затираем.");
        }

        return new CleanupResult(removable.Count, foreignRegistry.Count, quarantine, detached, blocked);
    }

    /// <summary>
    /// Чинит запускатели, указывающие в версионную папку. Ищет тот же exe выше по дереву,
    /// вне версионного сегмента, и переписывает манифест на стабильный путь.
    ///
    /// Зачем: `patch\13225\UbisoftConnect.exe` и `EA Desktop\13.768.7.6285\EADesktop.exe`
    /// перестают существовать после первого же обновления лаунчера. Пакет при этом выглядит
    /// исправным: батник на месте, ссылки целы, проверка зелёная — а Run.bat запускает пустоту.
    /// Пересобирать весь пакет из-за одной строки в манифесте бессмысленно.
    /// </summary>
    public static int RefreshLaunchers(string packageFolder, bool apply, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];

        log($"Проверка запускателей: {profile.Name}");
        var fixedCount = 0;

        foreach (var batch in profile.AllBatches())
        {
            if (string.IsNullOrWhiteSpace(batch.TargetExe))
            {
                continue;
            }

            var expanded = PathTokens.Expand(batch.TargetExe, profile);

            // Гниют не только версионные пути. Живой случай этапа 6, пакет Epic: сборщик
            // взял запускатель из папки САМООБНОВЛЕНИЯ
            // (ProgramData\Epic\EpicGamesLauncher\Data\Update\Install\…), потому что на
            // момент сборки апдейт лежал именно там. Epic эту папку вычищает, как только
            // обновление применено, — и Run.bat начинает запускать несуществующий файл.
            // На клубной машине это выглядит так: ссылки починились, реестр импортировался,
            // а лаунчер не открылся, и в логе ни слова.
            var missing = !File.Exists(expanded);
            if (!missing && !PackageVerifier.HasVersionedSegment(batch.TargetExe))
            {
                continue;
            }

            var stable = FindStableTwin(expanded, profile);
            if (stable is null)
            {
                log(missing
                    ? $"  «{batch.Name}»: запускателя нет на диске, замены в пакете не нашлось — оставляю как есть."
                    : $"  «{batch.Name}»: путь версионный, но стабильной копии рядом нет — оставляю как есть.");
                log($"      {batch.TargetExe}");
                continue;
            }

            log($"  «{batch.Name}»:");
            log($"      было:  {expanded}");
            log($"      стало: {stable}");
            fixedCount++;

            if (apply)
            {
                batch.TargetExe = stable;
                batch.WorkingDirectory = Path.GetDirectoryName(stable) ?? batch.WorkingDirectory;
            }
        }

        if (fixedCount == 0)
        {
            log("  версионных путей не найдено");
            return 0;
        }

        if (!apply)
        {
            log($"  Найдено запускателей с гниющим путём: {fixedCount}. Это ПЛАН, добавьте --apply.");
            return fixedCount;
        }

        ConfigStore.SavePackage(root, config);
        PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), log);
        PackageIntegrity.Write(root, log);
        log($"  Исправлено запускателей: {fixedCount}. Run.bat пересобран.");
        return fixedCount;
    }

    // Тот же exe, но вне версионной папки.
    //
    // Просто «идти вверх» не годится: у Ubisoft стабильный `UbisoftConnect.exe` лежит в другой
    // ветке пакета (`ProgramFilesX86\...`, а версионный — в `ProgramData\...\patch\13225`),
    // у EA — на уровень глубже (`EA Desktop\EA Desktop\EADesktop.exe` против
    // `EA Desktop\<версия>\EA Desktop\EADesktop.exe`). Поэтому ищем по ВСЕМУ дереву от корня
    // приложения — первого предка без версионного сегмента — и берём ближайший к корню
    // (самый короткий путь): это и есть стабильный стаб, который вендор держит на месте.
    private static string? FindStableTwin(string versionedExe, AppProfile profile)
    {
        try
        {
            var fileName = Path.GetFileName(Path.GetFullPath(versionedExe));

            // Где искать: папки ссылок пакета — и со стороны пакета (Target), и со стороны
            // Windows (Source). Одной веткой не обойтись: у Ubisoft версионный exe лежит в
            // `ProgramData\…\patch\13225`, а стабильный — в `ProgramFilesX86\…`; подъём вверх
            // от версионной папки до него не доходит.
            var roots = new List<string>();
            foreach (var link in profile.AllLinks())
            {
                foreach (var raw in new[] { link.Target, link.Source })
                {
                    try
                    {
                        var path = Path.GetFullPath(PathTokens.Expand(raw, profile));
                        if (Directory.Exists(path))
                        {
                            roots.Add(path);
                        }
                    }
                    catch
                    {
                        // битая запись манифеста — просто пропускаем корень
                    }
                }
            }

            // Reparse-точки НЕ пропускаем: корень поиска сам бывает junction'ом пакета
            // (`C:\Program Files\Electronic Arts\EA Desktop` → папка на игровом диске), и с
            // фильтром перечисление возвращало пусто. От зацикливания защищает глубина.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                MaxRecursionDepth = 4
            };

            string? best = null;
            var bestDepth = int.MaxValue;
            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                IEnumerable<string> found;
                try
                {
                    found = Directory.EnumerateFiles(root, fileName, options);
                }
                catch
                {
                    continue;
                }

                foreach (var candidate in found)
                {
                    if (PackageVerifier.HasVersionedSegment(candidate))
                    {
                        continue;
                    }

                    var depth = candidate.Count(c => c == Path.DirectorySeparatorChar);
                    if (depth < bestDepth)
                    {
                        best = candidate;
                        bestDepth = depth;
                    }
                }
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsForeignRegistryFile(string packageName, string path)
    {
        // Заведомо чужая программа (GitHub, Telegram, AnyDesk…) — независимо от имени ключа.
        if (ForeignSoftware.OwnerOfRegistryFile(packageName, path) is not null)
        {
            return true;
        }

        var key = FirstRegistryKey(path);
        if (key is null)
        {
            return false;
        }

        var leaf = key.TrimEnd('\\').Split('\\').LastOrDefault();
        if (string.IsNullOrWhiteSpace(leaf) || leaf.StartsWith('{') ||
            leaf.Contains("Uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return PackageVerifier.LooksLikeForeignName(packageName, leaf);
    }

    private static string? FirstRegistryKey(string regFile)
    {
        try
        {
            using var reader = new StreamReader(regFile, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("[HKEY_", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith("]"))
                {
                    return trimmed.Trim('[', ']');
                }
            }
        }
        catch
        {
            // нечитаемый .reg — забота проверки целостности
        }

        return null;
    }

    private static string LeafOfPath(string path)
    {
        return Path.GetFileName(path.TrimEnd('\\')) ?? "";
    }

    private static string? SafePath(string path)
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

    private static bool IsReparsePoint(string? path)
    {
        try
        {
            return path is not null && Directory.Exists(path) &&
                   (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}

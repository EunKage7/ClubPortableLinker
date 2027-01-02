using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace ClubPortableLinker;

public static class PortableEngine
{
    // Полный путь к reg.exe — защита от подмены бинаря рядом с нашим exe (мы под админом).
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");
    // Полным путём: по голому имени Windows сперва ищет рядом с exe и в текущей папке, а
    // линкер работает под админом и часто запускается с игрового диска, куда пишут юзеры.
    private static readonly string CmdExePath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static readonly string RobocopyExePath = Path.Combine(Environment.SystemDirectory, "robocopy.exe");

    public static PackagePlan CreatePlan(AppProfile profile)
    {
        var issues = InspectProfile(profile);
        var links = profile.AllLinks().ToList();
        return new PackagePlan(
            profile.Name,
            PathTokens.Expand(profile.PortableRoot, profile),
            links.Count,
            links.Count(link => link.ExistingSourceAction == ExistingSourceAction.MoveToTargetOrBackup),
            links.Count(link => link.ExistingSourceAction == ExistingSourceAction.BackupOnly),
            links.Count(link => link.ExistingSourceAction == ExistingSourceAction.Stop),
            profile.AllRegistryFiles().Count(),
            profile.AllBatches().Count(),
            issues,
            profile.Games);
    }

    public static ExecutionResult Execute(AppProfile profile, ExecutionOptions options, Action<string> log)
    {
        var errors = 0;
        var plan = CreatePlan(profile);
        LogPlanHeader(plan, options.Apply, log);

        if (options.Apply && plan.HasBlockingIssues)
        {
            log("Применение остановлено: в плане есть опасные пути. Исправьте manifest и повторите.");
            return new ExecutionResult(false, 1);
        }

        // Из упакованного приложения НОВЫЕ папки в AppData уходят в его виртуальную копию:
        // ссылка «создана», проверка зелёная, а настоящая Windows её не видит (живой случай:
        // RSI и EXBO, 13.12). Останавливаемся ДО первой ссылки.
        if (options.Apply && options.Mode is OperationMode.All or OperationMode.Links)
        {
            var inAppData = profile.AllLinks()
                .Select(link => PathTokens.Expand(link.Source, profile))
                .Where(AppDataVirtualization.IsUnderAppData)
                .ToList();
            if (inAppData.Count > 0 && AppDataVirtualization.RedirectingPackage is { } package)
            {
                log($"Применение остановлено: AppData подменяется копией приложения «{package}».");
                log("  Программа запущена из упакованного приложения — ссылки в AppData встали бы «понарошку»:");
                foreach (var path in inAppData)
                {
                    log("  " + path);
                }

                log("  Запустите ClubPortableLinker.exe или Run.bat напрямую (Проводник, ярлык, cpl.cmd) и повторите.");
                return new ExecutionResult(false, 1);
            }
        }

        // Кто держит исходные папки — выясняем ДО первой ссылки, а не после падения.
        // Раньше перенос шёл, пока не упирался в занятый файл: часть ссылок уже создана,
        // часть данных уже уехала, и пакет оставался ПОЛУСОБРАННЫМ. Живые случаи: Steam,
        // занятый Wallpaper Engine, и GOG Galaxy со своей службой GalaxyCommunication.
        if (options.Apply && options.Mode is OperationMode.All or OperationMode.Links)
        {
            var holders = FindProcessesHoldingSources(profile);
            if (holders.Count == 0)
            {
                holders = FindBusyFiles(profile);
            }

            if (holders.Count > 0)
            {
                log("Применение остановлено ДО переноса: исходные папки заняты работающими программами.");
                foreach (var holder in holders)
                {
                    log("  " + holder);
                }

                log("Закройте их (Stop.bat в корне пакета или диспетчер задач) и повторите — ");
                log("так пакет не окажется применённым наполовину.");
                return new ExecutionResult(false, 1, holders);
            }
        }

        if (options.Apply)
        {
            PackageHistory.Append(profile, HistoryOperations.ApplyStarted, note: $"режим {options.Mode}");
        }

        if (options.Mode is OperationMode.All or OperationMode.Links)
        {
            foreach (var link in profile.AllLinks())
            {
                if (!RunSafely(() => ProcessLink(profile, link, options.Apply, log), log))
                {
                    errors++;
                }
            }
        }

        // Ссылки НЕ встали (папка занята запущенной программой и т.п.) — дальше идти нельзя:
        // reg-импорт и перезапись Run.bat на живой системе создали бы ПОЛУСОБРАННОЕ
        // состояние (реальный случай: Roblox был запущен, перенос упал с Access denied,
        // а 3 ветки реестра всё равно импортировались — пакет «применён», но данных в нём нет).
        if (options.Apply && errors > 0)
        {
            // Формулировка «ссылки не созданы» врала: часть ссылок к этому моменту уже
            // создана (у Ubisoft Connect встала одна из двух), и по логу выходило, будто
            // система не тронута. Говорим счётом, сколько встало и сколько нет.
            var total = profile.AllLinks().Count();
            log($"Применение остановлено: ссылок не создано {errors} из {total}, поэтому реестр и Run.bat не трогаем.");
            log("ВНИМАНИЕ: уже созданные ссылки остались — пакет применён ЧАСТИЧНО.");
            log("Закройте программу (Stop.bat) и повторите — иначе пакет будет полусобранным.");
            PackageHistory.Append(profile, HistoryOperations.ApplyFinished,
                note: $"остановлено: ссылок не создано {errors} из {total}, применено частично");
            return new ExecutionResult(false, errors);
        }

        if (options.Mode is OperationMode.All or OperationMode.Registry or OperationMode.SafeMode)
        {
            // Импортируем то же, что и Run.bat: манифест ПЛЮС все .reg из служебных папок
            // пакета (рекурсивно). Раньше применение брало только манифест, а Run.bat —
            // glob по папке, и один и тот же пакет давал РАЗНЫЙ результат.
            // Поймано живьём на Ubisoft: reg игры лежит в `Registry\Games\<игра>\`, в манифест
            // не записан. После «Сделать всё» игра оставалась невидимой, после Run.bat —
            // появлялась. Оператор при этом видел «применено успешно».
            //
            // В .reg пакета — настройки на день сборки. То, что человек поменял с тех пор, сперва
            // снимаем в пакет, а после импорта возвращаем поверх, как Run.bat.
            var runBat = options.Apply && PackageRegistrySettings.Branches(profile).Count > 0 ? RunBatPath(profile) : null;
            if (runBat is not null && !PackageRegistrySettings.Save(runBat))
            {
                log("Реестр не тронут: настройки программы с этого ПК не записались в пакет. Проверь место на диске пакета и повтори.");
                errors++;
            }
            else
            {
                if (runBat is not null)
                {
                    PackageRegistrySettings.Unmark(profile);
                }

                foreach (var file in CollectRegistryFilesForApply(profile))
                {
                    if (!RunSafely(() => ImportRegistry(profile, file, options.Apply, log), log))
                    {
                        errors++;
                    }
                }

                // Старый Run.bat возвращать не умеет, но метки уже нет: вернёт новый при первом запуске.
                if (runBat is not null && !PackageRegistrySettings.Load(runBat))
                {
                    log("  Сохранённые настройки вернутся при следующем запуске через Run.bat.");
                }
            }
        }

        if (options.Mode is OperationMode.All or OperationMode.Batches or OperationMode.SafeMode)
        {
            foreach (var batch in profile.AllBatches())
            {
                if (!RunSafely(() => WriteBatch(profile, batch, options.Apply, log), log))
                {
                    errors++;
                }
            }
        }

        // Пакет применён — данные уже лежат в нём, папки служб существуют. Теперь закрываем
        // его от записи юзерами клуба: Run.bat исполняет .reg и скрипты пакета под админом,
        // а службы работают от SYSTEM (см. PackageAcl). Без прав администратора права чужих
        // папок не поменять — тогда только напоминаем.
        if (options.Apply && options.Mode == OperationMode.All && errors == 0)
        {
            try
            {
                var root = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
                if (PackageWatchState.Load(root).KeepOpen)
                {
                    log("Права пакета не меняю: его открыли вручную («Открыть обратно»).");
                }
                else if (IsAdministrator())
                {
                    PackageAcl.Harden(root, profile, log);
                }
                else if (PackageAcl.FindWeakSpots(root, profile).Count > 0)
                {
                    log("Пакет открыт на запись обычным пользователям. Закрыть: «Обслуживание» → «Закрывать пакеты от записи» (или --harden-package --apply).");
                }
            }
            catch (Exception ex)
            {
                log($"Права пакета не выставлены: {ex.Message}");
            }
        }

        if (options.Apply)
        {
            PackageHistory.Append(profile, HistoryOperations.ApplyFinished,
                note: errors == 0 ? "успешно" : $"ошибок: {errors}");
        }

        return new ExecutionResult(errors == 0, errors);
    }

    // ОТКАТ пакета: снять junction на путях Windows и вернуть данные из пакета на исходные
    // места. Оператор раньше видел «Откат вручную нетривиален» и боялся тестировать сборку —
    // теперь возврат есть как обычная операция.
    // Реестр НЕ трогаем сознательно: что было в ключах ДО импорта, пакет не знает, и «удалить
    // импортированное» вслепую опаснее, чем оставить (лишние ключи безвредны).
    public static ExecutionResult Restore(AppProfile profile, bool apply, Action<string> log)
    {
        var links = profile.AllLinks().ToList();
        log($"{(apply ? "ОТКАТ" : "ПЛАН ОТКАТА")}: {profile.Name} — ссылок: {links.Count}");
        log("  Реестр не откатывается: прежние значения ключей пакету неизвестны (лишние ключи безвредны).");

        if (apply)
        {
            // Как и у применения: кто держит папки — выясняем ДО снятия первой ссылки. Раньше
            // откат снимал ссылку, robocopy упирался в занятый файл, и половина данных
            // оставалась в пакете, а половина — на C:.
            var holders = FindProcessesHoldingSources(profile, includeTargets: true);
            if (holders.Count > 0)
            {
                log("Откат остановлен ДО снятия ссылок: папки пакета заняты работающими программами.");
                foreach (var holder in holders)
                {
                    log("  " + holder);
                }

                log("Закройте их (Stop.bat в корне пакета или диспетчер задач) и повторите.");
                return new ExecutionResult(false, 1, holders);
            }

            PackageHistory.Append(profile, HistoryOperations.RestoreStarted, note: $"ссылок: {links.Count}");
        }

        var errors = 0;
        foreach (var link in links)
        {
            if (!RunSafely(() => RestoreLink(profile, link, apply, log), log))
            {
                errors++;
            }
        }

        ReportBackedUpData(profile, log);

        if (!apply)
        {
            log("Это план. Добавьте --apply, чтобы реально вернуть данные на исходные пути.");
            return new ExecutionResult(true, 0);
        }

        log(errors == 0
            ? "Откат завершён. Папку пакета можно удалить, если данные вернулись."
            : $"Откат завершён НЕ полностью, проблем: {errors}. Папку пакета НЕ удаляйте — в ней остались данные. Подробности выше.");
        PackageHistory.Append(profile, HistoryOperations.RestoreFinished,
            note: errors == 0 ? "успешно" : $"ошибок: {errors}");
        return new ExecutionResult(errors == 0, errors);
    }

    // Данные, которые при сборке уехали в _Replaced/_Backups, откат НЕ возвращает: на пути
    // Windows уже лежат данные пакета, и залить копию поверх — потерять свежее. Но молчать
    // о них тоже нельзя: оператор считал папку пакета удаляемой и сносил её вместе с
    // единственной копией замещённых данных. Журнал знает точные пути — показываем их.
    private static void ReportBackedUpData(AppProfile profile, Action<string> log)
    {
        try
        {
            var root = PathTokens.Expand(profile.PortableRoot, profile);
            var backups = PackageHistory.Read(root)
                .Where(entry => entry.Operation == HistoryOperations.SourceBackedUp
                    && string.Equals(entry.Profile, profile.Name, StringComparison.OrdinalIgnoreCase))
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Target) && Directory.Exists(entry.Target))
                // Один и тот же путь замещался при каждом применении — интересен последний.
                .GroupBy(entry => entry.Target!, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .ToList();

            if (backups.Count == 0)
            {
                return;
            }

            log($"  По журналу в пакете лежат замещённые данные ({backups.Count}) — откат их НЕ возвращает:");
            foreach (var entry in backups)
            {
                log($"    {entry.Source}  ->  {entry.Target}");
            }

            log("    Нужны эти данные — перенесите их вручную ПЕРЕД удалением папки пакета.");
        }
        catch
        {
            // Журнала может не быть (пакет собран старой версией) — это не ошибка отката.
        }
    }

    /// <summary>
    /// Возврат ОДНОЙ ссылки: снять junction и вернуть её данные на путь Windows.
    /// Нужен чистке пакета (`--clean-package`): чужую папку надо отцепить, не откатывая
    /// весь пакет — иначе вместе с ней снялись бы все нужные ссылки платформы.
    /// </summary>
    internal static void RestoreSingleLink(AppProfile profile, LinkRule link, Action<string> log)
    {
        RestoreLink(profile, link, apply: true, log);
    }

    private static void RestoreLink(AppProfile profile, LinkRule link, bool apply, Action<string> log)
    {
        var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile));
        var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile));
        log($"Возврат: {link.Name}");
        log($"  путь Windows: {source}");
        log($"  данные в пакете: {target}");

        var sourceIsLink = (SafeGetAttributes(source) & FileAttributes.ReparsePoint) != 0;
        var targetHasData = Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any();

        // Ссылка есть, но ведёт НЕ сюда: путь занял другой пакет (или диск её пакета сейчас не
        // подключён). Снять её — отцепить чужую программу и положить на её путь наши данные.
        if (sourceIsLink && ForeignLinkOwner(source, target) is { } owner)
        {
            var text = $"ссылка на пути Windows ведёт не в этот пакет, а в {owner} — не трогаю";
            if (targetHasData)
            {
                throw new InvalidOperationException($"{text}. Данные остались в пакете: {target}");
            }

            // Живая ссылка в старое место ЭТОГО ЖЕ пакета: данные там, и «папку можно удалить»
            // было бы враньём.
            if (TryResolveLinkTarget(source) is { Length: > 0 } current
                && IsSameOrUnder(SafeFullPath(current), SafeFullPath(PathTokens.Expand(profile.PortableRoot, profile)))
                && Directory.Exists(current) && Directory.EnumerateFileSystemEntries(current).Any())
            {
                throw new InvalidOperationException(
                    $"ссылка ведёт в другую папку этого же пакета ({current}), а не туда, где её ждёт манифест. Данные там — пересоберите пакет и повторите");
            }

            log("  " + text);
            return;
        }

        var merge = false;
        if (!sourceIsLink && Directory.Exists(source) && Directory.EnumerateFileSystemEntries(source).Any())
        {
            if (!targetHasData)
            {
                log("  данные уже на пути Windows, в пакете ничего не осталось");
                return;
            }

            // Прошлый откат сорвался на середине: ссылку снял он, часть файлов уже здесь, а
            // остаток — в пакете. Довозим остаток. Без записи в журнале это настоящая чужая
            // установка поверх, и затирать её данными пакета нельзя.
            merge = RestoreWasInterrupted(profile, source);
            if (!merge)
            {
                const string text = "на пути Windows уже реальная папка с данными — не трогаю, чтобы не потерять их";
                if (apply)
                {
                    throw new InvalidOperationException($"{text}. Копия пакета осталась в {target}");
                }

                log($"  {text}; копия пакета останется в {target}");
                return;
            }

            log("  прошлый откат не дошёл до конца — довожу остаток данных из пакета");
        }

        if (!apply)
        {
            log(merge
                ? "  план: довезти остаток данных из пакета (при совпадении имён остаётся более новый файл)"
                : sourceIsLink
                    ? (targetHasData ? "  план: снять ссылку и вернуть данные из пакета" : "  план: снять ссылку (в пакете данных нет)")
                    : (targetHasData ? "  план: вернуть данные из пакета на путь Windows" : "  план: нечего возвращать"));
            return;
        }

        if (sourceIsLink)
        {
            // Место проверяем ДО снятия ссылки: иначе программа оставалась и без ссылки, и без данных.
            if (targetHasData)
            {
                EnsureEnoughFreeSpace(target, source, log);
            }

            // Снимается ТОЛЬКО ссылка (висячая тоже), данные по цели не трогаются.
            DeleteLinkOnly(source);
            log("  ссылка снята");
            PackageHistory.Append(profile, HistoryOperations.LinkRemoved, source, target, link.Name);
        }

        if (!targetHasData)
        {
            log("  в пакете данных нет — возвращать нечего");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(source.TrimEnd('\\'))!);
        if (merge)
        {
            SetAsideLosers(profile, source, target, log);
        }

        PackageHistory.Append(profile, HistoryOperations.RestoreMoveStarted, source, target);
        MoveDirectoryResilient(target, source, windowsSide: source, log);
        log("  данные возвращены на путь Windows");
        PackageHistory.Append(profile, HistoryOperations.DataRestored, source, target,
            "данные из пакета возвращены на путь Windows");
    }

    // Чей это junction, если не наш. null — наш или мусор: ведёт в папку, которой больше нет,
    // на подключённом диске, и пакета за ней нет — такой снимаем, данных за ним нет.
    private static string? ForeignLinkOwner(string source, string target)
    {
        var owner = FindConflictingPackage(source, target);
        if (owner is null || TryResolveLinkTarget(source) is not { Length: > 0 } current)
        {
            return owner;
        }

        // Живость проверяем по ЦЕЛИ: про саму мёртвую ссылку Directory.Exists отвечает «есть».
        if (Directory.Exists(current) || !Directory.Exists(Path.GetPathRoot(current)))
        {
            return owner;   // живая чужая или диск её пакета не подключён
        }

        for (var dir = Path.GetDirectoryName(current); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (Directory.Exists(Path.Combine(dir, ConfigStore.PortableDirectoryName)))
            {
                return owner;
            }
        }

        return null;
    }

    // Последнее, что журнал знает об этом пути НА ЭТОМ ПК: откат начал возвращать данные, а
    // записи о конце нет — перенос оборвался (занятый файл, питание). Одного снятия ссылки мало:
    // если перенос не начинался, папка на C: — это свежая установка, сливать с ней нельзя.
    private static bool RestoreWasInterrupted(AppProfile profile, string source)
    {
        try
        {
            var last = PackageHistory.Read(PathTokens.Expand(profile.PortableRoot, profile))
                .LastOrDefault(entry =>
                    (entry.Operation is HistoryOperations.LinkRemoved or HistoryOperations.RestoreMoveStarted or HistoryOperations.DataRestored
                        or HistoryOperations.LinkCreated or HistoryOperations.SourceMoved or HistoryOperations.SourceMerged)
                    && string.Equals(entry.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Source?.TrimEnd('\\'), source.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            return last?.Operation == HistoryOperations.RestoreMoveStarted;
        }
        catch
        {
            return false;
        }
    }

    private static void LogPlanHeader(PackagePlan plan, bool apply, Action<string> log)
    {
        log($"{(apply ? "ПРИМЕНЕНИЕ" : "ПЛАН")}: {plan.ProfileName} ({plan.PortableRoot})");
        log($"  Ссылок:  {plan.LinkCount}  (Move: {plan.MoveLinkCount}, BackupOnly: {plan.BackupOnlyLinkCount}, Stop: {plan.StopLinkCount})");
        log($"  Reg:     {plan.RegistryCount}");
        log($"  Batches: {plan.BatchCount}");
        if (plan.Games.Count > 0)
        {
            log($"  Игр внутри платформы: {plan.Games.Count(g => g.Enabled)} вкл. / {plan.Games.Count} всего");
            foreach (var game in plan.Games)
            {
                var mark = game.Enabled ? "+" : "-";
                log($"    [{mark}] {game.Name}: ссылок {game.Links.Count}, reg {game.RegistryFiles.Count}, batch {game.Batches.Count}");
            }
        }

        foreach (var issue in plan.Issues)
        {
            var label = issue.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)
                ? "БЛОК"
                : "Внимание";
            var path = string.IsNullOrWhiteSpace(issue.Path) ? "" : $" [{issue.Path}]";
            log($"  {label}: {issue.Message}{path}");
        }
    }

    private static IReadOnlyList<PlanIssue> InspectProfile(AppProfile profile)
    {
        var issues = new List<PlanIssue>();
        var isAdmin = IsAdministrator();

        foreach (var link in profile.AllLinks())
        {
            var source = SafeFullPath(PathTokens.Expand(link.Source, profile));
            var target = SafeFullPath(PathTokens.Expand(link.Target, profile));

            if (IsDangerousSourceRoot(source, profile.Name))
            {
                issues.Add(new PlanIssue(
                    "error",
                    "dangerous_source",
                    $"Опасный Windows-путь для ссылки «{link.Name}». Корневые и системные папки нельзя линковать. " +
                    "Если пакет собран старой версией — верните данные (--restore-package --apply) и соберите его заново.",
                    source));
            }

            if (!isAdmin && NeedsAdminForPath(source))
            {
                issues.Add(new PlanIssue(
                    "warning",
                    "admin_required",
                    $"Для ссылки «{link.Name}» нужны права администратора.",
                    source));
            }

            if (IsLikelyImageDrive(target))
            {
                issues.Add(new PlanIssue(
                    "warning",
                    "target_on_image_drive",
                    $"Данные ссылки «{link.Name}» лежат на C:. Если C: откатывается, пакет пропадёт: держи его на игровом диске.",
                    target));
            }

            // Путь Windows уже отдан ДРУГОМУ пакету. Так теряют данные: второй пакет молча
            // перебивал junction на себя, и программа начинала смотреть в его (часто пустую)
            // папку. Поймано живьём: C:\Program Files\OpenTTD принадлежал пакету OpenTTD-GUI,
            // а пакет NppTest забрал ссылку себе — игра перестала запускаться, при том что
            // оба пакета считались исправными.
            var owner = FindConflictingPackage(source, target);
            if (owner is not null)
            {
                issues.Add(new PlanIssue(
                    "error",
                    "path_owned_by_other_package",
                    $"Путь «{source}» уже принадлежит пакету «{owner}». Сначала верните его как было " +
                    $"(--restore-package для того пакета) или уберите ссылку «{link.Name}» из одного из манифестов.",
                    source));
            }
        }

        foreach (var batch in profile.AllBatches())
        {
            var exe = SafeFullPath(PathTokens.Expand(batch.TargetExe, profile));
            // Сразу после переезда в Data\ ссылка на C: ещё смотрит в старое место (или её нет),
            // а exe уже лежит в пакете — это не «запускатель не найден», применение его найдёт.
            var inPackage = MapThroughLinks(exe, profile);
            if (!File.Exists(exe) && VersionFolder.CurrentExe(exe) is null
                && !File.Exists(inPackage) && VersionFolder.CurrentExe(inPackage) is null)
            {
                issues.Add(new PlanIssue(
                    "warning",
                    "launcher_missing",
                    $"Запускатель «{batch.Name}» пока не найден. Пакет будет считаться частично готовым.",
                    exe));
            }
        }

        foreach (var registryFile in profile.AllRegistryFiles())
        {
            var path = SafeFullPath(PathTokens.Expand(registryFile, profile));
            if (!File.Exists(path))
            {
                issues.Add(new PlanIssue(
                    "warning",
                    "registry_missing",
                    "Reg-файл из manifest пока не найден.",
                    path));
            }
        }

        return issues;
    }


    // Если на пути Windows уже стоит junction и ведёт он не в наш пакет, а в чужой —
    // возвращаем корень того пакета. null означает «конфликта нет»: пути свободен, ведёт
    // к нам самим или это вообще не ссылка.
    private static string? PackageRootOf(string path)
    {
        try
        {
            var dir = Path.GetFullPath(path);
            for (var depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (File.Exists(Path.Combine(dir, ".portable", "manifest.json")))
                {
                    return dir.TrimEnd('\\');
                }

                dir = Path.GetDirectoryName(dir) ?? "";
            }
        }
        catch
        {
            // не путь — не пакет
        }

        return null;
    }

    internal static string? FindConflictingPackage(string source, string ourTarget)
    {
        try
        {
            // Не Directory.Exists: на висячей ссылке он отвечает «нет», и ссылка на пакет с
            // отключённого диска проскакивала как «пустое место». Смотрим сам элемент.
            var info = new DirectoryInfo(source);
            if ((int)info.Attributes == -1 || !info.Attributes.HasFlag(FileAttributes.Directory))
            {
                return null;
            }

            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;   // обычная папка — это не конфликт, а обычный перенос
            }

            var current = info.ResolveLinkTarget(false)?.FullName ?? info.LinkTarget;
            if (string.IsNullOrWhiteSpace(current))
            {
                return null;
            }

            // Сравниваем ФАКТИЧЕСКИЕ места: цель может лежать за ещё одной ссылкой
            // (папка-ярлык на рабочем столе, ведущая в настоящий пакет). Иначе исправный
            // пакет объявляется чужим владельцем пути.
            var currentReal = PlatformGameScanner.ResolveThroughLinks(current) ?? current;
            var ourReal = PlatformGameScanner.ResolveThroughLinks(ourTarget) ?? ourTarget;
            if (string.Equals(
                    Path.GetFullPath(currentReal).TrimEnd('\\'),
                    Path.GetFullPath(ourReal).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;   // ссылка уже ведёт туда, куда нужно нам — повторное применение
            }

            // Ссылка ведёт на диск, которого сейчас нет: её пакет живёт на отключённом игровом
            // диске. Перебить её значит потерять пакет, когда диск вернётся. Поймано 2026-12-14:
            // D: пропал, C:\Program Files (x86)\Ubisoft висел в пустоту.
            var drive = Path.GetPathRoot(current);
            if (!string.IsNullOrEmpty(drive) && !Directory.Exists(drive))
            {
                return $"{current} (диск {drive.TrimEnd('\\')} не подключён — подключите его или откатите тот пакет)";
            }

            // Поднимаемся от цели чужой ссылки, пока не найдём корень пакета.
            var ours = PackageRootOf(ourTarget);
            var dir = Path.GetFullPath(current);
            for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (File.Exists(Path.Combine(dir, ".portable", "manifest.json")))
                {
                    // Ссылка ведёт в ТОТ ЖЕ пакет, в старое место, которого больше нет (переезд в
                    // Data\) — это не чужой владелец, перепривязываем. Но если старое место
                    // ЖИВОЕ (данные там, а мы целимся в другую, часто пустую папку пакета) —
                    // блок: иначе программа молча стартовала бы с нуля.
                    var samePackage = ours is not null && string.Equals(dir.TrimEnd('\\'), ours, StringComparison.OrdinalIgnoreCase);
                    return samePackage && !Directory.Exists(currentReal) ? null : dir;
                }

                dir = Path.GetDirectoryName(dir) ?? "";
            }

            // Манифеста за ссылкой не видно — чаще всего потому, что игровой диск сейчас не
            // подключён. Раньше тут возвращалась сама цель, и оператор читал «путь принадлежит
            // пакету D:\Programs\Ubisoft\ProgramData\Ubisoft» — подпапку вместо пакета (поймано
            // в журнале обслуживания 25.09). Корень восстанавливаем по раскладке: всё до
            // раздела ProgramData / ProgramFiles / Local / Roaming… и есть папка пакета.
            var guessed = GuessPackageRootByLayout(current);
            if (guessed is not null)
            {
                return Directory.Exists(guessed) ? guessed : guessed + " (диск недоступен)";
            }

            // Чужая ссылка есть, но пакета за ней нет — всё равно предупреждаем: путь занят.
            return current;
        }
        catch
        {
            return null;   // проверка-подсказка не должна ронять план
        }
    }

    // Разделы, в которые линкер раскладывает данные внутри пакета (см. MapPortableTarget).
    private static readonly string[] LayoutSections =
    [
        "ProgramFiles", "ProgramFilesX86", "ProgramData", "Local", "Roaming", "LocalLow",
        "Documents", "MyGames", "SavedGames", "UserLocal", "UserRoaming"
    ];

    // «D:\Programs\Ubisoft\ProgramData\Ubisoft» → «D:\Programs\Ubisoft». null — если в пути
    // нет ни одного раздела раскладки (это не пакет линкера, а чья-то своя ссылка).
    internal static string? GuessPackageRootByLayout(string target)
    {
        try
        {
            var parts = Path.GetFullPath(target).TrimEnd('\\').Split('\\');
            // Новая раскладка: <пакет>\Data\<путь как на C:>. Data ищем с НАЧАЛА: дальше по
            // пути идут «ProgramData», «AppData\Local» — разделы старой схемы, на них не ведёмся.
            for (var i = 1; i < parts.Length - 1; i++)
            {
                if (string.Equals(parts[i], PackageLayout.DataFolder, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(Path.Combine(string.Join('\\', parts, 0, i), ConfigStore.PortableDirectoryName)))
                {
                    return string.Join('\\', parts, 0, i);
                }
            }

            // Ищем раздел ближе к концу: имя пакета само может совпасть с разделом («Local»).
            for (var i = parts.Length - 2; i >= 1; i--)
            {
                if (LayoutSections.Contains(parts[i], StringComparer.OrdinalIgnoreCase))
                {
                    var root = string.Join('\\', parts, 0, i);
                    return root.EndsWith(':') ? null : root;   // раздел прямо в корне диска — не пакет
                }
            }
        }
        catch
        {
            // кривой путь — просто не угадываем
        }

        return null;
    }

    private static bool RunSafely(Action action, Action<string> log)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            log("ОШИБКА: " + ex.Message);
            // Сырое «Access to the path ... is denied» оператору ничего не говорит: в 90%
            // случаев это ЗАПУЩЕННАЯ программа держит свои файлы (у Roblox — залоченная
            // rbx-storage.db-wal). Подсказываем причину и что делать.
            if (ex is UnauthorizedAccessException || ex is IOException)
            {
                log("  Причина обычно одна: программа ЗАПУЩЕНА и держит свои файлы.");
                log("  Закройте её (Stop.bat в корне пакета либо через диспетчер задач) и повторите.");
                LogLockingProcesses(ex, log);
            }

            return false;
        }
    }

    // Пишет в лог процессы, чьи exe запущены из проблемного пути (по подстроке пути из
    // текста исключения). Это не полноценный handle-трейсинг, но в клубной практике
    // виновник — сам лаунчер/игра, запущенный из этой же папки, и его видно так.

    // Папки, которые ещё предстоит унести, но в них открыт файл. Программа могла запуститься из другой
    // папки: 25.12.2026 перенос настроек открытого Epic остановился на середине.
    private static List<string> FindBusyFiles(AppProfile profile)
    {
        var found = new List<string>();
        foreach (var source in profile.AllLinks().Select(link => PathTokens.Expand(link.Source, profile)))
        {
            if (Directory.Exists(source) && !SafeGetAttributes(source).HasFlag(FileAttributes.ReparsePoint) && LockingProcesses.FirstBusyFile(source) is { } file)
            {
                var names = string.Join(", ", LockingProcesses.Find(file).Select(p => $"{p.Name} (PID {p.Pid})").Distinct());
                found.Add($"{(names.Length > 0 ? names : "неизвестная программа")} — {file}");
            }
        }

        return found;
    }

    // Процессы, запущенные ИЗ переносимых папок. Именно они делают перенос невозможным:
    // Windows не даёт переместить файл, который держит живой процесс.
    internal static List<string> FindProcessesHoldingSources(AppProfile profile, bool includeTargets = false)
    {
        var found = new List<string>();
        var sources = new List<string>();
        foreach (var link in profile.AllLinks())
        {
            try
            {
                var expanded = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
                if (Directory.Exists(expanded))
                {
                    sources.Add(expanded);
                }

                // Процесс, запущенный через ссылку, Windows показывает по НАСТОЯЩЕМУ пути —
                // в папке пакета. Откату важны оба.
                if (includeTargets)
                {
                    var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
                    if (Directory.Exists(target))
                    {
                        sources.Add(target);
                    }
                }
            }
            catch
            {
                // кривой путь разберёт проверка манифеста, здесь просто пропускаем
            }
        }

        if (sources.Count == 0)
        {
            return found;
        }

        var all = System.Diagnostics.Process.GetProcesses();
        try
        {
            foreach (var process in all)
            {
                if (found.Count >= 8)
                {
                    break;
                }

                string? exePath = null;
                try { exePath = process.MainModule?.FileName; } catch { /* чужой процесс — не наше дело */ }

                // MainModule недоступен для процессов ЧУЖОЙ СЕССИИ и служб под LocalSystem —
                // и это была дыра, а не мелочь: служба «Battle.net Update Helper Svc» живёт
                // в C:\ProgramData\Battle.net_components и держала свой AgentHelper.exe.
                // Проверка «папки свободны» её не видела, применение шло дальше, robocopy
                // /MOVE не смог унести занятый файл — пакет оставался применённым наполовину.
                // Win32-запрос пути работает и там, где .NET отказывает: мы под админом.
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    exePath = TryGetProcessPath(process.Id);
                }

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    continue;
                }

                foreach (var source in sources)
                {
                    if (exePath.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add($"{process.ProcessName} (PID {process.Id}) — {exePath}");
                        break;
                    }
                }
            }
        }
        finally
        {
            foreach (var process in all)
            {
                process.Dispose();
            }
        }

        return found;
    }

    // Путь exe процесса без обращения к его модулям. PROCESS_QUERY_LIMITED_INFORMATION
    // (0x1000) — то самое право, которое даёт доступ к службам и процессам чужой сессии
    // там, где Process.MainModule бросает Access denied.
    private static string? TryGetProcessPath(int processId)
    {
        var handle = IntPtr.Zero;
        try
        {
            handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size)
                ? buffer.ToString()
                : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(handle);
            }
        }
    }

    private static class NativeMethods
    {
        internal const int ProcessQueryLimitedInformation = 0x1000;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(int desiredAccess, bool inheritHandle, int processId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder exeName, ref int size);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
    }

    private static void LogLockingProcesses(Exception ex, Action<string> log)
    {
        // Путь в сообщении .NET идёт в кавычках: Access to the path 'C:\...' is denied.
        var match = System.Text.RegularExpressions.Regex.Match(ex.Message, @"'([^']+)'");
        if (!match.Success)
        {
            return;
        }

        var path = match.Groups[1].Value.TrimEnd('\\');
        // Ищем по имени папки-приложения: процесс может жить не в самой папке (Roblox
        // держит данные в AppData, а exe — в Program Files\Roblox\Versions\...).
        var leaf = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(leaf))
        {
            return;
        }

        try
        {
            // Процессы обязательно освобождаем: метод зовётся на КАЖДУЮ упавшую ссылку, и без
            // Dispose в долгоживущем GUI-процессе накапливались хендлы всей таблицы процессов.
            var all = System.Diagnostics.Process.GetProcesses();
            var suspects = new List<string>();
            try
            {
                foreach (var process in all)
                {
                    if (suspects.Count >= 5)
                    {
                        break;
                    }

                    string? exePath = null;
                    try { exePath = process.MainModule?.FileName; } catch { /* доступ к чужому процессу */ }
                    if (exePath is null)
                    {
                        continue;
                    }

                    if (exePath.Contains(path, StringComparison.OrdinalIgnoreCase)
                        || exePath.Contains("\\" + leaf + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        suspects.Add($"    {process.ProcessName} (PID {process.Id}) — {exePath}");
                    }
                }
            }
            finally
            {
                foreach (var process in all)
                {
                    process.Dispose();
                }
            }

            if (suspects.Count == 0)
            {
                return;
            }

            log("  Похоже, файлы держат эти процессы:");
            foreach (var line in suspects)
            {
                log(line);
            }
        }
        catch
        {
            // Диагностика не должна ронять применение.
        }
    }

    private static void ProcessLink(AppProfile profile, LinkRule link, bool apply, Action<string> log)
    {
        var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile));
        var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile));

        log($"Ссылка: {link.Name}");
        log($"  путь Windows: {source}");
        log($"  данные на диске: {target}");
        log("  тип: junction для папки");

        if (!apply)
        {
            return;
        }

        // Защита от потери данных: источник и цель не должны совпадать или быть вложены
        // друг в друга (перенос пошёл бы сам в себя), а цель — быть системным/корневым путём.
        // Именно исключение, не тихий return: пропуск считался успехом, Execute отдавал
        // Success=true (exit 0), и пакет без ссылки уезжал на клубные ПК как «применённый».
        if (IsSameOrUnder(source, target) || IsSameOrUnder(target, source))
        {
            throw new InvalidOperationException("Источник и цель совпадают или вложены друг в друга — ссылка не создана во избежание потери данных.");
        }

        if (IsDangerousRoot(target))
        {
            throw new InvalidOperationException($"Цель ссылки указывает на системный/корневой путь ({target}) — ссылка не создана.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var sourceExists = Directory.Exists(source) || File.Exists(source);
        // ВИСЯЧИЙ junction (цель удалена/диск переключён): Directory.Exists и File.Exists
        // оба возвращают false, но reparse-точка на месте и mklink упадёт «уже существует».
        // GetAttributes видит атрибуты самой ссылки даже у битой — проверяем им.
        bool sourceIsLink;
        try
        {
            sourceIsLink = File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            sourceIsLink = false; // пути нет вовсе — нечего снимать
        }

        if (sourceIsLink)
        {
            // Куда вёл junction ДО нас — читаем ПЕРЕД удалением: после снятия ссылки эта
            // информация теряется навсегда, а именно она отвечает на вопрос «данные этой
            // машины уехали в чей пакет» (пути Windows делят между собой разные пакеты).
            var previousTarget = TryResolveLinkTarget(source);
            DeleteLinkOnly(source);
            sourceExists = false;
            log("  старая ссылка убрана");
            PackageHistory.Append(profile, HistoryOperations.LinkReplaced, source, previousTarget,
                previousTarget is null ? "старая ссылка снята (цель не определена)" : "старая ссылка вела сюда");
        }

        if (sourceExists)
        {
            sourceExists = PrepareExistingSource(profile, source, target, link, log);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(target);

        CreateLink(source, target);
        log("  ссылка создана");
        PackageHistory.Append(profile, HistoryOperations.LinkCreated, source, target, link.Name);
    }

    private static bool PrepareExistingSource(AppProfile profile, string source, string target, LinkRule link, Action<string> log)
    {
        if (link.OverwriteEmptySource && IsEmptyDirectory(source))
        {
            Directory.Delete(source);
            log("  пустая папка Windows убрана перед созданием ссылки");
            PackageHistory.Append(profile, HistoryOperations.EmptySourceRemoved, source, note: "папка была пустой");
            return false;
        }

        return link.ExistingSourceAction switch
        {
            ExistingSourceAction.Stop => throw new InvalidOperationException("На пути Windows уже есть папка или файл. Остановлено, данные не тронуты."),
            ExistingSourceAction.BackupOnly => BackupExistingSource(profile, source, log),
            ExistingSourceAction.MoveToTargetOrBackup => MoveExistingSource(profile, source, target, log),
            _ => throw new InvalidOperationException("Неизвестный режим обработки существующего пути.")
        };
    }

    private static bool MoveExistingSource(AppProfile profile, string source, string target, Action<string> log)
    {
        if (Directory.Exists(source))
        {
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                // Цель уже непустая — типичный случай: прошлый перенос упал на середине,
                // и в source остался ОСТАТОК (единственная копия недоехавших файлов).
                // Раньше остаток тихо уезжал в _Replaced и пакет оставался неполным.
                // Теперь ДОмерживаем остаток в цель (robocopy /MOVE в непустую папку).
                log("  цель непустая — домерживаю остаток источника в portable-папку...");
                SetAsideLosers(profile, source, target, log);
                MoveDirectoryResilient(source, target, windowsSide: source, log);
                log("  остаток источника домержен в portable-папку");
                PackageHistory.Append(profile, HistoryOperations.SourceMerged, source, target,
                    "остаток источника домержен в непустую цель");
                return false;
            }

            if (Directory.Exists(target))
            {
                Directory.Delete(target);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            MoveDirectoryResilient(source, target, windowsSide: source, log);
            log("  существующая папка Windows перенесена в portable-папку");
            PackageHistory.Append(profile, HistoryOperations.SourceMoved, source, target,
                "данные с пути Windows перенесены в пакет");
            return false;
        }

        throw new InvalidOperationException("Тип ссылки не совпадает с существующим объектом на пути Windows.");
    }

    // Слияние двух живых копий (2026-12-13). robocopy /MOVE при совпадении имени молча
    // перетирал файл пакета копией с пути Windows — даже если копия в пакете НОВЕЕ (лаунчер
    // обновился, будучи запущенным из пакета на другом ПК, а здесь лежит старая установка).
    // Теперь при конфликте побеждает более свежий файл. Проигравший не удаляется: он уезжает
    // в _Replaced\merge-older внутри пакета — вернуть его можно руками.
    // Перед слиянием откладываем проигравших с обеих сторон: на откатанном C: лаунчер мог создать
    // свежий пустой конфиг, и он молча затирал вход и настройки из пакета.
    //
    // Метка прошлого переноса важнее дат. Robocopy, убитый посреди файла, оставляет в назначении огрызок
    // нужного размера со СВЕЖЕЙ датой, и по датам он побеждал целый файл. Целый — там, откуда везли.
    private static void SetAsideLosers(AppProfile profile, string source, string target, Action<string> log)
    {
        const string packageFiles = "прежние файлы пакета";
        switch (ReadMovingMarker(source))
        {
            case MovingToPackage:
                SetAsideOlderDuplicates(profile, target, source, log, "перенос обрывался, верю пути Windows", packageFiles, ignoreDates: true);
                break;
            case MovingToWindows:
                SetAsideOlderDuplicates(profile, source, target, log, "возврат обрывался, верю пакету", ignoreDates: true);
                break;
            default:
                SetAsideOlderDuplicates(profile, source, target, log);
                SetAsideOlderDuplicates(profile, target, source, log, "на пути Windows новее", packageFiles);
                break;
        }
    }

    internal static int SetAsideOlderDuplicates(AppProfile profile, string source, string target, Action<string> log,
        string newerWhere = "в пакете новее", string olderWhat = "старые копии с пути Windows", bool ignoreDates = false)
    {
        var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
        var asideRoot = Path.Combine(portableRoot, "_Replaced", "merge-older");
        var relativeKey = source.TrimEnd('\\')
            .Replace(':', '_')
            .TrimStart('\\');
        var asideBase = Path.Combine(asideRoot, relativeKey);
        if (!IsSameOrUnder(asideBase, asideRoot) || IsSameOrUnder(source, asideBase))
        {
            return 0;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };

        var moved = 0;
        var failed = new List<string>();
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, file);
            var twin = Path.Combine(target, relative);
            try
            {
                var keep = !File.Exists(twin) || (ignoreDates
                    ? File.GetLastWriteTimeUtc(twin) == File.GetLastWriteTimeUtc(file) && new FileInfo(twin).Length == new FileInfo(file).Length
                    : File.GetLastWriteTimeUtc(twin) <= File.GetLastWriteTimeUtc(file).AddSeconds(2));
                if (keep)
                {
                    continue;   // в пакете файла нет или он не новее — обычный перенос
                }

                var aside = Path.Combine(asideBase, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                // Прошлую отложенную копию не затираем: в ней может лежать как раз нужный вход.
                if (File.Exists(aside)) aside += "." + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                File.Move(file, aside);
                moved++;
            }
            catch (Exception ex)
            {
                failed.Add(relative);
                log($"  не удалось отложить старую копию {relative}: {ex.Message}");
            }
        }

        if (moved > 0)
        {
            log($"  {newerWhere}: {moved} файл(ов) — {olderWhat} отложены в _Replaced\\merge-older");
            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp, source, asideBase,
                $"при слиянии {newerWhere}: {moved} — здесь {olderWhat}");
        }

        // Дальше идёт robocopy, и он положил бы неотложенный файл поверх более нового.
        if (failed.Count > 0)
        {
            throw new InvalidOperationException(
                $"Перенос остановлен, чтобы не затереть файлы: не удалось отложить {failed.Count} (первый — {failed[0]}). Закройте программу (Stop.bat) и повторите.");
        }

        return moved;
    }

    private static bool BackupExistingSource(AppProfile profile, string source, Action<string> log)
    {
        // KeepBackups=false (по умолчанию для клуба): данные уже есть в portable,
        // дублирующий путь Windows убираем в одну общую папку _Replaced без накопления
        // версий. KeepBackups=true: полноценный архив с датой в _Backups.
        var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
        var backupRoot = profile.KeepBackups
            ? Path.Combine(portableRoot, "_Backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"))
            : Path.Combine(portableRoot, "_Replaced");
        var label = profile.KeepBackups ? "резерв" : "_Replaced";
        // ВАЖНО: ключ пути должен получиться ОТНОСИТЕЛЬНЫМ. У UNC-источника (\\SERVER\share\Foo)
        // замена ':' ничего не давала, путь оставался rooted, а Path.Combine с rooted вторым
        // аргументом возвращает ЕГО ЖЕ — backupTarget совпадал с источником, и удаление старой
        // копии ниже сносило папку на файловом сервере целиком. Поэтому режем и ведущие слеши.
        var relativeKey = source.TrimEnd('\\')
            .Replace(':', '_')
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);
        var backupTarget = Path.Combine(backupRoot, relativeKey);

        // Пояс безопасности: если ключ всё равно вывел за пределы папки бэкапов (или совпал
        // с источником) — не удаляем и не переносим ничего.
        if (!IsSameOrUnder(backupTarget, backupRoot) || IsSameOrUnder(source, backupTarget))
        {
            throw new InvalidOperationException(
                $"Путь резервной копии вышел за пределы пакета ({backupTarget}) — операция отменена во избежание потери данных.");
        }

        // Без накопления версий старую копию в _Replaced перезаписываем.
        // Но не ту, куда прошлый перенос не довёз остаток: в ней уже часть этой же папки.
        if (!profile.KeepBackups && !File.Exists(Path.Combine(source, MovingMarker)))
        {
            if (Directory.Exists(backupTarget)) Directory.Delete(backupTarget, recursive: true);
            else if (File.Exists(backupTarget)) File.Delete(backupTarget);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(backupTarget)!);

        if (Directory.Exists(source))
        {
            MoveDirectoryResilient(source, backupTarget, windowsSide: source, log);
            log($"  существующая папка Windows убрана в {label}: {backupTarget}");
            // Ключевая запись для разбора «куда делись данные»: --restore-package их НЕ
            // возвращает (в пакете уже свои данные), и без журнала путь копии знал только лог.
            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp, source, backupTarget, label);
            return false;
        }

        throw new InvalidOperationException("Не удалось убрать существующий путь.");
    }

    private static bool IsEmptyDirectory(string path)
    {
        return Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any();
    }

    private static void DeleteLinkOnly(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path);
            return;
        }

        // Висячий каталожный junction: Directory.Exists=false (цели нет), но снять его
        // может только Directory.Delete — File.Delete на нём даёт AccessDenied.
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            {
                Directory.Delete(path);
                return;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return; // пути нет вовсе — удалять нечего
        }

        File.Delete(path);
    }

    // Куда указывает junction. Возвращает null, если это не ссылка или прочитать не вышло:
    // используется только для журнала, поэтому неудача здесь ничего не ломает.
    private static string? TryResolveLinkTarget(string path)
    {
        try
        {
            // returnFinalTarget: false — нужна цель ИМЕННО этой ссылки, а не конец цепочки:
            // если junction вёл на другой junction, важно, куда указывал наш.
            return Directory.ResolveLinkTarget(path, returnFinalTarget: false)?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static void CreateLink(string source, string target)
    {
        // Только junction: symlink (/D) и hardlink (/H) вырезаны — на диклесс/iSCSI
        // symlink-политики бывают выключены, а junction работает всегда.
        RunProcess(CmdExePath, $"/c mklink /J \"{source}\" \"{target}\"");
    }

    // Полный список .reg для применения: записи манифеста + всё, что лежит в служебных
    // папках пакета (те же, что глобит Run.bat). Порядок как в Run.bat: сперва манифест.
    // Тот же список, что уходит в apply и в глоб Run.bat. Нужен репетиции отката
    // (RollbackDrill): она обязана снести РОВНО те ветки, которые Run.bat потом вернёт,
    // иначе репетиция проверяла бы не самолечение, а собственную выдумку.
    internal static List<string> CollectRegistryFilesForApply(AppProfile profile)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in profile.AllRegistryFiles())
        {
            result.Add(entry);
            var full = SafeFullPath(PathTokens.Expand(entry, profile));
            if (!string.IsNullOrEmpty(full))
            {
                seen.Add(full);
            }
        }

        string portableRoot;
        try
        {
            portableRoot = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        }
        catch
        {
            return result;
        }

        foreach (var folder in new[] { Path.Combine(ConfigStore.PortableDirectoryName, "Registry"), "Registry", "Reg" })
        {
            var directory = Path.Combine(portableRoot, folder);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*.reg", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (seen.Add(file))
                {
                    result.Add(file);
                }
            }
        }

        return result;
    }

    // Run.bat в корне пакета: он снимает и возвращает настройки из реестра (/cpl-save, /cpl-load).
    private static string RunBatPath(AppProfile profile) =>
        PackageLayout.RunScript(Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)));

    private static void ImportRegistry(AppProfile profile, string file, bool apply, Action<string> log)
    {
        var path = Path.GetFullPath(PathTokens.Expand(file, profile));
        log($"Импорт реестра: {path}");

        if (!File.Exists(path))
        {
            // Раньше это было «пропущено» = УСПЕХ, хотя PackageVerifier тот же случай считает
            // ошибкой. Из-за расхождения `--apply-package` отдавал 0, скрипт считал машину
            // готовой, а ключи реестра лаунчера не восстанавливались (лаунчер «не установлен»).
            throw new FileNotFoundException(
                $"Reg-файл из манифеста не найден: {path}. Пакет доехал не полностью " +
                "(не докопировали / вырезал антивирус / обрезался ZIP) — реестр не восстановлен.", path);
        }

        // То же правило, что в Run.bat: автозапуск, перехват exe и системные ветки пакету
        // прописывать нельзя никогда — даже если файл лежит в манифесте.
        var forbidden = PackageTrust.FindForbidden(path);
        if (forbidden.Count > 0)
        {
            throw new InvalidOperationException(
                $"В reg-файле запрещённая ветка ({forbidden[0]}): {path}. Пакету нельзя прописывать " +
                "автозапуск и системные ветки — файл не импортирован. Уберите его: --clean-package --apply.");
        }

        if (apply)
        {
            ImportForThisPc(profile, path, log);
            log("  импортировано");
            // Что именно импортировали — единственный след: сам импорт реестра необратим,
            // прежние значения ключей пакету неизвестны (см. комментарий к Restore).
            PackageHistory.Append(profile, HistoryOperations.RegistryImported, path,
                note: "ветки реестра импортированы (откату не подлежат)");
        }
    }

    // Пакет собран под другим пользователем или программа с тех пор обновилась: подставляем папку
    // этого пользователя и свежую версию, как Run.bat. Сам файл не меняем.
    private static void ImportForThisPc(AppProfile profile, string path, Action<string> log)
    {
        var text = File.ReadAllText(path);
        var mine = VersionFolder.RebaseToCurrent(profile, RegistryExportFix.RebaseUserPaths(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        if (text.Contains('\uFFFD') || text.StartsWith("REGEDIT4", StringComparison.Ordinal) || string.Equals(text, mine, StringComparison.OrdinalIgnoreCase))
        {
            RunProcess(RegExePath, $"import \"{path}\"");
            return;
        }

        var folder = Directory.CreateTempSubdirectory("cpl-reg-");
        try
        {
            var copy = Path.Combine(folder.FullName, Path.GetFileName(path));
            File.WriteAllText(copy, mine, Encoding.Unicode);
            RunProcess(RegExePath, $"import \"{copy}\"");
            log("  пути подставлены под этот ПК");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    // Те же папки, что импортирует Run.bat.
    internal static IReadOnlyList<string> PackageRegistryFiles(AppProfile profile)
    {
        var root = SafeFullPath(PathTokens.Expand(profile.PortableRoot, profile));
        return string.IsNullOrEmpty(root)
            ? []
            : [.. new[] { Path.Combine(ConfigStore.PortableDirectoryName, "Registry"), "Registry", "Reg" }
                .Select(f => Path.Combine(root, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*.reg", SearchOption.AllDirectories))];
    }

    // Под какими пользователями записаны пути к программе в .reg пакета.
    internal static IReadOnlyList<string> PackageUserFolders(AppProfile profile)
    {
        // Папки программы в профиле; сам профиль отрезаем: пакет мог быть собран под другим именем.
        var inProfile = profile.AllLinks().Select(l => RunBatSourceInProfile(SafeFullPath(PathTokens.Expand(l.Source, profile))))
            .Where(rest => rest.Length > 0).ToList();
        return [.. PackageRegistryFiles(profile)
            .SelectMany(f => RegistryExportFix.UserFolders(File.ReadAllText(f), inProfile))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static string RunBatSourceInProfile(string source)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\') + "\\";
        if (source.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
        {
            return source[profile.Length..].TrimEnd('\\');
        }

        var match = System.Text.RegularExpressions.Regex.Match(source, @"^[A-Za-z]:\\Users\\(?!Public\\|Default\\|All Users\\)[^\\]+\\(.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.TrimEnd('\\') : "";
    }

    internal const string UserPathsRoutine = ":reguser";

    // Run.bat, собранный до этой правки, импортирует пути сборщика как есть.
    internal static bool RunBatKeepsBuilderPaths(AppProfile profile, string batchPath) =>
        File.Exists(batchPath) && PackageUserFolders(profile).Count > 0
        && !File.ReadLines(batchPath).Any(line => line.Trim().Equals(UserPathsRoutine, StringComparison.OrdinalIgnoreCase));

    // Кодировка командных файлов.
    //
    // Run.bat и Stop.bat писались в UTF-8, а cmd.exe читает их в OEM-кодировке консоли —
    // поэтому весь русский текст внутри превращался в «╨б╨╜╨╕╨╝╨░╨╡╨╝». Пока там были одни
    // комментарии, это никого не трогало; но сообщение «программа не установлена на этом
    // ПК» читает оператор в клубе, и оно обязано быть читаемым. Берём кодировку консоли
    // системы (на русской Windows — 866).
    private static Encoding BatchEncoding()
    {
        // Пишем в UTF-8, а нужную кодовую страницу командный файл ставит себе сам
        // (`chcp 65001` в первой строке). Угадывать кодировку машины бессмысленно: на этом
        // ПК консоль уже 65001, на другом может быть 866 — и любой жёсткий выбор ломается
        // на второй машине. Проверено обоими способами: под 866 текст в UTF-8-файле
        // превращался в «╨б╨╜╨╕╨╝╨░╨╡╨╝», под 65001 — наоборот.
        return new UTF8Encoding(false);
    }

    /// <summary>
    /// Run.bat на диске не тот, что линкер собрал бы сейчас: сменились ссылки, .reg, PreRun,
    /// запускатель или сам генератор. Нет файла — true. Текст от времени не зависит, поэтому
    /// сравнение честное: у свежего пакета совпадает байт в байт.
    /// </summary>
    internal static bool IsRunBatStale(AppProfile profile, BatchRule batch)
    {
        var (path, text) = ComposeBatch(profile, batch);
        return !File.Exists(path) || !string.Equals(File.ReadAllText(path), text, StringComparison.Ordinal);
    }

    internal static void WriteBatch(AppProfile profile, BatchRule batch, bool apply, Action<string> log)
    {
        var (path, text) = ComposeBatch(profile, batch);
        log($"Командный файл: {batch.Name} -> {path}");
        if (!apply)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BackupExistingBatchIfChanged(profile, path, text, log);
        File.WriteAllText(path, text, BatchEncoding());
        log($"  {Path.GetFileName(path)} обновлён");
        SpareCopy.Refresh(profile, log);

        // Рядом с главным Run.bat кладём Stop.bat — корректно закрыть пакет
        // (службы + процессы), чтобы папку можно было перенести/удалить.
        // Run.cmd — главный файл пакетов прошлых версий: их Stop.cmd закрывал процессы по имени
        // (taskkill /IM), то есть и чужие, поэтому он становится переходником на новый Stop.bat.
        if (Path.GetFileName(path).ToLowerInvariant() is "run.bat" or "run.cmd")
        {
            WriteStopBatch(profile, path, log);
            PackageUndo.Write(profile, PathTokens.Expand(profile.PortableRoot, profile), path, log);
            PackageCredentials.Write(profile, PathTokens.Expand(profile.PortableRoot, profile));
            PackageLayout.RetireScript(Path.GetDirectoryName(path)!, "Stop.cmd", "Stop.bat", log);
        }
    }

    private static (string Path, string Text) ComposeBatch(AppProfile profile, BatchRule batch)
    {
        var path = Path.GetFullPath(PathTokens.Expand(batch.Path, profile));
        var exeRaw = PathTokens.Expand(batch.TargetExe, profile);

        // Пустой TargetExe раньше приводил к Path.GetFullPath("") → сырое
        // «The value cannot be an empty string. (Parameter 'path')», причём УЖЕ ПОСЛЕ того,
        // как ссылки и реестр применены. Говорим по-человечески и называем виновника.
        if (string.IsNullOrWhiteSpace(exeRaw))
        {
            throw new InvalidOperationException(
                $"У запускателя «{batch.Name}» не задан TargetExe — Run.bat создать нечем. " +
                "Укажите .exe в манифесте (или пересоберите пакет).");
        }

        var workDirRaw = string.IsNullOrWhiteSpace(batch.WorkingDirectory)
            ? Path.GetDirectoryName(exeRaw) ?? ""
            : PathTokens.Expand(batch.WorkingDirectory, profile);
        // Если exe/рабочая папка лежат под Source ссылки — переписываем на её Target
        // (папку ВНУТРИ пакета). Тогда запуск идёт из РЕАЛЬНОГО расположения пакета
        // (%~dp0 = D:/E:), а не через junction на C:. Так на образном ПК сразу видно,
        // где физически лежит платформа/игра, и запуск не зависит от junction.
        // Исключение — лаунчеры, которым свой путь важен (рецепт, FromWindowsPath).
        var exeName = Path.GetFileName(exeRaw);
        var fromWindows = RecipeStore.All.Any(r => r.Launcher?.Batch?.FromWindowsPath == true
                                                   && r.Launcher.Exe.Contains(exeName, StringComparer.OrdinalIgnoreCase));
        var exe = fromWindows ? MapBackToWindows(exeRaw, profile) : MapThroughLinks(exeRaw, profile);
        var workDir = fromWindows ? MapBackToWindows(workDirRaw, profile) : MapThroughLinks(workDirRaw, profile);
        var batchExe = ToBatchPath(exe, profile);
        var batchWorkDir = ToBatchPath(workDir, profile);

        // Батч может лежать НЕ в корне пакета (напр. .portable\Tools\*.bat у BlueStacks).
        // Тогда %~dp0 — это НЕ корень пакета, и все %~dp0-пути в шаблоне ломались бы:
        // relink снёс бы живые junction и пересоздал их на несуществующие цели.
        // Поэтому PORTABLE_ROOT считаем от реального расположения батча, а все пути
        // внутри шаблона идут через %PORTABLE_ROOT% (см. ToBatchPath).
        var portableRootFull = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        var batchDir = (Path.GetDirectoryName(path) ?? portableRootFull).TrimEnd('\\');
        var rootPrefix = "%~dp0";
        if (!string.Equals(batchDir, portableRootFull, StringComparison.OrdinalIgnoreCase))
        {
            var relToRoot = Path.GetRelativePath(batchDir, portableRootFull);
            // GetRelativePath возвращает АБСОЛЮТНЫЙ путь, если пути на разных дисках
            // (Rel('C:\Users\Public\Desktop','D:\Pack') = 'D:\Pack'), — тогда «%~dp0» + это
            // давало мусор вида «%~dp0D:\Pack\», и ВСЕ %PORTABLE_ROOT%-пути в Run.bat
            // вели в никуда (а дальше :relink получал несуществующие цели). В этом случае
            // берём абсолютный корень пакета как есть.
            if (Path.IsPathRooted(relToRoot))
            {
                rootPrefix = portableRootFull + "\\";
            }
            else if (relToRoot != ".")
            {
                rootPrefix = "%~dp0" + relToRoot.TrimEnd('\\') + "\\";
            }
        }

        return (path, BuildRunBatch(profile, batch, path, rootPrefix, batchExe, batchWorkDir).ToString());
    }

    private static void WriteStopBatch(AppProfile profile, string runPath, Action<string> log)
    {
        var stopPath = Path.Combine(Path.GetDirectoryName(runPath)!, "Stop.bat");

        var content = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul")
            .AppendLine("setlocal EnableExtensions")
            // %~f0 и %~dp0 — ДО смены папки: у батника, запущенного по голому имени, после cd
            // они указывали бы уже в System32.
            .AppendLine("set \"CPL_SELF=%~f0\"")
            .AppendLine("set \"CPL_HOME=%~dp0\"")
            .AppendLine("cd /d \"%SystemRoot%\\System32\"")
            .AppendLine("rem Закрыть программы и службы пакета, чтобы папку можно было перенести или удалить.");

        // Настройки из реестра — в пакет, пока их ветки на месте. Старый Run.bat ключа не знает и открыл бы программу.
        var run = "\"%CPL_HOME%" + Path.GetFileName(runPath) + "\"";
        content
            .AppendLine($"findstr /l /c:\"{PackageRegistrySettings.SaveSwitch}\" {run} >nul 2>nul && call {run} {PackageRegistrySettings.SaveSwitch}")
            .AppendLine($"title {SafeCmdName(profile.Name)} - закрытие")
            .AppendLine("echo.")
            .AppendLine($"echo   {SafeEchoText(profile.Name)} - закрываю пакет")
            .AppendLine("echo   ----------------------------------------")
            .AppendLine();

        var exeNames = profile.AllBatches()
            .Select(b => Path.GetFileName(PathTokens.Expand(b.TargetExe, profile)))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        // taskkill /IM по имени здесь больше НЕ пишем: он убивал одноимённые exe ЧУЖИХ пакетов
        // (два пакета с launcher.exe, «Stop.bat» одного закрывал оба). Дерево процессов
        // лаунчера закрываем по PID, и только у процессов, чей путь лежит в этом пакете
        // (CPL_STOPEXES ниже).

        // Всё, что запущено из папок пакета (дочерние процессы лаунчера/служб).
        var likePaths = new List<string> { "%CPL_HOME%*" };
        foreach (var link in profile.AllLinks())
        {
            likePaths.Add(StopPath(PathTokens.Expand(link.Source, profile)) + "\\*");
        }

        // Точный путь exe каждого запускателя: лаунчер может жить вне папок пакета и ссылок
        // (на игровом диске рядом), раньше его ловил только taskkill по имени.
        foreach (var batch in profile.AllBatches())
        {
            var exe = PathTokens.Expand(batch.TargetExe, profile);
            if (!string.IsNullOrWhiteSpace(exe) && Path.IsPathFullyQualified(exe))
            {
                likePaths.Add(StopPath(exe));
            }
        }
        // Пути передаём через cmd-переменную (cmd корректно раскрывает %~dp0/%ProgramFiles%
        // и не парсит кавычки), а PowerShell читает $env и сплитит по ';'. Так путь пакета
        // с апострофом (напр. "Mike's Games") или '&' не ломает PS-массив. ';' в путях не бывает.
        var joined = string.Join(";", likePaths.Distinct(StringComparer.OrdinalIgnoreCase));
        content
            .AppendLine("rem --- Закрыть всё, что запущено из папок пакета ---")
            .AppendLine($"set \"CPL_STOPPATHS={joined}\"")
            // Имена exe запускателей — для закрытия ДЕРЕВА лаунчера (taskkill /T по PID): его
            // дочерние процессы (игра с игрового диска) могут лежать вне пакета. Берём только
            // процессы с таким именем И путём внутри пакета — чужой launcher.exe не трогаем.
            .AppendLine($"set \"CPL_STOPEXES={EscapeBatchPercent(string.Join(";", exeNames))}\"")
            // Игрок без прав админа: своё закрываем сразу, права просим, только если остались служба
            // или программа, запущенная от администратора. Раньше права просились первым делом, и без
            // пароля админа Stop.bat не закрывал ничего.
            .AppendLine("set \"CPL_ADMIN=\"")
            .AppendLine("net session >nul 2>nul && set \"CPL_ADMIN=1\"")
            .AppendLine($"powershell -NoProfile -Command \"{StopScript}\"")
            .AppendLine("if not errorlevel 1 goto :stop_done")
            .AppendLine("if defined CPL_ADMIN goto :stop_failed")
            // Просить есть смысл, только если этот человек сам админ (группа видна и у урезанного токена):
            // на окно с паролем чужой учётки игроку ответить нечем, оно просто повиснет.
            .AppendLine("whoami /groups 2>nul | findstr /l /c:\"S-1-5-32-544\" >nul 2>nul || goto :stop_player")
            .AppendLine("echo   Их закроет только администратор - сейчас Windows спросит разрешение...")
            .AppendLine("powershell -NoProfile -Command \"try { Start-Process -Verb RunAs -FilePath $env:CPL_SELF -ErrorAction Stop } catch { exit 1 }\" >nul 2>nul")
            .AppendLine("if not errorlevel 1 exit /b 0")
            .AppendLine(":stop_player")
            .AppendLine("echo.")
            .AppendLine("echo   Остальное закрыто. Чтобы перенести или удалить папку, запустите Stop.bat от администратора.")
            .AppendLine("echo.")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 1")
            .AppendLine();

        // Честный итог вместо безусловного «Готово»: раньше оператор верил Stop.bat,
        // а сборка следом падала на «Access is denied».
        // Пауза через ping, а НЕ timeout: timeout читает stdin и при запуске из скрипта
        // (перенаправленный ввод) сразу падает с «Input redirection is not supported»,
        // отдавая наружу errorlevel 1 — вызывающий скрипт видел ложную ошибку у успешного
        // Stop.bat. Код выхода задаём явно: 0 — всё закрыто, 1 — остались процессы.
        // При ошибке окно не закрывается само: список «ещё работают» надо успеть прочитать.
        content
            .AppendLine(":stop_done")
            .AppendLine("echo.")
            .AppendLine("echo   Готово: пакет закрыт. Папку можно переносить или удалять.")
            .AppendLine("if not defined CPL_NOPAUSE ping -n 3 127.0.0.1 >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":stop_failed")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] Закрылось не всё - список выше.")
            .AppendLine("echo            Закройте эти программы вручную: Диспетчер задач, вкладка «Подробности».")
            .AppendLine("echo            Потом запустите Stop.bat ещё раз.")
            .AppendLine("echo.")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 1");

        File.WriteAllText(stopPath, content.ToString(), BatchEncoding());
        log("  Stop.bat обновлён");
    }

    // Что делает Stop.bat — одним вызовом PowerShell: каждый новый стоит полсекунды.
    // НИ ОДНОЙ «"» и НИ ОДНОГО «%» внутри: команда уже в кавычках для cmd, а «%» батник съедает. Раньше и то
    // и другое ломало разбор, процессы оставались жить, а Stop.bat писал «Готово». Поэтому [char]34 и полные
    // имена вместо «%{}» и «?{}». StartsWith, а не -like: в «Fallout [GOTY]» скобки для -like — шаблон.
    private static readonly string StopScript = string.Concat(
        "$m=@($env:CPL_STOPPATHS -split ';' | ForEach-Object{$_.TrimEnd('*')} | Where-Object{$_.Length -gt 3}); ",
        "$n=@($env:CPL_STOPEXES -split ';' | Where-Object{$_}); ",
        // «\\?\» бывает и у служб, и у запущенных программ (так открывает себя помощник Telegram).
        "$own={param($p) $p=$p.Trim([char]34).Replace('\\??\\','').Replace('\\\\?\\',''); @($m | Where-Object{$p.StartsWith($_,[System.StringComparison]::OrdinalIgnoreCase)}).Count -gt 0}; ",
        // Путь берём у CIM: Get-Process на каждое чтение Path тратит миллисекунды, проход по ПК выходил в две
        // секунды, а их тут несколько. CIM молчит (сломан или выключен) — спрашиваем Get-Process.
        "$all={ $a=@(Get-CimInstance Win32_Process -Property ProcessId,Name,ExecutablePath -ErrorAction SilentlyContinue); if($a.Count -eq 0){ $a=@(Get-Process | Select-Object @{n='ProcessId';e={$_.Id}},@{n='Name';e={$_.Name + '.exe'}},@{n='ExecutablePath';e={$_.Path}}) }; $a }; ",
        "$mine={ & $all | Where-Object{$_.ExecutablePath -and (& $own $_.ExecutablePath)} }; ",
        // Дерево лаунчера — по PID: игра, которую он открыл, может лежать вне пакета.
        "$busy=$false; & $mine | Where-Object{$n -contains $_.Name} | ForEach-Object{ $busy=$true; taskkill.exe /F /T /PID $_.ProcessId 2>&1 | Out-Null }; ",
        // Службы пакета узнаём по пути из реестра. Останавливаем их ДО процессов: убитый процесс службы Windows
        // поднимет заново, и файл снова занят (Battle.net Update Helper). Ждём не дольше 15 секунд:
        // LoadingBayService висела в «останавливается» больше пяти минут.
        "$svc=@(Get-ChildItem 'HKLM:\\SYSTEM\\CurrentControlSet\\Services' -ErrorAction SilentlyContinue | Where-Object{ $ip=[string]$_.GetValue('ImagePath'); $ip -and (& $own $ip) } | ForEach-Object{$_.PSChildName}); ",
        "$alive={ if($svc.Count -gt 0){ Get-Service -Name $svc -ErrorAction SilentlyContinue | Where-Object{$_.Status -ne 'Stopped'} } }; ",
        "if($env:CPL_ADMIN){ $on=@(& $alive); if($on.Count -gt 0){ $busy=$true; $on | ForEach-Object{ Stop-Service -Name $_.Name -Force -NoWait -ErrorAction SilentlyContinue }; $t=(Get-Date).AddSeconds(15); while((Get-Date) -lt $t -and @(& $alive | Where-Object{$_.Status -eq 'StopPending'}).Count -gt 0){ Start-Sleep -Milliseconds 300 } } }; ",
        // До четырёх заходов: помощник Epic успевал подняться заново уже после первого.
        "foreach($i in 1..4){ $run=@(& $mine); if($run.Count -eq 0 -and -not $busy){ break }; $busy=$false; $run | ForEach-Object{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; Start-Sleep -Milliseconds 800 }; ",
        "$left=@(& $mine | ForEach-Object{$_.Name}); ",
        // Без прав путь чужого повышенного процесса не виден — узнаём его по имени запускателя.
        "if(-not $env:CPL_ADMIN){ $left+=@(& $all | Where-Object{ -not $_.ExecutablePath -and $n -contains $_.Name } | ForEach-Object{$_.Name}); $left+=@(& $alive | ForEach-Object{$_.Name}) }; ",
        "if($left.Count -gt 0){ Write-Host ('         Ещё работают: ' + (($left | Sort-Object -Unique) -join ', ')); exit 1 }");

    // Папка в профиле — через переменную того, кто запустил: пакет собирали под другим именем.
    private static string StopPath(string path)
    {
        var full = Path.GetFullPath(path);
        var inProfile = RunBatSourceInProfile(full);
        return (inProfile.Length > 0 ? "%USERPROFILE%\\" + EscapeBatchPercent(inProfile) : ToKnownFolderBatchPath(full)).TrimEnd('\\');
    }

    private static void BackupExistingBatchIfChanged(AppProfile profile, string path, string newContent, Action<string> log)
    {
        if (!profile.KeepBackups)
        {
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        var current = File.ReadAllText(path);
        if (string.Equals(NormalizeLineEndings(current), NormalizeLineEndings(newContent), StringComparison.Ordinal))
        {
            return;
        }

        var backupRoot = Path.Combine(
            PathTokens.Expand(profile.PortableRoot, profile),
            ConfigStore.PortableDirectoryName,
            "BatchBackups");
        Directory.CreateDirectory(backupRoot);

        var backupPath = Path.Combine(
            backupRoot,
            Path.GetFileNameWithoutExtension(path) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + Path.GetExtension(path));
        File.Copy(path, backupPath, overwrite: true);
        log($"  старый batch сохранен: .portable\\BatchBackups\\{Path.GetFileName(backupPath)}");
    }

    private static string NormalizeLineEndings(string value)
    {
        return value.Replace("\r\n", "\n").Replace("\r", "\n");
    }

    // ======================================================================
    //  Run.bat (раскладка 2026-12-14): сверху — ОДИН столбец путей Windows,
    //  которые пакет подключает, и строка запуска; всё служебное — внизу,
    //  под чертой. Папка в пакете для пути считается по общему правилу
    //  (Data\<тот же путь>, см. PackageLayout) прямо в батнике — поэтому
    //  чтобы добавить папку, достаточно дописать строку `call :link "…"`.
    //  Линкер читает этот столбец обратно (RunBatLinks), так что правка руками
    //  не расходится с проверкой и применением.
    // ======================================================================
    // Поколение генератора Run.bat. Растёт, когда в батнике меняется то, что пакетам нужно
    // получить ВСЕМ: 3 — robocopy /XJ в :absorb, две части (/cpl-machine), фильтр .reg;
    // 4 — фильтр .reg видит кривые записи ключа, проверка «ссылка живая», команды из System32.
    // 5 — после обновления программы берётся свежая папка версии, даже если прежняя осталась.
    // 6 — служба получает права, которые дал ей установщик, а Stop.bat не ждёт зависшую службу вечно.
    // 7 — настройки из реестра возвращаются в пакет, на новом ПК Run.bat спрашивает, прежде чем отложить
    // уже стоящую программу, есть Remove.bat, и видно, чего не хватает в Windows (Visual C++).
    // Run.bat без метки или со старым числом — собран старым линкером: проверка говорит
    // batch_outdated, --serve пересобирает такие батники сам (данные пакета не трогаются).
    // 8 — обновившаяся программа забирается в пакет целиком или никак, недоехавшие файлы не уходят в .bak.
    // 9 — батники короче: один список опасных веток, :absorb только у самообновляемых программ,
    // Stop.bat закрывает пакет одним вызовом PowerShell вместо трёх, многострочные настройки возвращаются как были, пакеты
    // не мешают друг другу при одновременном запуске.
    internal const int RunBatGeneration = 9;
    internal const string RunBatGenerationPrefix = "rem cpl-gen ";

    internal static bool IsRunBatOutdated(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(path).Take(12))
            {
                if (line.StartsWith(RunBatGenerationPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return !int.TryParse(line[RunBatGenerationPrefix.Length..].Trim(), out var gen) || gen < RunBatGeneration;
                }
            }

            return true;
        }
        catch
        {
            return false;   // нет файла или нечитаем — это уже batch_missing, не «устарел»
        }
    }

    internal const string RunBatLinksHeader = "rem ===== Папки программы: путь в Windows. В пакете они лежат в Data\\ по тому же пути =====";
    private const string RunBatServiceLine = "rem ======================= ниже служебное, править не нужно =======================";

    // Имя метки «машинная часть сделана» (HKLM\SOFTWARE\ClubPortableLinker\Up). Зависит от
    // того, что машинная часть делает: ссылки, набор .reg, PortablePreRun. Поменялось (новая
    // игра, новая папка) — новое имя, и клиент с меткой от прежнего Run.bat сделает машинную
    // часть заново. От времени не зависит: иначе каждое применение плодило бы бэкап Run.bat.
    internal static string UpMarkName(AppProfile profile, BatchRule batch)
    {
        var seed = new StringBuilder()
            .Append(profile.Name).Append('|').Append(batch.Name).Append('|').Append(batch.TargetExe).Append('|');
        foreach (var line in RunBatLinkLines(profile))
        {
            seed.Append(line).Append('|');
        }

        string portableRoot;
        try
        {
            portableRoot = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        }
        catch
        {
            portableRoot = "";
        }

        foreach (var file in CollectRegistryFilesForApply(profile)
                     .Select(f => SafeFullPath(PathTokens.Expand(f, profile)))
                     .Where(f => !string.IsNullOrEmpty(f))
                     .Select(f => portableRoot.Length > 0 && f.StartsWith(portableRoot, StringComparison.OrdinalIgnoreCase) ? f[portableRoot.Length..] : f)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            seed.Append(file.ToLowerInvariant()).Append('|');
        }

        var preRun = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        if (portableRoot.Length > 0 && File.Exists(preRun))
        {
            try
            {
                seed.Append(File.ReadAllText(preRun));
            }
            catch
            {
                // не прочитали — метка просто не учтёт PreRun
            }
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString())), 0, 6).ToLowerInvariant();
        var name = new string((profile.Name ?? "pkg").Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return $"{(name.Length == 0 ? "pkg" : name)}-{hash}";
    }

    private static StringBuilder BuildRunBatch(AppProfile profile, BatchRule batch, string path, string rootPrefix, string batchExe, string batchWorkDir)
    {
        var name = SafeEchoText(batch.Name);
        var settings = PackageRegistrySettings.Branches(profile);
        var runtimes = RuntimeNeeds.Find(profile);
        var content = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine($"title {SafeCmdName(batch.Name)}")
            .AppendLine($"{RunBatGenerationPrefix}{RunBatGeneration}")
            .AppendLine($"set \"PORTABLE_ROOT={rootPrefix}\"")
            .AppendLine("set \"CPL_FAILED=\"")
            .AppendLine("set \"CPL_KEEP=\"")
            .AppendLine("set \"CPL_SELF=%~f0\"")
            .AppendLine($"set \"CPL_UP={UpMarkName(profile, batch)}\"")
            .AppendLine($"set \"CPL_ID={PackageRegistrySettings.PackageId(profile)}\"")
            .AppendLine($"set \"CPL_SET=%PORTABLE_ROOT%{PackageLayout.DataFolder}\\{PackageRegistrySettings.FolderName}\"")
            // cmd ищет программы сперва в ТЕКУЩЕЙ папке. Двойной клик по Run.bat делает ею папку
            // пакета, и подложенный туда reg.exe выполнился бы под админом вместо настоящего.
            .AppendLine("cd /d \"%SystemRoot%\\System32\"")
            // Две части (2026-12-20). Машинная — ссылки вне профиля, реестр машины, службы —
            // нужна админу; пользовательская — ссылки в профиле, HKCU и сам запуск — делается
            // от имени того, кто запустил. Раньше Run.bat целиком перезапускал себя с правами:
            // лаунчер (и все игры из него) работал под админом, а при UAC «через плечо»
            // AppData и HKCU уезжали в профиль админа. /cpl-machine — только машинная часть,
            // без запуска: так зовёт повышенная копия и автоподключение при загрузке (ClientUp).
            .AppendLine("if /i \"%~1\"==\"/cpl-machine\" goto :machine_only")
            .AppendLine($"if /i \"%~1\"==\"{PackageRegistrySettings.SaveSwitch}\" goto :settings_save")
            .AppendLine($"if /i \"%~1\"==\"{PackageRegistrySettings.LoadSwitch}\" (call :settings_in & exit /b 0)")
            .AppendLine("echo.")
            .AppendLine($"echo   {name} - подключаю пакет...")
            .AppendLine("call :newpc")
            .AppendLine("call :newpc_ask || exit /b 1")
            .AppendLine("call :elevate")
            .AppendLine("if errorlevel 1 exit /b 1")
            .AppendLine("goto :start");

        var version = VersionFolder.Parse(batchExe);
        var links = RunBatLinkLines(profile);
        content.AppendLine();
        if (links.Count > 0)
        {
            content
                .AppendLine(RunBatLinksHeader)
                .AppendLine("rem      Добавить папку - допишите строку. Убрать - удалите строку.");
        }

        // Столбец — подпрограмма: его проходят дважды (машинная и пользовательская часть),
        // каждая берёт свои строки (см. :link). Сам столбец и его отпечаток не изменились.
        content.AppendLine(":links");
        foreach (var line in links)
        {
            content.AppendLine(line);
        }

        // Строка ниже столбца не исполнилась бы (подпрограмма уже вышла) — говорим об этом прямо.
        content.AppendLine("exit /b 0 & rem конец списка папок: новые строки дописывайте выше этой");

        // PortablePreRun.bat — только если он реально есть (BlueStacks/RAGE MP/Launcher.ini).
        // Идёт в ОБЕИХ частях: в машинной делает то, что требует админа (службы, HKLM), в
        // пользовательской задаёт переменные запуска (BS_INSTANCE, CPL_LAUNCH_ARGS) и правит
        // конфиги в профиле того, кто запускает. Админские команды там без прав молча не
        // проходят — они уже сделаны машинной частью.
        var preRunFile = Path.Combine(Path.GetDirectoryName(path)!, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        var preRunLine = File.Exists(preRunFile)
            ? $"call \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\PortablePreRun.bat\" %*"
            : null;

        content
            .AppendLine()
            .AppendLine("rem ===== Запуск =====")
            .AppendLine(":start")
            .AppendLine("call :undo_save")
            .AppendLine("call :links");
        if (version is not null)
        {
            content.AppendLine($"call {VersionRoutine}");
        }

        // Сначала снять то, что человек настроил на этом ПК, и только потом заливать .reg пакета.
        if (settings.Count > 0)
        {
            // Метка снимается до импорта: оборвётся посередине (закрыли окно, выдернули диск) — в реестре
            // значения со сборки, и следующий запуск не должен унести их в пакет как свежие.
            content
                .AppendLine("call :settings_out")
                .AppendLine($"if not defined CPL_KEEP reg delete \"{PackageRegistrySettings.MarkKey}\" /v \"%CPL_ID%\" /f >nul 2>nul")
                .AppendLine("call :reg")
                .AppendLine("if not defined CPL_KEEP call :settings_in");
        }
        else
        {
            content.AppendLine("call :reg");
        }

        if (preRunLine is not null)
        {
            content.AppendLine(preRunLine);
        }

        content
            .AppendLine("if \"%CPL_PHASE%\"==\"all\" call :up_mark")
            .AppendLine("if defined CPL_NEWPC call :pc_known");
        if (runtimes.Count > 0)
        {
            content.AppendLine("call :runtime");
        }

        // Сверху — одна строка: какую программу запускаем. Свежую версию (Roblox: version-<hash>,
        // Squirrel: app-1.2.3) к этому месту уже нашла :version, проверка «программа есть» и
        // рабочая папка — в подпрограмме :exe внизу.
        content
            // До :exe — та переходит в папку программы, а подложенный туда powershell.exe запустился бы вместо настоящего.
            .AppendIf(PackageCredentials.Needed(profile), $"powershell -NoProfile -ExecutionPolicy Bypass -File \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\{PackageCredentials.ScriptName}\" start")
            .AppendLine($"call :exe \"{batchExe}\" || goto :end")
            .AppendLine($"start \"{SafeCmdName(batch.Name)}\" \"%CPL_EXE%\" {SanitizeBatchArguments(batch.Arguments)}".TrimEnd())
            .AppendLine("goto :end")
            .AppendLine()
            .AppendLine(RunBatServiceLine)
            .AppendLine()
            .AppendLine("rem Только снять настройки с этого ПК в пакет (Stop.bat, линкер). Код 1 - не вышло.")
            .AppendLine(":settings_save")
            .AppendLine("call :settings_out")
            .AppendLine("if defined CPL_KEEP exit /b 1")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine("rem Только машинная часть, без запуска программы (повышенная копия, ClientUp при загрузке).")
            .AppendLine(":machine_only")
            .AppendLine("set \"CPL_PHASE=machine\"")
            .AppendLine("net session >nul 2>nul || (echo   [ОШИБКА] /cpl-machine нужны права администратора. & exit /b 1)")
            .AppendLine("call :newpc >nul")
            .AppendLine("set \"CPL_PHASE=machine\"")
            .AppendLine("call :undo_save")
            .AppendLine("call :links")
            .AppendLine(version is null ? "call :reg" : $"call {VersionRoutine}\r\ncall :reg")
            .AppendIf(preRunLine is not null, preRunLine?.Replace(" %*", "") ?? "")
            .AppendLine("call :up_mark")
            .AppendLine("goto :end")
            .AppendLine()
            // Отпечаток столбца: совпал — столбец не трогали, линкер верит манифесту; не совпал —
            // человек правил строки, и линкер подстраивает манифест под них.
            .AppendLine(RunBatLinks.FingerprintPrefix + RunBatLinks.Fingerprint(links) + " - отпечаток списка папок, не править")
            .AppendLine()
            .AppendLine("rem :exe \"программа\" - найти программу (после обновления - свежую версию) и перейти в её папку.")
            .AppendLine(":exe")
            .AppendLine("set \"CPL_EXE=%~1\"");

        if (version is not null)
        {
            content.AppendLine("if exist \"%CPL_FRESH%\" set \"CPL_EXE=%CPL_FRESH%\"");
        }

        content.AppendLine("for %%I in (\"%CPL_EXE%\") do set \"CPL_EXE_DIR=%%~dpI\"");
        var launchDir = string.Equals(batchWorkDir.TrimEnd('\\'), (Path.GetDirectoryName(batchExe) ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            ? "%CPL_EXE_DIR%"
            : batchWorkDir;

        // Самообновляемых лаунчеров (Electron: Arizona/Родина, RSI) в пакете нет намеренно —
        // на ПК без установленной программы `cd /d` уходил в никуда.
        content
            .AppendLine("if exist \"%CPL_EXE%\" goto :exe_found")
            .AppendLine("call :fail \"На этом ПК нет самой программы - установите её или подключите диск, где она лежит\" \"%~1\"")
            .AppendLine("exit /b 1")
            .AppendLine(":exe_found")
            .AppendLine($"cd /d \"{launchDir}\"")
            .AppendLine("exit /b 0");

        AppendRunBatVersion(content, version, UpMarkName(profile, batch));
        AppendRunBatServiceRoutines(content, profile, version);
        content.AppendLine();
        PackageUndo.AppendRoutines(content, SafeEchoText(profile.Name), HasAbsorb(profile));
        PackageRegistrySettings.AppendRoutines(content, settings);
        RuntimeNeeds.AppendRoutine(content, runtimes);
        return content;
    }

    internal const string VersionRoutine = ":version";

    // Какую версию запускать — тем же правилом, что VersionFolder.Freshest: exe новее прежнего.
    // Время файлов сравнивает xcopy /L /D (ничего не копирует): в самом cmd дата — текст в формате
    // этой Windows. Версия входит в имя метки: обновилась программа — реестр машины вернём заново.
    private static void AppendRunBatVersion(StringBuilder content, VersionFolder? version, string upMark)
    {
        if (version is null)
        {
            return;
        }

        content
            .AppendLine()
            .AppendLine("rem :version - после обновления программа лежит в новой папке, а старая может остаться: берём свежую.")
            .AppendLine(VersionRoutine)
            .AppendLine($"set \"CPL_VER={version.Name}\"")
            .AppendLine($"set \"CPL_FRESH={version.Exe}\"")
            .AppendLine($"for /f \"delims=\" %%D in ('dir /b /ad \"{version.Parent}\\{version.Pattern}\" 2^>nul') do set \"CPL_TRYVER=%%D\"& call :version_try")
            .AppendLine($"set \"CPL_UP={upMark}-%CPL_VER%\"")
            .AppendLine("exit /b 0")
            .AppendLine(":version_try")
            .AppendLine($"set \"CPL_TRY={version.Parent}\\%CPL_TRYVER%\\{version.Rest}\"")
            .AppendLine("if not exist \"%CPL_TRY%\" exit /b 0")
            .AppendLine("if /i \"%CPL_TRY%\"==\"%CPL_FRESH%\" exit /b 0");
        if (version.ReadyFile is { } ready)
        {
            content
                .AppendLine("rem Обновление не докачано - эту папку не запускаем.")
                .AppendLine($"if not exist \"{version.Parent}\\%CPL_TRYVER%\\{ready}\" exit /b 0");
        }

        content
            .AppendLine("if not exist \"%CPL_FRESH%\" goto :version_take")
            .AppendLine("xcopy \"%CPL_TRY%\" \"%CPL_FRESH%\" /L /D /Y 2>nul | findstr /l /c:\"\\\\\" >nul || exit /b 0")
            .AppendLine(":version_take")
            .AppendLine("set \"CPL_FRESH=%CPL_TRY%\"")
            .AppendLine("set \"CPL_VER=%CPL_TRYVER%\"")
            .AppendLine("exit /b 0");
    }

    // Строки `call :link "<путь Windows>"` — по одной на ссылку. Если цель лежит не по
    // правилу (старая раскладка, RAGEMP, Games\…), второй путь пишется явно.
    private static List<string> RunBatLinkLines(AppProfile profile)
    {
        var lines = new List<string>();
        foreach (var link in profile.AllLinks())
        {
            string source, target;
            try
            {
                source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
                target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
            }
            catch
            {
                continue;
            }

            var sourceBatch = RunBatSourcePath(source);

            // Самоссылка (кривой PortableRoot) отодвинула бы реальную папку в .bak и
            // слинковала её саму на себя; «%» в пути cmd раскрыл бы как переменную.
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add($"rem ПРОПУСК - путь и папка в пакете совпадают: \"{sourceBatch}\"");
                continue;
            }

            if (source.Contains('%') || target.Contains('%'))
            {
                lines.Add($"rem ПРОПУСК - в пути есть знак процента, подключите вручную: \"{source.Replace("%", "%%")}\"");
                continue;
            }

            // Самообновляемые программы (electron-builder в %LOCALAPPDATA%\Programs) при
            // обновлении сносят свою папку вместе с содержимым пакета — :absorb втягивает
            // установленную мимо пакета новую версию обратно.
            var absorb = AutoPortableBuilder.IsSelfUpdating(source, target) ? " absorb" : "";
            lines.Add(PackageLayout.FollowsRule(profile, link)
                ? $"call :link \"{sourceBatch}\"{absorb}"
                : $"call :link \"{sourceBatch}\" \"{ToBatchPath(target, profile)}\"{absorb}");
        }

        return lines;
    }

    // Есть ли в пакете самообновляемая программа. Нет (почти у всех) — Run.bat обходится без :absorb.
    private static bool HasAbsorb(AppProfile profile) =>
        RunBatLinkLines(profile).Any(line => line.EndsWith(" absorb", StringComparison.Ordinal));

    private static StringBuilder AppendIf(this StringBuilder content, bool needed, string line) =>
        needed ? content.AppendLine(line) : content;

    // Путь Windows для батника: известные папки — переменными (%ProgramFiles(x86)%,
    // %LOCALAPPDATA%…), чтобы пакет работал под любым пользователем. Папка ЧУЖОГО
    // пользователя (пакет собран на другом ПК) — через %USERPROFILE%: на этом ПК данные
    // программы лежат в профиле того, кто её запускает.
    internal static string RunBatSourcePath(string source)
    {
        var batchPath = ToKnownFolderBatchPath(source);
        if (batchPath.StartsWith('%'))
        {
            return batchPath;
        }

        var match = System.Text.RegularExpressions.Regex.Match(source,
            @"^[A-Za-z]:\\Users\\(?!Public\\|Default\\|Default User\\|All Users\\)[^\\]+\\(?<rest>.+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? "%USERPROFILE%\\" + EscapeBatchPercent(match.Groups["rest"].Value) : batchPath;
    }

    internal static void AppendRunBatServiceRoutines(StringBuilder content, AppProfile profile, VersionFolder? version = null)
    {
        var log = $"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs";
        var absorb = HasAbsorb(profile);
        content
            .AppendLine()
            // :elevate — кто делает машинную часть. Уже админ (клуб без UAC, репетиция,
            // сервер) — всё в этом же окне, одним проходом. Иначе: если машинная часть уже
            // сделана с последнего отката (метка в HKLM + все ссылки на месте) — UAC не
            // спрашиваем вовсе; если нет — повышенная КОПИЯ делает только её, а запуск
            // остаётся в этом окне, от имени того, кто запустил.
            .AppendLine("rem :elevate - машинная часть: здесь (уже админ), не нужна (сделана) или в повышенной копии.")
            .AppendLine(":elevate")
            .AppendLine("net session >nul 2>nul && (set \"CPL_PHASE=all\" & exit /b 0)")
            .AppendLine("set \"CPL_PHASE=user\"")
            .AppendLine("call :up_check")
            .AppendLine("if not defined CPL_NEED exit /b 0")
            .AppendLine("echo   Нужны права администратора - Windows спросит разрешение...")
            // Путь — через переменную: литерал '%~f0' в кавычках PowerShell ломался на
            // апострофе в пути (D:\Mike's Games), и элевация тихо не происходила.
            // 99 — отказ в окне UAC; иначе код повышенной копии (1 — что-то не встало, она
            // сама показала и записала что).
            .AppendLine("powershell -NoProfile -Command \"try { $p = Start-Process -Verb RunAs -FilePath $env:CPL_SELF -ArgumentList '/cpl-machine' -Wait -PassThru -ErrorAction Stop; exit $p.ExitCode } catch { exit 99 }\" >nul 2>nul")
            .AppendLine("if errorlevel 99 goto :elevate_refused")
            .AppendLine("if errorlevel 1 set \"CPL_FAILED=1\"")
            .AppendLine("exit /b 0")
            .AppendLine(":elevate_refused")
            .AppendLine("echo   [ОШИБКА] Без прав администратора пакет не подключить: в окне Windows нужно нажать «Да».")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 1")
            .AppendLine()
            // Метка «машинная часть сделана» живёт в HKLM — на бездисковом ПК откат образа
            // стирает её вместе со ссылками и ветками. Имя метки меняется при каждой
            // пересборке Run.bat (новые игры, ссылки), так что устаревшая метка не обманет.
            .AppendLine("rem :up_check - нужна ли машинная часть: нет метки или какая-то ссылка вне профиля не стоит.")
            .AppendLine(":up_check")
            .AppendLine(version is null ? "set \"CPL_NEED=\"" : $"set \"CPL_NEED=\"\r\ncall {VersionRoutine}")
            // В метке — папка пакета: у копии на другом диске то же имя метки, но ссылки ведут не в неё.
            .AppendLine("set \"CPL_NEED=1\"")
            .AppendLine("for /f \"skip=2 tokens=2,*\" %%a in ('reg query \"HKLM\\SOFTWARE\\ClubPortableLinker\\Up\" /v \"%CPL_UP%\" 2^>nul') do if /i \"%%b\"==\"%PORTABLE_ROOT%.\" set \"CPL_NEED=\"")
            .AppendLine("if defined CPL_NEED exit /b 0")
            .AppendLine("set \"CPL_PHASE=check\"")
            .AppendLine("call :links")
            .AppendLine("set \"CPL_PHASE=user\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":up_mark")
            .AppendLine("if defined CPL_FAILED exit /b 0")
            .AppendLine("reg add \"HKLM\\SOFTWARE\\ClubPortableLinker\\Up\" /v \"%CPL_UP%\" /d \"%PORTABLE_ROOT%.\" /f >nul 2>nul")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine($"rem :link \"путь Windows\" [\"папка в пакете\"]{(absorb ? " [absorb]" : "")} - направить путь Windows в пакет.")
            .AppendLine(":link")
            .AppendLine("set \"W=%~1\"")
            .AppendLine("set \"T=%~2\"")
            // Чья строка: путь в профиле (AppData, Документы) — пользовательская часть, от
            // имени запустившего; остальное (Program Files, ProgramData) — машинная.
            .AppendLine("set \"CPL_U=\"")
            .AppendLine("call set \"R=%%W:*%USERPROFILE%\\=%%\"")
            .AppendLine("if not \"%R%\"==\"%W%\" set \"CPL_U=1\"")
            .AppendLine("if \"%CPL_PHASE%\"==\"machine\" if defined CPL_U exit /b 0")
            .AppendLine("if \"%CPL_PHASE%\"==\"user\" if not defined CPL_U exit /b 0")
            .AppendLine("if \"%CPL_PHASE%\"==\"check\" goto :link_check")
            .AppendLine("if /i \"%T%\"==\"absorb\" set \"T=\"")
            .AppendLine("if not defined T call :target")
            // ГЛАВНАЯ ЗАЩИТА ОТ ПОТЕРИ ДАННЫХ: нет папки в пакете (диск не подключился,
            // сменилась буква) — не трогаем НИЧЕГО. Иначе реальная папка ушла бы в .bak,
            // а mklink на несуществующую цель «успешно» создал бы висячую ссылку.
            // absorb — ДО проверки «папка в пакете есть»: если её нет (обновлятор снёс, ZIP не
            // сохранил пустую), самообновившаяся программа должна заехать в пакет, а не
            // навсегда остаться снаружи с ошибкой при каждом запуске.
            .AppendIf(absorb, "set \"CPL_ABS=\"")
            .AppendIf(absorb, "if /i \"%~2\"==\"absorb\" set \"CPL_ABS=1\"")
            .AppendIf(absorb, "if /i \"%~3\"==\"absorb\" set \"CPL_ABS=1\"")
            .AppendLine("if \"%CPL_PHASE%\"==\"ask\" goto :link_ask")
            .AppendIf(absorb, "if defined CPL_ABS call :absorb || exit /b 0")
            .AppendLine("if not exist \"%T%\\\" goto :link_missing")
            // Любую reparse-точку (живую или висячую) снимаем: rmdir убирает только ссылку.
            .AppendLine("call :is_link && rmdir \"%W%\" >nul 2>nul")
            // Линкер переносил эту папку и не закончил: остаток на C: может быть единственной копией.
            .AppendLine($"if exist \"%W%\\{MovingMarker}\" goto :link_half")
            .AppendLine("if exist \"%W%\\\" call :set_aside")
            .AppendLine("if not exist \"%~dp1\" mkdir \"%~dp1\" >nul 2>nul")
            .AppendLine("mklink /J \"%W%\" \"%T%\" >nul 2>nul")
            .AppendLine("call :is_link && exit /b 0")
            .AppendLine("call :fail \"Папка не подключилась - программа ещё открыта? Закройте её через Stop.bat\" \"%W%\"")
            .AppendLine("exit /b 0")
            .AppendLine(":link_half")
            .AppendLine("call :fail \"Перенос этой папки не закончен. Откройте пакет в линкере и нажмите Применить. Ничего не трогал\" \"%W%\"")
            .AppendLine("exit /b 0")
            .AppendLine(":link_missing")
            .AppendLine("call :fail \"В пакете нет папки - диск не подключён или пакет скопирован не целиком. Ничего не трогал\" \"%T%\"")
            .AppendLine("exit /b 0")
            // Проверка без прав: стоит ли ссылка.
            .AppendLine(":link_check")
            .AppendLine("if defined CPL_U exit /b 0")
            .AppendLine("call :is_link || set \"CPL_NEED=1\"")
            // Ссылка стоит, но ведёт в пустоту (пакет переехал, сменилась буква диска). Именно
            // «\*»: у мёртвой ссылки «if exist X\» отвечает «есть».
            .AppendLine("if not exist \"%W%\\*\" set \"CPL_NEED=1\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            // Атрибут l = точка повторного разбора, живая или висячая. Раньше спрашивали fsutil:
            // это отдельный процесс, два на ссылку, а атрибуты cmd читает сам.
            .AppendLine("rem :is_link - код 0, если путь W сейчас ссылка (хоть бы и в пустоту).")
            .AppendLine(":is_link")
            .AppendLine("for %%A in (\"%W%\") do set \"A=-%%~aA\"")
            .AppendLine("if \"%A:l=%\"==\"%A%\" exit /b 1")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine("rem Папка в пакете = Data\\ + путь Windows без папки пользователя и без C:\\")
            .AppendLine(":target")
            .AppendLine("call set \"R=%%W:*%USERPROFILE%\\=%%\"")
            .AppendLine("if \"%R%\"==\"%W%\" call set \"R=%%W:*%SystemDrive%\\=%%\"")
            .AppendLine("if \"%R%\"==\"%W%\" set \"R=%W::=%\"")
            .AppendLine($"set \"T=%PORTABLE_ROOT%{PackageLayout.DataFolder}\\%R%\"")
            .AppendLine("exit /b 0")
            .AppendLine();

        if (absorb)
        {
            content
                .AppendLine("rem Программа обновилась сама и поставилась мимо пакета - забираем её обратно.")
                .AppendLine(":absorb")
                .AppendLine("dir /b /a \"%T%\" 2>nul | findstr /r /c:\".\" >nul && exit /b 0")
                .AppendLine("call :is_link && goto :absorb_spare")
                .AppendLine("dir /b /a \"%W%\" 2>nul | findstr /r /c:\".\" >nul || goto :absorb_spare")
                .AppendLine("echo   Программа обновилась сама - забираю её обратно в пакет...")
                // /XJ обязателен: без него robocopy заходит ВНУТРЬ вложенных junction (соседний пакет,
                // библиотека игр на D:) и /MOVE утаскивает и стирает ЧУЖИЕ данные. Ссылки, которые
                // остались, уедут вместе с папкой в .bak ниже — цель их не тронута.
                // Сначала целая копия рядом, потом переименование. Раньше шло /MOVE прямо в пакет: обрыв или
                // занятый файл оставлял там половину программы, а вторую половину Run.bat уносил в .bak.
                .AppendLine("set \"S=%W%\"")
                .AppendLine("call :absorb_copy || exit /b 1")
                // Вложенные ссылки не копируются (/XJ): с ними папку оставляем, она уедет в .bak.
                .AppendLine("dir /s /b /al \"%W%\" 2>nul | findstr /r /c:\".\" >nul && exit /b 0")
                // Переименование не даст стереть половину папки, если программа ещё открыта.
                .AppendLine("set \"S=%W%.old.%RANDOM%\"")
                .AppendLine("move \"%W%\" \"%S%\" >nul 2>nul && rmdir /s /q \"%S%\" >nul 2>nul")
                .AppendLine("exit /b 0")
                // Обновилась, а ПК успел откатиться: нет ни в пакете, ни на C:. Берём запасную (SpareCopy).
                .AppendLine(":absorb_spare")
                .AppendLine($"for %%I in (\"%W%\") do set \"S=%PORTABLE_ROOT%{PackageLayout.DataFolder}\\{SpareCopy.FolderName}\\%%~nxI\"")
                .AppendLine("if not exist \"%S%\\\" exit /b 0")
                .AppendLine("echo   Обновление удалило программу из пакета - возвращаю запасную копию...")
                .AppendLine("call :absorb_copy")
                .AppendLine("exit /b")
                .AppendLine("rem S целиком в пустую папку T. Код 1 - не вышло: T как была пустой, S не тронута.")
                .AppendLine(":absorb_copy")
                .AppendLine($"for %%I in (\"%W%\") do set \"N=%PORTABLE_ROOT%{PackageLayout.DataFolder}\\{SpareCopy.FolderName}\\%%~nxI.in\"")
                .AppendLine($"robocopy \"%S%\" \"%N%\" /MIR /XJ /XF {MovingMarker} /NFL /NDL /NJH /NJS /R:1 /W:1 >nul 2>nul")
                .AppendLine("if errorlevel 8 goto :absorb_failed")
                .AppendLine("if exist \"%T%\\\" rmdir \"%T%\" >nul 2>nul")
                .AppendLine("for %%I in (\"%T%\") do if not exist \"%%~dpI\" mkdir \"%%~dpI\" >nul 2>nul")
                .AppendLine("move \"%N%\" \"%T%\" >nul 2>nul && exit /b 0")
                .AppendLine(":absorb_failed")
                .AppendLine("call :fail \"Не удалось вернуть программу в пакет целиком: закройте её, проверьте место на диске и запустите Run.bat ещё раз\" \"%S%\"")
                .AppendLine("exit /b 1")
                .AppendLine();
        }

        content
            .AppendLine("rem Реестр программы: пути в нём на C:, как при обычной установке.")
            .AppendLine(":reg");

        var (userFolders, versions, gameFolders) = AppendRunBatRegistry(content, profile, version);

        content
            .AppendLine("exit /b 0")
            .AppendLine();

        AppendRunBatRegistryPaths(content, userFolders, version, versions, gameFolders);

        content
            // Импорт одного .reg под админом — только если в нём нет запрещённых веток
            // (автозапуск, перехват exe, политики: PackageTrust). Файл мог появиться в пакете
            // ПОСЛЕ сборки — игровой диск доступен на запись юзерам клуба, — поэтому проверка
            // здесь, на клиенте, а не только на сервере. type переводит UTF-16 из reg export
            // в текст, который понимает findstr.
            //
            // :regscan смотрит все файлы папки разом: по две проверки на файл — это четыре
            // процесса на каждый .reg, у EA на них уходила секунда. Чисто — :regimport файлы по
            // одному не перечитывает. Нашлось хоть что-то или файл не прочитался (тогда вместо
            // него идёт заведомо кривая строка) — каждый файл проверяется сам, как раньше.
            .AppendLine("rem :regscan \"папка\" - проверить все .reg папки одним проходом (CPL_CLEAN=1 - чисто).")
            .AppendLine(":regscan")
            .AppendLine("set \"CPL_CLEAN=1\"")
            .AppendLine("call :regbad \"%~1\" folder && set \"CPL_CLEAN=\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            // Списки стоят здесь же, перед самой проверкой, а не в начале батника: пустая переменная
            // дала бы findstr без образцов, и опасный файл сошёл бы за чистый.
            .AppendLine("rem :regbad \"файл\" или \"папка\" folder - код 0, если там автозапуск, системная ветка или кривой ключ.")
            .AppendLine(":regbad")
            .AppendLine($"set CPL_BAD={PackageTrust.FindstrArguments()}")
            .AppendLine($"set CPL_ODD={PackageTrust.MalformedKeyFindstrArguments()}")
            .AppendLine("set \"CPL_WHY=Опасная ветка реестра (автозапуск/системная)\"")
            // Папку называет вызывающий: «if exist "файл.reg\"» бывает правдой (зависит от того, кто запустил
            // батник), и опасный файл проверялся как пустая папка, то есть сходил за чистый.
            .AppendLine("if \"%~2\"==\"folder\" goto :regbad_folder")
            .AppendLine("type \"%~1\" 2>nul | findstr /i /l %CPL_BAD% >nul 2>nul && exit /b 0")
            .AppendLine("set \"CPL_WHY=Кривая запись ключа реестра\"")
            .AppendLine("type \"%~1\" 2>nul | findstr /i /r %CPL_ODD% >nul 2>nul && exit /b 0")
            .AppendLine("exit /b 1")
            .AppendLine(":regbad_folder")
            .AppendLine($"{RegScanSource} | findstr /i /l %CPL_BAD% >nul 2>nul && exit /b 0")
            .AppendLine($"{RegScanSource} | findstr /i /r %CPL_ODD% >nul 2>nul && exit /b 0")
            .AppendLine("exit /b 1")
            .AppendLine()
            .AppendLine("rem :regimport \"файл.reg\" - импорт, если в файле нет автозапуска и системных веток.")
            .AppendLine(":regimport")
            .AppendLine("if defined CPL_CLEAN goto :regimport_part")
            .AppendLine("call :regbad \"%~1\" && goto :regimport_bad")
            // Чей файл: есть ветки машины (HKLM, HKCR, HKU) — машинная часть, иначе (только
            // HKCU) — пользовательская: в куст того, кто запустил, а не повысившего админа.
            .AppendLine(":regimport_part")
            .AppendLine("if \"%CPL_PHASE%\"==\"all\" if not defined CPL_KEEP goto :regimport_do")
            .AppendLine("set \"CPL_M=\"")
            .AppendLine("type \"%~1\" 2>nul | findstr /i /b /l /c:\"[HKEY_LOCAL_MACHINE\" /c:\"[HKEY_CLASSES_ROOT\" /c:\"[HKEY_USERS\" /c:\"[HKEY_CURRENT_CONFIG\" /c:\"[-HKEY_LOCAL_MACHINE\" /c:\"[-HKEY_CLASSES_ROOT\" /c:\"[-HKEY_USERS\" >nul 2>nul && set \"CPL_M=1\"")
            .AppendLine("if \"%CPL_PHASE%\"==\"machine\" if not defined CPL_M exit /b 0")
            .AppendLine("if \"%CPL_PHASE%\"==\"user\" if defined CPL_M exit /b 0")
            .AppendLine("if defined CPL_KEEP if not defined CPL_M exit /b 0")
            .AppendLine(":regimport_do")
            .AppendLine("reg import \"%~1\" >nul 2>nul || call :fail \"Не применились настройки реестра\" \"%~nx1\"")
            .AppendLine("exit /b 0")
            .AppendLine(":regimport_bad")
            .AppendLine("call :fail \"%CPL_WHY% - файл НЕ импортирован, покажите администратору\" \"%~1\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":fail")
            .AppendLine("set \"CPL_FAILED=1\"")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] %~1:")
            .AppendLine("echo            \"%~2\"")
            .AppendLine($"if not exist \"{log}\\\" mkdir \"{log}\" >nul 2>nul")
            .AppendLine($"echo %date% %time% %~1: \"%~2\">>\"{log}\\{PackageLayout.RunLogName}\"")
            .AppendLine("exit /b 0")
            .AppendLine()
            .AppendLine(":end")
            .AppendLine("if not defined CPL_FAILED exit /b 0")
            .AppendLine("echo.")
            .AppendLine("echo   Не всё прошло гладко - см. выше. Журнал: .portable\\Logs\\run.log")
            .AppendLine("echo   Если программа ведёт себя странно - позовите администратора.")
            .AppendLine("if defined CPL_NOPAUSE exit /b 1")
            .AppendLine("timeout /t 60 >nul 2>nul")
            .AppendLine("exit /b 1");
    }

    // Пути в .reg под этот ПК: C:\Users\<сборщик> → профиль того, кто запустил, старая версия программы →
    // свежая. Менять нечего — выходит сразу: PowerShell стоит полсекунды. При загрузке от SYSTEM профиль
    // не подставляет: это не профиль игрока. Не вышло (PowerShell закрыт политикой) — строка в журнале, и
    // импортируются исходные файлы, как раньше.
    private static void AppendRunBatRegistryPaths(StringBuilder content, IReadOnlyList<string> userFolders, VersionFolder? version, IReadOnlyList<string> versions, IReadOnlyList<string> gameFolders)
    {
        if (userFolders.Count == 0 && versions.Count == 0 && gameFolders.Count == 0)
        {
            return;
        }

        content
            .AppendLine("rem Другой пользователь, новая версия программы или другая буква у диска с играми: пути в .reg - под этот ПК.")
            .AppendLine(UserPathsRoutine)
            .AppendLine("set \"CPL_REGHOME=\"")
            .AppendLine("set \"CPL_REGVER=\"")
            .AppendLine("set \"CPL_GAMES=\"");
        var script = "";
        if (userFolders.Count > 0)
        {
            content
                .AppendLine("set \"CPL_REGHOME=%USERPROFILE%\"")
                .AppendLine("if /i \"%USERPROFILE%\"==\"%SystemRoot%\\system32\\config\\systemprofile\" set \"CPL_REGHOME=\"");
            if (userFolders is [var only] && only.All(c => char.IsLetterOrDigit(c) || c is ':' or '\\' or ' ' or '-' or '_' or '.'))
            {
                content.AppendLine($"if /i \"%USERPROFILE%\"==\"{only}\" set \"CPL_REGHOME=\"");
            }

            script += "if ($env:CPL_REGHOME) { $h=$env:CPL_REGHOME.TrimEnd('\\').Replace('\\','\\\\').Replace('$','$$'); "
                + $"$n=[regex]::Replace($n,'(?i){RegistryExportFix.UserFolderPattern}',$h) }}; ";
        }

        if (version is not null && versions.Count > 0)
        {
            content.AppendLine("set \"CPL_REGVER=%CPL_VER%\"");
            if (versions is [var name])
            {
                content.AppendLine($"if /i \"%CPL_VER%\"==\"{name}\" set \"CPL_REGVER=\"");
            }

            var (text, hex) = version.Patterns(versions);
            script += "$v=$env:CPL_REGVER; if ($v) { if ($v -notmatch '^[A-Za-z0-9._-]+$') { throw 'name' }; "
                + $"$n=[regex]::Replace($n,'(?i){PowerShellLiteral(text)}',$v); "
                + "$x=[BitConverter]::ToString([Text.Encoding]::Unicode.GetBytes($v)).Replace('-',',').ToLower(); "
                + $"$n=[regex]::Replace($n,'(?i){PowerShellLiteral(hex)}',$x) }}; ";
        }

        if (gameFolders.Count > 0)
        {
            foreach (var folder in gameFolders)
            {
                content.AppendLine($"call :game_folder \"{folder}\"");
            }

            // То же правило, что GameStalenessCheck.RetargetText: меняем букву только у известных папок игр.
            script += "if ($env:CPL_GAMES) { $l=$env:PORTABLE_ROOT.Substring(0,1); foreach ($g in $env:CPL_GAMES.Trim('|').Split('|')) { $g=$g.Substring(1); "
                + "foreach ($p in $g.Replace('\\','\\\\'),$g.Replace('\\','/')) { "
                + "$n=[regex]::Replace($n,'(?im)(?<![A-Z])[A-Z]('+[regex]::Escape($p)+')(?=[\\\\/\\x22]|\\r?$)',($l+'$1')) } } }; ";
        }

        content
            .AppendLine("if not defined CPL_REGHOME if not defined CPL_REGVER if not defined CPL_GAMES exit /b 0")
            .AppendLine("set \"CPL_REGTMP=%TEMP%\\cpl-reg-%CPL_ID%-%RANDOM%%RANDOM%\"")
            .AppendLine("powershell -NoProfile -Command \"$ErrorActionPreference='Stop'; $d=$env:CPL_REGTMP; [void][IO.Directory]::CreateDirectory($d); $i=0; "
                + "foreach ($f in [IO.Directory]::GetFiles($env:CPL_REG,'*.reg','AllDirectories')) { $t=[IO.File]::ReadAllText($f); $n=$t; "
                + script + "$i++; "
                + "$o=[IO.Path]::Combine($d,$i.ToString('d4')+'-'+[IO.Path]::GetFileName($f)); "
                + "if ($n -ceq $t -or $t.StartsWith('REGEDIT4') -or $t.Contains([string][char]0xFFFD)) { [IO.File]::Copy($f,$o) } else { [IO.File]::WriteAllText($o,$n,[Text.Encoding]::Unicode) } }\" >nul 2>nul")
            .AppendLine("if errorlevel 1 goto :reguser_raw")
            .AppendLine("set \"CPL_REG=%CPL_REGTMP%\"")
            .AppendLine("exit /b 0")
            .AppendLine(":reguser_raw")
            .AppendLine($"if not exist \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\\\" mkdir \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\" >nul 2>nul")
            .AppendLine($"echo %date% %time% Пути в реестре под этот ПК не подставлены, остались от сборочного>>\"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\Logs\\{PackageLayout.RunLogName}\"")
            .AppendLine("exit /b 0")
            .AppendLine();
        if (gameFolders.Count > 0)
        {
            content
                .AppendLine("rem Игры нет там, где записано в .reg, но та же папка есть на диске пакета - диск сменил букву.")
                .AppendLine(":game_folder")
                .AppendLine("if exist \"%~1\\*\" exit /b 0")
                .AppendLine("set \"G=%~1\"")
                .AppendLine("if exist \"%PORTABLE_ROOT:~0,2%%G:~2%\\*\" set \"CPL_GAMES=%CPL_GAMES%|%G%\"")
                .AppendLine("exit /b 0")
                .AppendLine();
        }
    }

    // Папки игр из .reg пакета, которые можно безопасно вписать в батник.
    internal static IReadOnlyList<string> RunBatGameFolders(AppProfile profile) =>
        [.. GameStalenessCheck.InstallFolders(profile)
            .Where(f => f.Length > 3 && f[3..].All(c => char.IsLetterOrDigit(c) || c is '\\' or ' ' or '-' or '_' or '.' or '(' or ')' or '\'' or '+' or ',' or '[' or ']'))];

    // Содержимое всех .reg папки подряд. Файл не прочитался — вместо него строка, на которую
    // срабатывает фильтр кривых ключей: непроверенный файл не должен сойти за чистый.
    // «echo(» между файлами: без перевода строки в конце файла следующий приклеился бы к нему.
    private const string RegScanSource =
        "(for /r \"%~1\" %%r in (*.reg) do @((type \"%%r\" 2>nul || echo [HKEY_\\\\x) & echo())";

    private static string PowerShellLiteral(string text) => text.Replace("'", "''").Replace("%", "%%");

    private static (IReadOnlyList<string> UserFolders, IReadOnlyList<string> Versions, IReadOnlyList<string> GameFolders) AppendRunBatRegistry(StringBuilder content, AppProfile profile, VersionFolder? version)
    {
        var serviceRegistry = ConfigStore.PortableDirectoryName + "\\Registry";
        var portableRoot = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        var globFolders = new List<string> { serviceRegistry };
        // Старые папки reg в корне пакета — только если они реально есть.
        globFolders.AddRange(new[] { "Registry", "Reg" }.Where(f => Directory.Exists(Path.Combine(portableRoot, f))));

        // Явные reg из манифеста ВНЕ служебных папок (install.reg в корне и т.п.).
        foreach (var registryFile in profile.AllRegistryFiles())
        {
            var expanded = Path.GetFullPath(PathTokens.Expand(registryFile, profile));

            // Reg ВНЕ пакета (старые profiles.json: {appDir}\Profiles\…) — копируем внутрь, иначе на
            // клубном ПК его нет и ветки не восстанавливались никогда.
            if (!IsSameOrUnder(expanded, portableRoot) && File.Exists(expanded))
            {
                try
                {
                    var insideDir = Path.Combine(portableRoot, serviceRegistry);
                    Directory.CreateDirectory(insideDir);
                    var copy = Path.Combine(insideDir, Path.GetFileName(expanded));
                    File.Copy(expanded, copy, overwrite: true);
                    expanded = copy;
                }
                catch
                {
                    // не скопировали — остаётся абсолютный путь
                }
            }

            var regPath = ToBatchPath(expanded, profile);
            var coveredByGlob = new[] { serviceRegistry, "Registry", "Reg" }.Any(folder =>
                regPath.StartsWith("%PORTABLE_ROOT%" + folder + "\\", StringComparison.OrdinalIgnoreCase));
            if (!coveredByGlob)
            {
                content.AppendLine($"if exist \"{regPath}\" call :regimport \"{regPath}\"");
            }
        }

        // Считаем после цикла выше: он мог докопировать .reg внутрь пакета.
        var userFolders = PackageUserFolders(profile);
        var versions = version?.NamesIn(PackageRegistryFiles(profile).Select(File.ReadAllText)) ?? [];
        var gameFolders = RunBatGameFolders(profile);
        // Все .reg из служебных папок пакета: положил/поправил .reg — импортируется без пересборки.
        foreach (var folder in globFolders)
        {
            if (userFolders.Count > 0 || versions.Count > 0 || gameFolders.Count > 0)
            {
                content
                    .AppendLine($"set \"CPL_REG=%PORTABLE_ROOT%{folder}\"")
                    .AppendLine("set \"CPL_REGTMP=\"")
                    .AppendLine($"call {UserPathsRoutine}")
                    .AppendLine("if exist \"%CPL_REG%\" call :regscan \"%CPL_REG%\"")
                    .AppendLine("if exist \"%CPL_REG%\" for /r \"%CPL_REG%\" %%r in (*.reg) do call :regimport \"%%r\"")
                    .AppendLine("set \"CPL_CLEAN=\"")
                    .AppendLine("if defined CPL_REGTMP rd /s /q \"%CPL_REGTMP%\" >nul 2>nul");
                continue;
            }

            content
                .AppendLine($"if exist \"%PORTABLE_ROOT%{folder}\" call :regscan \"%PORTABLE_ROOT%{folder}\"")
                .AppendLine($"if exist \"%PORTABLE_ROOT%{folder}\" for /r \"%PORTABLE_ROOT%{folder}\" %%r in (*.reg) do call :regimport \"%%r\"")
                .AppendLine("set \"CPL_CLEAN=\"");
        }

        return (userFolders, versions, gameFolders);
    }

    // Имя программы в echo/rem: убираем то, что cmd поймёт как команду или переменную.
    // Управляющие символы (\r, \n, \0, \x1A…) и U+2028/U+2029 — тоже: перевод строки в
    // имени из manifest давал НОВУЮ строку батника, а Run.bat выполняется под админом,
    // ClientUp — вообще от SYSTEM при загрузке. «^» в конце строки склеил бы её со
    // следующей, «%» (в т.ч. «%~») раскрывается даже в rem и может уронить батник.
    internal static string SafeEchoText(string? value)
    {
        var chars = (value ?? "").Where(c => !IsBatchLineBreaker(c)
            && c is not ('&' or '|' or '<' or '>' or '^' or '%' or '(' or ')' or '"')).ToArray();
        var text = new string(chars).Trim();
        return text.Length == 0 ? "Программа" : text;
    }

    // Аргументы запуска из манифеста идут в start ВНЕ кавычек — убираем cmd-метасимволы
    // (& | < > ^), которыми можно дописать произвольную команду (аналог SanitizeLauncherArgs
    // в ini-ветке). '%' не трогаем: аргументы легально ссылаются на %*, %CPL_LAUNCH_ARGS%
    // и другие env-переменные.
    private static string SanitizeBatchArguments(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        // Вырезаем не только batch-метасимволы, но и то, чем строку можно РАЗОРВАТЬ.
        // Перевод строки в Arguments превращал остаток значения в отдельную команду
        // Run.bat, а он запускается на каждом клубном ПК и сам просит прав администратора:
        //   "Arguments": "-fullscreen<CRLF>net user pwn P@ss /add"
        // давало в батнике вторую строку «net user …». Кавычка позволяла выйти из
        // закавыченного аргумента.
        var cleaned = new string(value
            .Where(c => c is not ('&' or '|' or '<' or '>' or '^' or '"' or '\r' or '\n' or '\0'))
            .ToArray());

        // Проценты. Экранировать ВСЕ, как было раньше, нельзя: «%*» превращалось в «%%*»,
        // и Run.bat передавал программе литерал «%*» вместо аргументов оператора; по той же
        // причине не работал «%CPL_LAUNCH_ARGS%» в ini-ветке лаунчеров.
        //
        // Но и раскрывать ЛЮБОЕ «%ИМЯ%» нельзя — это дыра. cmd подставляет значение
        // переменной ДО разбора строки на команды и разбирает результат заново, а аргументы
        // подставляются вне кавычек. Значит «"Arguments": "%CD%"» в недоверенном манифесте
        // плюс папка пакета с «&» в имени (легальный символ, ConfigStore его специально
        // разрешает ради «Tom & Jerry») дают выполнение произвольной команды под админом.
        //
        // Поэтому белый список: подстановки аргументов и ровно те переменные, которые
        // подставляем мы сами. Всё остальное — включая «%CD%» и «%ProgramFiles%» — остаётся
        // литералом «%%», как было до правки.
        return Regex.Replace(
            cleaned,
            @"%\*|%[0-9]|%(?:BS_INSTANCE|CPL_LAUNCH_ARGS)%|%",
            match => match.Value == "%" ? "%%" : match.Value);
    }

    // Имя службы/задачи/заголовка start подставляется в .cmd внутри кавычек — убираем
    // batch-метасимволы и кавычки, чтобы значение из манифеста не вырвалось из строки.
    // Имена служб/задач Windows эти символы и так не допускают, потерь нет.
    internal static string SafeCmdName(string? value)
    {
        return new string((value ?? "")
            .Where(c => !IsBatchLineBreaker(c)
                && c is not ('"' or '%' or '!' or '^' or '&' or '|' or '<' or '>'))
            .ToArray());
    }

    // То, чем значение может разорвать строку батника или испортить её разбор: все
    // управляющие символы плюс разделители строки/абзаца Unicode.
    private static bool IsBatchLineBreaker(char c)
        => char.IsControl(c) || c is '\u2028' or '\u2029';

    private static string ToKnownFolderBatchPath(string path)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd('\\');
        var replacements = new (string Root, string Token)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "%ProgramData%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "%ProgramFiles(x86)%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "%ProgramFiles%")
        };

        foreach (var (root, token) in replacements
            .Where(item => !string.IsNullOrWhiteSpace(item.Root))
            .OrderByDescending(item => item.Root.Length))
        {
            var normalizedRoot = Path.GetFullPath(root).TrimEnd('\\');
            if (string.Equals(fullPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }

            if (fullPath.StartsWith(normalizedRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return token + "\\" + EscapeBatchPercent(Path.GetRelativePath(normalizedRoot, fullPath));
            }
        }

        return EscapeBatchPercent(fullPath);
    }

    // Литеральный '%' в пути (например D:\Games\100%off) cmd раскрыл бы как переменную —
    // экранируем %%. Применять ТОЛЬКО к литеральной части: токены (%PORTABLE_ROOT%,
    // %LOCALAPPDATA% и т.п.) добавляются к результату уже ПОСЛЕ экранирования.
    private static string EscapeBatchPercent(string value)
    {
        return value.Replace("%", "%%");
    }

    // Переписывает путь, лежащий под Source какой-либо ссылки, на её Target
    // (расположение ВНУТРИ пакета). Самую длинную (конкретную) Source берём первой,
    // чтобы вложенные ссылки разрешались точнее. Если совпадений нет — путь как есть.
    internal static string MapThroughLinks(string path, AppProfile profile)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch
        {
            return path;
        }

        foreach (var link in profile.AllLinks()
                     .OrderByDescending(l => PathTokens.Expand(l.Source, profile).Length))
        {
            string source;
            try
            {
                source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
            }
            catch
            {
                continue;
            }

            var target = PathTokens.Expand(link.Target, profile);
            if (string.Equals(full, source, StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }

            if (full.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(target, full[(source.Length + 1)..]);
            }
        }

        return path;
    }

    // Обратное к MapThroughLinks: путь внутри пакета → путь, по которому его видит Windows.
    private static string MapBackToWindows(string path, AppProfile profile)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        foreach (var link in profile.AllLinks().OrderByDescending(l => PathTokens.Expand(l.Target, profile).Length))
        {
            var target = Path.GetFullPath(PathTokens.Expand(link.Target, profile)).TrimEnd('\\');
            if (full.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\') + full[target.Length..];
            }
        }

        return path;
    }

    private static string ToBatchPath(string path, AppProfile profile)
    {
        var rootWithoutSlash = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        var root = rootWithoutSlash + "\\";
        var fullPath = Path.GetFullPath(path);
        // %PORTABLE_ROOT% (а не %~dp0): переменная задаётся в начале каждого батча и
        // указывает на корень пакета ДАЖЕ если сам батч лежит в подпапке (.portable\Tools).
        if (string.Equals(fullPath.TrimEnd('\\'), rootWithoutSlash, StringComparison.OrdinalIgnoreCase))
        {
            return "%PORTABLE_ROOT%";
        }

        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return ToKnownFolderBatchPath(fullPath);
        }

        return "%PORTABLE_ROOT%" + EscapeBatchPercent(Path.GetRelativePath(rootWithoutSlash, fullPath));
    }

    // Метка «перенос не закончен» в папке на C:, пока robocopy возит файлы. Видит её Run.bat: без неё он
    // после обрыва отодвигал остаток в .bak, и откат C: стирал единственную копию. Лежит именно на C:,
    // поэтому другим ПК с тем же пакетом не мешает, а при откате исчезает вместе с остатком.
    // Внутри — куда везли: от этого зависит, на какой стороне целые файлы.
    internal const string MovingMarker = ".cpl-moving";
    internal const string MovingToPackage = "to-package";
    internal const string MovingToWindows = "to-windows";

    private static string ReadMovingMarker(string folder)
    {
        var marker = Path.Combine(folder, MovingMarker);
        return File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
    }

    private static void WriteMovingMarker(string folder, string direction)
    {
        using var stream = new FileStream(Path.Combine(folder, MovingMarker), FileMode.Create, FileAccess.Write);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(direction));
        stream.Flush(flushToDisk: true);   // метка нужна как раз после выключенного питания
    }

    private static void DeleteMovingMarker(string folder)
    {
        try { File.Delete(Path.Combine(folder, MovingMarker)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void MoveDirectoryResilient(string source, string target, string windowsSide, Action<string> log)
    {
        var sourceRoot = Path.GetPathRoot(Path.GetFullPath(source));
        var targetRoot = Path.GetPathRoot(Path.GetFullPath(target));

        // На одном томе Directory.Move — это мгновенное переименование. Но только
        // если цели ещё НЕТ: в существующую папку Move не умеет — такой случай
        // (домерживание остатка после упавшего переноса) идёт через robocopy ниже,
        // он корректно сливает в непустую цель и на одном томе.
        if (!string.IsNullOrEmpty(sourceRoot) &&
            string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(target))
        {
            DeleteMovingMarker(source);
            MoveWithRetry(source, target, log);
            return;
        }

        // Между дисками (например C: -> game-disk D:/E:) Directory.Move бросает
        // IOException «Source and destination path must have identical roots».
        // Переносим через robocopy /MOVE: надёжно для больших игровых каталогов
        // (длинные пути, докопирование, удаление исходника после успеха).
        // Перед копированием убеждаемся, что на целевом диске хватит места —
        // иначе robocopy упадёт на середине и оставит данные «на полпути».
        var totalBytes = EnsureEnoughFreeSpace(source, target, log);

        log("  перенос между разными дисками — копирую содержимое (robocopy /MOVE)...");
        log("  для больших пакетов (BlueStacks и т.п.) это может занять несколько минут — НЕ закрывайте окно.");
        Directory.CreateDirectory(target);
        WriteMovingMarker(windowsSide, windowsSide == source ? MovingToPackage : MovingToWindows);
        // /XJ обязателен: без него robocopy заходит ВНУТРЬ junction/symlink как в обычную
        // папку и /MOVE удаляет файлы ЦЕЛИ ссылки (например, данные другого пакета на D:),
        // а ссылка внутрь dest даёт бесконечное копирование до заполнения диска.
        //
        // /NFL убран сознательно (был): построчный вывод файлов — единственный способ
        // показать оператору, сколько уже перенесено. Список НЕ накапливается в памяти,
        // читается построчно и сразу отбрасывается (см. RunRobocopy). /BYTES — чтобы
        // размер печатался числом байт, а не «12.3 m» (парсится без привязки к локали).
        var args = $"\"{source.TrimEnd('\\')}\" \"{target.TrimEnd('\\')}\" /E /MOVE /COPY:DAT /DCOPY:DAT /XJ /R:1 /W:1 /BYTES /NDL /NP /NJH /NJS /XF {MovingMarker}";
        var exitCode = RunRobocopy(args, totalBytes, log);

        // robocopy: коды 0..7 — успех, 8 и выше — ошибка.
        if (exitCode >= 8)
        {
            throw new InvalidOperationException(
                $"Не удалось перенести «{source}» на другой диск: robocopy вернул код {exitCode}.");
        }

        // Проверяем, что источник реально переехал целиком. Если robocopy не смог
        // перенести часть файлов (заняты антивирусом/игрой), НЕ создаём ссылку поверх
        // остатка — иначе часть данных «спрячется» под junction (тихая потеря).
        bool hasRemaining;
        try
        {
            // Не заходим в reparse-точки: junction в источнике (исключён /XJ выше) —
            // это не «оставшиеся файлы», а ссылка; обход внутрь дал бы ложный отказ
            // или IOException на цикле ссылок.
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            };
            hasRemaining = Directory.Exists(source) &&
                Directory.EnumerateFiles(source, "*", opts).Any(f => Path.GetFileName(f) != MovingMarker);
        }
        catch
        {
            hasRemaining = true; // не смогли проверить — считаем неполным (безопаснее)
        }

        // robocopy /MOVE удаляет из источника ТОЛЬКО то, что реально скопировал. Файл,
        // уже лежащий в цели с тем же размером и временем, он считает совпадающим,
        // пропускает — и, соответственно, НЕ удаляет. Источник остаётся непустым, хотя
        // все данные давно в пакете.
        //
        // Живой тупик этапа 6, пакет Battle.net: служба Update Helper пересоздала на C:
        // свой AgentHelper.exe, байт в байт совпадающий с копией в пакете. robocopy
        // возвращал 0 («копировать нечего»), остаток находился, и apply отвечал «часть
        // файлов осталась — возможно, заняты другим процессом, закройте Stop.bat».
        // Оператор закрывал всё подряд, повторял — и получал тот же ответ, потому что
        // занятость была ни при чём. Пакет не применялся НИКОГДА.
        if (hasRemaining)
        {
            var dropped = DropSourceFilesAlreadyInTarget(source, target, log);
            if (dropped > 0)
            {
                log($"  дочищено из источника (уже в пакете, идентичны): {dropped}");
                try
                {
                    var opts = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = true
                    };
                    hasRemaining = Directory.Exists(source) &&
                        Directory.EnumerateFiles(source, "*", opts).Any(f => Path.GetFileName(f) != MovingMarker);
                }
                catch
                {
                    hasRemaining = true;
                }
            }
        }

        if (hasRemaining)
        {
            throw new InvalidOperationException(
                $"Перенос «{source}» неполный (robocopy код {exitCode}): часть файлов осталась — возможно, заняты другим процессом. Закройте программу (Stop.bat) и повторите.");
        }

        // Вложенные junction/symlink robocopy НЕ переносит (/XJ), проверка остатка их не видит
        // (AttributesToSkip = ReparsePoint), а Directory.Delete(recursive) на них ПАДАЕТ с
        // «Параметр задан неверно» — и оператор получал ложную подсказку «программа запущена,
        // закройте Stop.bat» при полусобранном пакете. Реальные случаи: DayZ !Workshop (DZSA),
        // Steam library links, ссылка ранее применённого пакета. Переносим такие ссылки в
        // пакет сами (данные цели не трогаем), только потом дочищаем источник.
        MigrateNestedReparsePoints(source, target, log);

        // источник пуст — дочищаем пустые каталоги
        if (Directory.Exists(source))
        {
            try
            {
                Directory.Delete(source, recursive: true);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Данные перенесены в пакет, но не удалось убрать пустой источник «{source}»: {ex.Message}. " +
                    "Уберите папку вручную и повторите — данные уже в пакете.", ex);
            }
        }

        DeleteMovingMarker(windowsSide);
    }

    // Directory.Move на одном томе — мгновенное переименование, но оно падает с
    // «Access to the path … is denied», если хоть один файл ВНУТРИ дерева открыт без
    // FILE_SHARE_DELETE. Держать его может кто угодно: антивирус сразу после проверки
    // exe-шников, индексатор Windows, — а также МЫ САМИ: этап автосборки перед переносом
    // читает файлы источника (детектор самообновления, отбор запускателя), и их handle
    // освобождается только финализатором.
    //
    // Живой случай: --auto-folder на Ubisoft Connect падал ЗДЕСЬ стабильно, при этом
    // --apply-package на том же пакете (без этапа сборки) проходил мгновенно, а оператор
    // получал полусобранный пакет: часть ссылок уже создана, реестр и Run.bat — нет.
    //
    // Поэтому: добираем финализаторы и повторяем. Пауза растёт (0.3 / 0.9 / 2.1 с) —
    // антивирус успевает отпустить файл. Лог печатает, какая попытка помогла: если
    // помогает первая же после GC — держали мы, если поздняя — держал кто-то снаружи.
    private static void MoveWithRetry(string source, string target, Action<string> log)
    {
        const int attempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(source, target);
                if (attempt > 1)
                {
                    log($"  перенос удался с попытки {attempt} (путь был занят)");
                }

                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException || ex is IOException) && attempt < attempts)
            {
                log($"  путь занят ({ex.Message.Trim()}) — попытка {attempt} из {attempts}, освобождаю и повторяю...");
                // Закрывает handle'ы наших же брошенных FileStream/перечислителей.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(300 * (int)Math.Pow(3, attempt - 1));
            }
        }
    }

    // Пересоздаёт вложенные reparse-точки источника внутри пакета и снимает их в источнике.
    // Само содержимое цели ссылки не копируется (оно и не должно — ссылка на то и ссылка).
    // Удаляет из источника файлы, точная копия которых уже лежит в цели. Критерий тот же,
    // по которому robocopy сам признал файл совпадающим: размер и время записи. Ничего
    // «почти похожего» не трогаем — иначе это была бы потеря данных, а не дочистка.
    internal static int DropSourceFilesAlreadyInTarget(string source, string target, Action<string> log)
    {
        var dropped = 0;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            };

            foreach (var file in Directory.EnumerateFiles(source, "*", opts))
            {
                var relative = Path.GetRelativePath(source, file);
                var twin = Path.Combine(target, relative);
                if (!File.Exists(twin) || !SameFileContent(file, twin))
                {
                    continue;
                }

                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    dropped++;
                }
                catch (Exception ex)
                {
                    // Не смогли — файл действительно занят. Остаток найдётся проверкой
                    // выше, и оператор получит честное «закройте программу».
                    log($"  не удалось убрать из источника: {file} — {ex.Message}");
                }
            }
        }
        catch
        {
            // источник исчез или недоступен — считать нечего
        }

        return dropped;
    }

    private static bool SameFileContent(string left, string right)
    {
        try
        {
            var a = new FileInfo(left);
            var b = new FileInfo(right);

            // Время записи сверяем с допуском в 2 секунды: FAT/exFAT хранят его с такой
            // грануляцией, и точное равенство на них не выполняется никогда.
            return a.Length == b.Length
                && Math.Abs((a.LastWriteTimeUtc - b.LastWriteTimeUtc).TotalSeconds) <= 2;
        }
        catch
        {
            return false;
        }
    }

    private static void MigrateNestedReparsePoints(string source, string target, Action<string> log)
    {
        var failed = new List<string>();
        foreach (var (path, isDirectory) in FindReparsePoints(source))
        {
            var relative = Path.GetRelativePath(source, path);
            var moved = Path.Combine(target, relative);
            try
            {
                FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
                var linkTarget = info.LinkTarget;
                if (string.IsNullOrWhiteSpace(linkTarget))
                {
                    if (!isDirectory)
                    {
                        // Не ссылка, а особый файл (заглушка OneDrive и т.п.): это данные, и
                        // молча стереть их вместе с источником нельзя.
                        failed.Add(relative);
                        continue;
                    }

                    log($"  вложенная ссылка битая, не переносим: {relative}");
                    Directory.Delete(path, recursive: false);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
                if (SafeGetAttributes(moved) == 0)
                {
                    if (isDirectory)
                    {
                        var absolute = info.ResolveLinkTarget(returnFinalTarget: false)?.FullName ?? linkTarget;
                        RunProcess(CmdExePath, $"/c mklink /J \"{moved.TrimEnd('\\')}\" \"{absolute.TrimEnd('\\')}\"");
                    }
                    else
                    {
                        File.CreateSymbolicLink(moved, linkTarget);
                    }

                    log($"  вложенная ссылка перенесена: {relative} -> {linkTarget}");
                }

                // Удаляется ТОЛЬКО ссылка, данные по её цели не затрагиваются.
                if (isDirectory)
                {
                    Directory.Delete(path, recursive: false);
                }
                else
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                log($"  не удалось перенести вложенную ссылку {relative}: {ex.Message}");
                failed.Add(relative);
            }
        }

        if (failed.Count > 0)
        {
            throw new InvalidOperationException(
                $"Данные «{source}» перенесены, но вложенные ссылки остались на месте ({failed.Count}): " +
                $"{string.Join(", ", failed.Take(3))}. Уберите или перенесите их вручную и повторите.");
        }
    }

    // Все reparse-точки дерева, НЕ заходя внутрь них. Рекурсивный обход .NET с
    // AttributesToSkip = 0 шёл сквозь junction: в чужую библиотеку игр (часы на сотнях ГБ), в
    // бесконечный круг у ссылки на родителя — и снимал ссылки уже ВНУТРИ чужой папки.
    internal static List<(string Path, bool IsDirectory)> FindReparsePoints(string root)
    {
        var found = new List<(string, bool)>();
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!Directory.Exists(current))
            {
                continue;
            }

            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
            {
                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    found.Add((entry.FullName, isDirectory));
                }
                else if (isDirectory)
                {
                    pending.Push(entry.FullName);
                }
            }
        }

        return found;
    }

    private static FileAttributes SafeGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch { return 0; }
    }

    // Возвращает размер источника в байтах (или -1, если посчитать не вышло) — он же
    // используется как знаменатель прогресса переноса, чтобы не обходить дерево дважды.
    private static long EnsureEnoughFreeSpace(string source, string target, Action<string> log)
    {
        long sourceSize;
        try
        {
            sourceSize = GetDirectorySize(source);
        }
        catch
        {
            // Не смогли посчитать размер — не блокируем перенос, но и не молчим:
            // иначе при нехватке места /MOVE расщепит данные между дисками незаметно.
            log("  внимание: не удалось оценить размер источника — проверка свободного места пропущена, перенос на свой риск.");
            return -1;
        }

        var targetRoot = Path.GetPathRoot(Path.GetFullPath(target));
        if (string.IsNullOrEmpty(targetRoot))
        {
            return sourceSize;
        }

        long free;
        try
        {
            free = new DriveInfo(targetRoot).AvailableFreeSpace;
        }
        catch
        {
            log($"  внимание: не удалось узнать свободное место на {targetRoot.TrimEnd('\\')} — проверка пропущена.");
            return sourceSize;
        }

        // Запас 256 МБ на служебные данные/округление.
        const long reserve = 256L * 1024 * 1024;
        if (sourceSize + reserve > free)
        {
            throw new InvalidOperationException(
                $"На диске {targetRoot.TrimEnd('\\')} не хватает места: нужно ~{FormatBytes(sourceSize)}, " +
                $"свободно {FormatBytes(free)}. Освободите место и повторите.");
        }

        log($"  свободно на {targetRoot.TrimEnd('\\')}: {FormatBytes(free)}, переносим ~{FormatBytes(sourceSize)}.");
        return sourceSize;
    }

    private static long GetDirectorySize(string path)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(path);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            // Пропускаем junction/symlink — это reparse-point, реальных данных в нём нет.
            try
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { total += new FileInfo(file).Length; } catch { /* недоступный файл — пропускаем */ }
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    stack.Push(sub);
                }
            }
            catch
            {
                // Каталог недоступен — пропускаем.
            }
        }

        return total;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    // Прогресс показываем только для заметных объёмов: перенос мелкой папки занимает
    // секунды, и строки «0 из 20 МБ» только зашумляли бы журнал.
    private const long ProgressMinimumBytes = 512L * 1024 * 1024;

    // Не чаще раза в 3 секунды: колбэк лога в UI идёт через Invoke, а файлов в пакете
    // бывают десятки тысяч — построчный отчёт залипал бы на самом логировании.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(3);

    private static int RunRobocopy(string arguments, long totalBytes, Action<string> log)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = RobocopyExePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Не удалось запустить robocopy.");

        var showProgress = totalBytes >= ProgressMinimumBytes;
        if (showProgress)
        {
            log($"  всего к переносу: {FormatBytes(totalBytes)}");
        }

        // Читаем оба потока асинхронно до WaitForExit — иначе при заполнении
        // буфера одного из pipe'ов процесс зависнет (классический deadlock).
        // stdout читаем ПОСТРОЧНО и сразу отбрасываем: с включённым списком файлов
        // ReadToEnd на 60-ГБ пакете держал бы в памяти сотни мегабайт текста.
        var outTask = Task.Run(() => ConsumeRobocopyOutput(
            process.StandardOutput, showProgress ? totalBytes : -1, log, ProgressInterval));
        var errTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        outTask.GetAwaiter().GetResult();
        errTask.GetAwaiter().GetResult();
        return process.ExitCode;
    }

    // totalBytes <= 0 — прогресс не нужен (мелкий перенос или размер неизвестен): поток
    // всё равно вычитываем до конца, иначе robocopy встанет на заполненном pipe.
    internal static void ConsumeRobocopyOutput(TextReader output, long totalBytes, Action<string> log, TimeSpan interval)
    {
        try
        {
            ReadAndReport(output, totalBytes, log, interval);
        }
        catch
        {
            // Прогресс — диагностика. Упасть здесь означало бы уронить ПРИМЕНЕНИЕ уже
            // после того, как данные физически переехали (ссылка бы не создалась, а
            // пакет остался полусобранным). Дочитываем поток вхолостую: недочитанный
            // pipe подвесил бы robocopy.
            try { output.ReadToEnd(); } catch { /* поток уже закрыт */ }
        }
    }

    private static void ReadAndReport(TextReader output, long totalBytes, Action<string> log, TimeSpan interval)
    {
        long copied = 0;
        var lastReport = DateTime.UtcNow;

        while (output.ReadLine() is { } line)
        {
            var size = TryParseRobocopyFileSize(line);
            if (size <= 0 || totalBytes <= 0)
            {
                continue;
            }

            copied += size;
            if (DateTime.UtcNow - lastReport < interval)
            {
                continue;
            }

            lastReport = DateTime.UtcNow;
            LogProgress(copied, totalBytes, log);
        }

        // Итоговая строка: без неё при быстром переносе оператор видел только «всего к
        // переносу», и было непонятно, довёз robocopy данные или молча вышел.
        if (totalBytes > 0 && copied > 0)
        {
            LogProgress(copied, totalBytes, log);
        }
    }

    // Хук прогресса для интерфейса: те же байты, что уходят в журнал, отдаём в UI, чтобы
    // рисовать полосу с процентами и остатком времени. Статическое поле, а не параметр —
    // перенос вызывается из десятка мест, и протаскивать колбэк через всю цепочку значило бы
    // менять сигнатуры на пути к самому опасному коду (перенос данных). Ставится на время
    // операции и снимается в finally.
    internal static Action<long, long>? ByteProgress;

    private static void LogProgress(long copied, long totalBytes, Action<string> log)
    {
        // Кламп: robocopy считает по файлам, а знаменатель — наш обход дерева. Мелкое
        // расхождение (файл дописали после подсчёта) не должно давать «103%».
        var done = Math.Min(copied, totalBytes);
        var percent = (int)(done * 100 / totalBytes);
        log($"  перенесено {FormatBytes(done)} из {FormatBytes(totalBytes)} ({percent}%)");

        try
        {
            ByteProgress?.Invoke(done, totalBytes);
        }
        catch
        {
            // Диагностика не должна ронять перенос данных.
        }
    }

    // Строка файла в выводе robocopy (/BYTES, без /NFL) выглядит так:
    //   "\t    New File  \t\t 3145728\tC:\путь\файл.bin"
    // Разбираем ПО СТРУКТУРЕ (табы), а не по словам: класс файла локализован, а имя
    // файла само может быть числом. Размер — предпоследнее поле, имя — последнее.
    // Строки ошибок и ожидания повтора табов не содержат и отсеиваются сами.
    internal static long TryParseRobocopyFileSize(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length < 3)
        {
            return 0;
        }

        return long.TryParse(
            parts[^2].Trim(),
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var bytes)
            ? bytes
            : 0;
    }

    private static void RunProcess(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException($"Failed to start {fileName}.");

        // Асинхронное чтение обоих потоков до WaitForExit во избежание deadlock.
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = outTask.GetAwaiter().GetResult();
        var error = errTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} завершился с кодом {process.ExitCode}: {error}{output}");
        }
    }

    // Известная папка Windows «Saved Games» (Ubisoft-серии, Cyberpunk, Fallout 76…).
    // В Environment.SpecialFolder её нет, поэтому строим от профиля пользователя: у
    // локализованной Windows отображаемое имя переведено, а имя на диске английское.
    internal static string SavedGamesRoot()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    // Корневые/системные пути, которые нельзя трогать НИ источником, НИ целью ссылки:
    // корень диска, C:\, %WINDIR% (+ всё поддерево), C:\Users, %USERPROFILE%,
    // ProgramFiles(x86). Именно ТОЧНОЕ совпадение корней — вложенные папки под ними
    // (например C:\Users\<юзер>\Desktop\MyPack) это нормальное место и НЕ опасны как цель.
    internal static bool IsDangerousRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var fullPath = SafeFullPath(path).TrimEnd('\\');
        var root = Path.GetPathRoot(fullPath)?.TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(root) &&
            string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dangerousExactPaths = new[]
        {
            @"C:\",
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetPathRoot(Environment.SystemDirectory) + "Users",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            // Общие для всех программ: ссылка на них увела бы в пакет чужие данные.
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow")
        };

        if (dangerousExactPaths
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => SafeFullPath(item).TrimEnd('\\'))
            .Any(item => string.Equals(fullPath, item, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Поддерево %WINDIR% (System32 и т.п.) — внутрь Windows ссылок не делаем никогда.
        var windows = SafeFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).TrimEnd('\\');
        return !string.IsNullOrWhiteSpace(windows) && IsSameOrUnder(fullPath, windows);
    }

    // Для ИСТОЧНИКА ссылки: всё из IsDangerousRoot ПЛЮС личные папки пользователя
    // (Документы/Рабочий стол/Картинки/Видео/Музыка и их поддеревья) — чтобы случайно
    // или злонамеренно не утащить пользовательские данные junction'ом. AppData при этом
    // разрешён (это нормальный источник для %LOCALAPPDATA%/%APPDATA%).
    // ВАЖНО: для ЦЕЛИ эта проверка НЕ применяется — собрать пакет В папку на рабочем
    // столе/в документах это законно (движок лишь мягко предупреждает про game-disk).
    internal static bool IsDangerousSourceRoot(string path)
    {
        return IsDangerousSourceRoot(path, null);
    }

    // packageName — имя пакета, если оно известно. Нужно для единственного исключения:
    // папки игры прямо в «Документах».
    internal static bool IsDangerousSourceRoot(string path, string? packageName)
    {
        if (IsDangerousRoot(path))
        {
            return true;
        }

        var fullPath = SafeFullPath(path).TrimEnd('\\');

        // Исключение: "Documents\My Games\<игра>" и "%USERPROFILE%\Saved Games\<игра>" —
        // две Microsoft-стандартные папки сейвов (их создают сами игры через KnownFolder).
        // Там ВСЕГДА данные игр, не личные документы, поэтому вынести их в портабл законно —
        // иначе на бездисковом клиенте сейвы теряются при откате образа. Разрешаем ТОЛЬКО
        // подпапку игры, но не сам корень (его junction'ить незачем: под ним лежат сейвы
        // ВСЕХ игр, включая те, что к пакету не относятся).
        var saveRoots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games"),
            SavedGamesRoot()
        };

        foreach (var saveRoot in saveRoots.Where(item => !string.IsNullOrWhiteSpace(item))
                     .Select(item => SafeFullPath(item).TrimEnd('\\')))
        {
            if (string.Equals(fullPath, saveRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IsSameOrUnder(fullPath, saveRoot))
            {
                return false;
            }
        }

        // Второе исключение: папка ИГРЫ прямо в «Документах». Многие игры держат там
        // конфиги и сейвы, не пользуясь «My Games» (у Assassin's Creed Syndicate это
        // Documents\Assassin's Creed Syndicate с AC.ini и настройками графики). Без этого
        // портабл игры собирался, но её настройки оставались на C: и гибли с откатом.
        //
        // Разрешаем ТОЛЬКО подпапку, имя которой совпадает с именем пакета: чтобы увезти
        // «Документы\Отчёты», пакет пришлось бы назвать «Отчёты». Сам Documents и любая
        // папка с посторонним именем по-прежнему запрещены.
        var documents = SafeFullPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(packageName)
            && !string.Equals(fullPath, documents, StringComparison.OrdinalIgnoreCase)
            && IsSameOrUnder(fullPath, documents))
        {
            var leaf = Path.GetFileName(fullPath);
            var parent = SafeFullPath(Path.GetDirectoryName(fullPath) ?? "").TrimEnd('\\');

            // Только ПЕРВЫЙ уровень под Documents: глубже начинаются личные подпапки.
            if (string.Equals(parent, documents, StringComparison.OrdinalIgnoreCase)
                && NamesMatch(leaf, packageName!))
            {
                return false;
            }
        }

        var userFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
        };
        return userFolders
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => SafeFullPath(item).TrimEnd('\\'))
            .Any(item => IsSameOrUnder(fullPath, item));
    }

    // Имена «той же вещи»: сравниваем без пробелов, дефисов и знаков препинания. Пакет
    // «Assassin's Creed Syndicate» и папка «Assassins Creed Syndicate» — одно и то же,
    // а «Отчёты» с ними не совпадёт никак.
    private static bool NamesMatch(string left, string right)
    {
        static string Compact(string value) =>
            new(value.Where(char.IsLetterOrDigit).ToArray());

        var a = Compact(left);
        var b = Compact(right);
        return a.Length >= 3 && b.Length >= 3 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsAdminForPath(string path)
    {
        var protectedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        };

        return protectedRoots
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Any(root => IsSameOrUnder(path, root));
    }

    private static bool IsLikelyImageDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.Equals(root, @"C:\", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        var fullPath = SafeFullPath(path).TrimEnd('\\');
        var fullRoot = SafeFullPath(root).TrimEnd('\\');
        return string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + "\\", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}

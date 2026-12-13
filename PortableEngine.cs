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
            foreach (var file in CollectRegistryFilesForApply(profile))
            {
                if (!RunSafely(() => ImportRegistry(profile, file, options.Apply, log), log))
                {
                    errors++;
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
            : $"Откат завершён с ошибками: {errors}. Проверьте журнал.");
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

        if (!sourceIsLink && Directory.Exists(source) && Directory.EnumerateFileSystemEntries(source).Any())
        {
            // На пути Windows уже РЕАЛЬНЫЕ данные (программу переустановили после сборки).
            // Затирать их данными из пакета нельзя — это была бы потеря свежих данных.
            log("  на пути Windows уже реальная папка с данными — пропуск, чтобы не потерять их");
            return;
        }

        if (!apply)
        {
            log(sourceIsLink
                ? (targetHasData ? "  план: снять ссылку и вернуть данные из пакета" : "  план: снять ссылку (в пакете данных нет)")
                : (targetHasData ? "  план: вернуть данные из пакета на путь Windows" : "  план: нечего возвращать"));
            return;
        }

        if (sourceIsLink)
        {
            // Directory.Delete(link, false) снимает ТОЛЬКО ссылку, данные по цели не трогает.
            Directory.Delete(source, recursive: false);
            log("  ссылка снята");
            PackageHistory.Append(profile, HistoryOperations.LinkRemoved, source, target, link.Name);
        }

        if (!targetHasData)
        {
            log("  в пакете данных нет — возвращать нечего");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(source.TrimEnd('\\'))!);
        MoveDirectoryResilient(target, source, log);
        log("  данные возвращены на путь Windows");
        PackageHistory.Append(profile, HistoryOperations.DataRestored, source, target,
            "данные из пакета возвращены на путь Windows");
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
                    $"Опасный Windows-путь для ссылки «{link.Name}». Корневые и системные папки нельзя линковать.",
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
                    $"Данные ссылки «{link.Name}» лежат на C:. Для бездисковых клубов лучше держать portable на game-disk.",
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
            if (!File.Exists(exe) && PackageVerifier.ResolveVersionedExe(exe) is null)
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
    internal static string? FindConflictingPackage(string source, string ourTarget)
    {
        try
        {
            if (!Directory.Exists(source))
            {
                return null;
            }

            var info = new DirectoryInfo(source);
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

            // Поднимаемся от цели чужой ссылки, пока не найдём корень пакета.
            var dir = Path.GetFullPath(current);
            for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (File.Exists(Path.Combine(dir, ".portable", "manifest.json")))
                {
                    return dir;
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

    // Процессы, запущенные ИЗ переносимых папок. Именно они делают перенос невозможным:
    // Windows не даёт переместить файл, который держит живой процесс.
    internal static List<string> FindProcessesHoldingSources(AppProfile profile)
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
                SetAsideOlderDuplicates(profile, source, target, log);
                MoveDirectoryResilient(source, target, log);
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
            MoveDirectoryResilient(source, target, log);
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
    internal static int SetAsideOlderDuplicates(AppProfile profile, string source, string target, Action<string> log)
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
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, file);
            var twin = Path.Combine(target, relative);
            try
            {
                if (!File.Exists(twin) ||
                    File.GetLastWriteTimeUtc(twin) <= File.GetLastWriteTimeUtc(file).AddSeconds(2))
                {
                    continue;   // в пакете файла нет или он не новее — обычный перенос
                }

                var aside = Path.Combine(asideBase, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                File.Move(file, aside, overwrite: true);
                moved++;
            }
            catch (Exception ex)
            {
                log($"  не удалось отложить старую копию {relative}: {ex.Message}");
            }
        }

        if (moved > 0)
        {
            log($"  в пакете новее: {moved} файл(ов) — старые копии с пути Windows отложены в _Replaced\\merge-older");
            PackageHistory.Append(profile, HistoryOperations.SourceBackedUp, source, asideBase,
                $"при слиянии оставлены более новые файлы пакета ({moved})");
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
        if (!profile.KeepBackups)
        {
            if (Directory.Exists(backupTarget)) Directory.Delete(backupTarget, recursive: true);
            else if (File.Exists(backupTarget)) File.Delete(backupTarget);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(backupTarget)!);

        if (Directory.Exists(source))
        {
            MoveDirectoryResilient(source, backupTarget, log);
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
        RunProcess("cmd.exe", $"/c mklink /J \"{source}\" \"{target}\"");
    }

    // Полный список .reg для применения: записи манифеста + всё, что лежит в служебных
    // папках пакета (те же, что глобит Run.bat). Порядок как в Run.bat: сперва манифест.
    // Тот же список, что уходит в apply и в глоб Run.bat. Нужен репетиции отката
    // (RollbackDrill): она обязана снести РОВНО те ветки, которые Run.bat потом вернёт,
    // иначе репетиция проверяла бы не самолечение, а собственную выдумку.
    // Запускатель в версионной папке (Roblox: Versions\version-<hash>, Squirrel: app-1.2.3,
    // Ubisoft: patch\13225) живёт до первого обновления: программа кладёт новую папку,
    // старую удаляет — и Run.bat запускал пустоту. На клиенте клуба обновление случается
    // само, без оператора, так что чинить --refresh-launcher уже поздно. Run.bat ищет exe
    // на лету: если прежнего пути нет, берёт самую свежую соседнюю версию с тем же exe.
    // Строка возвращается готовой для вставки; без версионного сегмента — пустая.
    internal static string VersionedExeResolver(string batchExe, string batchWorkDir, out string launchExe, out string launchDir)
    {
        launchExe = batchExe;
        launchDir = batchWorkDir;

        var segments = batchExe.Split('\\');
        var at = -1;
        string pattern = "";
        for (var i = segments.Length - 2; i >= 1; i--)
        {
            var segment = segments[i];
            if (PackageVerifier.IsHashVersionSegment(segment))
            {
                pattern = "version-*";
            }
            else if (segment.StartsWith("app-", StringComparison.OrdinalIgnoreCase) && segment.Length > 4 && char.IsDigit(segment[4]))
            {
                pattern = "app-*";
            }
            else if (segment.Any(char.IsDigit) && segment.All(c => char.IsDigit(c) || c == '.'))
            {
                pattern = "*";
            }
            else
            {
                continue;
            }

            at = i;
            break;
        }

        if (at < 0)
        {
            return "";
        }

        var parent = string.Join("\\", segments[..at]);
        var rest = string.Join("\\", segments[(at + 1)..]);
        var exeDir = Path.GetDirectoryName(batchExe) ?? "";
        launchExe = "%CPL_EXE%";
        if (string.Equals(batchWorkDir.TrimEnd('\\'), exeDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            launchDir = "%CPL_EXE_DIR%";
        }

        return new StringBuilder()
            .AppendLine("rem Версионная папка запускателя меняется при обновлении: прежней нет - берём свежую.")
            .AppendLine($"set \"CPL_EXE={batchExe}\"")
            .AppendLine("if exist \"%CPL_EXE%\" goto :cpl_exe_ok")
            .AppendLine($"for /f \"delims=\" %%D in ('dir /b /ad /o-d \"{parent}\\{pattern}\" 2^>nul') do if exist \"{parent}\\%%D\\{rest}\" ( set \"CPL_EXE={parent}\\%%D\\{rest}\" & goto :cpl_exe_ok )")
            .AppendLine(":cpl_exe_ok")
            .Append("for %%I in (\"%CPL_EXE%\") do set \"CPL_EXE_DIR=%%~dpI\"")
            .ToString();
    }

    internal static List<string> CollectRegistryFilesForDrill(AppProfile profile)
    {
        return CollectRegistryFilesForApply(profile);
    }

    private static List<string> CollectRegistryFilesForApply(AppProfile profile)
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

        if (apply)
        {
            RunProcess(RegExePath, $"import \"{path}\"");
            log("  импортировано");
            // Что именно импортировали — единственный след: сам импорт реестра необратим,
            // прежние значения ключей пакету неизвестны (см. комментарий к Restore).
            PackageHistory.Append(profile, HistoryOperations.RegistryImported, path,
                note: "ветки реестра импортированы (откату не подлежат)");
        }
    }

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

    private static void WriteBatch(AppProfile profile, BatchRule batch, bool apply, Action<string> log)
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
        var exe = MapThroughLinks(exeRaw, profile);
        var workDir = MapThroughLinks(workDirRaw, profile);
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

        log($"Командный файл: {batch.Name} -> {path}");
        if (!apply)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var content = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine("rem ============================================================")
            .AppendLine($"rem  Club Portable Linker — запуск пакета: {batch.Name}")
            .AppendLine("rem  Этот файл можно открыть и поправить вручную.")
            .AppendLine("rem  Ссылки и reg применяются автоматически при каждом запуске.")
            .AppendLine("rem ============================================================")
            .AppendLine()
            .AppendLine("rem --- Корень portable-пакета ---")
            .AppendLine($"set \"PORTABLE_ROOT={rootPrefix}\"")
            // Флаг «что-то пошло не так»: его ставят :relink/:regfail, а в конце по нему
            // решается, закрыть окно сразу или оставить человеку прочитать, что случилось.
            .AppendLine("set \"CPL_FAILED=\"")
            .AppendLine($"title {SafeCmdName(batch.Name)} - запуск")
            .AppendLine();

        AppendAdminCheck(content);

        // Что видит человек: заголовок и шаги. Раньше окно было пустым, пока всё шло
        // хорошо, а при ошибке строка «[ОШИБКА]» мелькала и окно закрывалось — прочитать
        // её не успевал никто (проверка батников 2026-12-12).
        var hasLinks = profile.AllLinks().Any();
        var steps = hasLinks ? 3 : 2;
        var step = 0;
        content
            .AppendLine()
            .AppendLine("echo.")
            .AppendLine($"echo   {SafeEchoText(batch.Name)} - запуск пакета")
            .AppendLine("echo   ----------------------------------------");

        if (hasLinks)
        {
            content
                .AppendLine()
                .AppendLine("rem --- Ссылки: переназначаем на ЭТОТ пакет (%~dp0) при каждом запуске ---")
                .AppendLine($"echo   [{++step}/{steps}] Подключаю папки пакета...");

            AppendLinkSelfHeal(content, profile);
        }

        content
            .AppendLine()
            .AppendLine("rem --- Импорт reg-файлов (manifest + служебные папки пакета) ---")
            .AppendLine($"echo   [{++step}/{steps}] Применяю настройки программы из реестра...");
        AppendRegistryImports(content, profile);

        // Строку про PortablePreRun.bat пишем ТОЛЬКО если файл реально есть в пакете.
        // Его кладут лишь некоторые платформы (BlueStacks/RAGE MP/Launcher.ini); у обычного
        // пакета (напр. лаунчер) файла нет — и незачем захламлять Run.bat непонятной строкой
        // с чужими именами платформ. На момент генерации Run.bat (фаза apply) спец-правила
        // сборки уже отработали, так что наличие файла — надёжный признак.
        var preRunFile = Path.Combine(Path.GetDirectoryName(path)!, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        if (File.Exists(preRunFile))
        {
            content
                .AppendLine()
                .AppendLine("rem --- Доп. подготовка перед запуском (.portable\\PortablePreRun.bat) ---")
                .AppendLine($"if exist \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\PortablePreRun.bat\" call \"%PORTABLE_ROOT%{ConfigStore.PortableDirectoryName}\\PortablePreRun.bat\" %*");
        }

        // Проверка ПЕРЕД запуском: программы может не быть на этой машине.
        //
        // Так бывает штатно у самообновляющихся лаунчеров (Electron: Arizona/Родина, RSI,
        // Sirus, Obsidian): их бинари намеренно НЕ уносятся в пакет — автообновление снесло
        // бы junction. Пакет несёт только данные, а сама программа ставится в образ клубного
        // ПК. Перенесли пакет на машину, где программа не установлена — и `cd /d` уходил в
        // никуда: оператор получал системное «The system cannot find the path specified»
        // и диалог Windows с полным путём. Поймано живьём при переносе пакета Родины
        // на второй ПК (2026-08-30).
        content
            .AppendLine()
            .AppendLine("rem --- Запуск основной программы ---")
            .AppendLine($"echo   [{++step}/{steps}] Запускаю {SafeEchoText(batch.Name)}...")
            .AppendLine(VersionedExeResolver(batchExe, batchWorkDir, out var launchExe, out var launchDir))
            .AppendLine($"if not exist \"{launchExe}\" goto :no_program")
            .AppendLine($"cd /d \"{launchDir}\"")
            .AppendLine($"start \"{SafeCmdName(batch.Name)}\" \"{launchExe}\" {SanitizeBatchArguments(batch.Arguments)}".TrimEnd())
            .AppendLine("goto :after_start")
            .AppendLine()
            .AppendLine(":no_program")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] На этом ПК не установлена сама программа:")
            .AppendLine($"echo            \"{batchExe}\"")
            .AppendLine("echo.")
            .AppendLine("echo   В пакете лежат только её данные: настройки, вход в аккаунт, реестр.")
            .AppendLine("echo   Саму программу нужно один раз поставить на этот ПК или в образ клуба -")
            .AppendLine("echo   она обновляется сама, поэтому её файлы в пакет не кладутся.")
            .AppendLine("echo.")
            .AppendLine("echo   Поставьте программу и запустите Run.bat снова.")
            .AppendLine($"echo %date% %time% no-program \"{batchExe}\" >> \"%PORTABLE_ROOT%relink-errors.log\"")
            .AppendLine("echo.")
            .AppendLine("if not defined CPL_NOPAUSE pause")
            .AppendLine("exit /b 1")
            .AppendLine()
            .AppendLine(":after_start")
            // Всё прошло — окно закрывается само. Были ошибки — итоговый экран (:cpl_problems).
            .AppendLine("if defined CPL_FAILED goto :cpl_problems")
            .AppendLine("echo   Готово.");

        if (profile.AllLinks().Any())
        {
            AppendRelinkSubroutine(content);
        }
        else
        {
            // Без ссылок подпрограммы :relink нет, а значит нет и её «goto :eof» —
            // без этой строки выполнение свалилось бы прямо в тело :regfail сразу
            // после запуска лаунчера и напечатало ошибку на ровном месте.
            content.AppendLine().AppendLine("goto :eof");
        }

        AppendRegistryFailSubroutine(content);
        AppendProblemsSummary(content);

        BackupExistingBatchIfChanged(profile, path, content.ToString(), log);
        File.WriteAllText(path, content.ToString(), BatchEncoding());
        log("  Run.bat обновлён");

        // Рядом с главным Run.bat кладём Stop.bat — корректно закрыть пакет
        // (службы + процессы), чтобы папку можно было перенести/удалить.
        if (string.Equals(Path.GetFileName(path), "Run.bat", StringComparison.OrdinalIgnoreCase))
        {
            WriteStopBatch(profile, path, log);
        }
    }

    private static void WriteStopBatch(AppProfile profile, string runPath, Action<string> log)
    {
        var stopPath = Path.Combine(Path.GetDirectoryName(runPath)!, "Stop.bat");

        var content = new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine("rem ============================================================")
            .AppendLine($"rem  Club Portable Linker — закрытие пакета: {profile.Name}")
            .AppendLine("rem  Закрывает процессы пакета, чтобы папку можно было")
            .AppendLine("rem  перенести или удалить. Файл можно править вручную.")
            .AppendLine("rem ============================================================")
            .AppendLine();

        content.AppendLine($"title {SafeCmdName(profile.Name)} - закрытие").AppendLine();
        AppendAdminCheck(content);
        content
            .AppendLine()
            .AppendLine("echo.")
            .AppendLine($"echo   {SafeEchoText(profile.Name)} - закрываю пакет")
            .AppendLine("echo   ----------------------------------------")
            .AppendLine("echo   [1/2] Закрываю программы и службы пакета...")
            .AppendLine();

        var exeNames = profile.AllBatches()
            .Select(b => Path.GetFileName(PathTokens.Expand(b.TargetExe, profile)))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (exeNames.Count > 0)
        {
            content.AppendLine("rem --- Закрыть процессы лаунчера ---");
            foreach (var name in exeNames)
            {
                // Имя файла может содержать литеральный '%' — внутри кавычек cmd всё равно
                // раскрыл бы его как переменную.
                content.AppendLine($"taskkill /F /T /IM \"{EscapeBatchPercent(name)}\" >nul 2>nul");
            }
            content.AppendLine();
        }

        // Всё, что запущено из папок пакета (дочерние процессы лаунчера/служб).
        var likePaths = new List<string> { "%~dp0*" };
        foreach (var link in profile.AllLinks())
        {
            var src = ToKnownFolderBatchPath(Path.GetFullPath(PathTokens.Expand(link.Source, profile)));
            likePaths.Add(src.TrimEnd('\\') + "\\*");
        }
        // Пути передаём через cmd-переменную (cmd корректно раскрывает %~dp0/%ProgramFiles%
        // и не парсит кавычки), а PowerShell читает $env и сплитит по ';'. Так путь пакета
        // с апострофом (напр. "Mike's Games") или '&' не ломает PS-массив. ';' в путях не бывает.
        var joined = string.Join(";", likePaths.Distinct(StringComparer.OrdinalIgnoreCase));
        content
            .AppendLine("rem --- Закрыть всё, что запущено из папок пакета ---")
            .AppendLine($"set \"CPL_STOPPATHS={joined}\"")
            // СЛУЖБЫ останавливаем ДО процессов и отдельно от них. Убить процесс службы
            // мало: диспетчер служб поднимет его заново, и файл снова окажется занят.
            // Живой случай этапа 6: «Battle.net Update Helper Svc» из
            // C:\ProgramData\Battle.net_components держала свой AgentHelper.exe —
            // robocopy /MOVE не смог унести файл, и пакет остался применённым наполовину.
            // Путь службы берём из реестра: у остановленной службы процесса нет вовсе,
            // а её ImagePath всё равно указывает внутрь пакета.
            // НИ ОДНОЙ двойной кавычки внутри: вся команда уже обёрнута в кавычки для cmd,
            // и вложенная «"» закрывает строку — остаток команды cmd пытается выполнить как
            // отдельные программы («'Where-Object{$ip.StartsWith' is not recognized»),
            // а Stop.bat при этом продолжает работать и рапортует «Готово». Кавычки вокруг
            // ImagePath снимаем через [char]34. Тот же запрет на «%», что и ниже.
            .AppendLine("powershell -NoProfile -Command \"$m=@($env:CPL_STOPPATHS -split ';' | ForEach-Object{$_.TrimEnd('*')}); Get-ChildItem 'HKLM:\\SYSTEM\\CurrentControlSet\\Services' -ErrorAction SilentlyContinue | ForEach-Object{ $ip=(Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ImagePath; if($ip){ $ip=$ip.Trim([char]34); $svc=$_.PSChildName; if(@($m | Where-Object{$ip.StartsWith($_,[System.StringComparison]::OrdinalIgnoreCase)}).Count -gt 0){ Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue } } }\"")
            // StartsWith вместо -like: в -like символы «[» и «]» — метасимволы wildcard, и
            // пакет в папке вида «D:\Games\Fallout [GOTY]» не матчил НИ ОДИН процесс —
            // Stop.bat писал «Готово», не закрыв ничего, а следующий apply падал на
            // залоченных файлах (с советом «закройте через Stop.bat»). Сравниваем префикс
            // строкой, регистронезависимо; «*» из шаблона убираем.
            //
            // НИ ОДНОГО '%' в этой строке: .bat съедает одиночный '%', а пару '%…%' считает
            // именем переменной и подставляет пустоту. Алиасы '%{}' (ForEach-Object) и '?{}'
            // (Where-Object) превращали команду в синтаксический мусор — PowerShell падал на
            // разборе, процессы оставались жить, а Stop.bat всё равно писал «Готово»
            // (живой случай: Ubisoft Connect, 9 процессов). Пишем алиасы полными именами.
            .AppendLine("echo   [2/2] Проверяю, что ничего не осталось...")
            .AppendLine("powershell -NoProfile -Command \"$m=@($env:CPL_STOPPATHS -split ';' | ForEach-Object{$_.TrimEnd('*')}); $find={Get-Process | Where-Object{$_.Path} | Where-Object{$p=$_.Path; @($m | Where-Object{$p.StartsWith($_,[System.StringComparison]::OrdinalIgnoreCase)}).Count -gt 0}}; & $find | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 800; $left=@(& $find); if($left.Count -gt 0){Write-Host ('         Не закрылись: ' + (($left | ForEach-Object{$_.Name} | Sort-Object -Unique) -join ', ')); exit 1}\"")
            .AppendLine();

        // Честный итог вместо безусловного «Готово»: раньше оператор верил Stop.bat,
        // а сборка следом падала на «Access is denied».
        // Пауза через ping, а НЕ timeout: timeout читает stdin и при запуске из скрипта
        // (перенаправленный ввод) сразу падает с «Input redirection is not supported»,
        // отдавая наружу errorlevel 1 — вызывающий скрипт видел ложную ошибку у успешного
        // Stop.bat. Код выхода задаём явно: 0 — всё закрыто, 1 — остались процессы.
        // Проверка errorlevel СРАЗУ после PowerShell, до любых echo. При ошибке окно
        // больше не закрывается через 2 секунды: список «не закрылись» надо успеть
        // прочитать (раньше его не видел никто).
        content
            .AppendLine("if errorlevel 1 goto :stop_failed")
            .AppendLine("echo.")
            .AppendLine("echo   Готово: пакет закрыт. Папку можно переносить или удалять.")
            .AppendLine("ping -n 3 127.0.0.1 >nul 2>nul")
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

    private static void AppendAdminCheck(StringBuilder content)
    {
        // Путь передаём через env-переменную (как в Stop.bat): литерал '%~f0' в одинарных
        // кавычках PS ломался на путях с апострофом (D:\Mike's Games\Run.bat) — элевация
        // тихо не происходила и скрипт завершался.
        content
            .AppendLine("rem --- Нужны права администратора (junction, реестр) ---")
            .AppendLine("net session >nul 2>nul || (")
            .AppendLine("  echo   Нужны права администратора - сейчас Windows спросит разрешение...")
            .AppendLine("  set \"CPL_SELF=%~f0\"")
            // Отказ в окне UAC раньше был немым: Start-Process падал, батник молча
            // закрывался, человек не понимал, что произошло. Теперь код 1 и объяснение.
            .AppendLine("  powershell -NoProfile -Command \"try { Start-Process -Verb RunAs -FilePath $env:CPL_SELF -ErrorAction Stop } catch { exit 1 }\" >nul 2>nul")
            .AppendLine("  if errorlevel 1 (")
            .AppendLine("    echo.")
            .AppendLine("    echo   [ОШИБКА] Без прав администратора пакет не подключить.")
            .AppendLine("    echo            В окне Windows нужно нажать «Да». Запустите файл ещё раз.")
            .AppendLine("    echo.")
            .AppendLine("    if not defined CPL_NOPAUSE pause")
            .AppendLine("    exit /b 1")
            .AppendLine("  )")
            .AppendLine("  exit /b 0")
            .AppendLine(")");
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

    private static void AppendLinkSelfHeal(StringBuilder content, AppProfile profile)
    {
        foreach (var link in profile.AllLinks())
        {
            var source = Path.GetFullPath(PathTokens.Expand(link.Source, profile));
            var target = ToBatchPath(PathTokens.Expand(link.Target, profile), profile);
            var parent = Path.GetDirectoryName(source);
            if (string.IsNullOrWhiteSpace(parent))
            {
                continue;
            }

            // Защита от самоссылки: если источник == цель (кривой PortableRoot/{configDir}),
            // :relink бы отодвинул реальную папку в .bak и слинковал её саму на себя → потеря.
            var targetReal = Path.GetFullPath(PathTokens.Expand(link.Target, profile));
            if (string.Equals(source.TrimEnd('\\'), targetReal.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                content.AppendLine($"rem ПРОПУСК «{link.Name}»: источник и цель совпадают — ссылка не создаётся");
                continue;
            }

            // Путь с литеральным '%' (напр. C:\Games\100%off) cmd раскрывает как
            // переменную — :relink сработает по неверному пути. Безопаснее пропустить.
            if (source.Contains('%') || targetReal.Contains('%'))
            {
                content.AppendLine($"rem ПРОПУСК «{link.Name}»: путь содержит '%' — поддержите вручную (cmd раскрывает % как переменную)");
                continue;
            }

            var sourceBatch = ToKnownFolderBatchPath(source);

            if (!string.IsNullOrWhiteSpace(link.Name))
            {
                content.AppendLine($"rem {link.Name}");
            }

            // Самообновляемые программы (electron-builder в %LOCALAPPDATA%\Programs) при
            // обновлении сносят свою папку — а если это junction, сносят содержимое ПАКЕТА
            // и ставят новую версию мимо него. Раньше из-за этого риска такие папки в пакет
            // не брали вовсе, и портабл переставал быть переносным: на другой машине
            // программы просто нет.
            //
            // Теперь берём — а риск закрываем обратным самолечением: если в пакете пусто, а
            // на диске лежит реальная папка с программой, она втягивается ОБРАТНО в пакет.
            // После агрессивного апдейта пакет чинится сам и получает новую версию.
            if (AutoPortableBuilder.IsSelfUpdatingElectronBinaries(source))
            {
                content.AppendLine($"call :absorb \"{sourceBatch.TrimEnd('\\')}\" \"{target.TrimEnd('\\')}\"");
            }

            // Через :relink — junction всегда переназначается на этот пакет
            // (чужая/битая пересоздаётся, реальная папка отодвигается в .bak).
            content.AppendLine($"call :relink \"{sourceBatch.TrimEnd('\\')}\" \"{target.TrimEnd('\\')}\" /J");
        }
    }

    // Подпрограмма Run.bat: переназначить junction-ссылку на ЭТОТ пакет.
    private static void AppendRelinkSubroutine(StringBuilder content)
    {
        content
            .AppendLine()
            .AppendLine("goto :eof")
            .AppendLine()
            .AppendLine("rem ============================================================")
            .AppendLine("rem  :absorb — втянуть программу ОБРАТНО в пакет.")
            .AppendLine("rem  %1 = путь на диске, %2 = папка в пакете.")
            .AppendLine("rem  Нужен самообновляемым программам: их апдейтер сносит папку")
            .AppendLine("rem  вместе с содержимым пакета и ставит новую версию мимо него.")
            .AppendLine("rem  Если пакет опустел, а на диске лежит рабочая программа —")
            .AppendLine("rem  забираем её в пакет, и портабл снова полный (уже новой версии).")
            .AppendLine("rem ============================================================")
            .AppendLine(":absorb")
            .AppendLine("rem Нет папки на диске — втягивать нечего.")
            .AppendLine("if not exist \"%~1\\\" goto :eof")
            .AppendLine("rem Это уже наша ссылка — данные и так в пакете.")
            .AppendLine("fsutil reparsepoint query \"%~1\" >nul 2>nul && goto :eof")
            .AppendLine("rem В пакете уже есть файлы — ничего не трогаем.")
            .AppendLine("if exist \"%~2\\\" dir /b /a \"%~2\" 2>nul | findstr /r /c:\".\" >nul && goto :eof")
            .AppendLine("echo          Программа обновилась сама - забираю её обратно в пакет: %~nx1")
            .AppendLine("robocopy \"%~1\" \"%~2\" /MOVE /E /NFL /NDL /NJH /NJS /R:1 /W:1 >nul 2>nul")
            .AppendLine("goto :eof")
            .AppendLine()
            .AppendLine("rem ============================================================")
            .AppendLine("rem  :relink — указать ссылку на ЭТОТ пакет.")
            .AppendLine("rem  %1 = путь-ссылка, %2 = цель в пакете, %3 = режим (/J или /D).")
            .AppendLine("rem  Чужая/битая ссылка пересоздаётся; реальная папка → в .bak.")
            .AppendLine("rem ============================================================")
            .AppendLine(":relink")
            // ГЛАВНАЯ ЗАЩИТА ОТ ПОТЕРИ ДАННЫХ. Цели в пакете может не быть: игровой диск не
            // смонтировался, сменилась буква (E:->F:), папку пакета переименовали. Раньше
            // :relink в этом случае всё равно шёл дальше: реальную папку с данными отодвигал
            // в .bak, а `mklink /J` на НЕсуществующую цель завершается УСПЕШНО и создаёт
            // висячую ссылку — контроль ниже через fsutil её подтверждал, и батник отчитывался
            // об успехе. На бездисковом клиенте C: откатывается при ребуте, .bak (единственная
            // копия данных) погибает. Поэтому: нет цели — не трогаем НИЧЕГО.
            .AppendLine("if not exist \"%~2\\\" goto :relink_no_target")
            .AppendLine("rem Снимаем ЛЮБУЮ reparse-точку (живую ИЛИ висячую — target пропал):")
            .AppendLine("rem fsutil видит reparse-данные даже у битого junction, rmdir убирает ТОЛЬКО ссылку.")
            .AppendLine("fsutil reparsepoint query \"%~1\" >nul 2>nul && rmdir \"%~1\" >nul 2>nul")
            .AppendLine("rem Осталась РЕАЛЬНАЯ папка (не ссылка) — отодвигаем в .bak, чтобы не потерять:")
            .AppendLine("if exist \"%~1\\\" move \"%~1\" \"%~1.bak.%RANDOM%\" >nul 2>nul")
            .AppendLine("if not exist \"%~dp1\" mkdir \"%~dp1\" >nul 2>nul")
            .AppendLine("mklink %~3 \"%~1\" \"%~2\" >nul 2>nul")
            .AppendLine("rem Контроль: если ссылка НЕ создана (папка занята и не отодвинулась) —")
            .AppendLine("rem говорим об этом, иначе программа тихо пишет на C: и теряет данные при ребуте.")
            // ВАЖНО: внутри скобочного блока cmd в echo НЕЛЬЗЯ писать «(...)» —
            // незакавыченная «)» в тексте (было: «(Stop.bat)») ОБРЫВАЛА парсинг блока,
            // батник умирал прямо в :relink, и всё после call :relink (импорт reg,
            // службы, запуск) не выполнялось. Поймано живым тестом self-heal.
            // Пути — ТОЛЬКО в кавычках: «C:\Program Files (x86)\…» без кавычек внутри
            // скобочного блока закрыл бы его на «)» и убил батник.
            .AppendLine("fsutil reparsepoint query \"%~1\" >nul 2>nul || (")
            .AppendLine("  set \"CPL_FAILED=1\"")
            .AppendLine("  echo.")
            .AppendLine("  echo   [ОШИБКА] Не удалось подключить папку программы:")
            .AppendLine("  echo            \"%~1\"")
            .AppendLine("  echo            Обычно это значит, что программа ещё открыта.")
            .AppendLine("  echo            Закройте её через Stop.bat и запустите Run.bat снова.")
            .AppendLine("  echo %date% %time% relink FAIL \"%~1\" -^> \"%~2\" >> \"%PORTABLE_ROOT%relink-errors.log\"")
            .AppendLine(")")
            .AppendLine("goto :eof")
            .AppendLine()
            .AppendLine("rem Цель в пакете недоступна — сообщаем и НЕ трогаем путь Windows.")
            .AppendLine(":relink_no_target")
            .AppendLine("set \"CPL_FAILED=1\"")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] В пакете нет папки:")
            .AppendLine("echo            \"%~2\"")
            .AppendLine("echo            Похоже, игровой диск не подключён или пакет скопирован не целиком.")
            .AppendLine("echo            Эту папку не трогал - данные на этом ПК целы.")
            .AppendLine("echo %date% %time% relink SKIP no-target \"%~1\" -^> \"%~2\" >> \"%PORTABLE_ROOT%relink-errors.log\"")
            .AppendLine("goto :eof");
    }

    private static void AppendRegistryImports(StringBuilder content, AppProfile profile)
    {
        var globFolders = new[] { ConfigStore.PortableDirectoryName + "\\Registry", "Registry", "Reg" };

        // 1) Явные reg из manifest, лежащие ВНЕ служебных папок (например install.reg в
        // корне пакета) — glob ниже их не видит, живой тест это поймал:
        // junction Run.bat чинил, а reg молча не реимпортировал.
        var portableRoot = Path.GetFullPath(PathTokens.Expand(profile.PortableRoot, profile)).TrimEnd('\\');
        foreach (var registryFile in profile.AllRegistryFiles())
        {
            var expanded = Path.GetFullPath(PathTokens.Expand(registryFile, profile));

            // Reg ВНЕ пакета (так выглядит образец из --init: {appDir}\Profiles\…\install.reg)
            // попадал в Run.bat абсолютным путём машины СБОРЩИКА: на клубном ПК файла нет,
            // `if exist` не срабатывает, `>nul 2>nul` глушит — ключи не восстанавливались
            // НИКОГДА, и в ZIP файл тоже не попадал. Копируем его внутрь пакета и ссылаемся
            // на копию, чтобы reg доехал вместе с пакетом.
            if (!IsSameOrUnder(expanded, portableRoot) && File.Exists(expanded))
            {
                try
                {
                    var insideDir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "Registry");
                    Directory.CreateDirectory(insideDir);
                    var copy = Path.Combine(insideDir, Path.GetFileName(expanded));
                    File.Copy(expanded, copy, overwrite: true);
                    expanded = copy;
                }
                catch
                {
                    // не смогли скопировать — оставляем как было (в батче будет абсолютный путь)
                }
            }

            var regPath = ToBatchPath(expanded, profile);
            var coveredByGlob = globFolders.Any(folder =>
                regPath.StartsWith("%PORTABLE_ROOT%" + folder + "\\", StringComparison.OrdinalIgnoreCase));
            if (!coveredByGlob)
            {
                content.AppendLine($"if exist \"{regPath}\" (");
                content.AppendLine($"  reg import \"{regPath}\" >nul 2>nul || call :regfail \"{regPath}\"");
                content.AppendLine(")");
            }
        }

        // 2) Все .reg из СЛУЖЕБНЫХ папок ВНУТРИ пакета. Это папки самого пакета, а не
        // «весь диск»: кто запускает Run.bat пакета — уже доверяет пакету, значит и его
        // reg. Работает сценарий «положил/поправил .reg в папке пакета — импортируется
        // без пересборки», reg игр (.portable\Registry\Games) подхватываются сами.
        foreach (var folder in globFolders)
        {
            content.AppendLine(
                $"if exist \"%PORTABLE_ROOT%{folder}\" for /r \"%PORTABLE_ROOT%{folder}\" %%r in (*.reg) do reg import \"%%r\" >nul 2>nul || call :regfail \"%%r\"");
        }
    }

    // Провал импорта ветки был ПОЛНОСТЬЮ немым: «reg import … >nul 2>nul» гасит и вывод,
    // и код возврата, а Run.bat идёт дальше и запускает лаунчер. На клубной машине это
    // худший вид отказа — платформа стартует, но игру «не видит», и причина не записана
    // нигде. Поймано этапом 6 на живом пакете Battle.net: два .reg (чужие COM-классы
    // BDATuner.Components, затянутые по слову «Components») давали «Ошибка при доступе
    // к реестру» — apply это видел и возвращал код 2, а Run.bat молчал.
    private static void AppendRegistryFailSubroutine(StringBuilder content)
    {
        content
            .AppendLine()
            .AppendLine("rem ============================================================")
            .AppendLine("rem  :regfail — ветка реестра НЕ импортировалась. %1 = файл.")
            .AppendLine("rem ============================================================")
            .AppendLine(":regfail")
            // Скобок в тексте echo быть не должно: незакавыченная «)» обрывает разбор
            // блока и убивает батник посреди работы — уже ловили это в :relink.
            .AppendLine("set \"CPL_FAILED=1\"")
            .AppendLine("echo.")
            .AppendLine("echo   [ОШИБКА] Не применились настройки из файла: \"%~nx1\"")
            .AppendLine("echo            Программа может открыться «с нуля» - без входа в аккаунт и своих настроек.")
            .AppendLine("echo %date% %time% reg-import FAIL \"%~1\" >> \"%PORTABLE_ROOT%relink-errors.log\"")
            .AppendLine("goto :eof");
    }

    // Итоговый экран, если по дороге что-то сломалось. Программа к этому моменту уже
    // запущена (ссылки и реестр — не повод не пускать клиента в игру), но окно не
    // закрывается молча: человек видит, что случилось и куда смотреть. На клиенте без
    // админа окно уйдёт само через минуту — не висит вечно поверх игры.
    private static void AppendProblemsSummary(StringBuilder content)
    {
        content
            .AppendLine()
            .AppendLine("rem ============================================================")
            .AppendLine("rem  :cpl_problems — итог, если что-то пошло не так.")
            .AppendLine("rem  CPL_NOPAUSE=1 — не ждать (запуск из линкера/тестов).")
            .AppendLine("rem ============================================================")
            .AppendLine(":cpl_problems")
            .AppendLine("echo.")
            .AppendLine("echo   ========================================================")
            .AppendLine("echo   Программа запущена, но не всё прошло гладко - см. выше.")
            .AppendLine("echo   Копия сообщений - в файле relink-errors.log в папке пакета.")
            .AppendLine("echo   Если программа ведёт себя странно - позовите администратора.")
            .AppendLine("echo   ========================================================")
            .AppendLine("echo.")
            .AppendLine("if defined CPL_NOPAUSE exit /b 1")
            .AppendLine("echo   Окно закроется само через минуту - или нажмите любую клавишу.")
            .AppendLine("timeout /t 60 >nul 2>nul")
            .AppendLine("exit /b 1");
    }

    // Имя программы в echo: убираем то, что cmd поймёт как команду или переменную.
    private static string SafeEchoText(string value)
    {
        var chars = (value ?? "").Where(c => c is not ('&' or '|' or '<' or '>' or '^' or '%' or '(' or ')' or '"')).ToArray();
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
    private static string SafeCmdName(string? value)
    {
        var v = value ?? "";
        foreach (var ch in new[] { '"', '%', '!', '^', '&', '|', '<', '>', '\r', '\n' })
        {
            v = v.Replace(ch.ToString(), "");
        }
        return v;
    }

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
    private static string MapThroughLinks(string path, AppProfile profile)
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

    private static void MoveDirectoryResilient(string source, string target, Action<string> log)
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
        // /XJ обязателен: без него robocopy заходит ВНУТРЬ junction/symlink как в обычную
        // папку и /MOVE удаляет файлы ЦЕЛИ ссылки (например, данные другого пакета на D:),
        // а ссылка внутрь dest даёт бесконечное копирование до заполнения диска.
        //
        // /NFL убран сознательно (был): построчный вывод файлов — единственный способ
        // показать оператору, сколько уже перенесено. Список НЕ накапливается в памяти,
        // читается построчно и сразу отбрасывается (см. RunRobocopy). /BYTES — чтобы
        // размер печатался числом байт, а не «12.3 m» (парсится без привязки к локали).
        var args = $"\"{source.TrimEnd('\\')}\" \"{target.TrimEnd('\\')}\" /E /MOVE /COPY:DAT /DCOPY:DAT /XJ /R:1 /W:1 /BYTES /NDL /NP /NJH /NJS";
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
                Directory.EnumerateFiles(source, "*", opts).Any();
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
                        Directory.EnumerateFiles(source, "*", opts).Any();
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
        List<string> links;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0
            };
            links = Directory.EnumerateDirectories(source, "*", opts)
                .Where(dir =>
                {
                    try { return (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0; }
                    catch { return false; }
                })
                .ToList();
        }
        catch
        {
            return;
        }

        foreach (var link in links)
        {
            if (!Directory.Exists(link) && (SafeGetAttributes(link) & FileAttributes.ReparsePoint) == 0)
            {
                continue;
            }

            string? linkTarget = null;
            try { linkTarget = Directory.ResolveLinkTarget(link, returnFinalTarget: false)?.FullName; }
            catch { /* битая ссылка — просто снимем её ниже */ }

            var relative = Path.GetRelativePath(source, link);
            var newLink = Path.Combine(target, relative);
            try
            {
                if (!string.IsNullOrWhiteSpace(linkTarget))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(newLink)!);
                    if (!Directory.Exists(newLink) && (SafeGetAttributes(newLink) & FileAttributes.ReparsePoint) == 0)
                    {
                        RunProcess("cmd.exe", $"/c mklink /J \"{newLink.TrimEnd('\\')}\" \"{linkTarget.TrimEnd('\\')}\"");
                        log($"  вложенная ссылка перенесена в пакет: {relative} -> {linkTarget}");
                    }
                }
                else
                {
                    log($"  вложенная ссылка битая, не переносим: {relative}");
                }

                // Directory.Delete(link, false) на junction снимает ТОЛЬКО ссылку,
                // данные по её цели не затрагиваются.
                Directory.Delete(link, recursive: false);
            }
            catch (Exception ex)
            {
                log($"  не удалось перенести вложенную ссылку {relative}: {ex.Message}");
            }
        }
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
            FileName = "robocopy.exe",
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
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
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

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}

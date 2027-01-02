namespace ClubPortableLinker;

public sealed record PackageVerificationIssue(string Severity, string Code, string Message, string? Path = null);

// Состояние пакета. Раньше исходов было два — «исправен» и «ошибка», и собранный, но ещё
// НЕ ПРИМЕНЁННЫЙ на этом ПК пакет попадал в «ошибку»: данные лежат на исходном пути, ссылок
// нет — верификатор писал два ERROR. Оператор видел «проблем: 2» у совершенно здорового
// пакета и переставал верить проверке вообще. Это ровно то состояние, в котором пакет
// приезжает на клубную машину до первого запуска Run.bat.
public enum PackageState
{
    Ok,          // применён и цел
    NotApplied,  // собран, но на этом ПК ещё не применён (ссылок нет / данные не перенесены)
    Broken       // настоящая поломка: манифест, целостность, потерянные данные, кривые ссылки
}

public sealed record PackageVerificationReport(
    string PackagePath,
    string? ManifestPath,
    string? ProfileName,
    bool Success,
    IReadOnlyList<PackageVerificationIssue> Issues)
{
    public bool HasErrors => Issues.Any(issue => issue.Severity.Equals("error", StringComparison.OrdinalIgnoreCase));

    // «Ещё не применён» — не ошибка и не повод для красного вердикта.
    public bool HasPending => Issues.Any(issue => issue.Severity.Equals("pending", StringComparison.OrdinalIgnoreCase));

    public PackageState State => HasErrors ? PackageState.Broken
        : HasPending ? PackageState.NotApplied
        : PackageState.Ok;

    public int ErrorCount => Issues.Count(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase));

    // Ссылок на этом ПК нет и у целого пакета, и у пустого, и у брошенной заготовки, но «запусти
    // Run.bat» помогает только первому.
    public bool IsEmpty => State == PackageState.NotApplied && Issues.Any(i => i.Code == "package_empty");
    public bool IsSuperseded => State == PackageState.NotApplied && Issues.Any(i => i.Code == "package_superseded");

    /// <summary>Данные вернули на C: («Вернуть на C:»): подключать нечего, и звать к этому не надо.</summary>
    public bool IsReturned => State == PackageState.NotApplied && Issues.Any(i => i.Code == "package_returned");

    public string StateText => State switch
    {
        PackageState.Ok => "исправен",
        PackageState.NotApplied => IsSuperseded ? "старая заготовка" : IsEmpty ? "пустой" : IsReturned ? "возвращён на C:" : "не подключён",
        _ => $"проблем {ErrorCount}"
    };
}

public static class PackageVerifier
{
    public static PackageVerificationReport Verify(string packagePath, string? profileName = null)
    {
        var issues = new List<PackageVerificationIssue>();
        var fullPackagePath = Path.GetFullPath(packagePath);
        string? manifestPath = null;
        AppProfile? profile = null;

        try
        {
            manifestPath = ConfigStore.ResolveConfigPath(fullPackagePath);
            if (!File.Exists(manifestPath))
            {
                issues.Add(Error("manifest_missing", "Manifest не найден.", manifestPath));
                return Report(fullPackagePath, manifestPath, profileName, issues);
            }

            var config = ConfigStore.Load(fullPackagePath);
            profile = string.IsNullOrWhiteSpace(profileName)
                ? config.Profiles[0]
                : config.FindProfile(profileName);
        }
        catch (Exception ex)
        {
            issues.Add(Error("manifest_invalid", "Manifest не читается: " + ex.Message, manifestPath ?? fullPackagePath));
            return Report(fullPackagePath, manifestPath, profileName, issues);
        }

        // Из упакованного приложения AppData виден через виртуальную копию — состояние ссылок
        // там не совпадает с настоящим. Говорим прямо, а не рисуем зелёный итог.
        var appDataLink = profile.AllLinks()
            .Select(link => PathTokens.Expand(link.Source, profile))
            .FirstOrDefault(AppDataVirtualization.IsUnderAppData);
        if (appDataLink is not null && AppDataVirtualization.RedirectingPackage is { } redirect)
        {
            issues.Add(Warning(
                "appdata_virtualized",
                $"Проверка запущена из упакованного приложения ({redirect}): AppData виден через его копию, " +
                "ссылки там могут не совпадать с настоящими. Запустите проверку из Проводника или cpl.cmd.",
                appDataLink));
        }

        // Старая раскладка (ProgramFilesX86, Local, Roaming прямо в корне) работает, но
        // выглядит не так, как пакеты образа. Подсказываем переезд — одной кнопкой.
        if (PackageLayout.IsLegacy(profile))
        {
            issues.Add(Warning(
                "layout_legacy",
                "Пакет в старой раскладке: папки программы лежат прямо в корне (ProgramFilesX86, Local, Roaming…). "
                + "«Переложить в Data» сделает как на образе: Data\\<тот же путь, что на C:>, а Run.bat станет коротким.",
                fullPackagePath));
        }

        // Целостность пакета проверяем ЗДЕСЬ, а не только при apply: сюда приходят и
        // `--verify-package`, и кнопка «Проверить пакет», и «Проверить все» в Библиотеке —
        // то есть ровно те места, где оператор смотрит пакет ПЕРЕД раздачей. Ловит
        // обрезанный ZIP, недокопированные .reg и подложенный чужой .reg (Run.bat импортирует
        // reg-папку глобом, т.е. чужой файл выполнился бы под админом на каждом клиенте).
        try
        {
            var portableRoot = ConfigStore.ResolvePortableRoot(fullPackagePath);
            foreach (var problem in PackageIntegrity.Verify(portableRoot, _ => { }))
            {
                issues.Add(Error("integrity_mismatch", "Целостность нарушена: " + problem, portableRoot));
            }
        }
        catch (Exception ex)
        {
            issues.Add(Warning("integrity_unavailable", "Не удалось проверить целостность: " + ex.Message, fullPackagePath));
        }

        VerifyTrust(profile, fullPackagePath, issues);

        // Протокол лаунчера не попал в пакет: на чистом ПК ссылка из Steam, Epic или браузера ничего
        // не откроет. Видно только там, где программа стоит, — на клиенте сравнивать не с чем.
        try
        {
            var missing = AutoPortableBuilder.MissingProtocols(profile, ConfigStore.ResolvePortableRoot(fullPackagePath), WindowsRegistryView.Instance);
            if (missing.Count > 0)
            {
                issues.Add(Warning("protocol_missing",
                    $"В пакете нет ссылок программы: {string.Join(", ", missing.Select(k => Path.GetFileName(k) + "://"))}. "
                    + "На чистом ПК запуск из браузера или другого лаунчера не сработает. «Починить» добавит их.", missing[0]));
            }

            var packageRoot = ConfigStore.ResolvePortableRoot(fullPackagePath);
            if (AutoPortableBuilder.MissingComServers(profile, packageRoot, WindowsRegistryView.Instance) is { Count: > 0 } servers)
            {
                issues.Add(Warning("com_missing",
                    "В пакете нет COM-классов программы: на чистом ПК она будет просить права администратора или не найдёт свою часть. "
                    + "«Починить» добавит их.", servers[0]));
            }

            if (AutoPortableBuilder.MissingRights(profile, packageRoot) is { Count: > 0 } rights)
            {
                issues.Add(Warning("rights_missing",
                    $"Программа разрешила обычным пользователям то, чего пакет не возвращает: {string.Join(", ", rights)}. "
                    + "На чистом ПК без прав администратора будут лишние запросы Windows. «Починить» добавит.", packageRoot));
            }

            foreach (var folder in AutoPortableBuilder.MissingRuleFolders(profile, packageRoot))
            {
                issues.Add(Warning("settings_outside",
                    $"Настройки программы лежат мимо пакета: {folder}. После отката C: они пропадут. "
                    + "Закройте программу и нажмите «Починить» — папка переедет в пакет.", folder));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            // не прочитали реестр — это не повод браковать пакет
        }

        // Ссылки-сироты: junction в системной папке ведёт внутрь этого пакета, но в манифесте его
        // нет — остался от прежней сборки. Живой случай 18.12: C:\Program Files\EA Games смотрел
        // в D:\Programs\EA\ProgramFiles\EA Games (старая раскладка, папки уже нет), и EA app
        // ставил игры по умолчанию в никуда.
        try
        {
            foreach (var (orphan, target) in FindOrphanLinks(ConfigStore.Load(fullPackagePath).Profiles, ConfigStore.ResolvePortableRoot(fullPackagePath)))
            {
                issues.Add(Warning("link_orphan",
                    Directory.Exists(target)
                        ? $"Ссылка ведёт в пакет, но в манифесте её нет (осталась от прежней сборки): {orphan} -> {target}"
                        : $"Ссылка-сирота ведёт в несуществующую папку пакета: {orphan} -> {target}. Программа, которая пишет туда, упадёт. Снять: rmdir \"{orphan}\" (удаляет только ссылку).",
                    orphan));
            }
        }
        catch
        {
            // проверка-подсказка; без прав на чтение системных папок просто молчим
        }

        // Пустой пакет — не «исправный». Профиль без единой ссылки, .reg и запуска не делает
        // на клиенте ничего, но проверка называла его OK: раздать такой пакет по клубу можно,
        // а работать он не будет. Отдельно ловим профиль без имени — с ним вердикт печатался
        // как «VERIFY OK: » с пустым местом вместо названия.
        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            issues.Add(Error("profile_unnamed", "У сборки в манифесте нет имени — пакет собран неправильно.", manifestPath ?? fullPackagePath));
        }

        if (profile.AllLinks().Count() == 0 && profile.AllRegistryFiles().Count() == 0 && profile.AllBatches().Count() == 0)
        {
            issues.Add(Error("package_empty",
                "В пакете нет ни ссылок, ни reg-файлов, ни запуска — на клиенте он ничего не сделает. Соберите пакет заново.",
                fullPackagePath));
            return Report(fullPackagePath, manifestPath, profileName, issues);
        }

        var plan = PortableEngine.CreatePlan(profile);
        // Чужие программы, затянутые в пакет по родовому слову (см. LooksLikeForeignLink).
        foreach (var link in profile.AllLinks())
        {
            // Ссылка на папку, которую программа пересоздаёт сама: держится ровно до
            // первого запуска лаунчера, потом на её месте снова реальная папка, и пакет
            // выглядит «не применённым» без всякой поломки. Собранные до этой проверки
            // пакеты такую ссылку уже содержат — оператор должен знать, что чинить нечего.
            if (AutoPortableBuilder.IsSelfHealingFolder(link.Source))
            {
                issues.Add(Warning(
                    "link_self_healing_folder",
                    $"Ссылка на самовосстанавливающуюся папку: «{Path.GetFileName(link.Source.TrimEnd('\\'))}». " +
                    "Лаунчер пересоздаёт её при каждом запуске и сносит junction — уберите ссылку из манифеста, " +
                    "данные в ней восстановятся сами.",
                    link.Source));
            }

            if (LooksLikeForeignLink(profile.Name, link.Source))
            {
                issues.Add(Error(
                    "link_foreign_program",
                    $"Ссылка ведёт на чужую программу: «{Path.GetFileName(link.Source.TrimEnd('\\'))}». " +
                    "Совпало только родовое слово в названии. Применение пакета увезёт её данные внутрь пакета — уберите ссылку из манифеста.",
                    link.Source));
            }
        }

        foreach (var issue in plan.Issues)
        {
            // Путь занят другим пакетом, а в НАШЕМ пакете под него пусто — значит, это старая
            // заготовка (сборку переделали в другом месте), а не авария. Раньше такая заготовка
            // роняла вердикт обслуживания в «клиентов пускать нельзя», хотя рабочий пакет
            // исправен. Применять её по-прежнему нельзя (это блокирует план), но и ломаным
            // её не зовём: «не применён» + подсказка убрать.
            if (issue.Code == "path_owned_by_other_package" && IsStubFor(profile, issue.Path))
            {
                issues.Add(new PackageVerificationIssue("pending", "package_superseded",
                    $"Путь «{issue.Path}» уже ведёт в другой пакет, а в этом пакете данных под него нет — " +
                    "похоже на старую заготовку. Если рабочий — тот, другой, этот пакет можно убрать (Обслуживание → «Исправить»).",
                    issue.Path));
                continue;
            }

            issues.Add(new PackageVerificationIssue(issue.Severity, issue.Code, issue.Message, issue.Path));
        }

        // Пустой пакет (2026-12-13): ни в пакете, ни на путях Windows нет данных ни под одну
        // ссылку. Живой случай — «DaVinci»: сборку начали, установщик не доехал, остались
        // пустые папки. «Не применён» с кнопкой «Применить» вело в никуда: применение связало
        // бы пустоту с пустотой. Честный итог — пакет надо пересобрать.
        if (IsEmptyPackage(profile))
        {
            issues.Add(new PackageVerificationIssue("pending", "package_empty",
                "В пакете нет данных, а самой программы нет ни в пакете, ни на этом ПК — сборка не закончена. " +
                "Применять нечего: установите программу и пересоберите пакет («Создать пакет» → «Уже установлено»).",
                PathTokens.Expand(profile.PortableRoot, profile)));
        }

        VerifyLinks(profile, issues);
        if (issues.Any(i => i.Code == "link_not_moved") && !issues.Any(i => i.Code == "link_not_applied") && WasReturned(profile))
        {
            issues.Add(Pending("package_returned",
                "Данные этого пакета вернули на C:, программа работает оттуда. Папку пакета можно удалить.",
                PathTokens.Expand(profile.PortableRoot, profile)));
        }

        VerifyRegistry(profile, issues);
        VerifyGamesVisibility(profile, issues);
        VerifyGamePaths(profile, issues);
        VerifyLauncherVersion(profile, issues);

        // Если ссылки ещё не применены, данных в пакете нет — и запускателя там тоже нет.
        // Ругаться на его отсутствие в этом состоянии бессмысленно: он появится после
        // переноса. Ошибкой это становится только для УЖЕ применённого пакета.
        var notApplied = issues.Any(i => i.Severity.Equals("pending", StringComparison.OrdinalIgnoreCase));
        VerifyBatches(profile, issues, notApplied);
        VerifyForeignServicesAndLaunchers(profile, issues);

        return Report(fullPackagePath, manifestPath, profile.Name, issues);
    }

    public static void WriteText(PackageVerificationReport report, TextWriter output)
    {
        var name = report.ProfileName ?? report.PackagePath;
        output.WriteLine(report.State switch
        {
            PackageState.Ok => $"VERIFY OK: {name}",
            PackageState.NotApplied => $"VERIFY OK (НЕ ПРИМЕНЁН НА ЭТОМ ПК): {name}",
            _ => $"VERIFY FAIL: {name}"
        });

        output.WriteLine($"Package:  {report.PackagePath}");
        output.WriteLine($"Manifest: {report.ManifestPath ?? "-"}");

        if (report.Issues.Count == 0)
        {
            output.WriteLine("Проблем не найдено.");
            return;
        }

        if (report.State == PackageState.NotApplied)
        {
            output.WriteLine(
                report.Issues.Any(i => i.Code == "package_superseded")
                    ? "Это старая заготовка: её пути уже ведут в другой, рабочий пакет. Применять не нужно — уберите её («Обслуживание» → «Убрать заготовку»)."
                : report.Issues.Any(i => i.Code == "package_empty")
                    ? "Пакет пустой: в нём нет данных, а программы нет и на этом ПК. Применять нечего — пересоберите его."
                    : "Пакет цел, но на этом ПК ещё не применён — запустите Run.bat или «Сделать всё».");
        }

        foreach (var issue in report.Issues)
        {
            var path = string.IsNullOrWhiteSpace(issue.Path) ? "" : $" [{issue.Path}]";
            output.WriteLine($"{issue.Severity.ToUpperInvariant()}: {issue.Code}: {issue.Message}{path}");
        }
    }

    // Разбор ссылки идёт по ПАРЕ «что на исходном пути ↔ что в пакете». Отдельные проверки
    // («нет данных», «источник не ссылка») по одиночке врали: у не применённого пакета оба
    // условия срабатывают одновременно, хотя ничего не сломано — просто Run.bat ещё не
    // запускали. Ошибкой считаем только то, после чего пакет нельзя раздавать.
    // Последнее, что делали с пакетом на этом ПК, — удачный возврат на C:.
    private static bool WasReturned(AppProfile profile)
    {
        try
        {
            var last = PackageHistory.Read(PathTokens.Expand(profile.PortableRoot, profile)).LastOrDefault(e =>
                e.Operation is HistoryOperations.RestoreFinished or HistoryOperations.ApplyStarted or HistoryOperations.LinkCreated
                && string.Equals(e.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase));
            return last is { Operation: HistoryOperations.RestoreFinished, Note: "успешно" };
        }
        catch
        {
            return false;
        }
    }

    private static void VerifyLinks(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        // AllLinks() = ссылки платформы + ссылки включённых игр (как в движке),
        // иначе вложенные игры платформы не проверялись бы.
        foreach (var link in profile.AllLinks())
        {
            var source = SafeFullPath(PathTokens.Expand(link.Source, profile));
            var target = SafeFullPath(PathTokens.Expand(link.Target, profile));

            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
            {
                issues.Add(Error("link_path_invalid", $"Некорректная ссылка: {link.Name}", link.Source));
                continue;
            }

            // Про самовосстанавливающуюся папку выше уже сказано отдельным предупреждением.
            // Здесь её судьбу не разбираем: junction на ней снесён самим лаунчером, и
            // «не применено» превращало ЗДОРОВЫЙ пакет в вечно недоприменённый — ровно та
            // потеря доверия к проверке, из-за которой когда-то появилось состояние
            // «не применён» вместо «ошибка».
            if (AutoPortableBuilder.IsSelfHealingFolder(link.Source))
            {
                continue;
            }

            // «Данные в пакете» = папка есть И в ней что-то лежит. Пустая папка-цель — это
            // не «всё хорошо»: junction ведёт в пустоту, программа по ссылке ничего не найдёт.
            // Поймано на живой машине этапом 4: C:\Program Files\OpenTTD → пустая папка
            // в пакете, а verify рапортовал VERIFY OK.
            var dataInPackage = HasContent(target);
            var sourceExists = PathExists(source);
            var sourceIsLink = sourceExists && IsReparsePoint(source);

            if (sourceIsLink)
            {
                var resolvedTarget = ResolveLinkTarget(source);
                if (string.IsNullOrWhiteSpace(resolvedTarget))
                {
                    issues.Add(Warning("link_target_unknown", $"Не удалось прочитать target ссылки: {link.Name}", source));
                    continue;
                }

                if (!SamePath(resolvedTarget, target))
                {
                    // Та же причина уже названа строкой про чужой пакет — вторая ошибка
                    // «ведёт не туда» только удваивала счётчик проблем.
                    if (issues.Any(i => i.Code is "path_owned_by_other_package" or "package_superseded" &&
                                        SamePath(i.Path ?? "", source)))
                    {
                        continue;
                    }

                    issues.Add(Error("link_target_mismatch", $"Ссылка ведёт не туда: {link.Name}. Сейчас: {resolvedTarget}", source));
                    continue;
                }

                // Ссылка стоит правильно, но данных в пакете нет — вот это уже настоящая
                // беда: программа пойдёт по ссылке в пустоту.
                // Папки настроек, которые лаунчер наполняет при первом запуске (Majestic, Minecraft),
                // правило кладёт в пакет заранее пустыми — так первая же игра ляжет в пакет. Пустая
                // папка пакета для них — норма, а не «программа не найдёт файлов».
                if (!dataInPackage && Directory.Exists(target) && (AutoPortableBuilder.IsFirstRunFolder(source) || AutoPortableBuilder.IsReplacedFolder(source)))
                {
                    continue;
                }

                if (!dataInPackage)
                {
                    issues.Add(Error("link_target_missing",
                        Directory.Exists(target)
                            ? $"Ссылка ведёт в ПУСТУЮ папку пакета: {link.Name}. Программа не найдёт своих файлов."
                            : $"Ссылка есть, а данных в пакете нет: {link.Name}",
                        target));
                }

                continue;
            }

            // Ссылки на исходном пути нет — разбираемся, где данные.
            if (dataInPackage && sourceExists)
            {
                issues.Add(Pending("link_not_applied",
                    $"Не применено на этом ПК: {link.Name}. Данные есть и в пакете, и на исходном пути — при применении они сольются (при совпадении остаётся более свежий файл, старый — в _Replaced).", source));
            }
            else if (dataInPackage)
            {
                issues.Add(Pending("link_not_applied",
                    $"Не применено на этом ПК: {link.Name}. Данные в пакете, ссылка не создана.", source));
            }
            else if (sourceExists)
            {
                var left = profile.LauncherStamps is { Count: > 0 } && !IsReparsePoint(source) &&
                           AutoPortableBuilder.IsSelfUpdating(source, target);
                issues.Add(left ? Pending(LauncherLeft,
                    $"«{link.Name}» обновился и встал на C: мимо пакета, в пакете его файлов больше нет. " +
                    "Закройте программу и запустите Run.bat (или --apply-package): он заберёт новую версию. Без этого она пропадёт при откате C:.", source)
                    : Pending("link_not_moved",
                    $"Не применено на этом ПК: {link.Name}. Данные ещё на исходном пути, в пакет не перенесены.", source));
            }
            else
            {
                issues.Add(Error("link_data_lost",
                    $"Данных нет нигде: {link.Name}. Ни в пакете, ни на исходном пути.", target));
            }
        }
    }


    // Увидит ли клубный ПК игры, установленные в эту платформу.
    //
    // Проверка смотрит не в манифест, а в САМУ ПЛАТФОРМУ: спрашивает у Ubisoft, EA,
    // Blizzard и Epic их собственные списки установленных игр. Оператор мог поставить
    // новую игру уже после сборки пакета — в манифесте её нет, reg-ветки не захвачены,
    // и на бездисковом клиенте, где C: откатывается, лаунчер её просто не увидит.
    // Раньше это выяснялось в клубе; теперь — на проверке пакета.
    private static void VerifyGamesVisibility(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        try
        {
            foreach (var coverage in GameSync.Analyze(profile))
            {
                if (coverage.VisibleOnClient)
                {
                    continue;
                }

                issues.Add(Warning(
                    "game_not_visible_on_client",
                    $"Игра «{coverage.Game.Name}» {coverage.Verdict}. Захватить — команда --sync-games.",
                    coverage.Game.InstallDir));
            }
        }
        catch
        {
            // сканер платформ — подсказка, а не приговор: его сбой не должен ломать verify
        }
    }

    // Игры пакета, которых уже нет на своём месте (эпик «пакет не протухает»).
    //  • game_path_wrong_drive — папка игры нашлась на другой букве: диск переназвали или пакет
    //    увезли на сервер с другим игровым диском. Чинится --sync-games (переписывает букву).
    //  • game_files_missing — диск на месте, папки нет: игру удалили, а .reg в пакете остался,
    //    и лаунчер на клиенте начнёт качать её заново. Чинится --sync-games --prune.
    //  • game_drive_absent — диска из .reg сейчас нет вовсе: просто сообщаем, ничего не трогаем.
    private static void VerifyGamePaths(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        try
        {
            foreach (var item in GameStalenessCheck.Analyze(profile))
            {
                var path = item.Primary is { } primary ? GameStalenessCheck.Normalize(primary.Path) : null;
                switch (item.State)
                {
                    case GamePathState.WrongDrive:
                        issues.Add(Warning("game_path_wrong_drive",
                            $"Игра «{item.Game.Name}» лежит на {item.NewRoot}, а её регистрация указывает на {GameStalenessCheck.RootOf(path!)}. " +
                            "Лаунчер на клиенте её не найдёт. Переписать букву: --sync-games (оригинал reg сохранится в .portable\\Removed).",
                            path));
                        break;
                    case GamePathState.Missing:
                        issues.Add(Warning("game_files_missing",
                            $"Игры «{item.Game.Name}» нет на диске, а её регистрация в пакете осталась — лаунчер покажет её установленной и начнёт качать заново. " +
                            (item.SafeToPrune
                                ? "Убрать регистрацию: --sync-games --prune."
                                : "Папки библиотеки тоже нет — проверьте, не переименовали ли её; если игру удалили: --sync-games --prune --force."),
                            path));
                        break;
                    case GamePathState.DriveAbsent:
                        issues.Add(Info("game_drive_absent",
                            $"Диска игры «{item.Game.Name}» сейчас нет ({GameStalenessCheck.RootOf(path!)}) — подключите игровой диск.",
                            path));
                        break;
                }
            }
        }
        catch
        {
            // подсказка, а не приговор: сбой разбора reg не должен ломать verify
        }
    }

    // Лаунчер обновился после сборки пакета: новая версия могла завести папку или ветку
    // реестра, которой в пакете нет — на клиенте после отката её не будет. Не ошибка (обычно
    // всё работает), но пакет надо пересмотреть: --diff-package покажет новое, --accept-launcher
    // примет версию.
    private static void VerifyLauncherVersion(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        try
        {
            foreach (var drift in LauncherStamps.FindDrift(profile))
            {
                issues.Add(Warning("launcher_updated",
                    (drift.Downgraded
                        ? $"Версия «{drift.Batch}» ОТКАТИЛАСЬ: пакет собран на {drift.Was}, на диске {drift.Now}. "
                        : $"«{drift.Batch}» обновился после сборки пакета: {drift.Was} → {drift.Now}. ") +
                    "Проверьте, не завёл ли он новых папок (--diff-package), и примите версию: --accept-launcher.",
                    drift.Exe));
            }
        }
        catch
        {
            // версия — подсказка; нечитаемый exe не повод валить проверку
        }
    }

    // Доверие к пакету: то, что Run.bat исполняет под администратором на каждом клиенте.
    //  • registry_forbidden_key — .reg с автозапуском, перехватом exe, политиками (PackageTrust).
    //    Смотрим ВСЕ .reg, которые импортирует Run.bat (глоб), а не только манифест: подложенный
    //    файл в манифест не попадает. Новый Run.bat такой файл не импортирует, старый — да.
    //  • registry_delete_key — в .reg есть «[-HKEY…]» или «"имя"=-»: предупреждение, Run.bat не блокирует.
    //  • package_acl_weak — юзеры клуба могут менять служебные файлы или exe служб (PackageAcl).
    private static void VerifyTrust(AppProfile profile, string fullPackagePath, List<PackageVerificationIssue> issues)
    {
        string portableRoot;
        try
        {
            portableRoot = ConfigStore.ResolvePortableRoot(fullPackagePath);
        }
        catch
        {
            return;
        }

        var files = PackageTrust.RegistryFilesImportedByRunBat(portableRoot)
            .Concat(profile.AllRegistryFiles().Select(entry => SafeFullPath(PathTokens.Expand(entry, profile))))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var hits = PackageTrust.FindForbidden(file);
            if (hits.Count > 0)
            {
                issues.Add(Error(
                    "registry_forbidden_key",
                    $"В reg-файле запрещённая ветка ({string.Join(", ", hits)}): {Path.GetFileName(file)}. " +
                    "Это автозапуск или системная ветка — лаунчеру она не нужна никогда, а подложить её мог кто угодно. " +
                    "Уберите файл: «Обслуживание» → «Исправить» или --clean-package --apply.",
                    file));
            }

            var deletions = PackageTrust.FindDeletions(file);
            if (deletions.Count > 0)
            {
                issues.Add(Warning(
                    "registry_delete_key",
                    $"В reg-файле есть удаление ключей или значений ({deletions.Count}), первое: {deletions[0]} — {Path.GetFileName(file)}. " +
                    "reg export такого не пишет: файл правили руками или подложили, а Run.bat на каждом ПК сотрёт эти ключи. " +
                    "Если удаление не нужно, уберите строки с «[-…]» и «=-» из файла.",
                    file));
            }
        }

        try
        {
            var weak = PackageAcl.FindWeakSpots(portableRoot, profile);
            if (weak.Count > 0)
            {
                var first = weak[0];
                // Человек сам нажал «Открыть обратно»: говорим об этом, но «Починить» не перечит ему.
                issues.Add(PackageWatchState.Load(portableRoot).KeepOpen ? Warning(
                    "package_kept_open",
                    "Пакет открыт на запись обычным пользователям: его открыли вручную («Открыть обратно»). Закрыть снова: --harden-package --apply или «Исправить» в «Обслуживании».",
                    first.Path) : Warning(
                    "package_acl_weak",
                    first.What == PackageAcl.WipedText ? $"Права: {first.What}. Починить: --harden-package --apply или «Исправить» в «Обслуживании»." :
                    $"Обычные пользователи могут менять пакет. Открыто на запись: {first.What} ({first.Who})" +
                    (weak.Count > 1 ? $" и ещё мест: {weak.Count - 1}" : "") +
                    ". Run.bat исполняет это под администратором. Закрыть: --harden-package --apply или «Исправить» в «Обслуживании».",
                    first.Path));
            }
        }
        catch
        {
            // права прочитать не удалось — не выдумываем находку
        }
    }

    private static void VerifyRegistry(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        foreach (var file in profile.AllRegistryFiles())
        {
            var path = SafeFullPath(PathTokens.Expand(file, profile));
            if (!File.Exists(path))
            {
                issues.Add(Error("registry_missing", "Reg-файл из manifest не найден.", path));
                continue;
            }

            // Чужая ветка реестра — то же родовое слово, но опаснее ссылки: Run.bat импортирует
            // ВСЕ .reg пакета глобом при каждом запуске, под админом. Живой случай: в пакете
            // «EA Desktop» лежали 22 чужие ветки из 30 — Telegram, Docker, GitHub, NVIDIA,
            // Remote Desktop Manager и даже меню правой кнопки Рабочего стола Windows
            // (`Classes\DesktopBackground`). Всё это уезжало бы на каждый клубный ПК.
            var key = RegistryKeyOfFile(path);

            // Ветка, которую реестр не даёт открыть на запись, не импортируется НИКОГДА:
            // «reg import» на ней падает с «Ошибка при доступе к реестру» при каждом запуске
            // Run.bat. Держать такой .reg в пакете бессмысленно, а раньше это было немым —
            // Run.bat глушил и вывод, и код возврата.
            //
            // Проверка чисто читающая: попытка открыть ключ с правом записи ничего не меняет.
            // Ловит то, чего правило «чужого имени» поймать не может в принципе: ветка
            // «BDATuner.Components» (COM-модель ТВ-тюнеров Windows) с именем пакета
            // «Battle.net» не роднится вообще, а ужесточать правило нельзя — под него
            // попали бы законные вендорские имена («Uplay» в пакете Ubisoft, «Origin» в EA).
            if (key is not null && IsExistingButReadOnlyKey(key))
            {
                issues.Add(Warning(
                    "registry_not_importable",
                    $"Ветку реестра не восстановить: {key}. Она защищена системой от записи, " +
                    "и «reg import» будет падать при каждом запуске Run.bat. Уберите этот .reg из пакета.",
                    path));
            }

            // Многострочное строковое значение, записанное «reg export», при импорте
            // становится ПУСТЫМ — и это единственный след. Пакеты, собранные до фикса,
            // такие значения содержат; пересборка ветки (--sync-games / повторный захват)
            // перепишет их в hex(1).
            if (RegistryExportFix.HasMultilineStringValue(path))
            {
                issues.Add(Warning(
                    "registry_multiline_value",
                    $"В reg-файле есть значение с переводом строки: {Path.GetFileName(path)}. " +
                    "«reg import» восстановит его ПУСТЫМ и не сообщит об ошибке — перезахватите ветку.",
                    path));
            }

            var foreignOwner = ForeignSoftware.OwnerOfRegistryFile(profile.Name, path);
            if (foreignOwner is not null)
            {
                issues.Add(Error(
                    "registry_foreign_key",
                    $"Ветка реестра другой программы ({foreignOwner}): {key ?? Path.GetFileName(path)}. " +
                    "Run.bat импортирует все .reg пакета под администратором — уберите файл («Обслуживание» → «Исправить» или --clean-package).",
                    path));
            }
            else if (key is not null && LooksLikeForeignRegistryKey(profile.Name, key))
            {
                issues.Add(Error(
                    "registry_foreign_key",
                    $"Ветка реестра чужой программы: {key}. Совпало только родовое слово в названии. " +
                    "Run.bat импортирует все .reg пакета под администратором — уберите файл (--clean-package).",
                    path));
            }
        }
    }

    // Ветка ЕСТЬ в реестре, но открыть её на запись нельзя (владелец TrustedInstaller или
    // жёсткий ACL). Отсутствующая ветка — не проблема: импорт её создаст.
    internal static bool IsExistingButReadOnlyKey(string registryKey)
    {
        var parts = registryKey.TrimEnd('\\').Split('\\', 2);
        if (parts.Length < 2)
        {
            return false;
        }

        var hive = parts[0].ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => Microsoft.Win32.Registry.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => Microsoft.Win32.Registry.CurrentUser,
            "HKEY_CLASSES_ROOT" or "HKCR" => Microsoft.Win32.Registry.ClassesRoot,
            "HKEY_USERS" or "HKU" => Microsoft.Win32.Registry.Users,
            "HKEY_CURRENT_CONFIG" or "HKCC" => Microsoft.Win32.Registry.CurrentConfig,
            _ => null
        };

        if (hive is null)
        {
            return false;
        }

        try
        {
            // Ветки нет — импорт её создаст, претензий нет.
            using var readOnly = hive.OpenSubKey(parts[1], writable: false);
            if (readOnly is null)
            {
                return false;
            }
        }
        catch
        {
            // Не смогли даже прочитать — судить не берёмся, молчим.
            return false;
        }

        try
        {
            using var writable = hive.OpenSubKey(parts[1], writable: true);
            return writable is null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Первая корневая ветка из .reg-файла (файлы reg export — UTF-16 LE с BOM).
    private static string? RegistryKeyOfFile(string regFile)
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
            // нечитаемый файл поймает отдельная проверка целостности
        }

        return null;
    }

    // Ветка чужая, если её ПОСЛЕДНИЙ сегмент роднится с именем пакета только через стоп-слово.
    // Последний сегмент, а не весь путь: у всех веток общие «SOFTWARE», «Microsoft», «Classes».
    internal static bool LooksLikeForeignRegistryKey(string packageName, string registryKey)
    {
        var leaf = registryKey.TrimEnd('\\').Split('\\').LastOrDefault();
        if (string.IsNullOrWhiteSpace(leaf))
        {
            return false;
        }

        // Ветки Uninstall с GUID разбирать бессмысленно — имя ничего не говорит о владельце.
        if (leaf.StartsWith('{') || leaf.Contains("Uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return LooksLikeForeignName(packageName, leaf);
    }

    // Чужие службы в ServicesPreRun.bat и запускатель, указывающий на чужую программу
    // (2026-12-13). Служба регистрируется через sc create на каждом клиентском ПК при каждом
    // запуске — чужой в пакете ей не место. Чужой запускатель автоматически не чиним: без
    // него пакет не стартует вовсе, тут нужна пересборка.
    private static void VerifyForeignServicesAndLaunchers(AppProfile profile, List<PackageVerificationIssue> issues)
    {
        var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
        foreach (var (service, owner) in AutoPortableBuilder.ForeignServices(profile, portableRoot))
        {
            issues.Add(Error(
                "service_foreign",
                $"Служба другой программы ({owner}) в ServicesPreRun.bat: {service.Name}. Она регистрируется на каждом клиентском ПК — уберите («Обслуживание» → «Исправить» или --clean-package).",
                service.BinPath));
        }

        foreach (var batch in profile.AllBatches())
        {
            if (ForeignSoftware.OwnerOfPath(profile.Name, batch.TargetExe) is { } owner)
            {
                issues.Add(Error(
                    "launcher_foreign",
                    $"Запускатель «{batch.Name}» указывает на другую программу ({owner}). Пакет собран не по той папке — пересоберите его по главной папке программы.",
                    batch.TargetExe));
            }
        }
    }

    private static void VerifyBatches(AppProfile profile, List<PackageVerificationIssue> issues, bool notApplied)
    {
        foreach (var batch in profile.AllBatches())
        {
            var batchPath = SafeFullPath(PathTokens.Expand(batch.Path, profile));
            var targetExe = SafeFullPath(PathTokens.Expand(batch.TargetExe, profile));

            if (!File.Exists(batchPath))
            {
                issues.Add(Warning("batch_missing", $"Командный файл ещё не создан: {batch.Name}", batchPath));
            }
            else if (PortableEngine.IsRunBatOutdated(batchPath))
            {
                // Старый батник работает, но без того, что добавили позже: /XJ в robocopy
                // (иначе /MOVE может унести данные соседнего пакета), двух частей для
                // автоподключения, фильтра опасных .reg. ClientUp такие пакеты пропускает.
                issues.Add(Warning("batch_outdated",
                    $"«{batch.Name}» собран старой версией линкера: без защиты robocopy от джанкшнов, без автоподключения при загрузке и фильтра .reg. " +
                    "Пересоберите: «Проверить и починить» (--serve) сделает сам, или --apply-package --mode Batches.",
                    batchPath));
            }
            else if (PortableEngine.RunBatKeepsBuilderPaths(profile, batchPath))
            {
                issues.Add(Warning("batch_user_paths",
                    $"В реестре пакета записана папка {string.Join(", ", PortableEngine.PackageUserFolders(profile))}. На ПК с другим именем пользователя "
                    + "программа или её ссылки могут не найтись. «Починить» научит Run.bat подставлять папку того, кто его запустил.", batchPath));
            }

            // Путь запускателя, который протухнет при следующем обновлении программы.
            // Живой случай: пакет Ubisoft запускал
            // `Ubisoft Game Launcher\patch\13225\UbisoftConnect.exe` — номер патча растёт с
            // каждым апдейтом лаунчера, и Run.bat однажды перестаёт запускать что-либо.
            // Молча: батник есть, ссылки целы, verify зелёный, а игра не стартует.
            var followsVersion = File.Exists(batchPath) && RunBatFollowsVersion(batchPath);
            var current = followsVersion ? VersionFolder.CurrentExe(targetExe) : null;
            if (!string.IsNullOrWhiteSpace(batch.TargetExe) && HasVersionedSegment(batch.TargetExe) && !followsVersion)
            {
                // Старый Run.bat без поиска свежей папки сломается на первом обновлении.
                issues.Add(Warning(
                    "launcher_versioned_path",
                    $"Запускатель «{batch.Name}» указывает на версионную папку — путь сломается после " +
                    "обновления программы. Пересоберите Run.bat (--apply-package --mode Batches): он научится брать свежую версию сам.",
                    batch.TargetExe));
            }

            if (current is not null)
            {
                issues.Add(Info("launcher_version_followed", current.Equals(targetExe, StringComparison.OrdinalIgnoreCase)
                    ? $"Запускатель «{batch.Name}» лежит в версионной папке; Run.bat после обновления сам возьмёт свежую."
                    : $"Программа обновилась — Run.bat запустит свежую версию: {batch.Name}", current));
            }
            else if (!File.Exists(targetExe))
            {
                // До применения exe лежит только в пакете, а batch.TargetExe указывает на
                // путь Windows — искать его там бессмысленно и пугать оператора «ошибкой» тоже.
                var inPackage = FindExeInPackage(profile, targetExe);
                if (inPackage is not null)
                {
                    issues.Add(Pending("launcher_not_applied",
                        $"Запускатель пока только в пакете: {batch.Name}", inPackage));
                }
                else if (notApplied)
                {
                    issues.Add(Pending("launcher_not_applied",
                        $"Запускатель появится после применения пакета: {batch.Name}", targetExe));
                }
                else
                {
                    issues.Add(Error("launcher_missing",
                        $"Запускатель не найден ни на диске, ни в пакете: {batch.Name}", targetExe));
                }
            }
        }
    }

    private static PackageVerificationReport Report(
        string packagePath,
        string? manifestPath,
        string? profileName,
        List<PackageVerificationIssue> issues)
    {
        var success = !issues.Any(issue => issue.Severity.Equals("error", StringComparison.OrdinalIgnoreCase));
        return new PackageVerificationReport(packagePath, manifestPath, profileName, success, issues);
    }

    private static bool PathExists(string path)
    {
        return Directory.Exists(path) || File.Exists(path);
    }

    // У ссылки с этим путём Windows в пакете нет данных — пакет под неё пустой.
    internal static bool IsEmptyPackage(AppProfile profile)
    {
        var links = profile.AllLinks().ToList();
        if (links.Count == 0)
        {
            return false;
        }

        // Файлы, а не записи: пустые подпапки от недоехавшего установщика — не данные.
        if (links.Any(link => HasAnyFile(PathTokens.Expand(link.Target, profile))))
        {
            return false;
        }

        // Главный признак — запускателя нет нигде. Пара конфигов на пути Windows (живой
        // случай: ProgramData\Blackmagic Design\…\config.bin без самого Resolve.exe) пакет
        // рабочим не делает.
        var launchers = profile.AllBatches()
            .Select(batch => batch.TargetExe)
            .Where(exe => !string.IsNullOrWhiteSpace(exe))
            .Select(exe => PathTokens.Expand(exe, profile))
            .ToList();
        if (launchers.Count > 0)
        {
            return !launchers.Any(exe => VersionFolder.CurrentExe(exe) is not null);
        }

        // Запускателя в манифесте нет — судим по данным на путях Windows.
        foreach (var link in links)
        {
            var source = PathTokens.Expand(link.Source, profile);
            try
            {
                if (Directory.Exists(source) &&
                    (new DirectoryInfo(source).Attributes & FileAttributes.ReparsePoint) == 0 &&
                    HasAnyFile(source))
                {
                    return false;
                }
            }
            catch
            {
                return false;   // не можем проверить — не объявляем пустым
            }
        }

        return true;
    }

    private static bool IsStubFor(AppProfile profile, string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        foreach (var link in profile.AllLinks())
        {
            if (SamePath(PathTokens.Expand(link.Source, profile), source))
            {
                return !HasContent(PathTokens.Expand(link.Target, profile));
            }
        }

        return false;
    }

    // Есть ли где-то внутри хоть один файл (по ссылкам не ходим).
    internal static bool HasAnyFile(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            }).Any();
        }
        catch
        {
            return true;   // не смогли заглянуть — не объявляем пустым
        }
    }

    internal static bool HasContent(string path)
    {
        try
        {
            return Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            return false;   // нет доступа — считаем, что данных нет: лучше лишний раз спросить
        }
    }

    private static bool IsReparsePoint(string path)
    {
        return PathExists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    }

    // Верхний уровень системных корней, куда пакеты ставят ссылки.
    internal static IEnumerable<string> OrphanScanRoots()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            local,
            Path.Combine(local, "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\"
        }.Where(r => r.Length > 0 && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    // Ссылки всех сборок пакета (в пакете их может быть несколько) — не сироты.
    internal static List<(string Source, string Target)> FindOrphanLinks(IEnumerable<AppProfile> profiles, string portableRoot)
    {
        var root = Path.GetFullPath(portableRoot).TrimEnd('\\') + "\\";
        var known = profiles.SelectMany(profile => profile.AllLinks()
            .Select(link => { try { return Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\'); } catch { return ""; } }))
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string)>();
        foreach (var scanRoot in OrphanScanRoots())
        {
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(scanRoot).ToList(); }
            catch { continue; }

            foreach (var dir in dirs)
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0 || known.Contains(dir.TrimEnd('\\')))
                    {
                        continue;
                    }

                    var target = ResolveLinkTarget(dir);
                    if (target is null)
                    {
                        continue;
                    }

                    var full = Path.GetFullPath(target).TrimEnd('\\') + "\\";
                    // Ссылка на сам корень пакета — способ его открыть, а не данные программы.
                    // Цель внутри вложенного пакета (у него свой .portable) — не наша сирота.
                    if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        && !full.Equals(root, StringComparison.OrdinalIgnoreCase)
                        && !InsideNestedPackage(full, root))
                    {
                        result.Add((dir, target));
                    }
                }
                catch
                {
                    // недоступная папка — не наша
                }
            }
        }

        return result;
    }

    private static bool InsideNestedPackage(string target, string root)
    {
        var dir = Path.GetDirectoryName(target.TrimEnd('\\'));
        while (!string.IsNullOrEmpty(dir) && (dir.TrimEnd('\\') + "\\").Length > root.Length)
        {
            if (File.Exists(Path.Combine(dir, ConfigStore.PortableDirectoryName, "manifest.json")))
            {
                return true;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return false;
    }

    internal static string? ResolveLinkTarget(string path)
    {
        try
        {
            var info = Directory.Exists(path)
                ? new DirectoryInfo(path) as FileSystemInfo
                : new FileInfo(path);

            var target = info.ResolveLinkTarget(false)?.FullName ?? info.LinkTarget;
            if (string.IsNullOrWhiteSpace(target))
            {
                return null;
            }

            return Path.GetFullPath(target);
        }
        catch
        {
            return null;
        }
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

    // Пути сравниваем ПОСЛЕ разрешения ссылок. Пакет может лежать за промежуточным
    // junction: на рабочем столе ярлык-ссылка «EXBO Launcher» ведёт в настоящую папку
    // PortableApps\EXBO Launcher, и обе строки означают одно и то же место. Сравнение
    // текстом объявляло это «ссылка ведёт не туда» и «путь занят другим пакетом» —
    // ложная тревога на полностью исправном пакете.
    internal static bool SamePath(string left, string right)
    {
        if (string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftReal = PlatformGameScanner.ResolveThroughLinks(left);
        var rightReal = PlatformGameScanner.ResolveThroughLinks(right);
        return string.Equals(Normalize(leftReal), Normalize(rightReal), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        try
        {
            return Path.GetFullPath(path).TrimEnd('\\');
        }
        catch
        {
            return path.TrimEnd('\\');
        }
    }


    // Ссылка на ЧУЖУЮ программу, попавшая в пакет по родовому слову в имени.
    //
    // Живой случай: пакет «EA Desktop» тянул `Roaming\Telegram Desktop`, `Docker Desktop` и
    // `GitHub Desktop` — совпало единственное слово «Desktop». Применение такого пакета
    // увезло бы 2,3 ГБ переписки Telegram внутрь EA, а на клубных машинах — у каждого
    // пользователя. Сборщик это давно не делает (стоп-слова + совпадение целым словом), но
    // ПАКЕТЫ, собранные старыми версиями, лежат на дисках и остаются опасными.
    //
    // Сигнатура точная: имя папки совпадает с именем пакета ТОЛЬКО через стоп-слово.
    // Вендорские папки из спец-правил (Battle.net → «Blizzard Entertainment») не совпадают
    // вовсе и под правило не попадают — ложных срабатываний нет.
    private static bool LooksLikeForeignLink(string packageName, string linkSource)
    {
        var leaf = Path.GetFileName(linkSource.TrimEnd('\\'));
        return !string.IsNullOrWhiteSpace(leaf) && LooksLikeForeignName(packageName, leaf);
    }

    // Есть ли в пути сегмент, который меняется при обновлении программы: «patch\13225»,
    // «app-1.2.3», «2.7.1». Токены вида {portableRoot} пропускаем — это не папки.
    // «version-d584fb6c717a43d9» — так Roblox называет папку каждой сборки плеера; после
    // обновления появляется новая, старая удаляется.
    internal static bool IsHashVersionSegment(string segment)
    {
        return segment.StartsWith("version-", StringComparison.OrdinalIgnoreCase)
               && segment.Length >= 8 + 8
               && segment[8..].All(Uri.IsHexDigit);
    }

    internal static bool HasVersionedSegment(string path)
    {
        foreach (var segment in path.Split('\\', '/'))
        {
            if (segment.Length == 0 || segment.Contains('{') || segment.Contains(':'))
            {
                continue;
            }

            if (segment.Equals("patch", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("patches", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (segment.StartsWith("app-", StringComparison.OrdinalIgnoreCase) &&
                segment.Length > 4 && char.IsDigit(segment[4]))
            {
                return true;
            }

            if (IsHashVersionSegment(segment))
            {
                return true;
            }

            // Чисто числовой сегмент: «13225», «2.7.1». «x64» не подходит — есть буквы.
            if (segment.Any(char.IsDigit) && segment.All(c => char.IsDigit(c) || c == '.'))
            {
                return true;
            }
        }

        return false;
    }

    // Общее правило для ссылок и веток реестра: имя роднится с пакетом ТОЛЬКО через
    // стоп-слово («Desktop», «Connect», «Games»…) — значит, это чужая программа, притянутая
    // старой версией сборщика.
    internal static bool LooksLikeForeignName(string packageName, string candidate)
    {
        if (string.IsNullOrWhiteSpace(packageName) || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        // Сначала — прямое родство имён. Иначе собственная папка пакета попадала под
        // подозрение: у «EA Desktop» слово «EA» короче порога и отбрасывалось, общим
        // оставалось родовое «Desktop», и проверка ругалась на сам EA.
        var compactName = Compact(packageName);
        var compactLeaf = Compact(candidate);
        if (compactName.Length >= 3 && compactLeaf.Length >= 3 &&
            (compactLeaf.Contains(compactName, StringComparison.OrdinalIgnoreCase) ||
             compactName.Contains(compactLeaf, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Сравниваем ТЕМ ЖЕ матчером, что и сборщик: он знает про camelCase. По целым словам
        // не хватало — «TelegramDesktop», «DesktopBackground», «NvApp.DesktopContext» пишутся
        // слитно, и слово «Desktop» в них не находилось, хотя именно оно их и притянуло.
        var words = SplitToWords(packageName);
        var meaningful = words
            .Where(w => !AutoPortableBuilder.TokenStopWords.Contains(w, StringComparer.OrdinalIgnoreCase))
            .ToList();

        // Есть значащее слово пакета — запись своя («Ubisoft» в «Ubisoft Game Launcher»).
        if (meaningful.Any(word => ContainsWordish(candidate, word)))
        {
            return false;
        }

        var generic = words
            .Where(w => AutoPortableBuilder.TokenStopWords.Contains(w, StringComparer.OrdinalIgnoreCase))
            .ToList();

        // Родство ТОЛЬКО через родовое слово — чужая программа.
        // Если не совпало вообще ничего, это не наш случай: так выглядят вендорские папки
        // спец-правил (Battle.net → «Blizzard Entertainment», EA → «Origin»), и трогать их нельзя.
        return generic.Any(word => ContainsWordish(candidate, word));
    }

    // Слово внутри имени с границей С ОБЕИХ сторон, включая camelCase-«горб».
    //
    // Матчер сборщика (`ContainsTokenAtWordStart`) намеренно строг слева: иначе «itch» ловил бы
    // «Twitch» и в пакет уезжали чужие папки. Но для ПОИСКА ЗАРАЗЫ нужна обратная строгость:
    // «TelegramDesktop» и «GitHubDesktop» пишутся слитно, и без разбора горба слева они
    // проскакивали мимо проверки — а притянуло их именно слово «Desktop».
    private static bool ContainsWordish(string value, string word)
    {
        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(word))
        {
            return false;
        }

        var index = value.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            if (IsBoundaryBefore(value, index) && IsBoundaryAfter(value, index + word.Length))
            {
                return true;
            }

            index = value.IndexOf(word, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsBoundaryBefore(string value, int index)
    {
        if (index == 0)
        {
            return true;
        }

        var previous = value[index - 1];
        if (!char.IsLetter(previous))
        {
            return true;
        }

        // «Telegram|Desktop»: строчная перед заглавной — тоже граница слова.
        return char.IsLower(previous) && char.IsUpper(value[index]);
    }

    private static bool IsBoundaryAfter(string value, int index)
    {
        if (index >= value.Length)
        {
            return true;
        }

        var next = value[index];
        if (!char.IsLetter(next))
        {
            return true;
        }

        return char.IsUpper(next) && char.IsLower(value[index - 1]);
    }


    private static string Compact(string value)
    {
        return System.Text.RegularExpressions.Regex.Replace(value, @"[^\p{L}\p{Nd}]+", "");
    }

    private static List<string> SplitToWords(string value)
    {
        return System.Text.RegularExpressions.Regex
            .Matches(value, @"[\p{L}\p{Nd}]+")
            .Select(m => m.Value)
            .Where(w => w.Length >= 3)
            .ToList();
    }

    private static PackageVerificationIssue Error(string code, string message, string? path = null)
    {
        return new PackageVerificationIssue("error", code, message, path);
    }

    private static PackageVerificationIssue Warning(string code, string message, string? path = null)
    {
        return new PackageVerificationIssue("warning", code, message, path);
    }

    // «Ещё не сделано», а не «сломано»: ожидаемое состояние пакета до первого применения.
    // Справка: не проблема, просто знать. Состояние пакета не портит.
    private static PackageVerificationIssue Info(string code, string message, string? path = null)
    {
        return new PackageVerificationIssue("info", code, message, path);
    }

    internal const string LauncherLeft = "launcher_left_package";

    private static PackageVerificationIssue Pending(string code, string message, string? path = null)
    {
        return new PackageVerificationIssue("pending", code, message, path);
    }

    // Тот же exe, но внутри пакета: ищем по имени файла в корне пакета.
    internal static bool RunBatFollowsVersion(string batchPath)
    {
        try
        {
            return File.ReadAllText(batchPath).Contains($"\n{PortableEngine.VersionRoutine}\r\n", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? FindExeInPackage(AppProfile profile, string targetExe)
    {
        try
        {
            var portableRoot = SafeFullPath(PathTokens.Expand(profile.PortableRoot, profile));
            if (!Directory.Exists(portableRoot))
            {
                return null;
            }

            var name = Path.GetFileName(targetExe);
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            return Directory.EnumerateFiles(portableRoot, name, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}

using System.IO.Compression;
using System.Text.Json;

namespace ClubPortableLinker;

public static partial class Cli
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var code = RunCommand(args, output, error);
        MarkAfterChange(args);
        return code;
    }

    // Команда могла подключить пакет, вернуть его на C: или починить: прежняя отметка в библиотеке
    // после этого врёт («Готов» у пакета, которого на C: уже нет). Перепроверяем и отмечаем заново.
    private static void MarkAfterChange(string[] args)
    {
        string[] changing = ["--apply", "--apply-package", "--reseal", "--sync-games"];
        if (!args.Any(a => changing.Contains(a, StringComparer.OrdinalIgnoreCase)) || args.Contains("--plan", StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (ValueAfter(args, "--package") is not { } folder || !Directory.Exists(folder)) return;
            var root = ConfigStore.ResolvePortableRoot(folder);
            LinkerSettings.MarkChecked(root, PackageVerifier.Verify(root));
        }
        catch
        {
            // отметка — удобство окна, код команды от неё не зависит
        }
    }

    private static int RunCommand(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Any(IsHelp))
            {
                PrintHelp(output);
                return 0;
            }

            // Опечатка в флаге раньше проглатывалась молча. Самое опасное: `--saf`
            // вместо `--safe` тихо НЕ включал SafeMode, и junction (mklink /J)
            // ставились на живой системе под админом. Теперь любой неизвестный
            // «--флаг» — явная ошибка (значения путей/имён с «--» не начинаются).
            ValidateKnownFlags(args);

            // Фоновое слежение не должно влезть посреди этой команды (сборка, репетиция отката).
            using var work = args.Contains("--watch", StringComparer.OrdinalIgnoreCase) ? null : MachineGate.HoldWork();

            // Вердикт режима ДО сборки: нужен ли линкер лаунчеру и какой режим (none/reg/full).
            // Ничего не меняет на ПК — только читает рецепты, каталог и где лежит папка.
            // Мастер «портировать программу»: один вход — и дальше сам (Cli.Port.cs).
            if (args.Contains("--port", StringComparer.OrdinalIgnoreCase))
            {
                return RunPort(args, output);
            }

            if (args.Contains("--decide", StringComparer.OrdinalIgnoreCase))
            {
                return RunDecide(args, output);
            }

            // Проверка лаунчера живым откатом: режим по опыту, а не по записи (Cli.Check.cs).
            if (args.Contains("--check-launcher", StringComparer.OrdinalIgnoreCase))
            {
                return RunCheckLauncher(args, output);
            }

            // Незнакомая программа: разведка, выученная схема игр (Cli.Footprint.cs).
            if (args.Contains("--footprint", StringComparer.OrdinalIgnoreCase))
            {
                return RunFootprint(args, output);
            }

            if (args.Contains("--learn-games", StringComparer.OrdinalIgnoreCase))
            {
                return RunLearnGames(args, output);
            }

            if (args.Contains("--auto-folder", StringComparer.OrdinalIgnoreCase))
            {
                var sourceFolder = ValueAfter(args, "--source")
                    ?? throw new InvalidOperationException("Не указан --source для --auto-folder.");
                var destinationFolder = ValueAfter(args, "--destination")
                    ?? throw new InvalidOperationException("Не указан --destination для --auto-folder.");
                var name = ValueAfter(args, "--name") ?? new DirectoryInfo(sourceFolder).Name;

                // --plan/--safe/--no-links/--mode раньше на этой ветке МОЛЧА игнорировались
                // (проходили whitelist, но не доходили до движка): оператор просил dry-run или
                // «без ссылок», а данные реально переезжали и junction ставились под админом.
                // Теперь ветка уважает их так же, как --apply-package.
                var autoMode = ParseMode(args);
                if (args.Contains("--safe", StringComparer.OrdinalIgnoreCase) ||
                    args.Contains("--no-links", StringComparer.OrdinalIgnoreCase))
                {
                    autoMode = OperationMode.SafeMode;
                }

                var autoApply = !args.Contains("--no-apply", StringComparer.OrdinalIgnoreCase)
                    && !args.Contains("--plan", StringComparer.OrdinalIgnoreCase);

                // Вердикт режима перед сборкой. Только точное совпадение имени с каталогом/рецептом:
                // подстрока «VLC» или «App» не должна приписать программе чужой режим. По умолчанию
                // только предупреждаем (пересборка уже собранных пакетов и автотест живут как раньше);
                // --strict не даёт собрать пакет, которому вердикт говорит «не нужен».
                if (DecideForBuild(name, sourceFolder, args, output) is { Effective: LauncherMode.None } noneVerdict &&
                    args.Contains("--strict", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine($"Сборка остановлена (--strict): «{noneVerdict.Name}» пакет не нужен. Уберите --strict, если всё же нужен полный.");
                    return 2;
                }

                AutoPortableBuilder.BuildFromInstalledFolder(new AutoBuildRequest
                {
                    MainFolder = sourceFolder,
                    PortableRoot = destinationFolder,
                    AppName = name,
                    ApplyAfterBuild = autoApply,
                    ApplyMode = autoMode
                }, output.WriteLine);
                return 0;
            }

            if (args.Contains("--apply-package", StringComparer.OrdinalIgnoreCase))
            {
                var packageFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --apply-package.");
                var packageConfig = ConfigStore.Load(packageFolder);
                var packageProfile = ResolveProfile(args, packageConfig);

                // Целостность пакета: манифест и .reg должны совпадать с тем, что было при
                // сборке. Ловит обрезанный ZIP / прерванное копирование / подложенный .reg
                // (Run.bat импортирует папку глобом, т.е. чужой .reg выполнится под админом).
                var integrityProblems = PackageIntegrity.Verify(
                    ConfigStore.ResolvePortableRoot(packageFolder), output.WriteLine);
                if (integrityProblems.Count > 0)
                {
                    output.WriteLine("ЦЕЛОСТНОСТЬ ПАКЕТА НАРУШЕНА:");
                    foreach (var problem in integrityProblems)
                    {
                        output.WriteLine("  " + problem);
                    }

                    if (!args.Contains("--force", StringComparer.OrdinalIgnoreCase))
                    {
                        output.WriteLine("Применение отменено. Перекопируйте пакет заново либо добавьте --force, если менялось осознанно.");
                        return 2;
                    }

                    output.WriteLine("--force: применяю несмотря на расхождения.");
                }

                var packageMode = ParseMode(args);
                if (args.Contains("--safe", StringComparer.OrdinalIgnoreCase) ||
                    args.Contains("--no-links", StringComparer.OrdinalIgnoreCase))
                {
                    packageMode = OperationMode.SafeMode;
                }

                // --plan числится в KnownFlags и раньше молча игнорировался здесь:
                // оператор ждал dry-run, а ссылки/reg применялись на живую систему.
                var packageApply = !args.Contains("--plan", StringComparer.OrdinalIgnoreCase);
                var packageResult = PortableEngine.Execute(packageProfile, new ExecutionOptions(packageApply, packageMode), output.WriteLine);
                return packageResult.Success ? 0 : 2;
            }

            // Убрать из пакета чужие программы, притянутые старой версией по родовому слову.
            // По умолчанию — только показать; реальная чистка требует --apply.
            if (args.Contains("--clean-package", StringComparer.OrdinalIgnoreCase))
            {
                var cleanFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --clean-package.");
                var cleanApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var cleanResult = PackageCleaner.Clean(cleanFolder, cleanApply, output.WriteLine);
                // Код 2 при находках без --apply: скрипт обслуживания видит, что пакет грязный.
                return cleanResult.Total > 0 && !cleanApply ? 2 : 0;
            }

            // Автоподключение пакетов при загрузке клиента (ClientUp): задача планировщика от
            // SYSTEM делает машинную часть каждого пакета до входа юзера — лаунчер, запущенный
            // с ярлыка игры или по протоколу, находит свои данные и без Run.bat.
            if (args.Contains("--client-up-install", StringComparer.OrdinalIgnoreCase))
            {
                var upRoots = (ValueAfter(args, "--roots") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
                var upPackages = PackageCatalog.Find(PackageCatalog.OperatorRoots(LinkerSettings.Load(), upRoots));
                return ClientUp.Install(upPackages, output.WriteLine) ? 0 : 2;
            }

            if (args.Contains("--client-up-remove", StringComparer.OrdinalIgnoreCase))
            {
                return ClientUp.Remove(output.WriteLine) ? 0 : 2;
            }

            if (args.Contains("--shortcuts", StringComparer.OrdinalIgnoreCase))
            {
                var lnkRoots = (ValueAfter(args, "--roots") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
                return PackageOps.CreateDesktopShortcuts(PackageCatalog.Find(PackageCatalog.OperatorRoots(LinkerSettings.Load(), lnkRoots)), output.WriteLine) ? 0 : 2;
            }

            if (args.Contains("--watch-install", StringComparer.OrdinalIgnoreCase))
            {
                return WatchTask.Install(output.WriteLine) ? 0 : 2;
            }

            if (args.Contains("--watch-remove", StringComparer.OrdinalIgnoreCase))
            {
                return WatchTask.Remove(output.WriteLine) ? 0 : 2;
            }

            // Программа после закрытия пакета ругается на запись — вернуть права как были.
            if (args.Contains("--unharden-package", StringComparer.OrdinalIgnoreCase))
            {
                var openFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --unharden-package.");
                return PackageAcl.Reopen(ConfigStore.ResolvePortableRoot(openFolder), output.WriteLine) ? 0 : 2;
            }

            // Закрыть пакет от записи юзерами клуба: служебные файлы, .reg, скрипты запуска и
            // папки exe служб — только чтение; данные программы — как были (PackageAcl).
            if (args.Contains("--harden-package", StringComparer.OrdinalIgnoreCase))
            {
                var hardenFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --harden-package.");
                var hardenRoot = ConfigStore.ResolvePortableRoot(hardenFolder);
                var hardenProfile = ConfigStore.Load(hardenRoot).Profiles[0];
                var weak = PackageAcl.FindWeakSpots(hardenRoot, hardenProfile);
                foreach (var spot in weak)
                {
                    output.WriteLine($"  ОТКРЫТО НА ЗАПИСЬ: {spot.What} — {spot.Path} ({spot.Who})");
                }

                if (weak.Count == 0)
                {
                    output.WriteLine("Пакет закрыт: юзеры не могут менять служебные файлы и папки служб.");
                    return 0;
                }

                if (!args.Contains("--apply", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine($"Открытых мест: {weak.Count}. Это ПЛАН, ничего не изменено — добавьте --apply.");
                    return 2;
                }

                return PackageAcl.Harden(hardenRoot, hardenProfile, output.WriteLine) ? 0 : 2;
            }

            // Портабл ЛЮБОЙ игры, включая не принадлежащую платформе (репак, сборка,
            // просто скопированная папка). Сама игра остаётся на игровом диске, в пакет
            // едут её данные с системного: сейвы, конфиги, ветки реестра.
            if (args.Contains("--portable-game", StringComparer.OrdinalIgnoreCase))
            {
                var gameFolder = ValueAfter(args, "--source")
                    ?? throw new InvalidOperationException("Не указан --source (папка игры) для --portable-game.");
                var gameDestination = ValueAfter(args, "--destination")
                    ?? throw new InvalidOperationException("Не указан --destination (куда собрать пакет) для --portable-game.");
                var gameName = ValueAfter(args, "--name") ?? new DirectoryInfo(gameFolder).Name;
                var gameApply = !args.Contains("--no-apply", StringComparer.OrdinalIgnoreCase)
                    && !args.Contains("--plan", StringComparer.OrdinalIgnoreCase);

                // Сразу говорим оператору, что это за игра: от платформы зависит, нужны ли
                // ей записи в реестре, чтобы лаунчер увидел её после отката образа.
                var identified = DiskGameScanner.Identify(Path.GetFullPath(gameFolder));
                if (identified is not null && !identified.Standalone)
                {
                    output.WriteLine($"Игра опознана: {identified.Platform} — {identified.Name} ({identified.Evidence})");
                }
                else
                {
                    output.WriteLine("Платформа не опознана — собираю как самостоятельную игру.");
                }

                var built = AutoPortableBuilder.BuildPortableGame(new GameBuildRequest
                {
                    GameFolder = gameFolder,
                    PortableRoot = gameDestination,
                    GameName = gameName,
                    ApplyAfterBuild = gameApply,
                    Platform = identified?.Standalone == false ? identified.Platform : null
                }, output.WriteLine);

                // Игра платформы: заодно чиним её видимость. Иначе пакет соберётся, а
                // лаунчер по-прежнему не будет знать, что игра установлена.
                if (gameApply && identified is not null && !identified.Standalone && identified.RegistryPlan.Count > 0)
                {
                    output.WriteLine("");
                    output.WriteLine("Проверяю, видит ли платформа эту игру:");
                    GameRegistrar.Register(built.Profile, [identified], apply: true, output.WriteLine);
                    ConfigStore.SavePackage(built.PackageFolder, ConfigStore.Load(built.PackageFolder));
                    PackageIntegrity.Write(built.PackageFolder, output.WriteLine);
                }

                output.WriteLine("");
                output.WriteLine($"Пакет игры готов: {built.PackageFolder}");
                return 0;
            }

            // Прописать игры обратно в платформу: файлы на игровом диске есть, а записи о
            // них нет — лаунчер показывает пустую библиотеку. Ищем игры НА ДИСКЕ по их
            // собственным файлам и восстанавливаем ветки реестра.
            if (args.Contains("--register-games", StringComparer.OrdinalIgnoreCase))
            {
                // Без пакета — только лаунчеры, которые помнят игры в своём файле (Wargaming, Lesta).
                var fileLauncher = args.Contains("--launcher", StringComparer.OrdinalIgnoreCase) ? FileLauncher(args) : null;
                var regPackage = ValueAfter(args, "--package");
                if (regPackage is null && fileLauncher is null)
                {
                    throw new InvalidOperationException("Не указан --package для --register-games (или --launcher lesta|wargaming, если пакета нет).");
                }

                var regApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var roots = SplitRoots(ValueAfter(args, "--roots")) ?? DefaultGameRoots();

                var regConfig = regPackage is null ? null : ConfigStore.Load(regPackage);
                var regProfile = regConfig is null
                    ? new AppProfile { Name = fileLauncher!.Name, PortableRoot = AppContext.BaseDirectory }
                    : ResolveProfile(args, regConfig);

                output.WriteLine($"Ищу игры на диске: {string.Join("; ", roots)}");
                var discovered = DiskGameScanner.Scan(roots, output.WriteLine);
                if (fileLauncher is not null)
                {
                    discovered = discovered.Where(g => fileLauncher.Id.Equals(g.RecipeId, StringComparison.OrdinalIgnoreCase)).ToList();
                }

                if (discovered.Count == 0)
                {
                    output.WriteLine("Игр не найдено. Укажите папки через --roots.");
                    return 0;
                }

                // Номер установки, указанный руками. Осмыслен только когда игра одна:
                // иначе непонятно, которой из них он принадлежит, а промах здесь означает
                // ветку-призрак в лаунчере.
                var manualId = ValueAfter(args, "--game-id");
                if (manualId is not null)
                {
                    var needId = discovered.Where(g => g.GameId is null && !g.Standalone).ToList();
                    if (needId.Count != 1)
                    {
                        throw new InvalidOperationException(
                            $"--game-id можно указать, только когда номера ждёт РОВНО одна игра (сейчас: {needId.Count}). " +
                            "Сузьте поиск через --roots до папки нужной игры.");
                    }

                    discovered = discovered
                        .Select(g => ReferenceEquals(g, needId[0]) ? WithManualId(g, manualId) : g)
                        .ToList();
                    output.WriteLine($"Номер установки задан вручную: {needId[0].Name} -> {manualId}");
                }

                output.WriteLine("");
                output.WriteLine($"Найдено игр: {discovered.Count}. Проверяю, видит ли их платформа.");
                var registration = GameRegistrar.Register(regProfile, discovered, regApply, output.WriteLine);

                output.WriteLine("");
                output.WriteLine($"Прописано: {registration.Registered}, уже видны: {registration.AlreadyVisible}, " +
                                 $"без платформы: {registration.Unknown}, ошибок: {registration.Failed}");

                if (regApply && registration.Registered > 0 && regConfig is not null)
                {
                    var regRoot = ConfigStore.ResolvePortableRoot(regPackage!);
                    // Манифест и целостность обязаны догнать реальность: без этого пакет
                    // приедет в клуб без новых .reg, и после отката образа всё повторится.
                    ConfigStore.SavePackage(regRoot, regConfig);
                    PortableEngine.Execute(regProfile, new ExecutionOptions(true, OperationMode.Batches), output.WriteLine);
                    PackageIntegrity.Write(regRoot, output.WriteLine);
                    output.WriteLine("Записи добавлены в пакет, Run.bat пересобран — на клиенте игры восстановятся сами.");
                }
                else if (!regApply && registration.Registered > 0)
                {
                    output.WriteLine("Это ПЛАН. Чтобы прописать — добавьте --apply.");
                }

                return registration.Failed > 0 ? 2 : registration.Registered > 0 && !regApply ? 2 : 0;
            }

            // Лёгкий пакет: лаунчер в образе C:, на игровом диске только Run.bat, который вписывает
            // ему найденные игры и запускает. Ссылок и .reg нет.
            if (args.Contains("--light-package", StringComparer.OrdinalIgnoreCase))
            {
                var light = GameFileWriter.BuildLightPackage(
                    FileLauncher(args),
                    ValueAfter(args, "--destination") ?? throw new InvalidOperationException("Не указан --destination (куда собрать пакет) для --light-package."),
                    ValueAfter(args, "--source"),
                    !args.Contains("--no-apply", StringComparer.OrdinalIgnoreCase),
                    output.WriteLine);
                output.WriteLine("");
                output.WriteLine($"Лёгкий пакет готов: {light.PackageFolder}");
                output.WriteLine("Запускайте лаунчер через его Run.bat. Проверка: --rollback-drill --package \"" + light.PackageFolder + "\" --clean-pc --apply");
                return 0;
            }

            // Репетиция отката образа C:. Единственный способ проверить самолечение Run.bat,
            // не имея под рукой бездискового клиента: ссылки и ветки пакета сносятся здесь,
            // затем Run.bat обязан вернуть всё на место. Без --apply — только план.
            if (args.Contains("--rollback-drill", StringComparer.OrdinalIgnoreCase))
            {
                var drillFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --rollback-drill.");
                var drillApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var stopAfter = !args.Contains("--no-stop", StringComparer.OrdinalIgnoreCase);
                var waitText = ValueAfter(args, "--wait");
                var drillOptions = new DrillOptions
                {
                    CleanPc = args.Contains("--clean-pc", StringComparer.OrdinalIgnoreCase),
                    RegSnapshotPath = ValueAfter(args, "--snapshot"),
                    LaunchTimeoutSeconds = int.TryParse(waitText, out var waitSeconds) && waitSeconds > 0 ? waitSeconds : 90
                };
                // Ctrl+C — та же отмена, что кнопкой в окне: оборванная командой репетиция
                // оставила бы C: без ссылок и веток.
                using var stop = new CancellationTokenSource();
                ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
                Console.CancelKeyPress += onCancel;
                try
                {
                    var drill = RollbackDrill.Run(drillFolder, drillApply, stopAfter, output.WriteLine, drillOptions with { Cancel = stop.Token });
                    return drill.Success ? 0 : 2;
                }
                finally
                {
                    Console.CancelKeyPress -= onCancel;
                }
            }

            // Переложить пакет в новую раскладку (Data\<путь как на C:>) и применить заново.
            // Без --apply только показывает, что куда переедет; код 2 = есть что перекладывать.
            if (args.Contains("--relayout", StringComparer.OrdinalIgnoreCase))
            {
                var layoutFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --relayout.");
                var layoutApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                if (!layoutApply)
                {
                    var moved = PackageLayout.Migrate(ConfigStore.ResolvePortableRoot(layoutFolder), apply: false, output.WriteLine);
                    return moved > 0 ? 2 : 0;
                }

                var force = args.Contains("--force", StringComparer.OrdinalIgnoreCase);
                return PackageLayout.MigrateAndApply(layoutFolder, force, output.WriteLine) ? 0 : 2;
            }

            // Ссылки в пакет, которых нет в манифесте (хвосты прежней сборки): живые — в манифест,
            // мёртвые — снять. Без --apply только показывает; код 2 = есть что делать.
            if (args.Contains("--adopt-orphans", StringComparer.OrdinalIgnoreCase))
            {
                var orphanFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --adopt-orphans.");
                return OrphanLinks.Adopt(orphanFolder, args.Contains("--apply", StringComparer.OrdinalIgnoreCase), output.WriteLine) == 2 ? 2 : 0;
            }

            // Кнопка «Починить» из окна: без --apply показывает, что вылечит; код 2 = осталось что чинить.
            // Чужую папку из пакета сама не выселяет: на C: её может стереть откат.
            if (args.Contains("--fix-package", StringComparer.OrdinalIgnoreCase))
            {
                var fixFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --fix-package.");
                var fixRoot = ConfigStore.ResolvePortableRoot(fixFolder);
                var found = PackageVerifier.Verify(fixRoot);
                if (found.Issues.Any(i => i.Code == "integrity_mismatch"))
                {
                    output.WriteLine("Файлы пакета меняли мимо линкера. Сначала проверь их и подтверди (--reseal), потом чини.");
                    return 2;
                }

                var fixable = found.Issues.Where(i => PackageSelfFix.CanFix(i.Code)).ToList();
                foreach (var issue in fixable)
                {
                    output.WriteLine($"  {issue.Code}: {issue.Message}");
                }

                foreach (var line in PackageSelfFix.ProtocolPreview(fixRoot))
                {
                    output.WriteLine("  добавлю " + line);
                }

                if (fixable.Count == 0)
                {
                    var rest = found.Issues.Where(i => i.Severity is "error" or "warning").ToList();
                    output.WriteLine(rest.Count == 0 ? "Чинить нечего." : "Сам починить это не могу:");
                    foreach (var issue in rest)
                    {
                        output.WriteLine($"  {issue.Code}: {issue.Message}");
                    }

                    return found.HasErrors ? 2 : 0;
                }

                if (!args.Contains("--apply", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine("Это просмотр. Починить: добавь --apply.");
                    return 2;
                }

                foreach (var fix in PackageSelfFix.FixVerify(new SelfFixContext(fixRoot, "", null), found, output.WriteLine))
                {
                    output.WriteLine("Починил: " + fix);
                }

                var left = PackageVerifier.Verify(fixRoot).Issues
                    .Where(i => PackageSelfFix.CanFix(i.Code) || i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)).ToList();
                output.WriteLine(left.Count == 0 ? "Готово, находок больше нет." : "Осталось: " + string.Join(", ", left.Select(i => i.Code).Distinct()));
                return left.Count == 0 ? 0 : 2;
            }

            // Починить запускатели, указывающие в версионную папку (patch\13225, 1.2.3).
            // Без --apply только показывает; код 2 = есть что чинить.
            if (args.Contains("--refresh-launcher", StringComparer.OrdinalIgnoreCase))
            {
                var refreshFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --refresh-launcher.");
                var refreshApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var fixedLaunchers = PackageCleaner.RefreshLaunchers(refreshFolder, refreshApply, output.WriteLine);
                return fixedLaunchers > 0 && !refreshApply ? 2 : 0;
            }

            // Проверка ДОСТАТОЧНОСТИ: заведётся ли пакет на чистой машине.
            // Код 2 = не заведётся, чего-то не хватает в образе.
            if (args.Contains("--audit-ready", StringComparer.OrdinalIgnoreCase))
            {
                var auditFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --audit-ready.");
                var report = ReadinessAudit.Inspect(auditFolder, output.WriteLine);
                return ReadinessAudit.Print(report, output.WriteLine);
            }

            // Показать профили-файлы: что подхватилось из папки profiles рядом с exe.
            if (args.Contains("--profiles", StringComparer.OrdinalIgnoreCase))
            {
                output.WriteLine($"Папка профилей: {ExternalProfileStore.RootPath}");
                var external = ExternalProfileStore.Load(output.WriteLine);
                if (external.Count == 0)
                {
                    output.WriteLine("Профилей-файлов нет. Заготовку можно выгрузить из готового пакета:");
                    output.WriteLine(@"  ClubPortableLinker.exe --export-profile --package ""D:\Programs\MyApp""");
                    return 0;
                }

                foreach (var item in external)
                {
                    output.WriteLine($"  {item.Name} ({Path.GetFileName(item.SourceFile)})");
                    output.WriteLine($"    маркеров: {item.DetectPaths.Count}, папок: {item.Folders.Count}, веток реестра: {item.RegistryKeys.Count}" +
                        (string.IsNullOrWhiteSpace(item.LauncherExe) ? "" : $", запуск: {Path.GetFileName(item.LauncherExe)}"));
                }

                return 0;
            }

            // Рецепты лаунчеров: что вшито, что перекрыл оператор, что отклонено и почему.
            // Код 2 — есть отклонённые файлы (опечатка или опасный ключ реестра).
            if (args.Contains("--check-recipes", StringComparer.OrdinalIgnoreCase))
            {
                output.WriteLine($"Рецепты оператора: {RecipeStore.OperatorRoot}");
                var problems = new List<string>();
                var recipes = RecipeStore.Load(problems.Add);
                foreach (var recipe in recipes)
                {
                    var source = recipe.BuiltIn ? "встроен" : Path.GetFileName(recipe.SourceFile);
                    var verified = recipe.Verified?.Mode is { Length: > 0 } ? "проверен на откате" : "не проверен на откате";
                    output.WriteLine($"  {recipe.Id,-12} {recipe.Name} — режим {recipe.Mode} ({verified}), {source}");
                }

                foreach (var problem in problems)
                {
                    output.WriteLine("  ! " + problem);
                }

                var rejected = problems.Count(p => p.Contains("пропущен", StringComparison.Ordinal));
                output.WriteLine(rejected == 0 ? $"Рецептов: {recipes.Count}, все годны." : $"Рецептов: {recipes.Count}, отклонено файлов: {rejected}.");
                return rejected == 0 ? 0 : 2;
            }

            // Выгрузить заготовку профиля из собранного пакета — чтобы править файлом, а не кодом.
            if (args.Contains("--export-profile", StringComparer.OrdinalIgnoreCase))
            {
                var exportFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --export-profile.");
                AutoPortableBuilder.ExportProfileTemplate(exportFolder, output.WriteLine);
                return 0;
            }

            // Переприменить правила особого профиля к собранному пакету (BlueStacks, Arizona…).
            // Без --apply только показывает; код 2 = есть что обновить.
            if (args.Contains("--refresh-profile", StringComparer.OrdinalIgnoreCase))
            {
                var profileFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --refresh-profile.");
                var profileApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var updated = AutoPortableBuilder.RefreshProfileRules(profileFolder, profileApply, output.WriteLine);

                // Код 2 у обслуживающих команд значит «требуется внимание оператора»: либо
                // есть что обновить (показ плана), либо Run.bat пересобрать не удалось.
                return updated == 2 || (updated > 0 && !profileApply) ? 2 : 0;
            }

            if (args.Contains("--diff-package", StringComparer.OrdinalIgnoreCase))
            {
                var diffFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --diff-package.");
                // Код 2, если нашлись новые папки: для скриптов «пакет протух, пересобери».
                var newFolders = AutoPortableBuilder.DiffPackage(diffFolder, ValueAfter(args, "--profile"), output.WriteLine);
                return newFolders > 0 ? 2 : 0;
            }

            if (args.Contains("--restore-package", StringComparer.OrdinalIgnoreCase))
            {
                var restoreFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --restore-package.");
                var restoreConfig = ConfigStore.Load(restoreFolder);
                var restoreProfile = ResolveProfile(args, restoreConfig);
                // Возврат данных ПЕРЕМЕЩАЕТ файлы обратно, поэтому по умолчанию — только план.
                // Реальный откат — явным --apply (как и просит здравый смысл для необратимого).
                var restoreApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
                var restoreResult = PortableEngine.Restore(restoreProfile, restoreApply, output.WriteLine);
                return restoreResult.Success ? 0 : 2;
            }

            if (args.Contains("--history", StringComparer.OrdinalIgnoreCase))
            {
                var historyFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --history.");
                return PrintHistory(historyFolder, args, output);
            }

            // Перепечатать контроль целостности пакета.
            //
            // Целостность считается при сборке и после захвата игр, но пакет иногда правят
            // руками: убирают мёртвую ссылку, дописывают свой .reg. После этого verify
            // справедливо кричит «файл изменился», и починить это было нечем — приходилось
            // пересобирать пакет целиком. Теперь есть отдельная команда.
            if (args.Contains("--reseal", StringComparer.OrdinalIgnoreCase))
            {
                var sealPackage = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --reseal.");
                var sealConfig = ConfigStore.Load(sealPackage);
                var sealProfile = ResolveProfile(args, sealConfig);
                var sealRoot = PathTokens.Expand(sealProfile.PortableRoot, sealProfile);

                PackageIntegrity.Write(sealRoot, output.WriteLine);
                output.WriteLine("Контроль целостности пересчитан. Проверьте пакет: --verify-package.");
                return 0;
            }

            // Ежедневное обслуживание сервера одной командой: обойти все пакеты, проверить,
            // забрать реестр новых игр, пересобрать батники и сказать, что клиенты не увидят.
            // --watch — то же самое, но быстро и молча: это фоновый обход по расписанию.
            if (args.Contains("--serve", StringComparer.OrdinalIgnoreCase) || args.Contains("--watch", StringComparer.OrdinalIgnoreCase))
            {
                var extraRoots = new List<string>();
                var rootValue = ValueAfter(args, "--roots");
                if (!string.IsNullOrWhiteSpace(rootValue))
                {
                    extraRoots.AddRange(rootValue.Split(';', StringSplitOptions.RemoveEmptyEntries));
                }

                // Если «--package» написан, но значение съедено следующим флагом, нельзя
                // молча расширять область до всех дисков: оператор просил один пакет, а
                // получил бы захват реестра и пересборку Run.bat во всех сразу.
                var askedSingle = args.Contains("--package", StringComparer.OrdinalIgnoreCase);
                var single = ValueAfter(args, "--package");
                if (askedSingle && string.IsNullOrWhiteSpace(single))
                {
                    throw new InvalidOperationException("Не указан путь для --package.");
                }

                var packages = string.IsNullOrWhiteSpace(single)
                    ? PackageCatalog.Find(PackageCatalog.OperatorRoots(LinkerSettings.Load(), extraRoots))
                    : [Path.GetFullPath(single)];

                if (packages.Count == 0)
                {
                    output.WriteLine("Пакетов не найдено. Укажите папки: --roots \"D:\\Programs;E:\\Programs\"");
                    // Диск с пакетами отключён, а ссылки на C: остались: программы не откроются, это не «всё хорошо».
                    // Часовой обход (--watch) молчит: диск могли отключить нарочно.
                    return args.Contains("--serve", StringComparer.OrdinalIgnoreCase)
                        && ServerMaintenance.FindDanglingLinks(output.WriteLine).Count > 0 ? 2 : 0;
                }

                output.WriteLine($"Обслуживание сервера: пакетов найдено {packages.Count}");
                var capture = !args.Contains("--no-capture", StringComparer.OrdinalIgnoreCase);

                output.WriteLine("");
                // Состояние МАШИНЫ проверяем до пакетов: пакет на непримонтированном диске
                // не найти, он выпадает из обхода, и отчёт получается ложно-зелёным при
                // сломанных ссылках на путях Windows.
                output.WriteLine("Проверка ссылок на путях Windows:");
                var dangling = ServerMaintenance.FindDanglingLinks(output.WriteLine);

                output.WriteLine("");
                output.WriteLine("Проверка конфликтов путей между пакетами:");
                var conflicts = ServerMaintenance.FindPathConflicts(packages, output.WriteLine);
                if (conflicts.Count == 0)
                {
                    output.WriteLine("  конфликтов нет");
                }

                var harden = args.Contains("--harden", StringComparer.OrdinalIgnoreCase) ? true : LinkerSettings.Load().MaintenanceHarden;
                if (args.Contains("--watch", StringComparer.OrdinalIgnoreCase))
                {
                    return WatchTask.RunOnce(packages, string.IsNullOrWhiteSpace(single), harden, output.WriteLine);
                }

                var results = ServerMaintenance.Run(packages, capture, output.WriteLine, new WatchOptions(Harden: harden));

                // Автоподключение на клиентах: если включено — держим список пакетов свежим
                // (новый пакет иначе не подключится при загрузке, пока не вспомнят про команду).
                if (string.IsNullOrWhiteSpace(single))
                {
                    output.WriteLine("");
                    if (!ClientUp.IsInstalled())
                    {
                        output.WriteLine("Автоподключение при загрузке выключено: лаунчер с ярлыка игры или по протоколу стартует без данных пакета. Включить: --client-up-install");
                    }
                    else if (capture)
                    {
                        ClientUp.RefreshIfInstalled(packages, output.WriteLine);
                    }
                }

                var broken = results.Where(r => r.State == PackageState.Broken).ToList();
                var notApplied = results.Where(r => r.State == PackageState.NotApplied).ToList();
                var stillInvisible = results.Sum(r => Math.Max(0, r.GamesInvisibleBefore - r.GamesCaptured));
                var capturedTotal = results.Sum(r => r.GamesCaptured);

                output.WriteLine("");
                output.WriteLine("=== ИТОГ ОБСЛУЖИВАНИЯ ===");
                output.WriteLine($"Пакетов: {results.Count}, исправных: {results.Count(r => r.State == PackageState.Ok)}, " +
                                 $"не применённых здесь: {notApplied.Count}, с проблемами: {broken.Count}");
                if (dangling.Count > 0)
                {
                    output.WriteLine($"Висячих ссылок на путях Windows: {dangling.Count} — программы по этим путям не запустятся.");
                }
                output.WriteLine($"Игр захвачено в пакеты: {capturedTotal}");

                // Переносимость и требования к образу — отдельной сводкой: первое чинится в
                // пакете, второе накатывается в образ один раз на весь клуб.
                var notPortable = results.Where(r => r.PortabilityIssues.Count > 0).ToList();
                if (notPortable.Count > 0)
                {
                    output.WriteLine($"Пакетов с проблемами переносимости: {notPortable.Count} — на другом ПК сломаются.");
                    foreach (var item in notPortable)
                    {
                        output.WriteLine($"  ⚠ {item.ProfileName}: {string.Join("; ", item.PortabilityIssues.Take(2))}");
                    }
                }

                var allNeeds = results.SelectMany(r => r.ImageNeeds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (allNeeds.Count > 0)
                {
                    output.WriteLine($"Нужно в образе C: {string.Join(", ", allNeeds)}");
                }

                foreach (var line in WatchSummary.From(results, DateTime.UtcNow).Describe())
                {
                    output.WriteLine(line);
                }

                foreach (var item in broken)
                {
                    output.WriteLine($"  ✖ {item.ProfileName} ({item.PackagePath})");
                    foreach (var problem in item.Problems.Take(3))
                    {
                        output.WriteLine($"      {problem}");
                    }
                }

                if (stillInvisible > 0)
                {
                    output.WriteLine($"  ⚠ игр, которые клиенты всё ещё не увидят: {stillInvisible}");
                }

                if (conflicts.Count > 0)
                {
                    output.WriteLine($"  ⚠ конфликтов путей: {conflicts.Count} — два пакета на один путь Windows");
                }

                // Отчёт смены: файл всегда, Telegram — по --report (ночная задача планировщика).
                var foreignCount = 0;
                var versionedCount = 0;
                var staleCount = 0;
                foreach (var issue in results.SelectMany(item => item.VerifyIssues))
                {
                    if (issue.Severity.Equals("info", StringComparison.OrdinalIgnoreCase)) continue;
                    if (issue.Code is "link_foreign_program" or "registry_foreign_key" or "service_foreign") foreignCount++;
                    else if (issue.Code == "launcher_versioned_path") versionedCount++;
                    else if (issue.Code is "launcher_updated" or "game_files_missing" or "game_path_wrong_drive") staleCount++;
                }

                var shiftInput = new ShiftInput(results, dangling, conflicts.Count, foreignCount, versionedCount, staleCount);
                output.WriteLine("");
                output.WriteLine("Вердикт: " + ShiftReport.Decide(shiftInput).Title);
                var shiftText = ShiftReport.BuildText(shiftInput, DateTime.Now, Environment.MachineName);
                var shiftFile = ShiftReport.Save(shiftText, DateTime.Now);
                if (shiftFile is not null)
                {
                    output.WriteLine("Отчёт смены: " + shiftFile);
                }

                if (args.Contains("--report", StringComparer.OrdinalIgnoreCase))
                {
                    var sendError = ShiftReport.SendTelegramAsync(LinkerSettings.Load(), shiftText).GetAwaiter().GetResult();
                    output.WriteLine(sendError ?? "Отчёт отправлен в Telegram.");
                }

                // Висячие ссылки — тоже код 2: для скрипта обслуживания это «машина сломана».
                // Без этого сервер с непримонтированным игровым диском отдавал 0, и ночной
                // прогон считал смену готовой при неработающих платформах.
                return broken.Count > 0 || conflicts.Count > 0 || stillInvisible > 0 || dangling.Count > 0 ? 2 : 0;
            }

            // Инвентаризация машины: какие игры вообще установлены и в каких платформах.
            // Пакет для этого не нужен — команда отвечает на вопрос «что тут есть».
            if (args.Contains("--list-games", StringComparer.OrdinalIgnoreCase))
            {
                var found = PlatformGameScanner.ScanAll(output.WriteLine);
                if (found.Count == 0)
                {
                    output.WriteLine("Установленных игр не найдено ни в одной известной платформе.");
                    return 0;
                }

                var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                foreach (var platform in found.GroupBy(g => g.Platform).OrderBy(g => g.Key))
                {
                    output.WriteLine($"{platform.Key}: игр {platform.Count()}");
                    foreach (var game in platform.OrderBy(g => g.Name))
                    {
                        var onSystem = !string.IsNullOrWhiteSpace(game.InstallDir)
                            && game.InstallDir!.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase);
                        var needsReg = game.RegistryKeys.Count > 0 ? "reg нужен" : "reg не нужен";
                        var place = onSystem ? "НА СИСТЕМНОМ ДИСКЕ" : "на игровом диске";
                        output.WriteLine($"  {game.Name}");
                        output.WriteLine($"      {game.InstallDir ?? "папка неизвестна"}  ({place}, {needsReg})");
                        output.WriteLine($"      откуда знаем: {game.Source}");
                    }
                }

                output.WriteLine();
                output.WriteLine("Игры «на системном диске» после отката образа C: исчезнут — их надо переносить на игровой диск.");
                return 0;
            }

            // Что за игры реально стоят в платформе и увидит ли их клубный ПК.
            if (args.Contains("--scan-games", StringComparer.OrdinalIgnoreCase))
            {
                var scanPackage = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --scan-games.");
                var scanConfig = ConfigStore.Load(scanPackage);
                var scanProfile = ResolveProfile(args, scanConfig);
                var coverage = GameSync.Analyze(scanProfile, output.WriteLine);

                if (coverage.Count == 0)
                {
                    output.WriteLine("Игр этой платформы на ПК не найдено.");
                    return 0;
                }

                var blind = 0;
                var unknownFolder = 0;
                output.WriteLine($"Игр в платформе: {coverage.Count}");
                foreach (var item in coverage)
                {
                    if (!item.VisibleOnClient) { blind++; }
                    else if (!item.InstallDirKnown) { unknownFolder++; }

                    // Метка обязана совпадать с вердиктом строкой ниже. Раньше игра с
                    // неопределённой папкой получала «OK» рядом с текстом «папка игры не
                    // определена — проверьте запуском»: модель говорила честно, а вывод
                    // рапортовал бодро.
                    var mark = !item.VisibleOnClient ? "!! " : item.InstallDirKnown ? "OK " : "?  ";
                    output.WriteLine($"  [{mark}] {item.Game.Name}");
                    output.WriteLine($"        папка: {item.Game.InstallDir ?? "неизвестна"}");
                    output.WriteLine($"        источник: {item.Game.Source}");
                    output.WriteLine($"        вердикт: {item.Verdict}");
                }

                if (blind > 0)
                {
                    output.WriteLine($"НЕ будут видны на других ПК: {blind}. Захватить их — команда --sync-games.");
                    return 2;
                }

                if (unknownFolder > 0)
                {
                    // «Все доедут» при неизвестной папке — обещание, которое проверить нечем.
                    output.WriteLine($"Игры платформы доедут, кроме {unknownFolder}: у них не определена папка — проверьте запуском на клиенте.");
                    return 0;
                }

                output.WriteLine("Все игры платформы доедут до клиента.");
                return 0;
            }

            // Захватить в пакет ветки реестра игр, которых там ещё нет.
            if (args.Contains("--sync-games", StringComparer.OrdinalIgnoreCase))
            {
                var syncPackage = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --sync-games.");
                var syncConfig = ConfigStore.Load(syncPackage);
                var syncProfile = ResolveProfile(args, syncConfig);
                var portableRoot = PathTokens.Expand(syncProfile.PortableRoot, syncProfile);

                var added = GameSync.Sync(syncProfile, portableRoot, output.WriteLine);

                // Игры, которых уже нет на месте: уехавшим на другую букву переписываем путь
                // всегда (оригинал — в карантин), удалённые убираем только по явному --prune.
                output.WriteLine("Игры, которых нет на своём месте:");
                var tidy = GameStalenessCheck.Tidy(
                    syncProfile, portableRoot,
                    prune: args.Contains("--prune", StringComparer.OrdinalIgnoreCase),
                    apply: true,
                    output.WriteLine,
                    force: args.Contains("--force", StringComparer.OrdinalIgnoreCase));
                if (!tidy.Changed && tidy.Skipped == 0)
                {
                    output.WriteLine("  все игры пакета на месте");
                }

                if (added > 0 || tidy.Changed)
                {
                    ConfigStore.SavePackage(syncProfile.ConfigDirectory, syncConfig);
                    output.WriteLine(added > 0
                        ? $"Добавлено игр в пакет: {added}. Пересобираю Run.bat…"
                        : $"Игр переписано на новый диск: {tidy.Retargeted}, убрано удалённых: {tidy.Pruned}. Пересобираю Run.bat…");
                    var batchResult = PortableEngine.Execute(
                        syncProfile, new ExecutionOptions(true, OperationMode.Batches), output.WriteLine);
                    PackageIntegrity.Write(portableRoot, output.WriteLine);

                    // Если Run.bat не пересобрался, reg новых игр на клиенте не применится —
                    // пакет раздавать нельзя, и скрипт обязан об этом узнать по коду выхода.
                    if (!batchResult.Success)
                    {
                        output.WriteLine("ВНИМАНИЕ: регистрация игр в пакете изменена, но Run.bat пересобрать не удалось — пакет неполный.");
                        return 2;
                    }
                }
                else
                {
                    output.WriteLine("Новых игр для захвата нет — пакет уже полный.");
                }

                // Код 2: остались игры, которые клиент увидит неправильно (удалённые без --prune,
                // диск отсутствует) — скрипту обслуживания есть о чём сказать оператору.
                return tidy.Skipped > 0 ? 2 : 0;
            }

            // Лаунчер обновился после сборки: показать, что нового он завёл, и принять версию.
            // Без --apply только показывает; код 2 = версия разошлась, а принять не просили.
            if (args.Contains("--accept-launcher", StringComparer.OrdinalIgnoreCase))
            {
                var acceptPackage = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --accept-launcher.");
                var acceptRoot = ConfigStore.ResolvePortableRoot(acceptPackage);
                var acceptConfig = ConfigStore.Load(acceptRoot);
                var acceptProfile = ResolveProfile(args, acceptConfig);
                var drift = LauncherStamps.FindDrift(acceptProfile);
                if (drift.Count == 0)
                {
                    var behind = VersionFolder.IsBehind(acceptProfile);
                    output.WriteLine(behind ? "Программа обновилась в новую папку, в пакете записана прежняя."
                        : acceptProfile.LauncherStamps is { Count: > 0 } ? "Версия лаунчера совпадает с пакетом — принимать нечего."
                        : "В пакете ещё нет отметки версии — ставлю её сейчас.");

                    if ((behind || acceptProfile.LauncherStamps is not { Count: > 0 }) && args.Contains("--apply", StringComparer.OrdinalIgnoreCase))
                    {
                        PackageWatch.Accept(acceptRoot, acceptConfig, acceptProfile, output.WriteLine);
                    }

                    return 0;
                }

                foreach (var item in drift)
                {
                    output.WriteLine($"  {item.Batch}: в пакете {item.Was}, на диске {item.Now}{(item.Downgraded ? " (ОТКАТ версии)" : "")}");
                }

                output.WriteLine("");
                output.WriteLine("Что новая версия завела вне пакета:");
                var fresh = AutoPortableBuilder.DiffPackage(acceptRoot, acceptProfile.Name, output.WriteLine);

                if (!args.Contains("--apply", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine("");
                    output.WriteLine(fresh > 0
                        ? "Есть новые папки — их нет в пакете, на клиенте после отката они пропадут. Пересоберите пакет или добавьте их, потом примите версию: --accept-launcher --apply"
                        : "Новых папок нет. Принять версию: --accept-launcher --apply");
                    return 2;
                }

                PackageWatch.Accept(acceptRoot, acceptConfig, acceptProfile, output.WriteLine);
                output.WriteLine(fresh > 0
                    ? $"Версия принята, но новых папок вне пакета: {fresh} — не забудьте пересобрать пакет."
                    : "Версия принята.");
                return 0;
            }

            if (args.Contains("--verify-package", StringComparer.OrdinalIgnoreCase))
            {
                // Без --package раньше молча проверялся profiles.json в текущей папке —
                // невнятный «manifest_missing» вместо понятной ошибки об аргументе.
                var packageFolder = ValueAfter(args, "--package")
                    ?? ValueAfter(args, "--config")
                    ?? throw new InvalidOperationException("Не указан --package для --verify-package.");
                var report = PackageVerifier.Verify(packageFolder, ValueAfter(args, "--profile"));
                if (ValueAfter(args, "--profile") is null) LinkerSettings.MarkChecked(ConfigStore.ResolvePortableRoot(packageFolder), report);
                if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine(JsonSerializer.Serialize(report, JsonOptions()));
                }
                else
                {
                    PackageVerifier.WriteText(report, output);
                }

                return report.HasErrors ? 2 : 0;
            }

            if (args.Contains("--export-zip", StringComparer.OrdinalIgnoreCase))
            {
                var packageFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --export-zip.");
                var packageRoot = ConfigStore.ResolvePortableRoot(packageFolder);
                // Папки нет вовсе — упаковывать нечего, и --force тут не поможет. Раньше
                // --force проскакивал проверку и писал «ZIP создан» с кодом 0: пустой архив
                // на 22 байта, который потом уезжал бы на клубные ПК (полный прогон CLI 2026-12-12).
                if (!Directory.Exists(packageRoot))
                {
                    output.WriteLine("ОШИБКА: " + ConfigStore.DescribeMissingPackage(packageFolder));
                    return 1;
                }

                var report = PackageVerifier.Verify(packageRoot, ValueAfter(args, "--profile"));
                var force = args.Contains("--force", StringComparer.OrdinalIgnoreCase);
                if (report.HasErrors && !force)
                {
                    PackageVerifier.WriteText(report, output);
                    output.WriteLine("ZIP не создан. Исправьте ошибки или добавьте --force, если нужно упаковать как есть.");
                    return 2;
                }

                var outputZip = ValueAfter(args, "--out")
                    ?? Path.Combine(Path.GetDirectoryName(packageRoot)!, Path.GetFileName(packageRoot.TrimEnd('\\')) + "-portable.zip");
                // Атомарная запись (tmp + замена) теперь внутри PackageArchiver — она нужна
                // и UI-пути, поэтому живёт в одном месте.
                var withoutLogin = args.Contains("--without-login", StringComparer.OrdinalIgnoreCase);
                var zipResult = PackageArchiver.CreateZip(packageRoot, outputZip, output.WriteLine, withoutLogin: withoutLogin);
                output.WriteLine($"ZIP создан: {Path.GetFullPath(outputZip)}");
                if (!withoutLogin && PackageLogin.Find(packageRoot) is { Any: true } login)
                {
                    output.WriteLine("ВНИМАНИЕ: в архиве твой вход в аккаунт. Не отдавай его чужим или упакуй заново с --without-login:");
                    output.WriteLine(login.Describe());
                }

                // Архив НЕПОЛНЫЙ (часть файлов не добавилась / папки не прочитались) — это не
                // успех: раньше такой пакет уезжал на клубные ПК с exit 0.
                if (!zipResult.Complete && !force)
                {
                    output.WriteLine("Код 2: архив неполный. Проверьте лог, устраните причину или пересоберите. С --force можно принять как есть.");
                    return 2;
                }

                // Сюда доходим либо без ошибок, либо с явным --force («упаковать как
                // есть»). ZIP создан — это успех; раньше с --force возвращалось 2,
                // и по exit-коду исход был неотличим от «ZIP не создан».
                return 0;
            }

            if (args.Contains("--reg-snapshot", StringComparer.OrdinalIgnoreCase))
            {
                var snapshotPath = ValueAfter(args, "--snapshot")
                    ?? ValueAfter(args, "--out")
                    ?? throw new InvalidOperationException("Не указан --snapshot для --reg-snapshot.");
                var snapshot = RegistryGameCollector.Capture(output.WriteLine);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(snapshotPath))!);
                File.WriteAllText(snapshotPath, JsonSerializer.Serialize(snapshot, JsonOptions()));
                output.WriteLine($"Reg-снимок сохранен: {Path.GetFullPath(snapshotPath)}");
                return 0;
            }

            if (args.Contains("--reg-capture", StringComparer.OrdinalIgnoreCase))
            {
                var packageFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --reg-capture.");
                var gameName = ValueAfter(args, "--game")
                    ?? throw new InvalidOperationException("Не указан --game для --reg-capture.");
                var snapshotPath = ValueAfter(args, "--snapshot");
                RegistryKeySnapshot? snapshot = null;
                if (!string.IsNullOrWhiteSpace(snapshotPath))
                {
                    // Опечатка в пути снимка раньше игнорировалась МОЛЧА — захват шёл
                    // без baseline и давал неполный результат без предупреждения.
                    if (!File.Exists(snapshotPath))
                    {
                        throw new InvalidOperationException($"Файл снимка не найден: {snapshotPath}");
                    }

                    // JSON «null»/битый снимок давал snapshot=null: захват молча шёл
                    // без before/after-сравнения — как и опечатка в пути выше.
                    snapshot = JsonSerializer.Deserialize<RegistryKeySnapshot>(File.ReadAllText(snapshotPath), JsonOptions())
                        ?? throw new InvalidOperationException($"Не удалось прочитать снимок реестра: {snapshotPath}");
                }

                var count = RegistryGameCollector.CaptureGameRegistry(
                    packageFolder,
                    ValueAfter(args, "--profile") ?? "",
                    gameName,
                    ValueAfter(args, "--game-folder") ?? "",
                    snapshot,
                    output.WriteLine);
                return count > 0 ? 0 : 2;
            }

            if (args.Contains("--fs-snapshot", StringComparer.OrdinalIgnoreCase))
            {
                var outPath = ValueAfter(args, "--out")
                    ?? ValueAfter(args, "--snapshot")
                    ?? throw new InvalidOperationException("Не указан --out для --fs-snapshot (куда сохранить снимок папок).");
                var snapshot = AutoPortableBuilder.CaptureSnapshot(output.WriteLine);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
                File.WriteAllText(outPath, JsonSerializer.Serialize(snapshot, JsonOptions()));
                output.WriteLine($"Снимок папок сохранён: {Path.GetFullPath(outPath)}");
                output.WriteLine("Теперь установите/докачайте игру и запустите --capture-delta с этим файлом.");
                return 0;
            }

            if (args.Contains("--capture-delta", StringComparer.OrdinalIgnoreCase))
            {
                var packageFolder = ValueAfter(args, "--package")
                    ?? throw new InvalidOperationException("Не указан --package для --capture-delta.");
                var snapshotPath = ValueAfter(args, "--snapshot")
                    ?? throw new InvalidOperationException("Не указан --snapshot (файл снимка ДО установки, из --fs-snapshot).");
                if (!File.Exists(snapshotPath))
                {
                    throw new InvalidOperationException($"Файл снимка не найден: {snapshotPath}");
                }

                var before = JsonSerializer.Deserialize<InstallSnapshot>(File.ReadAllText(snapshotPath), JsonOptions())
                    ?? throw new InvalidOperationException("Не удалось прочитать снимок папок.");
                var deltaGame = ValueAfter(args, "--game");
                var deltaApply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);

                // Без --game --apply перенёс бы ВСЕ новые папки (в т.ч. посторонние,
                // появившиеся между снимками). Требуем --game или явное --yes.
                var deltaRefused = false;
                if (deltaApply && string.IsNullOrWhiteSpace(deltaGame) && !args.Contains("--yes", StringComparer.OrdinalIgnoreCase))
                {
                    output.WriteLine("Отказ: --apply без --game перенесёт ВСЕ новые папки (возможны посторонние).");
                    output.WriteLine("Уточните игру: --game \"Имя\", либо подтвердите перенос всего: --yes.");
                    output.WriteLine("Сейчас покажу превью без переноса:");
                    deltaApply = false;
                    deltaRefused = true;
                }

                AutoPortableBuilder.CaptureDelta(
                    before,
                    packageFolder,
                    ValueAfter(args, "--profile"),
                    deltaGame,
                    deltaApply,
                    output.WriteLine);
                // Запрошенный --apply НЕ выполнен (отказ) — код 2, а не «успех»:
                // скрипты автоматизации не должны считать перенос сделанным.
                return deltaRefused ? 2 : 0;
            }

            // Способ А целиком: собрать НОВЫЙ пакет по разнице со снимком, сделанным до
            // установки. В окне это «Шаг 1 → установщик → Шаг 2»; из CLI не выводился вовсе,
            // поэтому автотест способ А не проверял — единственная дыра, найденная при
            // сквозном прогоне 2026-08-29.
            //
            // Отличие от --capture-delta: тот ДОПОЛНЯЕТ существующий пакет новой игрой,
            // а этот создаёт пакет с нуля (тот же BuildFromSnapshot, что жмёт «Шаг 2»).
            if (args.Contains("--build-from-snapshot", StringComparer.OrdinalIgnoreCase))
            {
                var snapshotPath = ValueAfter(args, "--snapshot")
                    ?? throw new InvalidOperationException(
                        "Не указан --snapshot (файл снимка ДО установки, из --fs-snapshot).");
                if (!File.Exists(snapshotPath))
                {
                    throw new InvalidOperationException($"Файл снимка не найден: {snapshotPath}");
                }

                var destination = ValueAfter(args, "--destination")
                    ?? throw new InvalidOperationException("Не указан --destination для --build-from-snapshot.");

                var beforeSnapshot = JsonSerializer.Deserialize<InstallSnapshot>(
                        File.ReadAllText(snapshotPath), JsonOptions())
                    ?? throw new InvalidOperationException("Не удалось прочитать снимок папок.");

                // --source необязателен: если главную папку не назвали, сборщик выводит её
                // из новых папок сам — так же, как «Шаг 2» при пустом поле в окне.
                var mainFolder = ValueAfter(args, "--source") ?? "";
                var buildName = ValueAfter(args, "--name")
                    ?? (mainFolder.Length > 0 ? new DirectoryInfo(mainFolder).Name : "");

                var snapshotRequest = new AutoBuildRequest
                {
                    AppName = buildName,
                    PortableRoot = destination,
                    MainFolder = mainFolder,
                    ApplyAfterBuild = !args.Contains("--no-apply", StringComparer.OrdinalIgnoreCase)
                                      && !args.Contains("--plan", StringComparer.OrdinalIgnoreCase),
                    ApplyMode = ParseMode(args)
                };

                // Сборщик сообщает о провале исключением (как и --auto-folder), поэтому
                // дошли сюда — значит пакет собран.
                var built = AutoPortableBuilder.BuildFromSnapshot(beforeSnapshot, snapshotRequest, output.WriteLine);
                output.WriteLine($"Пакет собран: {built.PackageFolder}");
                return 0;
            }

            if (args.Contains("--preview", StringComparer.OrdinalIgnoreCase))
            {
                var sourceFolder = ValueAfter(args, "--source")
                    ?? throw new InvalidOperationException("Не указан --source для --preview.");
                AutoPortableBuilder.PreviewBuild(new AutoBuildRequest
                {
                    MainFolder = sourceFolder,
                    AppName = ValueAfter(args, "--name") ?? "",
                    PortableRoot = ValueAfter(args, "--destination") ?? ""
                }, output.WriteLine);
                return 0;
            }

            var profileName = ValueAfter(args, "--profile");
            if (string.IsNullOrWhiteSpace(profileName))
            {
                throw new InvalidOperationException("Не указан --profile. Примеры есть в --help.");
            }

            var mode = ParseMode(args);
            if (args.Contains("--safe", StringComparer.OrdinalIgnoreCase) ||
                args.Contains("--no-links", StringComparer.OrdinalIgnoreCase))
            {
                mode = OperationMode.SafeMode;
            }

            var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
            if (args.Contains("--plan", StringComparer.OrdinalIgnoreCase))
            {
                apply = false;
            }

            var configPath = ValueAfter(args, "--config")
                ?? throw new InvalidOperationException("Не указан --config <папка пакета>. Список команд: --help.");
            var config = ConfigStore.Load(configPath);
            var profile = config.FindProfile(profileName);
            if (args.Contains("--plan", StringComparer.OrdinalIgnoreCase) &&
                args.Contains("--json", StringComparer.OrdinalIgnoreCase))
            {
                output.WriteLine(JsonSerializer.Serialize(PortableEngine.CreatePlan(profile), JsonOptions()));
                return 0;
            }

            var result = PortableEngine.Execute(profile, new ExecutionOptions(apply, mode), output.WriteLine);
            return result.Success ? 0 : 2;
        }
        catch (Exception ex)
        {
            error.WriteLine("ОШИБКА: " + ex.Message);
            return 1;
        }
    }

    // Журнал реально выполненных операций пакета. Отвечает на вопросы, на которые манифест
    // ответить не может: куда уехали замещённые данные, какой junction стоял тут до нас,
    // на какой машине и когда это было.
    private static int PrintHistory(string packageFolder, string[] args, TextWriter output)
    {
        // Опечатка в пути иначе выглядела бы как «записей нет» с кодом 0: ResolvePortableRoot
        // для несуществующего пути отдаёт его РОДИТЕЛЬСКУЮ папку, и оператор делал бы вывод
        // «пакет ничего не делал» вместо «я ошибся путём».
        if (!Directory.Exists(packageFolder) && !File.Exists(packageFolder))
        {
            throw new InvalidOperationException($"Пакет не найден: {Path.GetFullPath(packageFolder)}");
        }

        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var last = ParseLast(args);
        var entries = PackageHistory.Read(root, last);

        if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine(JsonSerializer.Serialize(entries, JsonOptions()));
            // Пустой журнал для скрипта — не ошибка (пакет мог быть просто не применён).
            return 0;
        }

        output.WriteLine($"Журнал пакета: {PackageHistory.GetPath(root)}");
        if (entries.Count == 0)
        {
            output.WriteLine("  Записей нет: пакет ещё не применяли, либо он собран версией без журнала.");
            return 0;
        }

        foreach (var entry in entries)
        {
            // Время показываем местное: оператор сверяет его с временем жалобы «всё пропало».
            var stamp = DateTimeOffset.TryParse(entry.Timestamp, out var parsed)
                ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : entry.Timestamp;
            var machine = string.IsNullOrWhiteSpace(entry.Machine) ? "" : $" [{entry.Machine}]";
            output.WriteLine($"{stamp}{machine}  {entry.Operation}  ({entry.Profile})");
            if (!string.IsNullOrWhiteSpace(entry.Source))
            {
                output.WriteLine($"    путь Windows: {entry.Source}");
            }

            if (!string.IsNullOrWhiteSpace(entry.Target))
            {
                output.WriteLine($"    куда:         {entry.Target}");
            }

            if (!string.IsNullOrWhiteSpace(entry.Note))
            {
                output.WriteLine($"    примечание:   {entry.Note}");
            }
        }

        output.WriteLine($"Всего записей показано: {entries.Count}");
        return 0;
    }

    private static int ParseLast(string[] args)
    {
        var value = ValueAfter(args, "--last");
        if (HasArg(args, "--last") && string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("Не задано значение для --last.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return 0; // весь журнал
        }

        return int.TryParse(value, out var count) && count > 0
            ? count
            : throw new InvalidOperationException($"--last ждёт положительное число, получено: {value}");
    }

    private static bool IsHelp(string arg)
    {
        return string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase)
            || arg == "/?";
    }

    // Whitelist всех допустимых «--флагов». Используется для отбраковки опечаток:
    // в этом CLI значения (пути/имена/режимы) с «--» не начинаются, поэтому любой
    // токен на «--», которого тут нет, — это опечатка или лишний аргумент.
    // Достроить план реестра для игры, номер которой оператор назвал сам. Шаблон ветки
    // знает сканер — здесь только подставляем номер, чтобы формат пути остался тем же
    // (у Ubisoft это прямые слеши и завершающий слеш, иначе лаунчер игру не подхватит).
    private static DiscoveredGame WithManualId(DiscoveredGame game, string id)
    {
        // Платформа с рецептом: шаблон ветки — Games.Write рецепта (Ubisoft: Installs\{id},
        // путь с прямыми слешами). Шаблонов с {id} нет — номер этой платформе не нужен.
        if (game.RecipeId is not null && RecipeStore.Get(game.RecipeId) is { } recipe)
        {
            var hasIdTemplate = recipe.Games?.Write.Any(w =>
                (w.Key + w.Value + w.Data).Contains("{id}", StringComparison.OrdinalIgnoreCase)) == true;
            if (!hasIdTemplate)
            {
                throw new InvalidOperationException(
                    $"Для платформы «{game.Platform}» номер установки вручную не задаётся — она помнит игры иначе.");
            }

            var recipePlan = RecipeGameScanner.PlanFromTemplates(recipe, game.InstallDir, id, game.Name);
            return game with { GameId = id, RegistryPlan = recipePlan.ToList(), Evidence = game.Evidence + $", номер задан вручную ({id})" };
        }

        var plan = game.Platform switch
        {
            "GOG Galaxy" => new List<RegistryValue>
            {
                new($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com\Games\{id}", "path", game.InstallDir.TrimEnd('\\')),
                new($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com\Games\{id}", "gameID", id),
                new($@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\GOG.com\Games\{id}", "gameName", game.Name)
            },
            _ => throw new InvalidOperationException(
                $"Для платформы «{game.Platform}» номер установки вручную не задаётся — она помнит игры иначе.")
        };

        return game with { GameId = id, RegistryPlan = plan, Evidence = game.Evidence + $", номер задан вручную ({id})" };
    }

    private static string[]? SplitRoots(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var roots = value.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .ToArray();

        return roots.Length > 0 ? roots : null;
    }

    // --launcher <id или имя>: лаунчер, чьи игры линкер умеет вписать в его файл.
    private static LauncherRecipe FileLauncher(string[] args)
    {
        var known = string.Join(", ", RecipeStore.All.Where(GameFileWriter.Supports).Select(r => r.Id));
        var name = ValueAfter(args, "--launcher") ?? throw new InvalidOperationException($"Не указан лаунчер: --launcher {known.Replace(", ", "|")}.");
        var recipe = RecipeStore.Get(name) ?? RecipeStore.ByName(name);
        return GameFileWriter.Supports(recipe)
            ? recipe!
            : throw new InvalidOperationException($"«{name}»: вписывать игры в файл лаунчера линкер умеет только для: {known}.");
    }

    // Где искать игры, если оператор не указал папки. Системный диск НЕ трогаем: игра
    // оттуда всё равно исчезнет с откатом образа, а обход C: занял бы минуты.
    private static string[] DefaultGameRoots()
    {
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                var letter = drive.RootDirectory.FullName;
                if (string.Equals(letter, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Типовые места и сам корень диска: в клубах игры лежат и там, и там.
                roots.Add(letter);
                foreach (var folder in new[] { "Games", "Игры", "Programs" })
                {
                    var candidate = Path.Combine(letter, folder);
                    if (Directory.Exists(candidate))
                    {
                        roots.Add(candidate);
                    }
                }
            }
            catch
            {
                // диск не отвечает — пропускаем, остальные проверим
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "--auto-folder", "--apply-package", "--verify-package",
        "--export-zip", "--without-login", "--restore-package", "--diff-package", "--clean-package", "--harden-package", "--fix-package", "--client-up-install", "--client-up-remove", "--shortcuts", "--refresh-launcher", "--relayout", "--refresh-profile", "--adopt-orphans",
        "--profiles", "--check-recipes", "--accept-launcher", "--prune", "--export-profile", "--audit-ready", "--history", "--reg-snapshot", "--reg-capture", "--fs-snapshot", "--capture-delta", "--build-from-snapshot",
        "--scan-games", "--sync-games", "--list-games", "--serve", "--watch", "--watch-install", "--watch-remove", "--unharden-package", "--harden", "--roots", "--no-capture", "--report", "--reseal",
        "--preview", "--plan",
        "--config", "--source", "--destination", "--name", "--last",
        "--package", "--profile", "--mode", "--snapshot", "--out", "--game", "--game-folder",
        "--rollback-drill", "--no-stop", "--clean-pc", "--wait", "--register-games", "--launcher", "--light-package", "--portable-game", "--game-id",
        "--safe", "--no-links", "--no-apply", "--apply", "--force", "--json", "--yes",
        "--decide", "--all", "--in-image", "--strict", "--check-launcher", "--undo",
        "--port", "--resume", "--silent", "--first-run-wait", "--no-first-run", "--no-drill", "--full",
        "--footprint", "--write-recipe", "--learn-games"
    };

    private static void ValidateKnownFlags(string[] args)
    {
        foreach (var token in args)
        {
            // Однодефисная опечатка — самая злая: «-safe» вместо «--safe» проходил мимо
            // проверки, SafeMode молча НЕ включался, и junction ставились на живой системе
            // под админом. Значения путей с одного дефиса не начинаются, так что любой
            // «-что-то» — это опечатка флага.
            if (token.Length > 1 && token[0] == '-' && token[1] != '-'
                && !double.TryParse(token, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                throw new InvalidOperationException(
                    $"Неизвестный аргумент «{token}». Флаги пишутся с двумя дефисами: «--{token.TrimStart('-')}». " +
                    "Список команд: --help");
            }

            if (token.StartsWith("--", StringComparison.Ordinal) && !KnownFlags.Contains(token))
            {
                throw new InvalidOperationException($"Неизвестный аргумент: {token}. Список — в --help.");
            }
        }
    }

    private static InImageAnswer InImageFrom(string[] args)
    {
        var raw = ValueAfter(args, "--in-image");
        if (args.Contains("--in-image", StringComparer.OrdinalIgnoreCase))
        {
            var parsed = ModeDecider.ParseInImage(raw);
            if (parsed == InImageAnswer.Unknown && !string.Equals(raw, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"--in-image ждёт yes|no|unknown, получено: {raw ?? "(пусто)"}.");
            }

            return parsed;
        }

        // Ответ, который оператор уже дал в окне (linker.settings.json рядом с exe).
        return ModeDecider.ParseInImage(LinkerSettings.Load().LaunchersInImage);
    }

    // --decide <имя|id> | --decide --all [--in-image yes|no] [--json]
    private static int RunDecide(string[] args, TextWriter output)
    {
        var inImage = InImageFrom(args);
        var recipes = ModeDecider.LoadRecipes(output.WriteLine);
        var query = ValueAfter(args, "--decide");
        var verdicts = new List<LauncherVerdict>();

        if (query is null || args.Contains("--all", StringComparer.OrdinalIgnoreCase))
        {
            verdicts.AddRange(LauncherCatalog.All.Select(l => ModeDecider.Decide(l, inImage, recipes)));
            // Рецепты оператора на лаунчеры, которых нет в каталоге, — тоже в таблицу.
            verdicts.AddRange(recipes
                .Where(r => !LauncherCatalog.All.Any(l => ModeDecider.RecipeFor(l, [r]) is not null))
                .Select(r => ModeDecider.Decide(r, inImage)));
        }
        else
        {
            var (launcher, recipe, candidates) = ModeDecider.Resolve(query, LauncherCatalog.All, recipes);
            if (launcher is not null)
            {
                verdicts.Add(ModeDecider.Decide(launcher, inImage, recipes));
            }
            else if (recipe is not null)
            {
                verdicts.Add(ModeDecider.Decide(recipe, inImage));
            }
            else if (candidates.Count > 0)
            {
                output.WriteLine($"«{query}» подходит к нескольким лаунчерам: {string.Join(", ", candidates)}. Уточните имя.");
                return 2;
            }
            else if (Directory.Exists(query))
            {
                // Не имя, а папка незнакомой программы — разведка вместо слепого «full».
                verdicts.Add(ModeDecider.Explore(Path.GetFileName(query.TrimEnd('\\')), query, inImage));
            }
            else
            {
                verdicts.Add(ModeDecider.Unknown(query, inImage));
            }
        }

        if (args.Contains("--json", StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine(JsonSerializer.Serialize(verdicts.Select(v => new
            {
                v.Name,
                v.Id,
                Mode = v.Effective.ToString().ToLowerInvariant(),
                Recommended = v.Recommended.ToString().ToLowerInvariant(),
                PortableNow = v.IsPortableNow,
                v.Verified,
                v.NeedsConfirm,
                v.UnknownVersion,
                v.Reason,
                v.Source,
                v.Folder,
                Placement = v.Placement.ToString(),
                InImage = ModeDecider.InImageText(v.InImage),
                v.Warnings,
                v.Advice
            }), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return 0;
        }

        if (verdicts.Count == 1)
        {
            foreach (var line in ModeDecider.Describe(verdicts[0]))
            {
                output.WriteLine(line);
            }

            return 0;
        }

        // Таблица: найденные сверху, как в окне.
        output.WriteLine($"Лаунчеры в образе: {ModeDecider.InImageText(inImage)}  (--in-image yes|no)");
        output.WriteLine($"  {"ЛАУНЧЕР",-30} {"РЕЖИМ",-16} {"В ОБРАЗЕ",-14} {"НА ПК",-10} ПОЧЕМУ");
        foreach (var v in verdicts.OrderByDescending(v => v.Placement != LauncherPlacement.NotFound).ThenBy(v => v.Name))
        {
            var found = v.Placement == LauncherPlacement.NotFound ? "нет на ПК" : "найден";
            // «В образе» — каким был бы режим, если лаунчер переживает откат; «?» — не проверено.
            var inImageMode = ModeDecider.Label(v.Recommended) + (v.Verified || v.Recommended == LauncherMode.Full ? "" : "?");
            output.WriteLine($"  {v.Name,-30} {v.Pill,-16} {inImageMode,-14} {found,-10} {v.Reason}");
        }

        output.WriteLine("Подробно по одному: --decide <имя>.");
        return 0;
    }

    // Вердикт для сборки по имени пакета (точное совпадение) — печатаем, если он не «полный».
    private static LauncherVerdict? DecideForBuild(string name, string sourceFolder, string[] args, TextWriter output)
    {
        try
        {
            var recipes = ModeDecider.LoadRecipes();
            var known = LauncherCatalog.All.FirstOrDefault(l =>
                string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Id, name, StringComparison.OrdinalIgnoreCase));
            var recipe = known is null
                ? recipes.FirstOrDefault(r => string.Equals(r.Id, name, StringComparison.OrdinalIgnoreCase) ||
                                              string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase) ||
                                              r.Aliases.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
                : null;
            if (known is null && recipe is null)
            {
                return null;
            }

            var verdict = known is not null
                ? ModeDecider.Decide(known, InImageFrom(args), recipes, sourceFolder)
                : ModeDecider.Decide(recipe!, InImageFrom(args), sourceFolder);
            if (verdict.Effective != LauncherMode.Full || verdict.Recommended != LauncherMode.Full)
            {
                output.WriteLine("Вердикт режима:");
                foreach (var line in ModeDecider.Describe(verdict))
                {
                    output.WriteLine(line);
                }
            }

            return verdict;
        }
        catch (Exception ex)
        {
            // Вердикт — подсказка, а не условие сборки: его поломка не должна ронять сборку.
            output.WriteLine($"Вердикт режима не посчитан: {ex.Message}");
            return null;
        }
    }

    private static string? ValueAfter(string[] args, string key)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
            {
                // Защита от «флаг как значение»: если следующий токен сам флаг
                // (--xxx), значит у key значение не задано. Пути/имена/режимы
                // в этом CLI с «--» не начинаются.
                var next = args[i + 1];
                return next.StartsWith("--", StringComparison.Ordinal) ? null : next;
            }
        }

        return null;
    }

    private static bool HasArg(string[] args, string key)
    {
        return args.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));
    }

    // Если --profile задан, но без значения (опечатка `--profile --safe`) — это ошибка,
    // а не молчаливое применение Profiles[0] (иначе под админом применится не та сборка).
    private static AppProfile ResolveProfile(string[] args, PortableConfig config)
    {
        var name = ValueAfter(args, "--profile");
        if (HasArg(args, "--profile") && string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Не задано значение для --profile.");
        }

        return string.IsNullOrWhiteSpace(name) ? config.Profiles[0] : config.FindProfile(name);
    }

    // Если --mode задан, но без значения (опечатка `--mode --profile X` или `--mode`
    // последним аргументом) — это ошибка, а не молчаливый откат на самый широкий
    // режим (All). См. аналогичную защиту для --profile выше.
    private static OperationMode ParseMode(string[] args)
    {
        var value = ValueAfter(args, "--mode");
        if (HasArg(args, "--mode") && string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("Не задано значение для --mode.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return OperationMode.All;
        }

        // Enum.TryParse принимает и числовые строки ВНЕ диапазона («--mode 99» давал
        // (OperationMode)99: ни один режим не совпадал, ничего не применялось, exit 0 —
        // ложный «успех»). IsDefined отсекает такие значения.
        return Enum.TryParse<OperationMode>(value, true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : throw new InvalidOperationException($"Неизвестный режим: {value}");
    }

    private static JsonSerializerOptions JsonOptions()
    {
        return new JsonSerializerOptions
        {
            WriteIndented = true
        };
    }

    private static void PrintHelp(TextWriter output)
    {
        output.WriteLine("ClubPortableLinker");
        output.WriteLine();
        output.WriteLine("Окно программы:");
        output.WriteLine("  ClubPortableLinker.exe");
        output.WriteLine();
        output.WriteLine("Командная строка:");
        output.WriteLine("  --- мастер «нажал и забыл»: распознать, решить, поставить, собрать, проверить, отрепетировать ---");
        output.WriteLine(@"  ClubPortableLinker.exe --port --source ""C:\Downloads\SteamSetup.exe""          (установщик)");
        output.WriteLine(@"  ClubPortableLinker.exe --port --source ""C:\Program Files (x86)\Steam\steam.exe"" (уже установлена)");
        output.WriteLine(@"  ClubPortableLinker.exe --port --source ""C:\Program Files\MyApp"" --plan         (только вердикт, ничего не менять)");
        output.WriteLine("  ClubPortableLinker.exe --port --resume   (продолжить прерванное: состояние лежит в <диск>\\Programs\\.cpl-wizard)");
        output.WriteLine("    --name, --destination   по умолчанию: имя из установщика/папки, <игровой диск>\\Programs\\<имя>");
        output.WriteLine("    --silent                тихая установка (MSI/NSIS/Inno), --first-run-wait N  сколько ждать на первом запуске");
        output.WriteLine("    --yes                   без вопросов (ответы по умолчанию), --full  собрать полный даже при вердикте «не нужен»");
        output.WriteLine("    --no-first-run, --no-drill, --in-image yes|no, --json;  код 0 = готово или пакет не нужен, 2 = проблемы");
        output.WriteLine();
        output.WriteLine("  --- незнакомая программа: линкер разбирается сам ---");
        output.WriteLine(@"  ClubPortableLinker.exe --footprint ""C:\Program Files\HoYoPlay""   (что ей принадлежит и почему: папки, реестр, протоколы,");
        output.WriteLine(@"        службы, файрвол, где путь к играм, догадка режима; --json; --write-recipe — черновик recipes\<id>.json)");
        output.WriteLine(@"  ClubPortableLinker.exe --decide ""C:\Program Files\Незнакомая""   (вердикт по разведке, а не слепое «полный»)");
        output.WriteLine(@"  ClubPortableLinker.exe --learn-games --package ""D:\Programs\Лаунчер""   (по захваченной игре выучить, как лаунчер");
        output.WriteLine("        регистрирует игры; дальше новые подхватит --sync-games/--serve. Первая игра — --reg-snapshot + --reg-capture)");
        output.WriteLine();
        output.WriteLine("  ClubPortableLinker.exe --auto-folder --source \"C:\\Program Files\\Epic Games\" --destination \"E:\\Programs\\Epic\" --name Epic");
        output.WriteLine("  ClubPortableLinker.exe --apply-package --package \"E:\\Programs\\Epic\"");
        output.WriteLine("  ClubPortableLinker.exe --auto-folder --source \"C:\\RAGEMP\" --destination \"E:\\Programs\\RAGEMP\" --name RAGEMP");
        output.WriteLine("  ClubPortableLinker.exe --auto-folder --source \"C:\\Program Files\\Roberts Space Industries\\RSI Launcher\" --destination \"E:\\Programs\\RSI\" --name \"RSI Launcher\"");
        output.WriteLine("  ClubPortableLinker.exe --auto-folder --source \"C:\\Program Files (x86)\\Steam\" --destination \"E:\\Programs\\Steam\" --name Steam --no-apply");
        output.WriteLine("  ClubPortableLinker.exe --reg-snapshot --snapshot \"D:\\Temp\\before-reg.json\"");
        output.WriteLine("  ClubPortableLinker.exe --reg-capture --package \"E:\\Programs\\Epic\" --game \"Game Name\" --snapshot \"D:\\Temp\\before-reg.json\"");
        output.WriteLine("  ClubPortableLinker.exe --preview --source \"C:\\Program Files\\Epic Games\" --name Epic");
        output.WriteLine("  ClubPortableLinker.exe --fs-snapshot --out \"D:\\Temp\\before-fs.json\"");
        output.WriteLine("  --- способ А: снимок ДО установки, установка, сборка по разнице ---");
        output.WriteLine("  ClubPortableLinker.exe --build-from-snapshot --snapshot \"D:\\Temp\\before-fs.json\" --destination \"D:\\Programs\\App\" --name App");
        output.WriteLine("  ClubPortableLinker.exe --build-from-snapshot --snapshot \"D:\\Temp\\before-fs.json\" --destination \"D:\\Programs\\App\" --no-apply");
        output.WriteLine("  ClubPortableLinker.exe --capture-delta --package \"E:\\Programs\\Steam\" --snapshot \"D:\\Temp\\before-fs.json\" --game Dota");
        output.WriteLine("  ClubPortableLinker.exe --capture-delta --package \"E:\\Programs\\Steam\" --snapshot \"D:\\Temp\\before-fs.json\" --apply");
        output.WriteLine("  ClubPortableLinker.exe --plan --config \"D:\\Programs\\BlueStacks\" --profile BlueStacks");
        output.WriteLine("  ClubPortableLinker.exe --plan --json --config \"D:\\Programs\\BlueStacks\" --profile BlueStacks");
        output.WriteLine("  ClubPortableLinker.exe --verify-package --package \"E:\\Programs\\Epic\" --json");
        output.WriteLine("  ClubPortableLinker.exe --export-zip --package \"E:\\Programs\\Epic\" --out \"E:\\Archives\\Epic-portable.zip\"");
        output.WriteLine("  ClubPortableLinker.exe --export-zip --package \"E:\\Programs\\Epic\" --without-login   (для другого человека: без твоего входа в аккаунт)");
        output.WriteLine("  ClubPortableLinker.exe --apply --config \"D:\\Programs\\BlueStacks\" --profile BlueStacks --mode All");
        output.WriteLine("  ClubPortableLinker.exe --apply-package --package \"E:\\Programs\\Epic\" --safe");
        output.WriteLine("  ClubPortableLinker.exe --apply-package --package \"E:\\Programs\\Epic\" --plan   (показать план, ничего не менять)");
        output.WriteLine();
        output.WriteLine("Нужен ли линкер лаунчеру и какой режим — ДО сборки (ничего не меняет):");
        output.WriteLine("  ClubPortableLinker.exe --decide Ubisoft                (не нужен / только reg / полный + почему и что делать)");
        output.WriteLine("  ClubPortableLinker.exe --decide --all                  (таблица по всем известным лаунчерам)");
        output.WriteLine("  ClubPortableLinker.exe --decide Wargaming --in-image yes   (лаунчеры стоят в образе C:; no — не стоят)");
        output.WriteLine("  ClubPortableLinker.exe --check-launcher Ubisoft        (живой откат: что лаунчер забыл, и режим по опыту; всё вернёт назад)");
        output.WriteLine("  ClubPortableLinker.exe --check-launcher \"C:\\папка лаунчера\" --plan   (показать, что будет отложено; --undo — вернуть после обрыва)");
        output.WriteLine("  Без ответа про образ вердикт берёт полный: он работает в обоих случаях. Знания — recipes\\<id>.json");
        output.WriteLine("  (свои кладите в папку recipes рядом с exe). --auto-folder печатает вердикт, если он не «полный»;");
        output.WriteLine("  с --strict не собирает пакет, которому вердикт говорит «не нужен» (код 2).");
        output.WriteLine();
        output.WriteLine("Игры внутри платформы (Ubisoft/EA/Battle.net помнят их в РЕЕСТРЕ — на клиенте он откатывается):");
        output.WriteLine(@"  ClubPortableLinker.exe --reseal --package ""D:\Programs\EA""   (пересчитать целостность после ручной правки)");
        output.WriteLine(@"  ClubPortableLinker.exe --harden-package --package ""D:\Programs\EA"" --apply   (закрыть от записи юзерами: .reg, скрипты, папки служб; код 2 = открыт)");
        output.WriteLine(@"  ClubPortableLinker.exe --clean-package --package ""D:\Programs\EA"" --apply    (убрать чужие и запрещённые ветки реестра в карантин)");
        output.WriteLine(@"  ClubPortableLinker.exe --refresh-profile --package ""D:\Programs\BlueStacks"" --apply   (обновить правила запуска старого пакета)");
        output.WriteLine(@"  ClubPortableLinker.exe --refresh-launcher --package ""D:\Programs\Ubisoft"" --apply   (Run.bat смотрит в папку с номером версии: перевести на актуальную)");
        output.WriteLine(@"  ClubPortableLinker.exe --relayout --package ""D:\Programs\Epic"" --apply   (старая раскладка пакета: переложить папки в Data\)");
        output.WriteLine(@"  ClubPortableLinker.exe --serve --report   (обслуживание + итог в Telegram, бот задаётся в linker.settings.json)");
        output.WriteLine(@"  ClubPortableLinker.exe --adopt-orphans --package ""D:\Programs\Epic"" --apply   (ссылки в пакет, которых нет в манифесте: живые взять, мёртвые снять)");
        output.WriteLine(@"  ClubPortableLinker.exe --audit-ready --package ""D:\Programs\RAGEMP""   (хватит ли пакету библиотек на ЧИСТОМ ПК; код 2 = не хватит)");
        output.WriteLine(@"  ClubPortableLinker.exe --profiles                                       (профили-файлы из папки profiles рядом с exe)");
        output.WriteLine(@"  ClubPortableLinker.exe --check-recipes                                  (рецепты лаунчеров: встроенные и из recipes рядом с exe; код 2 = есть отклонённые)");
        output.WriteLine(@"  ClubPortableLinker.exe --export-profile --package ""D:\Programs\MyApp""  (выгрузить рецепт пакета в файл — правится без пересборки)");
        output.WriteLine();
        output.WriteLine("Ежедневное обслуживание сервера (одна команда на все пакеты):");
        output.WriteLine("  ClubPortableLinker.exe --serve                      (найти пакеты, проверить, забрать reg новых игр)");
        output.WriteLine(@"  ClubPortableLinker.exe --serve --roots ""D:\Programs;E:\Programs""");
        output.WriteLine("  ClubPortableLinker.exe --serve --no-capture         (только отчёт, ничего не менять)");
        output.WriteLine("  ClubPortableLinker.exe --serve --harden             (заодно закрыть открытые пакеты от записи; иначе решает переключатель в «Обслуживании»)");
        output.WriteLine("  ClubPortableLinker.exe --watch                      (быстрый обход: заметить и поправить; его зовёт задача планировщика)");
        output.WriteLine("  ClubPortableLinker.exe --watch-install              (следить в фоне раз в час; выключить: --watch-remove)");
        output.WriteLine(@"  ClubPortableLinker.exe --fix-package --package ""D:\Programs\EA"" --apply   (то же, что кнопка «Починить»; без --apply только показывает)");
        output.WriteLine(@"  ClubPortableLinker.exe --unharden-package --package ""D:\Programs\Steam""   (вернуть права, какими были до закрытия)");
        output.WriteLine("  код 2 = есть проблемы, конфликты путей или игры, которых клиент не увидит");
        output.WriteLine();
        output.WriteLine("Автоподключение на клиентах (задача при загрузке ПК, от SYSTEM; потом сохранить образ C:):");
        output.WriteLine(@"  ClubPortableLinker.exe --client-up-install [--roots ""D:\Programs""]   (ярлыки игр и протоколы лаунчеров работают и без Run.bat)");
        output.WriteLine("  ClubPortableLinker.exe --client-up-remove");
        output.WriteLine();
        output.WriteLine(@"  ClubPortableLinker.exe --shortcuts [--roots ""D:\Programs""]   (ярлыки всех пакетов на рабочий стол)");
        output.WriteLine();
        output.WriteLine("  ClubPortableLinker.exe --list-games   (что вообще установлено на этом ПК и где)");
        output.WriteLine(@"  ClubPortableLinker.exe --scan-games --package ""D:\Programs\Ubisoft""   (что стоит и увидит ли клиент; код 2 = есть невидимые)");
        output.WriteLine(@"  ClubPortableLinker.exe --sync-games --package ""D:\Programs\Ubisoft""   (захватить reg новых игр в пакет;");
        output.WriteLine("      игре, уехавшей на другую букву диска, переписать путь в reg; код 2 = остались игры не на месте)");
        output.WriteLine(@"  ClubPortableLinker.exe --sync-games --package ""D:\Programs\Ubisoft"" --prune   (ещё и убрать reg УДАЛЁННЫХ игр в .portable\Removed;");
        output.WriteLine("      если нет и папки библиотеки — не трогает, тогда --prune --force)");
        output.WriteLine();
        output.WriteLine("Что разъехалось с момента сборки (лаунчер обновился и завёл новые папки):");
        output.WriteLine("  ClubPortableLinker.exe --diff-package --package \"E:\\Programs\\Epic\"   (код 2 = есть новое)");
        output.WriteLine("  ClubPortableLinker.exe --accept-launcher --package \"E:\\Programs\\Epic\"          (версия в пакете и на диске + что нового; код 2 = разошлась)");
        output.WriteLine("  ClubPortableLinker.exe --accept-launcher --package \"E:\\Programs\\Epic\" --apply  (принять новую версию: проверка перестанет говорить launcher_updated)");
        output.WriteLine();
        output.WriteLine("Вернуть как было (снять junction и увезти данные обратно на путь Windows):");
        output.WriteLine("  ClubPortableLinker.exe --restore-package --package \"E:\\Programs\\Epic\"          (только план)");
        output.WriteLine("  ClubPortableLinker.exe --restore-package --package \"E:\\Programs\\Epic\" --apply  (вернуть)");
        output.WriteLine("  Реестр при откате не меняется: прежние значения ключей пакету неизвестны.");
        output.WriteLine();
        output.WriteLine("Игра лежит на диске, а лаунчер её НЕ ВИДИТ (пустая библиотека):");
        output.WriteLine("  ClubPortableLinker.exe --register-games --package \"D:\\Programs\\Ubisoft\"                 (что найдено, план)");
        output.WriteLine("  ClubPortableLinker.exe --register-games --package \"D:\\Programs\\Ubisoft\" --apply         (прописать)");
        output.WriteLine("  ClubPortableLinker.exe --register-games --package \"D:\\Programs\\Ubisoft\" --roots \"D:\\Games\" --apply");
        output.WriteLine("  Линкер опознаёт игру по ЕЁ ФАЙЛАМ (uplay_install.state, .build.info, installerdata.xml,");
        output.WriteLine("  goggame-*.info) и восстанавливает ветки реестра — на этой машине и в пакете.");
        output.WriteLine("  --game-id <номер>: задать номер установки вручную, если определить не вышло.");
        output.WriteLine();
        output.WriteLine("Wargaming и Lesta помнят игры в своём файле, а не в реестре. Пакет для этого не нужен:");
        output.WriteLine("  ClubPortableLinker.exe --register-games --launcher lesta --apply                           (вписать игры на этом ПК)");
        output.WriteLine("  ClubPortableLinker.exe --light-package --launcher lesta --destination \"D:\\Programs\\Lesta\"  (лаунчер в образе C:, игры");
        output.WriteLine("  вписывает Run.bat при каждом запуске; ссылок и .reg нет)");
        output.WriteLine();
        output.WriteLine("Портабл ЛЮБОЙ игры, в том числе не из лаунчера (репак, сборка, просто папка):");
        output.WriteLine("  ClubPortableLinker.exe --portable-game --source \"D:\\Games\\Моя игра\" --destination \"D:\\Programs\\МояИгра\"");
        output.WriteLine("  ClubPortableLinker.exe --portable-game --source \"D:\\Games\\Моя игра\" --destination \"...\" --no-apply");
        output.WriteLine("  Сама игра остаётся на игровом диске; в пакет уезжает то, что живёт на C: и гибнет");
        output.WriteLine("  при откате образа — сейвы, конфиги (Documents, My Games, Saved Games, AppData) и реестр.");
        output.WriteLine();
        output.WriteLine("Переживёт ли пакет откат образа C: (репетиция на этом ПК):");
        output.WriteLine("  ClubPortableLinker.exe --rollback-drill --package \"D:\\Programs\\Ubisoft\"          (только план)");
        output.WriteLine("  ClubPortableLinker.exe --rollback-drill --package \"D:\\Programs\\Ubisoft\" --apply  (репетиция)");
        output.WriteLine("  Ссылки и ветки пакета сносятся (с бэкапом), затем Run.bat обязан вернуть всё сам.");
        output.WriteLine("  Провал = пакет не поднимется после перезагрузки. Код 2 = провал.");
        output.WriteLine("  --no-stop: не закрывать лаунчер после репетиции (посмотреть глазами).");
        output.WriteLine("  --clean-pc: «чистый ПК» — ещё удаляет службы пакета из системы и ждёт окно программы");
        output.WriteLine("    (снимок окна в .portable\\Drill\\launch.png). --snapshot <reg.json из --reg-snapshot ДО установки>:");
        output.WriteLine("    ещё сносит ключи установщика вне пакета (COM и т.п.). --wait <сек>: сколько ждать окно (90).");
        output.WriteLine();
        output.WriteLine("Что пакет реально делал с этой машиной (.portable\\history.jsonl):");
        output.WriteLine("  ClubPortableLinker.exe --history --package \"E:\\Programs\\Epic\"");
        output.WriteLine("  ClubPortableLinker.exe --history --package \"E:\\Programs\\Epic\" --last 20");
        output.WriteLine("  ClubPortableLinker.exe --history --package \"E:\\Programs\\Epic\" --json");
        output.WriteLine();
        output.WriteLine("Для скриптов зовите cpl.cmd рядом с exe — он ждёт завершения и отдаёт код выхода");
        output.WriteLine("(PowerShell при прямом вызове GUI-процесса не ждёт и оставляет $LASTEXITCODE пустым):");
        output.WriteLine("  cpl.cmd --verify-package --package \"E:\\Programs\\Epic\"");
        output.WriteLine();
        output.WriteLine("Режимы: All, Links, Registry, Batches, SafeMode");
    }
}


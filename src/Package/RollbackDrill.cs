using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ClubPortableLinker;

// Репетиция отката образа C: — единственный способ проверить самолечение Run.bat, НЕ имея
// под рукой бездискового клиента. До сих пор Run.bat был проверен только тем, что
// «строки в нём правильные»: живого отката C: не видел никто.
//
// Что делает репетиция: воспроизводит на этой машине ровно то, что делает откат образа —
// junction-ссылки на путях Windows исчезают, ветки реестра пакета исчезают, — а данные в
// пакете на игровом диске остаются нетронутыми. Дальше запускается Run.bat пакета и
// проверяется, вернул ли он всё на место.
//
// Разница с настоящим откатом одна и она названа честно: системные ветки (SOFTWARE\Microsoft
// и подобные) репетиция НЕ удаляет — на рабочей машине это снос куска Windows. На клиенте их
// вернёт образ, а не пакет, так что для проверки пакета они и не нужны.
public static partial class RollbackDrill
{
    private static readonly string RegExePath = Path.Combine(Environment.SystemDirectory, "reg.exe");

    // Служебная папка репетиции внутри пакета: бэкапы веток и список ссылок. Лежит в пакете,
    // а не во временных файлах, чтобы после падения процесса (или выдернутого питания)
    // оператор мог восстановить машину руками — всё нужное рядом с пакетом.
    private const string DrillFolder = "Drill";

    public static DrillResult Run(string packagePath, bool apply, bool stopAfter, Action<string> log, DrillOptions? options = null)
    {
        options ??= new DrillOptions();
        var cancel = options.Cancel;
        void Step(string text) => options.Progress?.Invoke(text);
        var checks = new List<DrillCheck>();
        var portableRoot = ConfigStore.ResolvePortableRoot(packagePath);
        var config = ConfigStore.Load(portableRoot);
        var profile = config.Profiles[0];

        log($"Репетиция отката образа: {profile.Name}");
        log($"Пакет: {portableRoot}");
        log("");

        // 1. Предполётная проверка. Репетиция имеет смысл только на ПРИМЕНЁННОМ пакете:
        // если ссылок нет изначально, сносить нечего и Run.bat нечего чинить.
        var before = PackageVerifier.Verify(portableRoot);
        log($"Состояние до репетиции: {before.StateText}");
        if (before.State != PackageState.Ok)
        {
            var why = before.State == PackageState.NotApplied
                ? "пакет не применён на этом ПК — сначала «--apply-package», иначе сносить нечего"
                : "в пакете есть проблемы — сначала почините их, иначе репетиция покажет их же";
            log($"ОТКАЗ: {why}.");
            foreach (var issue in before.Issues.Where(i => !i.Severity.Equals("info", StringComparison.OrdinalIgnoreCase)).Take(10))
            {
                log($"  [{issue.Severity}] {issue.Code}: {issue.Message}");
            }

            return new DrillResult(false, [new DrillCheck("Предполётная проверка", false, why) { Code = "preflight" }], 0, 0);
        }

        // Чужие ветки в пакете (Telegram/Docker/меню Рабочего стола — реальный случай из
        // пакета EA) репетиция удалять не станет ни при каких условиях: это уже не откат
        // образа, а порча чужой программы. Verify их ловит — если поймал, пакет чистят.
        if (before.Issues.Any(i => i.Code is "registry_foreign_key" or "link_foreign_program"))
        {
            log("ОТКАЗ: в пакете есть чужие ветки/ссылки. Сначала «--clean-package --apply».");
            return new DrillResult(false, [new DrillCheck("Чистота пакета", false, "чужие ветки/ссылки в пакете") { Code = "foreign" }], 0, 0);
        }

        // 2. Что именно снесём. Ссылки берём не из манифеста «как есть», а только те, что
        // реально стоят и ведут В ЭТОТ пакет: чужую ссылку трогать нельзя.
        var links = CollectAppliedLinks(profile);
        var registryKeys = CollectRegistryKeys(profile, out var skippedSystemKeys);

        log($"Ссылок будет снято: {links.Count}");
        foreach (var link in links)
        {
            log($"  {link.Source}  ->  {link.Target}");
        }

        var fileGames = CollectFileGames(portableRoot);
        foreach (var file in fileGames)
        {
            log($"Записей об играх будет убрано из {file.Path}: {file.Games.Count}");
            foreach (var game in file.Games)
            {
                log($"  {game}");
            }
        }

        log($"Веток реестра будет удалено: {registryKeys.Count}");
        foreach (var key in registryKeys)
        {
            log($"  {key}");
        }

        if (skippedSystemKeys.Count > 0)
        {
            log($"Системных веток пропущено: {skippedSystemKeys.Count} (на клиенте их вернёт образ, а не пакет)");
            foreach (var key in skippedSystemKeys)
            {
                log($"  пропуск: {key}");
            }
        }

        // Чистый ПК: службы пакета и следы установщика вне пакета (по снимку до установки).
        var programRoots = ProgramRoots(profile, portableRoot);
        var services = new List<string>();
        var installerKeys = new List<string>();
        if (options.CleanPc)
        {
            log("");
            log("Режим «чистый ПК»: как будто пакет принесли на ПК, где программу никогда не ставили.");
            services = CollectPackageServices(profile, programRoots);
            log($"Служб пакета будет удалено из системы: {services.Count}");
            foreach (var service in services)
            {
                log($"  {service}");
            }

            if (!string.IsNullOrWhiteSpace(options.RegSnapshotPath))
            {
                if (!File.Exists(options.RegSnapshotPath))
                {
                    log($"ОТКАЗ: снимок реестра не найден: {options.RegSnapshotPath}");
                    return new DrillResult(false, [new DrillCheck("Снимок реестра", false, options.RegSnapshotPath)], 0, 0);
                }

                var snapshot = JsonSerializer.Deserialize<RegistryKeySnapshot>(File.ReadAllText(options.RegSnapshotPath))
                    ?? new RegistryKeySnapshot();
                log("Сверяю реестр со снимком до установки…");
                installerKeys = InstallerKeysSinceSnapshot(snapshot, registryKeys, RegistryGameCollector.CurrentKeys());
                log($"Веток установщика вне пакета (на чужом ПК их нет): {installerKeys.Count}");
                foreach (var key in installerKeys.Take(40))
                {
                    log($"  {key}");
                }

                if (installerKeys.Count > 40)
                {
                    log($"  … и ещё {installerKeys.Count - 40}");
                }
            }
            else
            {
                log("Снимка реестра до установки нет — ключи установщика вне пакета не проверяются (--snapshot).");
            }
        }

        var runBat = PackageLayout.RunScript(portableRoot);
        if (!File.Exists(runBat))
        {
            log($"ОТКАЗ: нет Run.bat — чинить откат нечем: {runBat}");
            return new DrillResult(false, [new DrillCheck("Run.bat на месте", false, runBat) { Code = "run_bat_missing" }], 0, 0);
        }

        if (links.Count == 0 && registryKeys.Count == 0 && services.Count == 0 && installerKeys.Count == 0 && fileGames.Count == 0)
        {
            log("ОТКАЗ: сносить нечего — ни применённых ссылок, ни несистемных веток реестра, ни игр в файле лаунчера.");
            return new DrillResult(false, [new DrillCheck("Есть что откатывать", false, "пусто")], 0, 0);
        }

        // 3. Занятые папки. Если лаунчер запущен, Run.bat не сможет пересоздать junction
        // (папка занята) — и репетиция покажет отказ пакета там, где виноват живой процесс.
        var busy = PortableEngine.FindProcessesHoldingSources(profile, includeTargets: true)
            .Concat(fileGames.Where(f => GameFileWriter.LauncherRunning(f.Recipe)).Select(f => f.Recipe.Name)).ToList();
        if (busy.Count > 0)
        {
            log("ОТКАЗ: папки пакета держат живые процессы — сначала Stop.bat:");
            foreach (var process in busy)
            {
                log($"  {process}");
            }

            return new DrillResult(false, [new DrillCheck("Папки свободны", false, string.Join("; ", busy)) { Code = "busy" }], 0, 0);
        }

        if (!apply)
        {
            log("");
            log("Это только план. Реальная репетиция: добавьте --apply.");
            log("Что произойдёт: ссылки снимаются, ветки удаляются (с бэкапом), запускается Run.bat,");
            log("затем проверяется, вернулось ли всё на место. При провале — восстановление из бэкапа.");
            return new DrillResult(true, [new DrillCheck("План построен", true, $"ссылок {links.Count}, веток {registryKeys.Count}")], links.Count, registryKeys.Count);
        }

        if (cancel.IsCancellationRequested)
        {
            return CancelledBeforeStart(log);
        }

        var drillDir = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, DrillFolder);
        Directory.CreateDirectory(drillDir);
        File.Delete(Path.Combine(drillDir, "launch.png")); // снимок прошлой репетиции не должен сойти за сегодняшний
        Step("Сохраняю копии веток реестра…");

        // Настройки, которые человек поменял после сборки, — в пакет: снос их сотрёт, а Run.bat вернёт.
        PackageRegistrySettings.Save(runBat);

        // 4. Бэкап ДО сноса. Единственная страховка: если Run.bat не справится, машину надо
        // вернуть в рабочее состояние, а прежние значения веток иначе взять неоткуда.
        var backups = BackupRegistryKeys(registryKeys, drillDir, log);
        var installerBackups = installerKeys.Count > 0
            ? BackupRegistryKeys(installerKeys, drillDir, log, "installer")
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Ветка в системе ЕСТЬ, а копии нет (диск полон, нет прав) — сносить её нельзя:
        // вернуть будет неоткуда. Отказываемся, пока ничего не тронуто.
        var unsaved = registryKeys.Where(key => !backups.ContainsKey(key) && RunReg($"query \"{key}\"") == 0).ToList();
        if (unsaved.Count > 0)
        {
            log($"ОТКАЗ: не удалось сделать бэкап веток ({unsaved.Count}) — ничего не трогаю. Проверьте место на диске пакета.");
            foreach (var key in unsaved)
            {
                log($"  {key}");
            }

            return new DrillResult(false, [new DrillCheck("Бэкап веток сделан", false, string.Join("; ", unsaved.Take(3))) { Code = "backup" }], 0, 0);
        }

        var serviceStates = services
            .Select(name => CaptureService(name, drillDir))
            .Where(state => state is not null)
            .Select(state => state!)
            .ToList();
        File.WriteAllText(
            Path.Combine(drillDir, "links.json"),
            JsonSerializer.Serialize(links, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));

        // Последнее место, где отменить можно даром: дальше C: уже разобран.
        if (cancel.IsCancellationRequested)
        {
            return CancelledBeforeStart(log);
        }

        PackageHistory.Append(profile, HistoryOperations.DrillStarted, portableRoot,
            note: $"репетиция отката: ссылок {links.Count}, веток {registryKeys.Count}");

        // Пока C: разобран, выйти отсюда можно только через возврат из бэкапа — и по кнопке
        // «Отменить», и при любой ошибке посередине. Раньше исключение после сноса оставляло
        // машину без ссылок и веток.
        var cancelled = false;
        HashSet<int>? pidsBefore = null;
        var removedLinks = 0;
        var removedKeys = 0;
        var removedServices = new List<ServiceState>();
        try
        {
            // 5. Собственно имитация отката образа.
            log("");
            log("=== Имитация отката C: ===");
            Step("Снимаю ссылки и ветки реестра пакета…");
            foreach (var link in links)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    DeleteLinkOnly(link.Source);
                    removedLinks++;
                    log($"  ссылка снята: {link.Source}");
                }
                catch (Exception ex)
                {
                    log($"  НЕ СНЯТА: {link.Source} — {ex.Message}");
                }
            }

            foreach (var file in fileGames)
            {
                cancel.ThrowIfCancellationRequested();
                File.Copy(file.Path, file.Backup(drillDir), overwrite: true);
                var text = GameFileWriter.ReadText(file.Path, out var encoding);
                GameFileWriter.WriteText(file.Path, GameFileWriter.RemoveAll(text, file.Write), encoding);
                log($"  игры убраны из файла: {file.Path}");
            }

            foreach (var key in registryKeys)
            {
                cancel.ThrowIfCancellationRequested();
                if (RunReg($"delete \"{key}\" /f") == 0)
                {
                    removedKeys++;
                    log($"  ветка удалена: {key}");
                }
                else
                {
                    log($"  ветка не удалена (возможно, её и не было): {key}");
                }
            }

            foreach (var service in serviceStates)
            {
                cancel.ThrowIfCancellationRequested();
                if (RemoveService(service.Name, log))
                {
                    removedServices.Add(service);
                }
            }

            var removedInstallerKeys = 0;
            foreach (var key in installerBackups.Keys)
            {
                cancel.ThrowIfCancellationRequested();
                if (RunReg($"delete \"{key}\" /f") == 0)
                {
                    removedInstallerKeys++;
                }
            }

            if (installerBackups.Count > 0)
            {
                log($"  веток установщика удалено: {removedInstallerKeys} из {installerBackups.Count}");
            }

            log($"Снято ссылок: {removedLinks} из {links.Count}, удалено веток: {removedKeys} из {registryKeys.Count}");

            // 6. Самолечение. Запускаем ровно тот файл, который запустится на клубной машине.
            //
            // relink-errors.log Run.bat ведёт сам: туда идут и несозданные ссылки, и ветки,
            // которые не импортировались. Файл живёт между запусками, поэтому запоминаем его
            // ДЛИНУ до старта — по времени модификации судить нельзя (лог мог обновиться
            // предыдущей репетицией в ту же минуту, и сегодняшний прогон провалился бы зря).
            // Следим за ОБОИМИ журналами: старый Run.bat пишет relink-errors.log в корень, новый —
            // .portable\Logs\run.log. Если смотреть один, жалобы другого не видны и проверка
            // «не сообщал об отказах» проходит ложно.
            var runLogs = PackageLayout.RunLogPaths(portableRoot);
            var sizesBefore = runLogs.Select(p => File.Exists(p) ? new FileInfo(p).Length : 0L).ToArray();

            log("");
            log("=== Самолечение: Run.bat ===");
            Step("Run.bat возвращает ссылки и реестр…");
            pidsBefore = CurrentProcessIds();
            var runOk = RunBatch(runBat, portableRoot, log, cancel);
            checks.Add(new DrillCheck("Run.bat отработал", runOk, runBat) { Code = "run_bat" });

            var sizesAfter = runLogs.Select(p => File.Exists(p) ? new FileInfo(p).Length : 0L).ToArray();
            var complaints = runLogs.SelectMany((p, i) => ReadNewComplaints(p, sizesBefore[i])).ToList();
            checks.Add(new DrillCheck("Run.bat не сообщал об отказах", sizesAfter.SequenceEqual(sizesBefore),
                complaints.Count == 0 ? "журнал Run.bat не пополнялся" : string.Join(" | ", complaints.Take(5))) { Code = "complaints" });
            foreach (var complaint in complaints)
            {
                log($"  жалоба Run.bat: {complaint}");
            }

            // 7. Проверка результата.
            log("");
            log("=== Проверка после самолечения ===");
            Step("Проверяю, что всё вернулось…");
            var after = PackageVerifier.Verify(portableRoot);
            log($"Состояние пакета: {after.StateText}");
            foreach (var issue in after.Issues.Where(i => !i.Severity.Equals("info", StringComparison.OrdinalIgnoreCase)).Take(10))
            {
                log($"  [{issue.Severity}] {issue.Code}: {issue.Message}");
            }

            checks.Add(new DrillCheck("Пакет исправен после отката", after.State == PackageState.Ok, after.StateText) { Code = "verify" });

            foreach (var service in removedServices)
            {
                var state = QueryService(service.Name);
                checks.Add(new DrillCheck($"Служба есть в системе: {service.Name}", state.Exists,
                    state.Exists
                        ? $"Run.bat зарегистрировал её сам ({state.State})"
                        : "Run.bat её не регистрирует: на чужом ПК служба появится только после перезагрузки, а если C: откатывается, перезагрузка сотрёт и её") { Code = "service" });
            }


            foreach (var link in links)
            {
                var restored = IsLinkTo(link.Source, link.Target);
                checks.Add(new DrillCheck($"Ссылка восстановлена: {Path.GetFileName(link.Source.TrimEnd('\\'))}", restored, link.Source) { Code = "link" });
            }

            // Ветки сверяем не «существует / нет», а по содержимому: Run.bat импортирует .reg,
            // и если файл в пакете неполный, ветка появится — но без значения, по которому
            // лаунчер находит игру. Живой случай ровно такой: игра «установлена», но невидима.
            foreach (var key in registryKeys)
            {
                var (ok, detail) = VerifyKeyMatchesPackage(key, profile, drillDir, PreRunManagedValues(portableRoot),
                    backups.TryGetValue(key, out var was) ? ParseReg(was) : null);
                checks.Add(new DrillCheck($"Ветка вернулась: {key}", ok, detail) { Code = "registry" });
            }

            foreach (var file in fileGames)
            {
                var back = file.CurrentGames();
                foreach (var game in file.Games)
                {
                    checks.Add(new DrillCheck($"Игра вписана снова: {Path.GetFileName(game)}", back.Contains(game, StringComparer.OrdinalIgnoreCase), $"{game} в {file.Path}") { Code = "games" });
                }
            }

            // Главный смысл всей программы: после отката клиент должен ВИДЕТЬ игры платформы.
            var invisible = CountInvisibleGames(profile, log);
            if (invisible >= 0)
            {
                checks.Add(new DrillCheck("Игры платформы видны", invisible == 0,
                    invisible == 0 ? "невидимых нет" : $"не увидит клиент: {invisible}") { Code = "games" });
            }

            // Запуск проверяем ПОСЛЕ сверки реестра: за время ожидания окна программа вправе
            // переписать свои ветки, и сверка после этого ловила бы поведение программы,
            // а не дыру пакета.
            cancel.ThrowIfCancellationRequested();
            if (options.CleanPc && profile.AllBatches().Any(b => !string.IsNullOrWhiteSpace(b.TargetExe)))
            {
                log("");
                log($"=== Запуск программы (жду окно до {options.LaunchTimeoutSeconds} с) ===");
                var probe = WaitForProgramWindow(programRoots, pidsBefore, drillDir, options, log);
                checks.Add(new DrillCheck("Программа запустилась и открыла окно", probe.Alive, probe.Detail) { Code = "launch" });
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            cancelled = true;
            log("");
            log("Репетицию отменили.");
        }
        catch (Exception ex)
        {
            log($"ОШИБКА посреди репетиции: {ex.Message}");
            checks.Add(new DrillCheck("Репетиция дошла до конца", false, ex.Message) { Code = "error" });
        }

        var success = !cancelled && checks.All(c => c.Ok);

        // 8. Провал — машину не оставляем сломанной. Оператору клуба тут чинить нечем,
        // а на сборочной машине это те самые платформы, которыми пользуются.
        if (!success)
        {
            log("");
            log(cancelled ? "=== ОТМЕНА — возвращаю всё из бэкапа ===" : "=== РЕПЕТИЦИЯ ПРОВАЛЕНА — восстанавливаю из бэкапа ===");
            Step("Возвращаю ссылки и реестр на место…");
            RestoreFromBackup(links, backups, log);
        }

        if (stopAfter)
        {
            var stopBat = Path.Combine(portableRoot, "Stop.bat");
            if (File.Exists(stopBat))
            {
                log("");
                log("Закрываю пакет (Stop.bat), чтобы папки не остались занятыми.");
                Step("Закрываю программу…");
                RunBatch(stopBat, portableRoot, _ => { }, limit: TimeSpan.FromMinutes(2));
            }

            // Лаунчер, которому игра передала запуск, стоит вне пакета, и Stop.bat его не знает.
            if (pidsBefore is not null)
            {
                CloseNewLaunchers(programRoots, pidsBefore, log);
            }
        }

        // Файл лаунчера — тоже состояние этой машины: возвращаем, как был. Лаунчер ещё открыт
        // (--no-stop) — не трогаем: он всё равно перепишет файл при выходе.
        foreach (var file in fileGames.Where(f => !GameFileWriter.LauncherRunning(f.Recipe)))
        {
            File.Copy(file.Backup(drillDir), file.Path, overwrite: true);
            log($"Файл лаунчера возвращён, как был: {file.Path}");
        }

        // Следы установщика и службы возвращаем ВСЕГДА, и при успехе тоже: это состояние
        // сборочной машины, а не пакета, — после проверки она должна остаться как была.
        if (installerBackups.Count > 0 || removedServices.Count > 0)
        {
            log("");
            log("Возвращаю машину как было: ветки установщика и службы.");
            foreach (var (key, file) in installerBackups)
            {
                if (RunReg($"import \"{file}\"") != 0)
                {
                    log($"  ВЕТКА НЕ ВОЗВРАЩЕНА: {key} (бэкап: {file})");
                }
            }

            foreach (var service in removedServices)
            {
                RestoreService(service, log);
            }
        }

        // «Отменено» без сверки — просто слово: смотрим, что ссылки и ветки действительно на месте.
        if (cancelled)
        {
            var lost = links.Where(l => !IsLinkTo(l.Source, l.Target)).Select(l => l.Source)
                .Concat(backups.Keys.Where(key => RunReg($"query \"{key}\"") != 0))
                .Concat(removedServices.Where(s => !QueryService(s.Name).Exists).Select(s => "служба " + s.Name))
                .ToList();
            checks.Clear();
            checks.Add(new DrillCheck("После отмены всё возвращено", lost.Count == 0,
                lost.Count == 0 ? $"ссылок {links.Count}, веток {backups.Count}" : "не вернулось: " + string.Join("; ", lost)) { Code = "cancelled" });
        }

        PackageHistory.Append(profile, HistoryOperations.DrillFinished, portableRoot,
            note: success ? "репетиция пройдена" : cancelled ? "репетиция отменена, восстановлено из бэкапа" : "репетиция ПРОВАЛЕНА, восстановлено из бэкапа");

        log("");
        log("=== ИТОГ РЕПЕТИЦИИ ===");
        foreach (var check in checks)
        {
            log($"  [{(check.Ok ? "OK" : "ПРОВАЛ")}] {check.Name} — {check.Detail}");
        }

        var onlyLaunch = !success && !cancelled && checks.Where(c => !c.Ok).All(c => c.Code == "launch");
        log(success
            ? "Пакет переживает откат образа C:. Самолечение Run.bat работает."
            : cancelled ? "Репетиция отменена, про пакет она ничего не доказала."
            : onlyLaunch ? "Ссылки и реестр Run.bat вернул. Не подтверждён только запуск программы, причина выше."
            : "Пакет НЕ переживает откат образа. Смотрите провалы выше — на рабочем ПК это случится после перезагрузки.");

        return new DrillResult(success, checks, removedLinks, removedKeys) { InstallerKeys = installerKeys, Cancelled = cancelled };
    }

    private static DrillResult CancelledBeforeStart(Action<string> log)
    {
        log("Репетицию отменили до начала: ничего не снято.");
        return new DrillResult(false, [new DrillCheck("После отмены всё возвращено", true, "ничего не снималось") { Code = "cancelled" }], 0, 0) { Cancelled = true };
    }

    private sealed record FileGames(LauncherRecipe Recipe, RecipeRegistryWrite Write, string Path, List<string> Games)
    {
        public string Backup(string drillDir) => System.IO.Path.Combine(drillDir, $"{Recipe.Id}-{System.IO.Path.GetFileName(Path)}");

        public List<string> CurrentGames()
        {
            try
            {
                return File.Exists(Path) ? GameFileWriter.Read(GameFileWriter.ReadText(Path, out _), Write) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                return [];
            }
        }
    }

    // Игры, которые пакет вписывает в файл лаунчера на C:. Файл за ссылкой живёт в пакете и отката
    // не боится. Игру на C: или без папки пакет вписать и не должен — её не ждём.
    private static List<FileGames> CollectFileGames(string portableRoot)
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        return GameFileWriter.RecipesOfPackage(portableRoot)
            .Select(recipe =>
            {
                var write = GameFileWriter.FileWrite(recipe)!;
                var file = new FileGames(recipe, write, GameFileWriter.FilePath(write), []);
                file.Games.AddRange(file.CurrentGames().Where(g => Directory.Exists(g) && !g.StartsWith(system, StringComparison.OrdinalIgnoreCase)));
                return file;
            })
            .Where(f => f.Games.Count > 0 && string.Equals(PlatformGameScanner.ResolveThroughLinks(f.Path), f.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // Ссылки, которые реально применены и ведут в этот пакет. Манифест может описывать
    // больше (игра не установлена, папка не создавалась) — такие сносить нечего.
    private static List<DrillLink> CollectAppliedLinks(AppProfile profile)
    {
        var result = new List<DrillLink>();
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

            // Самовосстанавливающиеся папки в репетицию не берём: лаунчер сносит junction
            // на них сам, так что проверка «ссылка вернулась» проваливалась бы всегда —
            // и провал говорил бы о поведении Battle.net, а не о самолечении пакета.
            if (AutoPortableBuilder.IsSelfHealingFolder(source))
            {
                continue;
            }

            if (IsLinkTo(source, target))
            {
                result.Add(new DrillLink(link.Name, source, target));
            }
        }

        return result;
    }

    // Корневые ветки всех .reg пакета — ровно то, что Run.bat импортирует при каждом запуске.
    // Системные отсеиваем: на рабочей машине их снос — это порча Windows, а не репетиция.
    private static List<string> CollectRegistryKeys(AppProfile profile, out List<string> skippedSystem)
    {
        var keys = new List<string>();
        var all = new List<string>();
        skippedSystem = [];

        foreach (var file in PortableEngine.CollectRegistryFilesForApply(profile))
        {
            string path;
            try
            {
                path = Path.GetFullPath(PathTokens.Expand(file, profile));
            }
            catch
            {
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            all.AddRange(ParseReg(path).Keys);
        }

        // Корни ищем по ВСЕМ файлам сразу, а не внутри каждого. Пакет держит ветки в
        // отдельных .reg (платформа и каждая игра — своим файлом), и родитель с потомком
        // регулярно лежат в разных: у Ubisoft это «…\Ubisoft» и «…\Ubisoft\Launcher\
        // Installs\1875». Пофайловое схлопывание оставляло оба, и после сноса родителя
        // удаление потомка возвращало ошибку — в отчёте появлялся шум про ветки,
        // которых «не было», хотя они только что уехали вместе с корнем.
        foreach (var key in RootKeysOf(all))
        {
            if (IsSystemKey(key))
            {
                skippedSystem.Add(key);
            }
            else
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    // Из набора веток одного файла оставляем только верхние: экспорт ветки рекурсивный,
    // так что удаление корня уносит и подключи, а отдельное удаление подключа лишь шумит.
    internal static List<string> RootKeysOf(IEnumerable<string> keys)
    {
        var all = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all
            .Where(key => !all.Any(other =>
                !string.Equals(other, key, StringComparison.OrdinalIgnoreCase)
                && key.StartsWith(other.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    // Ветки, которые репетиция не удаляет никогда. Две причины: (1) снести их на рабочей
    // машине = сломать Windows или чужую программу; (2) на клубном клиенте их восстановит
    // образ, а не пакет, поэтому к проверке пакета они отношения не имеют.
    internal static bool IsSystemKey(string key)
    {
        var normalized = key.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_CURRENT_USER", "HKCU", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_CLASSES_ROOT", "HKCR", StringComparison.OrdinalIgnoreCase)
            .Replace("HKEY_USERS", "HKU", StringComparison.OrdinalIgnoreCase)
            // 32-битное зеркало — тот же реестр, и стоп-список обязан ловить его так же.
            // Живой прогон на Ubisoft: «SOFTWARE\WOW6432Node\Microsoft\Windows\
            // CurrentVersion\…» проезжал мимо префикса «SOFTWARE\Microsoft» и попадал
            // в список на снос. Для 64-битного пути та же ветка отсеивалась — то есть
            // защита зависела от разрядности лаунчера, а клубные лаунчеры почти все 32-битные.
            .Replace("\\WOW6432Node\\", "\\", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('\\');

        var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);

        // Запись «программа установлена» лежит внутри системной ветки Microsoft, но
        // принадлежит программе, и пакет захватывает её законно (без неё лаунчер считает
        // себя неустановленным). Отсекать её вместе с остальным Microsoft нельзя: тогда
        // репетиция не проверила бы ровно ту ветку, ради которой пакет и собирают.
        if (segments.Length >= 2
            && normalized.Contains("\\CurrentVersion\\Uninstall\\", StringComparison.OrdinalIgnoreCase)
            && !normalized.EndsWith("\\Uninstall", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Корень или один сегмент под корнем (HKLM\SOFTWARE) — снос целого куста.
        if (segments.Length < 3 && !normalized.StartsWith("HKCR\\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] systemPrefixes =
        [
            "HKLM\\SYSTEM", "HKLM\\SAM", "HKLM\\SECURITY", "HKLM\\HARDWARE", "HKLM\\BCD",
            "HKLM\\SOFTWARE\\Microsoft", "HKCU\\Software\\Microsoft",
            "HKLM\\SOFTWARE\\Policies", "HKCU\\Software\\Policies",
            "HKLM\\SOFTWARE\\Classes\\Directory", "HKLM\\SOFTWARE\\Classes\\DesktopBackground",
            "HKCR\\Directory", "HKCR\\DesktopBackground", "HKCR\\*", "HKCR\\Folder",
            "HKU\\.DEFAULT"
        ];

        return systemPrefixes.Any(prefix =>
            normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> BackupRegistryKeys(IReadOnlyList<string> keys, string drillDir, Action<string> log, string folder = "before")
    {
        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var backupDir = Path.Combine(drillDir, folder);
        Directory.CreateDirectory(backupDir);

        for (var i = 0; i < keys.Count; i++)
        {
            var file = Path.Combine(backupDir, $"{i:00}-{SafeFileName(keys[i])}.reg");
            if (RunReg($"export \"{keys[i]}\" \"{file}\" /y") == 0 && File.Exists(file))
            {
                backups[keys[i]] = file;
            }
            else
            {
                log($"  бэкап не сделан (ветки нет в реестре): {keys[i]}");
            }
        }

        log($"Бэкап веток: {backups.Count} из {keys.Count} → {backupDir}");
        return backups;
    }

    // Сверяем ветку в реестре с тем, что лежит в .reg пакета: каждое значение из пакета
    // должно присутствовать в системе с тем же содержимым. Лишнее в системе не мешает —
    // лаунчер дописывает своё, и требовать побайтного равенства значило бы ложные провалы.
    // Значения, которые PortablePreRun.bat сам пишет через «reg add» (путь библиотеки игр,
    // ключи Rockstar для GTA и т.п.). Они НАМЕРЕННО отличаются от снимка сборочного ПК —
    // PreRun подставляет игровой диск этого ПК, поэтому сверять их с .reg нельзя.
    // Имя значения через переменную (%GTA_VALUE%) — под управлением вся ветка («*»).
    internal static HashSet<string> PreRunManagedValues(string portableRoot)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(portableRoot, ConfigStore.PortableDirectoryName, "PortablePreRun.bat");
        string text;
        try
        {
            text = File.Exists(path) ? File.ReadAllText(path) : "";
        }
        catch
        {
            return result;
        }

        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     text, "^[ \\t]*(?:if [^\\r\\n]*?)?reg\\s+add\\s+\"([^\"]+)\"\\s+/v\\s+(\"[^\"]*\"|\\S+)",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline))
        {
            var key = ExpandHive(SubstituteSetVariables(match.Groups[1].Value, text).TrimEnd('\\'));
            if (key.Contains('%'))
            {
                continue;   // ключ не вычислить без запуска — не гадаем
            }

            var name = match.Groups[2].Value.Trim('"');
            result.Add(key + "|" + (name.Contains('%') ? "*" : name));
        }

        return result;
    }

    // %VAR% в ключе — из строк «set "VAR=значение"» того же PreRun (значение без переменных).
    private static string SubstituteSetVariables(string value, string script)
    {
        return System.Text.RegularExpressions.Regex.Replace(value, "%([A-Za-z_][A-Za-z0-9_]*)%", m =>
        {
            var set = System.Text.RegularExpressions.Regex.Matches(
                    script, "set\\s+\"" + m.Groups[1].Value + "=([^\"%]*)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .LastOrDefault();
            return set is null ? m.Value : set.Groups[1].Value;
        });
    }

    private static string ExpandHive(string key)
    {
        foreach (var (shortName, longName) in new[] { ("HKCU", "HKEY_CURRENT_USER"), ("HKLM", "HKEY_LOCAL_MACHINE"), ("HKCR", "HKEY_CLASSES_ROOT"), ("HKU", "HKEY_USERS") })
        {
            if (key.StartsWith(shortName + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return longName + key[shortName.Length..];
            }
        }

        return key;
    }

    internal static (bool Ok, string Detail) VerifyKeyMatchesPackage(string key, AppProfile profile, string drillDir, ISet<string>? managed = null,
        IReadOnlyDictionary<string, Dictionary<string, string>>? before = null)
    {
        var expected = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        // Сохранённые настройки Run.bat накладывает поверх .reg пакета — ждём именно их.
        foreach (var file in PortableEngine.CollectRegistryFilesForApply(profile).Concat(PackageRegistrySettings.Files(profile)))
        {
            string path;
            try
            {
                path = Path.GetFullPath(PathTokens.Expand(file, profile));
            }
            catch
            {
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            foreach (var (parsedKey, values) in ParseReg(path))
            {
                if (!parsedKey.Equals(key, StringComparison.OrdinalIgnoreCase)
                    && !parsedKey.StartsWith(key.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!expected.TryGetValue(parsedKey, out var bucket))
                {
                    bucket = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    expected[parsedKey] = bucket;
                }

                foreach (var (name, value) in values)
                {
                    bucket[name] = value;
                }
            }
        }

        var actualFile = Path.Combine(drillDir, "after.reg");
        if (RunReg($"export \"{key}\" \"{actualFile}\" /y") != 0 || !File.Exists(actualFile))
        {
            return (false, "ветки нет в реестре — Run.bat её не импортировал");
        }

        var actual = ParseReg(actualFile);
        // Пакет собран под другим пользователем или программа обновилась: Run.bat подставил папку
        // этого пользователя и свежую версию, так и должно быть.
        var userPaths = PortableEngine.PackageUserFolders(profile).Count > 0;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Ветку репетиция удалила, вернуть её мог только Run.bat. Если в ней снова то, что было до
        // репетиции, а не то, что в пакете, значит программа успела открыться и переписать значение сама.
        var own = new List<string>();

        foreach (var (expectedKey, expectedValues) in expected)
        {
            if (!actual.TryGetValue(expectedKey, out var actualValues))
            {
                return (false, $"нет подключа {expectedKey}");
            }

            foreach (var (name, value) in expectedValues)
            {
                if (managed is not null && (managed.Contains(expectedKey + "|" + name) || managed.Contains(expectedKey + "|*")))
                {
                    continue;   // это значение ставит PreRun под диск этого ПК
                }

                Dictionary<string, string>? beforeValues = null;
                before?.TryGetValue(expectedKey, out beforeValues);
                string? old = null;
                beforeValues?.TryGetValue(name, out old);
                if (!actualValues.TryGetValue(name, out var current))
                {
                    if (beforeValues is not null && old is null)
                    {
                        own.Add(name);
                        continue;
                    }

                    return (false, $"нет значения «{name}» в {expectedKey}");
                }

                if (!string.Equals(CanonicalValue(current), CanonicalValue(value), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(CanonicalValue(current), CanonicalValue(VersionFolder.RebaseToCurrent(profile, value)), StringComparison.OrdinalIgnoreCase)
                    && !(userPaths && string.Equals(CanonicalValue(current), CanonicalValue(RegistryExportFix.RebaseUserPaths(value, home)), StringComparison.OrdinalIgnoreCase)))
                {
                    if (old is not null && string.Equals(CanonicalValue(current), CanonicalValue(old), StringComparison.OrdinalIgnoreCase))
                    {
                        own.Add(name);
                        continue;
                    }

                    return (false, $"значение «{name}» разошлось: в пакете {Shorten(value)}, в реестре {Shorten(current)}");
                }
            }
        }

        var count = expected.Sum(pair => pair.Value.Count);
        return (true, $"значений сверено: {count}"
            + (own.Count > 0 ? $"; программа сама меняет: {string.Join(", ", own.Take(5))}" : ""));
    }

    // Разбор .reg (экспорт reg.exe — UTF-16 LE с BOM). Возвращает ветка → (имя → значение).
    // Своего декодера типов нет и не нужно: сравниваем сырые строки одного и того же
    // формата — файл из пакета против свежего экспорта той же ветки.
    internal static Dictionary<string, Dictionary<string, string>> ParseReg(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, DetectEncoding(path));
        }
        catch
        {
            return result;
        }

        Dictionary<string, string>? current = null;
        var buffer = new StringBuilder();
        var insideString = false;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();

            // Продолжение уже начатого значения. Два разных случая, и путать их нельзя:
            // hex переносится обратным слешем и склеивается без разделителя, а СТРОКОВОЕ
            // значение переносится буквальным CRLF внутри кавычек — там перевод строки
            // является частью данных.
            if (buffer.Length > 0)
            {
                if (insideString)
                {
                    buffer.Append('\n').Append(line);
                    if (!IsIncompleteString(buffer.ToString()))
                    {
                        AddValue(current, buffer.ToString());
                        buffer.Clear();
                        insideString = false;
                    }

                    continue;
                }

                if (line.EndsWith('\\'))
                {
                    buffer.Append(line.TrimEnd('\\').Trim());
                    continue;
                }

                buffer.Append(line.Trim());
                AddValue(current, buffer.ToString());
                buffer.Clear();
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';'))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                var key = trimmed.Trim('[', ']').TrimStart('-');
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                result[key] = current;
                continue;
            }

            if (current is null || !trimmed.Contains('='))
            {
                continue;
            }

            if (trimmed.EndsWith('\\'))
            {
                buffer.Append(trimmed.TrimEnd('\\').Trim());
                continue;
            }

            // REG_SZ с переводами строк внутри: «reg export» пишет их буквально, и значение
            // занимает несколько строк файла. Живой случай — описание Battle.net на три
            // абзаца в ветке Capabilities. Построчный разбор обрывал такое значение на
            // первой строке, и сверка после самолечения объявляла провал на здоровой ветке.
            if (IsIncompleteString(trimmed))
            {
                buffer.Append(trimmed);
                insideString = true;
                continue;
            }

            AddValue(current, trimmed);
        }

        if (buffer.Length > 0)
        {
            AddValue(current, buffer.ToString());
        }

        return result;
    }

    // Одно и то же значение реестра записывается в .reg по-разному, и сравнивать сырые
    // строки нельзя. Строку с переводами строк пакет хранит как hex(1) (иначе «reg import»
    // вернул бы пустоту — см. RegistryExportFix), а свежий экспорт той же ветки пишет её
    // текстом. Без приведения к общему виду репетиция объявляла провал на ветке, которую
    // Run.bat восстановил ПРАВИЛЬНО, — и это хуже пропущенной ошибки: оператор перестаёт
    // верить проверке.
    internal static string CanonicalValue(string raw)
    {
        var value = raw.Trim();

        // REG_SZ / REG_EXPAND_SZ, записанные байтами UTF-16LE.
        foreach (var prefix in new[] { "hex(1):", "hex(2):" })
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var bytes = value[prefix.Length..]
                    .Replace("\\", "").Replace("\n", "").Replace("\r", "").Replace(" ", "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => Convert.ToByte(part, 16))
                    .ToArray();
                return NormalizeNewlines(Encoding.Unicode.GetString(bytes).TrimEnd('\0'));
            }
            catch
            {
                return value;
            }
        }

        if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2)
        {
            var inner = value[1..^1];
            var text = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length && (inner[i + 1] == '\\' || inner[i + 1] == '"'))
                {
                    text.Append(inner[i + 1]);
                    i++;
                    continue;
                }

                text.Append(inner[i]);
            }

            return NormalizeNewlines(text.ToString());
        }

        return value;
    }

    // Реестр хранит CRLF, разбор файла даёт LF — на сравнение это влиять не должно.
    private static string NormalizeNewlines(string value)
    {
        return value.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    // Значение открыло кавычку и не закрыло её: число НЕэкранированных кавычек нечётно.
    private static bool IsIncompleteString(string line)
    {
        var separator = line.IndexOf('=');
        if (separator < 0)
        {
            return false;
        }

        var value = line[(separator + 1)..];
        var quotes = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '"')
            {
                continue;
            }

            // Кавычка экранирована, если ей предшествует НЕЧЁТНОЕ число слешей подряд.
            var slashes = 0;
            for (var j = i - 1; j >= 0 && value[j] == '\\'; j--)
            {
                slashes++;
            }

            if (slashes % 2 == 0)
            {
                quotes++;
            }
        }

        return quotes % 2 == 1;
    }

    private static void AddValue(Dictionary<string, string>? bucket, string line)
    {
        if (bucket is null)
        {
            return;
        }

        var separator = line.IndexOf('=');
        if (separator <= 0)
        {
            return;
        }

        var name = line[..separator].Trim().Trim('"');
        var value = line[(separator + 1)..].Trim();
        bucket[name] = value;
    }

    private static Encoding DetectEncoding(string path) => RegistryExportFix.DetectEncoding(path);

    // Сколько игр платформы клиент не увидит после отката. -1 = платформа без игр
    // (обычная программа), проверка неприменима.
    private static int CountInvisibleGames(AppProfile profile, Action<string> log)
    {
        try
        {
            var coverage = GameSync.Analyze(profile, _ => { });
            if (coverage.Count == 0)
            {
                return -1;
            }

            foreach (var item in coverage)
            {
                log($"  игра: {item.Game.Name} — {(item.VisibleOnClient ? "видна на клиенте" : "НЕ УВИДИТ КЛИЕНТ")}");
            }

            return coverage.Count(item => !item.VisibleOnClient);
        }
        catch (Exception ex)
        {
            log($"  проверка игр не выполнена: {ex.Message}");
            return -1;
        }
    }

    private static void RestoreFromBackup(IReadOnlyList<DrillLink> links, IReadOnlyDictionary<string, string> backups, Action<string> log)
    {
        foreach (var link in links)
        {
            if (IsLinkTo(link.Source, link.Target))
            {
                continue;
            }

            try
            {
                if (Directory.Exists(link.Source) || File.Exists(link.Source))
                {
                    DeleteLinkOnly(link.Source);
                }

                var parent = Path.GetDirectoryName(link.Source);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                RunProcess("cmd.exe", $"/c mklink /J \"{link.Source}\" \"{link.Target}\"");
                log($"  ссылка восстановлена вручную: {link.Source}");
            }
            catch (Exception ex)
            {
                log($"  НЕ ВОССТАНОВЛЕНА: {link.Source} — {ex.Message}");
            }
        }

        foreach (var (key, file) in backups)
        {
            if (RunReg($"import \"{file}\"") == 0)
            {
                log($"  ветка восстановлена из бэкапа: {key}");
            }
            else
            {
                log($"  ВЕТКА НЕ ВОССТАНОВЛЕНА: {key} (бэкап: {file})");
            }
        }
    }

    private static bool RunBatch(string batchPath, string workingDirectory, Action<string> log, CancellationToken cancel = default, TimeSpan? limit = null)
    {
        // Вывод забираем ЧЕРЕЗ ФАЙЛ, а не через пайп. Run.bat заканчивается `start`, и
        // запущенный лаунчер наследует хэндлы вывода: ReadToEnd() на пайпе не возвращался,
        // пока жив Battle.net, — репетиция висела до внешнего таймаута, оставляя машину
        // с половиной снятых ссылок. Файл лаунчер тоже наследует, но чтению это не мешает.
        //
        // Имя файла — своё на каждый батник и каждый запуск. Лаунчер, запущенный Run.bat,
        // держит унаследованный хэндл run-output.log открытым, и Stop.bat с тем же файлом
        // не мог даже стартовать (cmd не открывал его на запись): репетиция писала
        // «закрываю пакет», а программа оставалась висеть с занятыми папками.
        var outputFile = Path.Combine(Path.GetDirectoryName(batchPath) ?? workingDirectory,
            ConfigStore.PortableDirectoryName, DrillFolder,
            $"{Path.GetFileNameWithoutExtension(batchPath).ToLowerInvariant()}-output-{DateTime.Now:HHmmss}.log");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);

            // Логи прошлых репетиций не копим. Занятый (его держит живая программа) просто
            // пропускаем — он уйдёт в следующий раз.
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(outputFile)!, "*-output*.log"))
            {
                try
                {
                    File.Delete(old);
                }
                catch
                {
                    // занят — не страшно
                }
            }

            var info = new ProcessStartInfo("cmd.exe", $"/c \"\"{batchPath}\" > \"{outputFile}\" 2>&1\"")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // Батник при ошибке ждёт человека (pause/timeout). Здесь человека нет — без
            // этой переменной репетиция висела бы до своего пятиминутного таймаута.
            info.Environment["CPL_NOPAUSE"] = "1";

            using var process = Process.Start(info);
            if (process is null)
            {
                log("  не удалось запустить cmd.exe");
                return false;
            }

            // Run.bat заканчивается `start`, то есть сам возвращается быстро; пять минут —
            // запас на robocopy-free случай, когда junction создаются по одной.
            // Недождавшийся батник обязательно гасим: живой, он ставил бы ссылки наперегонки с
            // восстановлением из бэкапа.
            var wait = limit ?? TimeSpan.FromMinutes(5);
            var clock = Stopwatch.StartNew();
            while (!process.WaitForExit(250))
            {
                if (!cancel.IsCancellationRequested && clock.Elapsed < wait)
                {
                    continue;
                }

                KillTree(process);
                cancel.ThrowIfCancellationRequested();
                log($"  {Path.GetFileName(batchPath)} не завершился за {wait.TotalMinutes:0} мин, остановлен");
                return false;
            }

            var stdout = ReadBatchOutput(outputFile);

            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var text = line.TrimEnd('\r');
                if (text.Trim().Length > 0)
                {
                    log($"  | {text}");
                }
            }

            // Батник может честно отработать и вернуть 0, напечатав [ОШИБКА] в тело —
            // именно так :relink сообщает, что ссылку создать не вышло.
            if (stdout.Contains("[ОШИБКА]", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"  запуск не удался: {ex.Message}");
            return false;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // уже закрылся сам
        }
    }

    // Только то, что Run.bat дописал В ЭТОТ раз: читаем хвост с прежней длины файла.
    private static List<string> ReadNewComplaints(string logPath, long offset)
    {
        var result = new List<string>();
        try
        {
            if (!File.Exists(logPath))
            {
                return result;
            }

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Ничего не дописано — и читать нечего. Без этой проверки файл читался
            // С НАЧАЛА, и в отчёт успешной репетиции попадали прошлогодние жалобы.
            if (offset >= stream.Length)
            {
                return result;
            }

            if (offset > 0)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length > 0)
                {
                    result.Add(line.Trim());
                }
            }
        }
        catch
        {
            // лог недоступен — жалоб не покажем, но провал всё равно виден по размеру
        }

        return result;
    }

    // Батник пишет в консольной кодировке (chcp 65001 в шапке, но сообщения cmd об ошибках
    // приходят в OEM). Файл может быть ещё открыт наследником — читаем разделяемо.
    private static string ReadBatchOutput(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static bool IsLinkTo(string source, string target)
    {
        try
        {
            if (!Directory.Exists(source) && !File.Exists(source))
            {
                return false;
            }

            if (!File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            var resolved = Directory.ResolveLinkTarget(source, returnFinalTarget: false)?.FullName;
            return !string.IsNullOrEmpty(resolved)
                && string.Equals(resolved.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteLinkOnly(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path);
            return;
        }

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
            return;
        }

        File.Delete(path);
    }

    private static int RunReg(string arguments)
    {
        return RunProcess(RegExePath, arguments);
    }

    private static int RunProcess(string fileName, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(info);
            if (process is null)
            {
                return -1;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromMinutes(2));
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static string SafeFileName(string value)
    {
        var name = value.Replace('\\', '-').Replace(':', '-');
        foreach (var bad in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(bad, '_');
        }

        return name.Length > 80 ? name[^80..] : name;
    }

    private static string Shorten(string value)
    {
        return value.Length <= 60 ? value : value[..57] + "...";
    }
}

public sealed record DrillLink(string Name, string Source, string Target);

public sealed record DrillCheck(string Name, bool Ok, string Detail)
{
    // Код провала для самопочинки (PackageSelfFix): по тексту проверки лечение не подбирают.
    public string Code { get; init; } = "";
}

public sealed record DrillResult(bool Success, IReadOnlyList<DrillCheck> Checks, int RemovedLinks, int RemovedKeys)
{
    // Ветки, которые появились после установки, но в пакет не попали: первый кандидат на
    // «чего не хватило», если программа без них не запустилась.
    public IReadOnlyList<string> InstallerKeys { get; init; } = [];

    // Отменил человек: это не провал пакета, а незаконченная проверка.
    public bool Cancelled { get; init; }
}

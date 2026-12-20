namespace ClubPortableLinker;

// Итог обслуживания одного пакета.
public sealed record PackageServiceResult(
    string PackagePath,
    string ProfileName,
    PackageState State,
    int GamesTotal,
    int GamesInvisibleBefore,
    int GamesCaptured,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> PortabilityIssues,
    IReadOnlyList<string> ImageNeeds);

// Ежедневное обслуживание игрового сервера одной командой.
//
// Клубная жизнь устроена так: почти каждый день на сервер ставят новые игры и обновляют
// платформы. Дальше нужно, чтобы бездисковые клиенты это увидели — а значит после каждой
// установки кто-то должен вспомнить про снимок реестра, захват веток игры и пересборку
// Run.bat. Держать это в голове ежедневно нельзя: рано или поздно игру забудут, и клиент
// покажет пустую библиотеку.
//
// Поэтому вся рутина сведена к одному проходу: найти пакеты → проверить → забрать реестр
// новых игр → пересобрать батники → сказать, что именно клиенты не увидят.
public static class ServerMaintenance
{
    public static IReadOnlyList<PackageServiceResult> Run(
        IReadOnlyList<string> packages,
        bool captureNewGames,
        Action<string> log)
    {
        var results = new List<PackageServiceResult>();

        foreach (var package in packages)
        {
            log("");
            log($"=== {package}");
            var problems = new List<string>();
            var profileName = Path.GetFileName(package.TrimEnd('\\'));
            var state = PackageState.Broken;
            var total = 0;
            var invisibleBefore = 0;
            var captured = 0;

            try
            {
                var report = PackageVerifier.Verify(package);
                state = report.State;
                profileName = report.ProfileName ?? profileName;
                log($"  состояние: {report.StateText}");

                foreach (var issue in report.Issues.Where(i =>
                             i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase)))
                {
                    problems.Add($"{issue.Code}: {issue.Message}");
                    log($"  ✖ {issue.Code}: {issue.Message}");
                }

                // Заготовка, вытесненная другим пакетом: не ошибка, но оператору надо видеть
                // и строку, и что её можно убрать — иначе «не применён» вечно висит без причины.
                foreach (var issue in report.Issues.Where(i => i.Code is "package_superseded" or "package_empty"))
                {
                    problems.Add($"{issue.Code}: {issue.Message}");
                    log($"  ⚠ {issue.Message}");
                }

                var config = ConfigStore.Load(package);
                var profile = config.Profiles[0];
                var coverage = GameSync.Analyze(profile);
                total = coverage.Count;
                invisibleBefore = coverage.Count(c => !c.VisibleOnClient);

                if (total > 0)
                {
                    log($"  игр в платформе: {total}, не увидит клиент: {invisibleBefore}");
                }

                // Захват только если пакет цел: у сломанного сначала чинят ссылки, иначе
                // reg-файлы лягут в пакет, которым всё равно нельзя пользоваться.
                if (captureNewGames && invisibleBefore > 0 && state != PackageState.Broken)
                {
                    var portableRoot = PathTokens.Expand(profile.PortableRoot, profile);
                    captured = GameSync.Sync(profile, portableRoot, line => log("  " + line));
                    if (captured > 0)
                    {
                        ConfigStore.SavePackage(profile.ConfigDirectory, config);
                        var batch = PortableEngine.Execute(
                            profile, new ExecutionOptions(true, OperationMode.Batches), line => log("  " + line));
                        PackageIntegrity.Write(portableRoot, line => log("  " + line));

                        if (batch.Success)
                        {
                            log($"  + захвачено игр: {captured}, Run.bat пересобран");
                        }
                        else
                        {
                            // Захват без пересборки батника бесполезен: на клиенте reg не применится.
                            problems.Add("reg игр захвачен, но Run.bat пересобрать не удалось");
                            state = PackageState.Broken;
                            log("  ✖ reg игр захвачен, но Run.bat пересобрать не удалось — пакет неполный");
                        }
                    }
                }
                else if (invisibleBefore > 0 && state == PackageState.Broken)
                {
                    log("  захват пропущен: сначала почините пакет");
                }

                // Пакет не протухает: игры не на месте и обновившийся лаунчер.
                //  • Игру, уехавшую на другую букву, переписываем сами, но только на диск, где
                //    лежит САМ пакет: значит, переназвали весь игровой диск. Нашлась на чужом
                //    диске — это может быть временно воткнутая флешка/USB-диск, решает оператор.
                //  • Удалённые игры ночью НЕ убираем: это решение оператора (--sync-games --prune
                //    или кнопка «Исправить»), обход только говорит о них.
                if (state != PackageState.Broken)
                {
                    var tidyRoot = PathTokens.Expand(profile.PortableRoot, profile);
                    var tidy = GameStalenessCheck.Tidy(
                        profile, tidyRoot, prune: false, apply: captureNewGames, line => log(line),
                        onlyToRoot: Path.GetPathRoot(Path.GetFullPath(package)));
                    if (captureNewGames && tidy.Retargeted > 0)
                    {
                        ConfigStore.SavePackage(profile.ConfigDirectory, config);
                        PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), line => log("  " + line));
                        PackageIntegrity.Write(tidyRoot, line => log("  " + line));
                        log($"  ↻ игр переписано на диск пакета: {tidy.Retargeted}");
                    }
                }

                foreach (var issue in report.Issues.Where(i => i.Code == "launcher_updated"))
                {
                    log($"  ⚠ {issue.Message}");
                }

                // Доверие: только у пакета, чья целостность сошлась, — иначе мы бы «узаконили»
                // подложенный файл новыми суммами и закрытыми правами. --no-capture = «только
                // отчёт»: тогда ничего не меняем, находка остаётся в проверке.
                if (captureNewGames && !report.Issues.Any(i => i.Code is "integrity_mismatch" or "registry_forbidden_key"))
                {
                    var trustRoot = PathTokens.Expand(profile.PortableRoot, profile);
                    if (PackageIntegrity.NeedsUpgrade(trustRoot))
                    {
                        PackageIntegrity.Write(trustRoot, _ => { });
                        log("  контроль целостности расширен: скрипты запуска .portable теперь под ним");
                    }

                    // Старый пакет без отметки версии лаунчера — ставим (только целому пакету:
                    // у сломанного exe может быть не тот, и мы «запомнили» бы мусор).
                    if (state != PackageState.Broken && profile.LauncherStamps is not { Count: > 0 }
                        && LauncherStamps.EnsureStamped(profile) > 0)
                    {
                        ConfigStore.SavePackage(profile.ConfigDirectory, config);
                        PackageIntegrity.Write(trustRoot, _ => { });
                        log("  запомнил версию лаунчера: теперь проверка заметит его обновление");
                    }

                    // Run.bat старого поколения — пересобрать: данные не трогаются, меняются только
                    // батники. Сломанный пакет не трогаем — сначала его чинят.
                    if (state != PackageState.Broken && report.Issues.Any(i => i.Code == "batch_outdated"))
                    {
                        var rebuilt = PortableEngine.Execute(
                            profile, new ExecutionOptions(true, OperationMode.Batches), line => log("  " + line));
                        PackageIntegrity.Write(trustRoot, _ => { });
                        log(rebuilt.Success
                            ? "  Run.bat был старой версии — пересобран (защита robocopy, автоподключение, фильтр .reg)"
                            : "  ✖ Run.bat старой версии пересобрать не удалось");
                        if (!rebuilt.Success)
                        {
                            problems.Add("batch_outdated: Run.bat старой версии пересобрать не удалось");
                        }
                    }

                    if (report.Issues.Any(i => i.Code == "package_acl_weak"))
                    {
                        log("  пакет был открыт юзерам на запись — закрываю (служебные файлы и папки служб)");
                        if (!PackageAcl.Harden(trustRoot, profile, line => log("  " + line)))
                        {
                            problems.Add("package_acl_weak: не удалось закрыть пакет от записи юзерами");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add(ex.Message);
                log("  ✖ " + ex.Message);
                // Сбой обслуживания — это проблема пакета, а не «состояние осталось прежним».
                // Раньше state сохранял прежнее значение (Ok/NotApplied), и ночная сводка
                // писала «с проблемами: 0» при видимой ошибке на экране.
                state = PackageState.Broken;
            }

            // Переносимость проверяем ЗДЕСЬ, а не отдельной командой, которую надо помнить.
            // Иначе дефект живёт до первой раздачи пакета по клубу: на сервере всё работает,
            // а на клиентах программа ищет данные по пути сборщика.
            var portability = new List<string>();
            var imageNeeds = new List<string>();
            try
            {
                var readiness = ReadinessAudit.Inspect(package, _ => { });

                foreach (var item in readiness.Missing)
                {
                    portability.Add($"нет библиотеки {item.Dll} (нужна для {string.Join(", ", item.NeededBy.Take(2))})");
                }

                if (readiness.PackagePathRefs.Count > 0)
                {
                    portability.Add($"в настройках зашит путь пакета ({readiness.PackagePathRefs.Count} файлов, напр. {readiness.PackagePathRefs[0].File})");
                }

                if (readiness.UserPathRefs.Count > 0)
                {
                    portability.Add($"в настройках зашит профиль сборщика ({readiness.UserPathRefs.Count} файлов, напр. {readiness.UserPathRefs[0].File})");
                }

                imageNeeds.AddRange(readiness.ImageNeeds.Select(n => n.Kind == "служба" ? $"служба {n.Name}" : n.Name));

                foreach (var line in portability)
                {
                    log($"  ⚠ переносимость: {line}");
                }

                foreach (var need in imageNeeds)
                {
                    log($"  ▸ нужно в образе: {need}");
                }
            }
            catch (Exception ex)
            {
                // Проверка переносимости не должна ронять ежедневный обход.
                log($"  проверка переносимости пропущена: {ex.Message}");
            }

            results.Add(new PackageServiceResult(
                package, profileName, state, total, invisibleBefore, captured, problems, portability, imageNeeds));
        }

        return results;
    }

    // Два пакета, претендующие на один путь Windows, — тихий способ потерять игру: второй
    // перебивает junction на себя, и лаунчер начинает смотреть в чужую (часто пустую) папку.
    // Так у нас уже ломался OpenTTD, поэтому обслуживание ищет такие пары заранее.

    // Висячие junction: ссылка на пути Windows стоит, а её цель недоступна (не смонтировался
    // игровой диск, папку пакета унесли/переименовали).
    //
    // Зачем отдельная проверка: обслуживание обходит НАЙДЕННЫЕ пакеты, а пакет на пропавшем
    // диске найти нельзя — он просто исчезает из отчёта, и сервер рапортует «проблем 0» при
    // сломанной машине. Поймано живьём: отвалился диск D:, три платформы (Epic, Battle.net,
    // EA) остались висячими ссылками, а --serve отчитался «исправно». Для клуба это худший
    // случай — смена начинается с неработающих игр.
    //
    // Смотрим ВЕРХНИЙ уровень типовых корней: туда линкер и ставит ссылки, а рекурсия по
    // Program Files стоила бы секунд на каждом запуске.
    /// <summary>Висячая ссылка: где стоит, куда ведёт и подключён ли её диск.</summary>
    public sealed record DanglingLink(string Link, string Target, bool DriveReady);

    public static IReadOnlyList<DanglingLink> FindDanglingLinks(Action<string> log)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        };

        var found = new List<DanglingLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (var dir in children)
            {
                if (!seen.Add(dir))
                {
                    continue;
                }

                try
                {
                    var info = new DirectoryInfo(dir);
                    if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        continue;
                    }

                    var target = info.LinkTarget;
                    if (string.IsNullOrWhiteSpace(target) || Directory.Exists(target))
                    {
                        continue;
                    }

                    var targetDrive = Path.GetPathRoot(target);
                    var driveReady = !string.IsNullOrEmpty(targetDrive) && Directory.Exists(targetDrive);
                    found.Add(new DanglingLink(dir, target, driveReady));
                }
                catch
                {
                    // Недоступную папку пропускаем: проверка не должна падать из-за прав.
                }
            }
        }

        if (found.Count == 0)
        {
            log("  висячих ссылок нет");
            return found;
        }

        // Две разные беды с разным лечением, и путать их нельзя:
        //   диска нет   — данные целы, лежат на неподключённом томе. Подключить и всё поедет.
        //   диск есть, а папки нет — пакет переехал/удалён, ссылка мусорная, её надо убрать.
        // Раньше на оба случая писалось «подключите диск» — по второму оператор ждал бы диск,
        // которого не существует.
        var offline = found.Where(x => !x.DriveReady).ToList();
        var stale = found.Where(x => x.DriveReady).ToList();

        log($"  ВИСЯЧИХ ССЫЛОК: {found.Count} — программы по этим путям не запустятся");

        if (offline.Count > 0)
        {
            var drives = string.Join(", ", offline
                .Select(x => Path.GetPathRoot(x.Target) ?? "?")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x));
            log($"  ▸ Диск не подключён ({drives}) — ссылок: {offline.Count}. Данные целы, подключите диск.");
            foreach (var item in offline)
            {
                log($"      {item.Link}  ->  {item.Target}");
            }
        }

        if (stale.Count > 0)
        {
            log($"  ▸ Папка пакета не найдена, хотя диск на месте — ссылок: {stale.Count}.");
            log("      Пакет переехал или удалён. Ссылку нужно убрать вручную (rmdir на самой ссылке).");
            foreach (var item in stale)
            {
                log($"      {item.Link}  ->  {item.Target}");
            }
        }

        return found;
    }

    public static IReadOnlyList<string> FindPathConflicts(IReadOnlyList<string> packages, Action<string> log)
    {
        // Собираем все притязания, а потом решаем по каждому пути. Пакет, у которого под
        // этот путь нет данных, — заготовка: настоящего спора за данные нет, и смену из-за
        // неё не останавливаем (живой случай 13.12: старый пустой Roblox рядом с рабочим).
        var claims = new Dictionary<string, List<(string Package, bool HasData)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            AppProfile profile;
            try
            {
                profile = ConfigStore.Load(package).Profiles[0];
            }
            catch
            {
                continue;
            }

            foreach (var link in profile.AllLinks())
            {
                string source;
                bool hasData;
                try
                {
                    source = Path.GetFullPath(PathTokens.Expand(link.Source, profile)).TrimEnd('\\');
                    hasData = PackageVerifier.HasContent(PathTokens.Expand(link.Target, profile));
                }
                catch
                {
                    continue;
                }

                if (!claims.TryGetValue(source, out var list))
                {
                    claims[source] = list = [];
                }

                if (!list.Any(c => c.Package.Equals(package, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add((package, hasData));
                }
            }
        }

        var conflicts = new List<string>();
        foreach (var (source, list) in claims)
        {
            if (list.Count < 2)
            {
                continue;
            }

            var withData = list.Where(c => c.HasData).ToList();
            if (withData.Count <= 1)
            {
                foreach (var stub in list.Where(c => !c.HasData))
                {
                    log($"  ⚠ {source} — «{stub.Package}» пустая заготовка (данных под этот путь нет); рабочий: «{withData.FirstOrDefault().Package ?? "—"}». Её можно убрать.");
                }

                continue;
            }

            var message = $"{source} — на него претендуют {string.Join(" и ", withData.Select(c => $"«{c.Package}»"))}";
            conflicts.Add(message);
            log("  ⚠ " + message);
        }

        return conflicts;
    }
}

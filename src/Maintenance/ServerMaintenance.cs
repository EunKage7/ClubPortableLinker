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
    IReadOnlyList<string> ImageNeeds,
    IReadOnlyList<WatchNote>? Notes = null,
    PackageVerificationReport? Report = null)
{
    /// <summary>Что линкер поправил сам и что осталось человеку — по-русски, для итога.</summary>
    public IReadOnlyList<WatchNote> WatchNotes => Notes ?? [];

    /// <summary>Находки проверки (после правок): отчёт смены берёт их отсюда, а не проверяет пакет ещё раз.</summary>
    public IReadOnlyList<PackageVerificationIssue> VerifyIssues => Report?.Issues ?? [];
}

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
        Action<string> log,
        WatchOptions? options = null,
        Action<int, string>? progress = null,
        CancellationToken stop = default)
    {
        options ??= new WatchOptions();
        var results = new List<PackageServiceResult>();

        // Какие пути Windows уже занял каждый пакет: новую папку соседа своей не считаем.
        Dictionary<string, List<string>>? claims = null;
        IReadOnlyCollection<string> OthersPaths(string package)
        {
            claims ??= packages.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, SourcesOf, StringComparer.OrdinalIgnoreCase);
            return claims.Where(c => !c.Key.Equals(package, StringComparison.OrdinalIgnoreCase)).SelectMany(c => c.Value).ToList();
        }

        var number = 0;
        foreach (var package in packages)
        {
            // Останавливаемся только между пакетами: правка пакета доводится до конца.
            stop.ThrowIfCancellationRequested();
            progress?.Invoke(++number, Path.GetFileName(package.TrimEnd('\\')));
            log("");
            log($"=== {package}");
            var problems = new List<string>();
            var notes = new List<WatchNote>();
            var profileName = Path.GetFileName(package.TrimEnd('\\'));
            var state = PackageState.Broken;
            var total = 0;
            var invisibleBefore = 0;
            var captured = 0;
            PackageVerificationReport? report = null;

            try
            {
                report = PackageVerifier.Verify(package);
                state = report.State;
                profileName = report.ProfileName ?? profileName;
                log($"  состояние: {report.StateText}");

                problems = ProblemsOf(report);
                foreach (var problem in problems)
                {
                    log("  ✖ " + problem);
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

                // Менять пакет можно, только если он цел и файлы в нём те, что записал линкер:
                // иначе мы бы «узаконили» подложенный файл новыми суммами. У сломанного сначала
                // чинят ссылки. --no-capture = «только отчёт»: ничего не меняем.
                var trusted = !report.Issues.Any(i => i.Code is "integrity_mismatch" or "registry_forbidden_key");
                if (captureNewGames && state != PackageState.Broken && trusted)
                {
                    var fixes = new PackageFixes(package, config, profile, coverage, report, options, OthersPaths(package), notes, log);
                    captured = fixes.Run();
                    if (fixes.Failure is { } failure)
                    {
                        // Захват без пересборки батника бесполезен: на клиенте reg не применится.
                        problems.Add(failure);
                        state = PackageState.Broken;
                        log("  ✖ " + failure);
                    }
                    else if (fixes.Changed)
                    {
                        // Итог — по пакету ПОСЛЕ правок, а не до них.
                        report = PackageVerifier.Verify(package);
                        state = report.State;
                        problems = ProblemsOf(report);
                        log($"  после правок: {report.StateText}");
                    }
                }
                else if (captureNewGames && invisibleBefore > 0)
                {
                    log("  захват игр пропущен: сначала почините пакет");
                }

                LinkerSettings.MarkChecked(package, report);
                if (!trusted)
                {
                    notes.Add(new WatchNote(WatchKind.NeedsYou, "integrity_mismatch",
                        "Файлы пакета изменил не линкер, поэтому сам я его не трогаю.",
                        "Перекопируй пакет заново. Если правил его сам, проверь список в журнале и выполни --reseal."));
                }
                else if (state == PackageState.Broken)
                {
                    notes.Add(new WatchNote(WatchKind.NeedsYou, "package_broken",
                        "Пакет сломан: " + (problems.FirstOrDefault() ?? "подробности в журнале"),
                        "Закрой программу и нажми «Починить»."));
                }

                foreach (var note in notes)
                {
                    log($"  {(note.Kind == WatchKind.Fixed ? "✔" : note.Kind == WatchKind.Waiting ? "⏳" : "⚠")} {note.Line}");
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
            if (!options.Quick) try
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
                package, profileName, state, total, invisibleBefore, captured, problems, portability, imageNeeds, notes, report));
        }

        return results;
    }

    // Ошибки пакета. Заготовка, вытесненная другим пакетом, — не ошибка, но оператору надо видеть
    // и её: иначе «не применён» вечно висит без причины.
    private static List<string> ProblemsOf(PackageVerificationReport report) => report.Issues
        .Where(i => i.Severity.Equals("error", StringComparison.OrdinalIgnoreCase) || i.Code is "package_superseded" or "package_empty")
        .Select(i => $"{i.Code}: {i.Message}")
        .ToList();

    private static List<string> SourcesOf(string package)
    {
        try
        {
            return ConfigStore.Load(package).Profiles
                .SelectMany(p => p.AllLinks().Select(l => Path.GetFullPath(PathTokens.Expand(l.Source, p)).TrimEnd('\\')))
                .ToList();
        }
        catch
        {
            return [];   // нечитаемый пакет ни на что не претендует
        }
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
        // Те же места, где ищем ссылки-сироты: раньше списки разошлись, и висячая ссылка в
        // Common Files (BattlEye, EasyAntiCheat) или в корне C: сюда не попадала.
        var roots = PackageVerifier.OrphanScanRoots();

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

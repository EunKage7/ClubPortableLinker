namespace ClubPortableLinker;

// Самопочинка пакета (2026-12-22). Репетиция «чистый ПК» давно умела сказать «служба не вернулась»,
// «окно не открылось», — и на этом всё: причину искал и добавлял человек. Здесь по коду провала
// подбирается лечение, мастер применяет его и репетирует снова (PortWizard.DrillStage).
//
// Правила: только добавляем своё или пересобираем свои же файлы; чужое не берём никогда (фильтры
// те же, что при сборке); одно и то же лечение второй раз не пробуем — не помогло, значит, не оно.
public sealed record SelfFixContext(string PackageFolder, string MainFolder, string? FsSnapshotPath)
{
    // Что уже пробовали за этот запуск мастера.
    public HashSet<string> Tried { get; } = new(StringComparer.OrdinalIgnoreCase);
}

// Fixes — что сделано, человеческими словами (для отчёта). Ask — папки, про которые решает оператор,
// Failed — папки программы, которые забрать не вышло.
public sealed record SelfFixResult(IReadOnlyList<string> Fixes, IReadOnlyList<string> Ask, IReadOnlyList<string> Failed)
{
    public static readonly SelfFixResult Nothing = new([], [], []);
}

public static class PackageSelfFix
{
    private const int MaxKeys = 200;

    // ---------- проверка пакета нашла ошибки ----------

    // Находки, которые FixVerify лечит сам. По этому же списку кнопка «Починить» решает, звать ли его.
    public static bool CanFix(string code) => code is "link_orphan" or "link_foreign_program" or "registry_foreign_key"
        or "registry_forbidden_key" or "registry_multiline_value" or "service_foreign" or "launcher_missing" or "batch_missing" or "batch_outdated" or "batch_user_paths" or "protocol_missing"
        or "com_missing" or "rights_missing" or "settings_outside" or "package_acl_weak";

    // detachForeign: чужая папка уезжает из пакета обратно на C:, а там её может стереть откат. Поэтому
    // только после явного «да» оператора (кнопка «Починить»), мастер сам этого не делает.
    public static IReadOnlyList<string> FixVerify(SelfFixContext context, PackageVerificationReport report, Action<string> log, bool detachForeign = false)
    {
        var fixes = new List<string>();
        var codes = report.Issues.Select(i => i.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(params string[] any) => any.Any(codes.Contains);

        // Файлы пакета кто-то менял мимо линкера. Любая починка перепечатала бы контрольные
        // суммы и спрятала чужую правку — это решает только человек.
        if (Has("integrity_mismatch"))
        {
            return fixes;
        }

        if (Has("link_orphan"))
        {
            Try(context, "orphans", fixes, log, "забрал в пакет ссылки, забытые прежней сборкой",
                () => OrphanLinks.Adopt(context.PackageFolder, true, log) > 0);
        }

        if ((detachForeign || !Has("link_foreign_program"))
            && Has("link_foreign_program", "registry_foreign_key", "registry_forbidden_key", "registry_multiline_value", "service_foreign"))
        {
            Try(context, "clean", fixes, log, "убрал из пакета чужие и запрещённые записи", () =>
            {
                PackageCleaner.Clean(context.PackageFolder, true, log);
                return true;
            });
        }

        // Раньше запуска: программа могла переехать именно в эту папку (новый Epic в AppData), и пока её
        // нет в пакете, запускатель не найти.
        var moved = false;
        if (Has("settings_outside"))
        {
            var root = ConfigStore.ResolvePortableRoot(context.PackageFolder);
            foreach (var folder in AutoPortableBuilder.MissingRuleFolders(ConfigStore.Load(root).Profiles[0], root))
            {
                Try(context, "folder " + folder, fixes, log, FolderTaken(folder), () =>
                {
                    var taken = TryAddFolder(root, folder, log);
                    moved |= taken;
                    return taken;
                });
            }
        }

        if (Has("launcher_missing"))
        {
            Try(context, "launcher", fixes, log, "нашёл, где теперь лежит программа, и поправил запуск",
                () => PackageCleaner.RefreshLaunchers(context.PackageFolder, true, log) > 0);
        }

        if (moved || Has("protocol_missing"))
        {
            Try(context, "protocols", fixes, log, "добавил в пакет ссылки программы (протоколы)", () => Edit(context, log, (root, profile) =>
                AutoPortableBuilder.MissingProtocols(profile, root, WindowsRegistryView.Instance)
                    .Count(key => AutoPortableBuilder.AddOwnRegistryKey(profile, root, key, log)) > 0));
        }

        if (Has("com_missing"))
        {
            Try(context, "com", fixes, log, "добавил в пакет COM-классы программы", () => Edit(context, log, (root, profile) =>
                AutoPortableBuilder.MissingComServers(profile, root, WindowsRegistryView.Instance)
                    .Count(key => AutoPortableBuilder.AddOwnRegistryKey(profile, root, key, log)) > 0));
        }

        // До прав служб: служба, чей файл открыт всем, своих прав не получит. Спрашивать настройку
        // «Закрывать пакеты от записи» не надо: она про фоновое слежение, а здесь человек уже сказал «да».
        var closed = false;
        if (Has("package_acl_weak"))
        {
            Try(context, "acl", fixes, log, "закрыл служебные файлы пакета от записи", () => closed = Close(context.PackageFolder, log));
        }

        // После веток реестра: права раздаются тем, что уже в пакете.
        if (moved || Has("rights_missing", "com_missing") || (closed && RightsMissing(context.PackageFolder)))
        {
            Try(context, "rights", fixes, log, "пакет теперь возвращает права служб и веток реестра",
                () => Edit(context, log, (root, profile) => AutoPortableBuilder.WriteServicesPreRun(profile, root, log) > 0));
        }

        if (Has("batch_missing", "batch_outdated", "batch_user_paths"))
        {
            Try(context, "batch", fixes, log, "пересобрал Run.bat", () => RebuildBatches(context.PackageFolder, log));
        }

        return fixes;
    }

    // Что именно допишет лечение protocol_missing: ветка и команда, которую она запускает.
    public static IReadOnlyList<string> ProtocolPreview(string packageFolder)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        return AutoPortableBuilder.MissingProtocols(ConfigStore.Load(root).Profiles[0], root, WindowsRegistryView.Instance)
            .Select(key => $"{key} → {WindowsRegistryView.Instance.Value(key + @"\shell\open\command", "")}").ToList();
    }

    // ---------- репетиция не прошла ----------

    public static IReadOnlyList<string> FixDrill(SelfFixContext context, DrillResult drill, Action<string> log)
    {
        var fixes = new List<string>();
        var failed = drill.Checks.Where(c => !c.Ok).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);

        if (failed.Contains("service"))
        {
            Try(context, "services", fixes, log, "добавил в пакет регистрацию служб программы",
                () => AutoPortableBuilder.RefreshProfileRules(context.PackageFolder, true, log) == 1);
        }

        if (failed.Contains("registry"))
        {
            Try(context, "registry", fixes, log, "переснял ветки реестра, которые вернулись не полностью", () => Edit(context, log, (_, profile) =>
                RegistryGameCollector.RefreshExistingRegistryFiles(profile, log) > 0));
        }

        if (failed.Contains("games"))
        {
            Try(context, "games", fixes, log, "добавил в пакет игры, которых клиент не увидел бы", () => Edit(context, log, (root, profile) =>
                GameSync.Sync(profile, root, log) > 0));
        }

        if (failed.Overlaps(["run_bat", "run_bat_missing", "link"]))
        {
            Try(context, "batch", fixes, log, "пересобрал Run.bat", () => RebuildBatches(context.PackageFolder, log));
        }

        if (failed.Contains("launch"))
        {
            // Программа не открылась без того, что оставил установщик: берём ветки, которые
            // принадлежат ей (названы её именем или ведут в её папки).
            var added = 0;
            Try(context, "keys", fixes, log, "", () =>
            {
                Edit(context, log, (root, profile) => (added = AddMissingKeys(context, drill.InstallerKeys, root, profile, log)) > 0);
                return false;
            });
            if (added > 0)
            {
                fixes.Add($"добавил в пакет недостающие ветки реестра программы: {added}");
            }

            Try(context, "launcher", fixes, log, "поправил путь запуска программы",
                () => PackageCleaner.RefreshLaunchers(context.PackageFolder, true, log) > 0);
        }

        return fixes;
    }

    private static int AddMissingKeys(SelfFixContext context, IReadOnlyList<string> installerKeys, string root, AppProfile profile, Action<string> log)
    {
        var registry = WindowsRegistryView.Instance;
        var folders = RollbackDrill.ProgramRoots(profile, root);
        var candidates = installerKeys.ToList();
        try
        {
            // Без снимка «до установки» (программа уже стояла) ветки ищет разведка.
            var report = ProgramFootprint.Analyze(context.MainFolder, profile.Name);
            candidates.AddRange(report.TakenRegistry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log("Разведка не удалась: " + ex.Message);
        }

        var covered = GameSync.ReadCoveredRegistryKeys(profile);
        var added = 0;
        foreach (var key in candidates.Distinct(StringComparer.OrdinalIgnoreCase)
                     .SelectMany(k => AutoPortableBuilder.OwnRegistryKeysWithin(profile.Name, context.MainFolder, k, folders, registry))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (added >= MaxKeys)
            {
                log($"Веток больше {MaxKeys} — остальные не беру: это уже не похоже на одну программу.");
                break;
            }

            if (covered.Any(c => GameSync.KeyCoveredBy(key, c))
                || !AutoPortableBuilder.AddOwnRegistryKey(profile, root, key, log))
            {
                continue;
            }

            log($"  + ветка программы: {key}");
            covered.Add(key);
            added++;
        }

        return added;
    }

    // ---------- папки, куда программа пишет мимо пакета ----------

    public static SelfFixResult AddWrittenFolders(SelfFixContext context, IReadOnlyCollection<string> written, Action<string> log)
    {
        if (written.Count == 0)
        {
            return SelfFixResult.Nothing;
        }

        var root = ConfigStore.ResolvePortableRoot(context.PackageFolder);
        var profile = ConfigStore.Load(root).Profiles[0];
        var snapshot = context.FsSnapshotPath is null ? null : new WizardBackend().LoadJson<InstallSnapshot>(context.FsSnapshotPath);
        var before = snapshot?.Directories.Select(d => Path.GetFullPath(d.Path).TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownRoots = snapshot?.Directories.Select(d => Path.GetFullPath(d.Root).TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = AutoPortableBuilder.FindMissingFolders(profile.Name, context.MainFolder, written, Covered(profile, root),
            // «Не было» говорим, только если снимок этот корень вообще знал.
            folder => before is null || !knownRoots!.Contains(Path.GetDirectoryName(folder) ?? "") ? null : before.Contains(folder),
            IsLink);

        var fixes = new List<string>();
        var failed = new List<string>();
        foreach (var folder in missing.Take.Where(f => Directory.Exists(f) && context.Tried.Add("folder " + f)))
        {
            if (TryAddFolder(root, folder, log))
            {
                fixes.Add(FolderTaken(folder));
            }
            else
            {
                failed.Add(folder);
            }
        }

        return new SelfFixResult(fixes, [.. missing.Ask.Where(f => Directory.Exists(f) && context.Tried.Add("ask " + f))], failed);
    }

    public static string FolderTaken(string folder) => $"забрал в пакет папку, куда программа пишет свои данные: {folder}";

    private static List<string> Covered(AppProfile profile, string root) =>
        [.. profile.AllLinks().Select(l => Path.GetFullPath(PathTokens.Expand(l.Source, profile)).TrimEnd('\\')), root.TrimEnd('\\')];

    // Диск кончился, антивирус держит манифест — пакет уже собран, мастер из-за этого не роняем:
    // папка попадёт в «не смог забрать», а состояние пакета покажет проверка.
    public static bool TryAddFolder(string packageFolder, string folder, Action<string> log)
    {
        try
        {
            return AddFolder(packageFolder, folder, log);
        }
        catch (Exception ex)
        {
            log($"Не смог забрать {folder}: {ex.Message}");
            return false;
        }
    }

    // Одна папка: правило в манифест → перенос со ссылкой. Не вышло, и данные на месте — правило
    // убираем; если часть уже переехала, оставляем: повторное применение довезёт остаток.
    private static bool AddFolder(string packageFolder, string folder, Action<string> log)
    {
        if (!Directory.Exists(folder) || IsLink(folder) || AutoPortableBuilder.NewLink(folder) is not { } link)
        {
            return false;
        }

        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var config = ConfigStore.Load(root);
        var profile = config.Profiles[0];
        if (Covered(profile, root).Any(c => ProgramFootprint.IsUnder(folder, c) || ProgramFootprint.IsUnder(c, folder)))
        {
            return false;
        }

        log($"Переношу в пакет: {folder}");
        profile.Links.Add(link);
        ConfigStore.SavePackage(root, config);
        var ok = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.All), log).Success;
        var target = PathTokens.Expand(link.Target, profile);
        if (!ok && !IsLink(folder) && !(Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()))
        {
            profile.Links.Remove(link);
            ConfigStore.SavePackage(root, config);
        }

        PackageIntegrity.Write(root, log);
        return ok;
    }

    // ---------- служебное ----------

    private static void Try(SelfFixContext context, string key, List<string> fixes, Action<string> log, string done, Func<bool> action)
    {
        if (!context.Tried.Add(key))
        {
            return;
        }

        try
        {
            if (action())
            {
                fixes.Add(done);
            }
        }
        catch (Exception ex)
        {
            // Лечение не должно ронять мастер: пакет собран, итог всё равно честно покажет репетиция.
            log($"Починка «{key}» не удалась: {ex.Message}");
        }
    }

    private static bool Close(string packageFolder, Action<string> log)
    {
        if (!PortableEngine.IsAdministrator())
        {
            log("Закрыть пакет от записи может только администратор: запусти линкер от имени администратора.");
            return false;
        }

        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        return PackageAcl.Harden(root, ConfigStore.Load(root).Profiles[0], log);
    }

    private static bool RightsMissing(string packageFolder)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        return AutoPortableBuilder.MissingRights(ConfigStore.Load(root).Profiles[0], root).Count > 0;
    }

    // Правка манифеста и его .reg: сохранить, пересобрать Run.bat, обновить контрольные суммы.
    private static bool Edit(SelfFixContext context, Action<string> log, Func<string, AppProfile, bool> change)
    {
        var root = ConfigStore.ResolvePortableRoot(context.PackageFolder);
        var config = ConfigStore.Load(root);
        if (!change(root, config.Profiles[0]))
        {
            return false;
        }

        ConfigStore.SavePackage(root, config);
        return RebuildBatches(root, log);
    }

    private static bool RebuildBatches(string packageFolder, Action<string> log)
    {
        var root = ConfigStore.ResolvePortableRoot(packageFolder);
        var ok = PortableEngine.Execute(ConfigStore.Load(root).Profiles[0], new ExecutionOptions(true, OperationMode.Batches), log).Success;
        PackageIntegrity.Write(root, log);
        return ok;
    }

    private static bool IsLink(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    // ---------- не вышло: что сказать оператору ----------

    // Без терминов: что случилось и что нажать. Технические подробности остаются в журнале.
    public static IReadOnlyList<string> Explain(DrillResult drill)
    {
        var advice = new List<string>();
        // Run.bat сам назвал причину — антивирус тут ни при чём, и повтор не поможет.
        if (drill.Checks.Any(c => !c.Ok && c.Code == "complaints" && c.Detail.Contains("НЕ импортирован", StringComparison.Ordinal)))
        {
            advice.Add(@"Run.bat не пропустил ветку реестра программы: посчитал её опасной. Какую — видно в файле .portable\Logs\run.log в папке пакета. Открой «Обслуживание» и проверь этот пакет.");
            return advice;
        }

        foreach (var code in drill.Checks.Where(c => !c.Ok).Select(c => c.Code).Distinct())
        {
            advice.Add(code switch
            {
                "busy" => "Программа ещё работает и держит свои файлы. Закрой её (проверь значки у часов) и нажми «Портировать» ещё раз.",
                "backup" => "Не хватило места или прав на игровом диске, чтобы сохранить копию реестра. Освободи место и нажми «Портировать» ещё раз.",
                "launch" => "На чистом ПК программа не открыла окно. Запусти её сам через Run.bat в папке пакета: если просит вход, обновление или установку компонента — пройди это, закрой программу и нажми «Портировать» ещё раз.",
                "service" => "Программе нужна служба Windows, а пакет не смог её завести. Переустанови программу её же установщиком и нажми «Портировать», выбрав этот установщик.",
                "games" => "Лаунчер на чистом ПК не увидит часть игр. Открой его, проверь, что игры стоят на игровом диске, закрой и нажми «Портировать» ещё раз.",
                "registry" => "Часть настроек программы не вернулась на чистом ПК. Запусти программу один раз как обычно, закрой и нажми «Портировать» ещё раз.",
                "link" or "run_bat" or "run_bat_missing" or "complaints" => "Run.bat не смог вернуть всё на место. Закрой программу, проверь, что антивирус не блокирует Run.bat, и нажми «Портировать» ещё раз.",
                _ => "Пакет не прошёл проверку. Открой раздел «Обслуживание», проверь этот пакет и нажми «Портировать» ещё раз."
            });
        }

        return [.. advice.Distinct()];
    }
}
